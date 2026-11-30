// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Models;
using DeskBox.Helpers;
using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;
using DeskBox.Services.Distribution;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

/// <summary>
/// Partial class containing Storage logic for WidgetManager.
/// </summary>
public sealed partial class WidgetManager
{

    public void SyncMappedWidgetShortcut(string widgetId)
    {
        var config = FindConfig(widgetId);
        if (config is null || IsDeleted(widgetId))
        {
            return;
        }

        SyncMappedWidgetShortcut(config);
    }

    /// <summary>
    /// Recreates the managed storage root and syncs mapped-widget shortcuts.
    /// Returns false when the root cannot be created (e.g. its drive is
    /// currently detached); callers must treat that as non-fatal so widget
    /// restoration continues without the root.
    /// </summary>
    public bool SyncStorageFolderEntries()
    {
        string rootPath = GetManagedStorageRootPath();
        try
        {
            Directory.CreateDirectory(rootPath);
        }
        catch (Exception ex)
        {
            // A detached drive must not abort the rest of startup: widgets
            // restore with unavailable folders and reconnect when the drive
            // returns.
            App.Log($"[WidgetManager] Managed storage root is unavailable ('{rootPath}'): {ex.Message}");
            return false;
        }

        var activeWidgetIds = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.File && !IsDeleted(widget.Id))
            .Select(widget => widget.Id)
            .ToHashSet(StringComparer.Ordinal);

        bool syncMappedShortcuts = _settingsService.Settings.FileWidget.SyncMappedWidgetShortcuts;
        if (syncMappedShortcuts)
        {
            RemoveStaleMappedWidgetShortcuts(rootPath, activeWidgetIds);
        }
        else
        {
            RemoveAllMappedWidgetShortcuts(rootPath);
        }

        var activeManagedNames = new List<string>();
        foreach (var config in _settingsService.Settings.Widgets
                     .Where(widget => widget.WidgetKind == WidgetKind.File && !IsDeleted(widget.Id))
                     .ToList())
        {
            if (config.FollowsDefaultStoragePath)
            {
                if (!string.IsNullOrWhiteSpace(config.MappedFolderPath))
                {
                    // Only stamp ownership inside rootPath when this widget's
                    // physical folder actually resides directly under rootPath.
                    if (ManagedStoragePathService.IsDirectChildOfRoot(config.MappedFolderPath, rootPath))
                    {
                        string folderName = Path.GetFileName(
                            Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.MappedFolderPath)));
                        if (!string.IsNullOrWhiteSpace(folderName))
                        {
                            activeManagedNames.Add(folderName);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(config.ManagedFolderName))
                {
                    activeManagedNames.Add(config.ManagedFolderName);
                }

                continue;
            }

            if (syncMappedShortcuts)
            {
                SyncMappedWidgetShortcut(config);
            }
        }

        ManagedStorageOwnershipFileOps.RegisterManagedFolders(
            rootPath,
            activeManagedNames,
            ManagedStorageMigrationService.TemporaryFolderName);
        EnsureManagedStorageRootWatcherStarted();

        return true;
    }

    public bool CanCleanupManagedStorageForWidget(string widgetId)
    {
        var config = FindConfig(widgetId);
        return config is not null &&
               IsDefaultManagedStorageFolder(config.MappedFolderPath) &&
               config.FollowsDefaultStoragePath &&
               Directory.Exists(config.MappedFolderPath);
    }

    internal Func<IReadOnlySet<string>>? SiblingChannelActivePathsProvider { get; set; }

    public IReadOnlyList<ManagedStorageFolderCleanupCandidate> GetOrphanManagedStorageFolders()
    {
        string rootPath = SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath);
        if (!Directory.Exists(rootPath))
        {
            return [];
        }

        bool rootIsValid = ManagedStoragePathService
            .ValidateStorageRootCandidate(rootPath, AppDistributionService.Current.IsMicrosoftStore)
            .IsValid;
        ManagedStorageOwnershipSnapshot ownership = ManagedStorageOwnershipFileOps.ReadSnapshot(rootPath);
        if (!rootIsValid && !ownership.HasManifest)
        {
            return [];
        }

        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _settingsService.MutateGraphUnderLock(() =>
        {
            foreach (WidgetConfig widget in _settingsService.Settings.Widgets)
            {
                if (widget.WidgetKind == WidgetKind.File &&
                    widget.FollowsDefaultStoragePath &&
                    !IsDeleted(widget.Id))
                {
                    foreach (string possiblePath in GetPossibleManagedStoragePaths(widget, rootPath))
                    {
                        activePaths.Add(possiblePath);
                    }
                }
            }
        });
        activePaths.UnionWith(GetSiblingChannelProtectedFolderPaths());

        return Directory.EnumerateDirectories(rootPath)
            .Select(Path.GetFullPath)
            .Where(path => !ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                path,
                ManagedStorageMigrationService.TemporaryFolderName))
            .Where(path => IsOwnedOrphanFolderCandidate(path, rootIsValid, ownership))
            .Where(path => !activePaths.Contains(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            .Select(path => new ManagedStorageFolderCleanupCandidate(
                Path.GetFileName(path),
                path,
                CountDirectoryEntries(path)))
            .OrderBy(candidate => candidate.Name, NaturalStringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task MoveOrphanManagedStorageFolderContentsToDesktopAsync(string folderPath)
    {
        string normalizedPath = ValidateOrphanManagedStorageFolderPath(folderPath);
        await MoveManagedFolderContentsToDesktopAsync(normalizedPath);
        ManagedStorageOwnershipFileOps.UnregisterRemovedOrphanFolder(
            GetManagedStorageRootPath(),
            Path.GetFileName(normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
    }

    public async Task DeleteOrphanManagedStorageFolderAsync(
        string folderPath,
        IntPtr ownerWindowHandle = default)
    {
        string normalizedPath = ValidateOrphanManagedStorageFolderPath(folderPath);
        IntPtr ownerHandle = Directory.Exists(normalizedPath) &&
            ShouldPassOwnerWindowForManagedDelete(normalizedPath)
                ? ownerWindowHandle
                : IntPtr.Zero;
        if (!await _fileService.DeleteEntryAsync(
                normalizedPath,
                recycle: _recycleManagedFolderDeletes,
                ownerHandle))
        {
            // The settings page reports "deleted" on success; a silent no-op
            // would promise a deletion that never happened.
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
        }

        ManagedStorageOwnershipFileOps.UnregisterRemovedOrphanFolder(
            GetManagedStorageRootPath(),
            Path.GetFileName(normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
    }

    // Test hosts construct this manager without a localization service;
    // the key itself is the best available fallback message there.
    private string LocalizeOrKey(string key)
        => _localizationService?.T(key) ?? key;

    public async Task<int> RestoreOrphanManagedStorageFoldersAsync(IEnumerable<string> folderPaths)
    {
        int restoredCount = 0;
        bool canCreateWindow = CanCreateWidgetWindowOnCurrentThread();
        foreach (var folderPath in folderPaths)
        {
            string normalizedPath = ValidateOrphanManagedStorageFolderPath(folderPath);
            if (!Directory.Exists(normalizedPath))
            {
                continue;
            }

            string folderName = Path.GetFileName(normalizedPath);
            var config = new WidgetConfig
            {
                Name = string.IsNullOrWhiteSpace(folderName)
                    ? _localizationService.T("Widget.DefaultNameShort")
                    : folderName,
                WidgetKind = WidgetKind.File,
                MappedFolderPath = normalizedPath,
                FollowsDefaultStoragePath = true,
                ManagedFolderName = folderName,
                BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
                Width = _settingsService.Settings.DefaultWidgetWidth,
                Height = _settingsService.Settings.DefaultWidgetHeight,
                IsVisible = true,
                IsDisabled = false
            };

            ApplyNewWidgetPlacement(config);
            _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
            _settingsService.Settings.Widgets.Add(config);
            ManagedStorageOwnershipFileOps.RegisterManagedFolders(
                GetManagedStorageRootPath(),
                [folderName],
                ManagedStorageMigrationService.TemporaryFolderName);
            if (canCreateWindow)
            {
                await CreateWidgetFromConfigAsync(config, revealAfterCreate: true);
            }
            restoredCount++;
            App.Log($"[WidgetManager] Restored orphan managed storage folder as widget: {normalizedPath} -> {config.Id}");
        }

        if (restoredCount > 0)
        {
            await _settingsService.SaveAsync();
        }

        return restoredCount;
    }

    public async Task NotifyItemsMovedOutAsync(string widgetId, IEnumerable<string> sourcePaths)
    {
        if (IsDeleted(widgetId))
        {
            return;
        }

        string[] paths = sourcePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length == 0)
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => NotifyItemsMovedOutAsync(widgetId, paths));
            return;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is not { } fileSurface)
        {
            App.Log(
                $"[WidgetManager] Moved-out refresh target not loaded " +
                $"widget={widgetId} paths={paths.Length}");
            return;
        }

        await fileSurface.ViewModel.HandleItemsMovedOutAsync(paths);
        fileSurface.Surface?.NotifyItemsMovedOutFromExternalWidget();
    }

    public async Task RefreshFileWidgetsAfterUndoAsync(
        string? targetWidgetId = null,
        IReadOnlyCollection<string>? restoredPaths = null,
        IReadOnlyDictionary<string, string>? sourceToRestoredPathMap = null)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RefreshFileWidgetsAfterUndoAsync(
                targetWidgetId,
                restoredPaths,
                sourceToRestoredPathMap));
            return;
        }

        bool hasRestored = restoredPaths is { Count: > 0 } || sourceToRestoredPathMap is { Count: > 0 };
        if (!string.IsNullOrWhiteSpace(targetWidgetId) &&
            FindLoadedFileWidgetAdapter(targetWidgetId) is { } targetAdapter)
        {
            await targetAdapter.ViewModel.RefreshFolderContentsAsync();
            if (hasRestored)
            {
                _ = targetAdapter.ViewModel.RestoreDepartedStackMemberships(
                    restoredPaths ?? Array.Empty<string>(),
                    sourceToRestoredPathMap);
            }
            targetAdapter.Surface?.NotifyItemsMovedOutFromExternalWidget();
            return;
        }

        foreach (WidgetConfig cfg in _settingsService.Settings.WidgetLayout.Widgets)
        {
            if (cfg.WidgetKind == WidgetKind.File &&
                FindLoadedFileWidgetAdapter(cfg.Id) is { } adapter)
            {
                await adapter.ViewModel.RefreshFolderContentsAsync();
                if (hasRestored)
                {
                    _ = adapter.ViewModel.RestoreDepartedStackMemberships(
                        restoredPaths ?? Array.Empty<string>(),
                        sourceToRestoredPathMap);
                }
                adapter.Surface?.NotifyItemsMovedOutFromExternalWidget();
            }
        }
    }

    private void SetManagedStorageMigrationBusy(IEnumerable<string> widgetIds, bool isBusy)
    {
        string[] snapshot = widgetIds.Distinct(StringComparer.Ordinal).ToArray();
        if (snapshot.Length == 0)
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(() => SetManagedStorageMigrationBusy(snapshot, isBusy));
            return;
        }

        foreach (string widgetId in snapshot)
        {
            FindLoadedFileWidgetAdapter(widgetId)?.SetMigrationBusy(isBusy);
        }
    }

    private async Task RenameManagedWidgetFolderAsync(WidgetConfig config, string newName)
    {
        if (!config.FollowsDefaultStoragePath)
        {
            return;
        }

        string rootPath = GetManagedStorageRootPath();
        string currentFolderPath = string.IsNullOrWhiteSpace(config.MappedFolderPath)
            ? Path.Combine(rootPath, config.ManagedFolderName ?? string.Empty)
            : Path.GetFullPath(config.MappedFolderPath);
        string currentFolderName = string.IsNullOrWhiteSpace(config.ManagedFolderName)
            ? Path.GetFileName(currentFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : config.ManagedFolderName;

        string desiredFolderName = FileService.SanitizeFileSystemName(newName);
        if (string.IsNullOrWhiteSpace(desiredFolderName))
        {
            desiredFolderName = _localizationService.T("Widget.ManagedFolderBaseName");
        }

        string destinationFolderPath = Path.Combine(rootPath, desiredFolderName);

        if (!Directory.Exists(currentFolderPath))
        {
            // Self-heal when the backing folder was already renamed externally
            // before the debounced watcher caught up, or on filesystems without
            // FileId when the user renames the widget title to match the new folder.
            if (DeskBox.Services.Storage.WidgetFolderIdentityService.TryGetPersistedIdentity(
                    config,
                    out DeskBox.Services.Storage.WidgetFolderObjectIdentity expectedId))
            {
                DeskBox.Services.Storage.FolderIdentityResolution resolution =
                    DeskBox.Services.Storage.WidgetFolderIdentityService.ResolveMissingFolderByIdentity(
                        currentFolderPath,
                        expectedId,
                        BuildOtherWidgetsClaimedPaths(config.Id));
                if (resolution.Kind == DeskBox.Services.Storage.FolderIdentityResolutionKind.Found &&
                    !string.IsNullOrWhiteSpace(resolution.Path) &&
                    Directory.Exists(resolution.Path))
                {
                    string recoveredPath = GetExactDiskDirectoryPath(resolution.Path);
                    WidgetPathRebaseHelper.RebaseFolderTree(config, currentFolderPath, recoveredPath);
                    if (_settingsService.OrganizationHistory.RebaseWidgetDirectory(
                            config.Id,
                            currentFolderPath,
                            recoveredPath,
                            refreshCopiedDestinationIdentities: false))
                    {
                        await _settingsService.OrganizationHistory.SaveCheckedAsync();
                    }

                    if (_organizerService?.DesktopIconPositions is not null)
                    {
                        await _organizerService.DesktopIconPositions.RelocateDirectoryPrefixAsync(
                            currentFolderPath,
                            recoveredPath);
                    }

                    currentFolderPath = recoveredPath;
                    currentFolderName = Path.GetFileName(
                        currentFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    config.MappedFolderPath = currentFolderPath;
                    if (ManagedStoragePathService.IsDirectChildOfRoot(currentFolderPath, rootPath))
                    {
                        config.ManagedFolderName = currentFolderName;
                    }
                }
            }

            if (!Directory.Exists(currentFolderPath))
            {
                if (!IsManagedWidgetNameInUse(newName, desiredFolderName, config.Id) &&
                    Directory.Exists(destinationFolderPath) &&
                    !StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(destinationFolderPath))
                {
                    EnsureFileWidgetPathAvailable(
                        destinationFolderPath,
                        excludedWidgetId: config.Id,
                        candidateFollowsDefaultStoragePath: true);
                    ManagedStorageOwnershipSnapshot missingAdoptOwnership =
                        ManagedStorageOwnershipFileOps.ReadSnapshot(rootPath);
                    if (!missingAdoptOwnership.ForeignFolders.Contains(desiredFolderName))
                    {
                        WidgetPathRebaseHelper.RebaseFolderTree(
                            config,
                            currentFolderPath,
                            destinationFolderPath);
                        config.ManagedFolderName = desiredFolderName;
                        config.MappedFolderPath = destinationFolderPath;
                        _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
                        if (_settingsService.OrganizationHistory.RebaseWidgetDirectory(
                                config.Id,
                                currentFolderPath,
                                destinationFolderPath,
                                refreshCopiedDestinationIdentities: false))
                        {
                            await _settingsService.OrganizationHistory.SaveCheckedAsync();
                        }

                        if (_organizerService?.DesktopIconPositions is not null)
                        {
                            await _organizerService.DesktopIconPositions.RelocateDirectoryPrefixAsync(
                                currentFolderPath,
                                destinationFolderPath);
                        }

                        ManagedStorageOwnershipFileOps.RecordManagedFolderRename(
                            rootPath,
                            currentFolderName,
                            desiredFolderName,
                            ManagedStorageMigrationService.TemporaryFolderName);
                        await RefreshFileWidgetAsync(config.Id);
                        return;
                    }
                }

                throw new DirectoryNotFoundException(currentFolderPath);
            }
        }

        if (string.Equals(currentFolderName, desiredFolderName, StringComparison.OrdinalIgnoreCase))
        {
            config.ManagedFolderName = currentFolderName;
            config.MappedFolderPath = currentFolderPath;
            _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
            ManagedStorageOwnershipFileOps.RegisterManagedFolders(
                rootPath,
                [currentFolderName],
                ManagedStorageMigrationService.TemporaryFolderName);
            await RefreshFileWidgetAsync(config.Id);
            return;
        }

        if (IsManagedWidgetNameInUse(newName, desiredFolderName, config.Id))
        {
            throw new InvalidOperationException(_localizationService.T("Widget.Error.ManagedFolderNameExists"));
        }

        if (!string.Equals(currentFolderPath, destinationFolderPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(destinationFolderPath))
        {
            bool currentFolderIsEmpty = !Directory.EnumerateFileSystemEntries(currentFolderPath).Any();
            if (!currentFolderIsEmpty)
            {
                // Both sides hold files and merging them could shadow either
                // copy, so the rename stays blocked with an accurate message
                // (the folder usually belongs to a closed widget, #113).
                throw new InvalidOperationException(_localizationService.T("Widget.Error.ManagedFolderNameUnavailable"));
            }

            // Never adopt a folder a live widget already claims (a mapped
            // widget's folder can sit under the managed root when the root
            // moved around it): two widgets sharing one directory means the
            // first "close and delete files" wipes the other's contents.
            // The shared resolved-path guard is required here — a junction
            // or symlink alias resolves to the claimed physical directory
            // while comparing lexical paths would wave it through.
            // Whether the destination is genuinely a closed widget's kept
            // folder is unprovable — RemoveWidgetImmediate drops the config
            // and only the id tombstone survives — so live-claim exclusion
            // is the only enforceable guard.
            EnsureFileWidgetPathAvailable(
                destinationFolderPath,
                excludedWidgetId: config.Id,
                candidateFollowsDefaultStoragePath: true);
            ManagedStorageOwnershipSnapshot renameOwnership =
                ManagedStorageOwnershipFileOps.ReadSnapshot(rootPath);
            if (renameOwnership.ForeignFolders.Contains(desiredFolderName))
            {
                throw new InvalidOperationException(
                    _localizationService.T("Widget.Error.ManagedFolderNameUnavailable"));
            }

            // Release ReadDirectoryChangesW on currentFolderPath before
            // deleting the adopted-out empty directory so the live watcher
            // does not surface a spurious ERROR_ACCESS_DENIED (5) fault.
            using IDisposable adoptEchoGuard = SuppressExternalRenameEcho(currentFolderPath, destinationFolderPath);
            await SuspendFileWidgetWatchersAsync(config.Id);
            bool adoptionRefreshed = false;
            try
            {
                // The empty current folder is the default folder a fresh widget
                // got; the existing destination is the managed folder a closed
                // widget kept behind on purpose. Adopt it as the storage
                // location instead of dead-ending the name (feedback #113):
                // nothing inside either folder is moved, merged, or deleted, and
                // the kept contents show up in the widget again.
                Directory.Delete(currentFolderPath);
                App.Log(
                    $"[WidgetManager] Managed folder rename adopted the existing " +
                    $"folder '{destinationFolderPath}' for widget '{config.Id}'");

                WidgetPathRebaseHelper.RebaseFolderTree(
                    config,
                    currentFolderPath,
                    destinationFolderPath);
                config.ManagedFolderName = desiredFolderName;
                config.MappedFolderPath = destinationFolderPath;
                _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
                if (_settingsService.OrganizationHistory.RebaseWidgetDirectory(
                        config.Id,
                        currentFolderPath,
                        destinationFolderPath,
                        refreshCopiedDestinationIdentities: false))
                {
                    await _settingsService.OrganizationHistory.SaveCheckedAsync();
                }
                if (_organizerService?.DesktopIconPositions is not null)
                {
                    await _organizerService.DesktopIconPositions.RelocateDirectoryPrefixAsync(
                        currentFolderPath,
                        destinationFolderPath);
                }
                ManagedStorageOwnershipFileOps.RecordManagedFolderRename(
                    rootPath,
                    currentFolderName,
                    desiredFolderName,
                    ManagedStorageMigrationService.TemporaryFolderName);

                await RefreshFileWidgetAsync(config.Id);
                adoptionRefreshed = true;
            }
            finally
            {
                if (!adoptionRefreshed)
                {
                    await ResumeFileWidgetWatchersIfStoppedAsync(config.Id);
                }
            }

            return;
        }
        else if (File.Exists(destinationFolderPath))
        {
            // A file holds the name: the widget needs a directory and there
            // is nothing safe to adopt here.
            throw new InvalidOperationException(_localizationService.T("Widget.Error.ManagedFolderNameUnavailable"));
        }

        using IDisposable moveEchoGuard = SuppressExternalRenameEcho(currentFolderPath, destinationFolderPath);
        await SuspendFileWidgetWatchersAsync(config.Id);
        bool moveRefreshed = false;
        try
        {
            if (!string.Equals(currentFolderPath, destinationFolderPath, StringComparison.OrdinalIgnoreCase) &&
                !Directory.Exists(destinationFolderPath))
            {
                await Task.Run(() => MoveManagedFolderWithRetry(currentFolderPath, destinationFolderPath));
            }

            WidgetPathRebaseHelper.RebaseFolderTree(
                config,
                currentFolderPath,
                destinationFolderPath);
            config.ManagedFolderName = desiredFolderName;
            config.MappedFolderPath = destinationFolderPath;
            _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
            if (_settingsService.OrganizationHistory.RebaseWidgetDirectory(
                    config.Id,
                    currentFolderPath,
                    destinationFolderPath,
                    refreshCopiedDestinationIdentities: false))
            {
                await _settingsService.OrganizationHistory.SaveCheckedAsync();
            }
            if (_organizerService?.DesktopIconPositions is not null)
            {
                await _organizerService.DesktopIconPositions.RelocateDirectoryPrefixAsync(
                    currentFolderPath,
                    destinationFolderPath);
            }
            ManagedStorageOwnershipFileOps.RecordManagedFolderRename(
                rootPath,
                currentFolderName,
                desiredFolderName,
                ManagedStorageMigrationService.TemporaryFolderName);

            await RefreshFileWidgetAsync(config.Id);
            moveRefreshed = true;
        }
        finally
        {
            if (!moveRefreshed)
            {
                await ResumeFileWidgetWatchersIfStoppedAsync(config.Id);
            }
        }
    }

    private async Task SuspendFileWidgetWatchersAsync(string widgetId)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() =>
            {
                SuspendFileWidgetWatchersCore(widgetId);
                return Task.CompletedTask;
            });
            return;
        }

        SuspendFileWidgetWatchersCore(widgetId);
    }

    private void SuspendFileWidgetWatchersCore(string widgetId)
    {
        FindLoadedFileWidgetAdapter(widgetId)?.ViewModel.SuspendFolderWatchers();
    }

    private async Task ResumeFileWidgetWatchersIfStoppedAsync(string widgetId)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => ResumeFileWidgetWatchersIfStoppedAsync(widgetId));
            return;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is { } fileSurface)
        {
            await fileSurface.ViewModel.ResumeFolderWatchersIfStoppedAsync();
        }
    }

    /// <summary>
    /// A managed-folder rename can be denied by a transient handle (antivirus
    /// scan, search indexer) or a long-lived one (an Explorer window parked
    /// inside the folder). A short bounded retry absorbs the transient class;
    /// the persistent class surfaces as a localized, actionable message
    /// instead of the raw OS denial (feedback 240).
    /// </summary>
    private void MoveManagedFolderWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 3;
        const int retryDelayMilliseconds = 300;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(sourcePath, destinationPath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= maxAttempts)
                {
                    App.Log(
                        "[WidgetManager] Managed folder rename denied after " +
                        $"{attempt} attempts '{sourcePath}': {ex.Message}");
                    throw new IOException(
                        _localizationService.T("Widget.Error.ManagedFolderInUse"),
                        ex);
                }

                Thread.Sleep(retryDelayMilliseconds);
            }
        }
    }

    private void RemoveMappedWidgetShortcut(WidgetConfig config)
    {
        DeleteMappedWidgetShortcut(GetExistingMappedWidgetShortcutPath(config, GetManagedStorageRootPath()), config.Id);
    }

    private void DeleteMappedWidgetShortcut(string shortcutPath, string widgetId)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            !File.Exists(shortcutPath) ||
            !IsDeskBoxMappedWidgetShortcut(shortcutPath, widgetId))
        {
            return;
        }

        try
        {
            File.Delete(shortcutPath);
        }
        catch (Exception ex)
        {
            App.Log($"[MappedShortcut] Failed to delete shortcut '{shortcutPath}': {ex}");
        }
    }

    private void RemoveStaleMappedWidgetShortcuts(string rootPath, ISet<string> activeWidgetIds)
    {
        if (!Directory.Exists(rootPath))
        {
            return;
        }

        foreach (string shortcutPath in Directory.EnumerateFiles(rootPath, "*.lnk", SearchOption.TopDirectoryOnly))
        {
            string? widgetId = GetDeskBoxMappedWidgetShortcutId(shortcutPath);
            if (string.IsNullOrWhiteSpace(widgetId) || activeWidgetIds.Contains(widgetId))
            {
                continue;
            }

            DeleteMappedWidgetShortcut(shortcutPath, widgetId);
        }
    }

    private void RemoveAllMappedWidgetShortcuts(string rootPath)
    {
        if (!Directory.Exists(rootPath))
        {
            return;
        }

        foreach (string shortcutPath in Directory.EnumerateFiles(rootPath, "*.lnk", SearchOption.TopDirectoryOnly))
        {
            string? widgetId = GetDeskBoxMappedWidgetShortcutId(shortcutPath);
            if (string.IsNullOrWhiteSpace(widgetId))
            {
                continue;
            }

            DeleteMappedWidgetShortcut(shortcutPath, widgetId);
        }
    }

    private string GetExistingMappedWidgetShortcutPath(WidgetConfig config, string rootPath)
    {
        if (!Directory.Exists(rootPath))
        {
            return string.Empty;
        }

        return Directory.EnumerateFiles(rootPath, "*.lnk", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(path => IsDeskBoxMappedWidgetShortcut(path, config.Id)) ?? string.Empty;
    }

    private string BuildAvailableMappedShortcutPath(
        string displayName,
        string widgetId,
        string rootPath,
        string currentShortcutPath)
    {
        string shortcutName = FileService.SanitizeFileSystemName(displayName);
        if (string.IsNullOrWhiteSpace(shortcutName))
        {
            shortcutName = _localizationService.T("Widget.MappedShortcutBaseName");
        }

        string desiredPath = Path.Combine(rootPath, $"{shortcutName}.lnk");
        if (!string.IsNullOrWhiteSpace(currentShortcutPath) &&
            string.Equals(Path.GetFullPath(currentShortcutPath), desiredPath, StringComparison.OrdinalIgnoreCase))
        {
            return currentShortcutPath;
        }

        if (CanUseMappedShortcutPath(desiredPath, widgetId))
        {
            return desiredPath;
        }

        int suffix = 2;
        while (true)
        {
            string candidatePath = Path.Combine(rootPath, $"{shortcutName} ({suffix++}).lnk");
            if (CanUseMappedShortcutPath(candidatePath, widgetId))
            {
                return candidatePath;
            }
        }
    }

    private bool CanUseMappedShortcutPath(string shortcutPath, string widgetId)
    {
        if (!File.Exists(shortcutPath) && !Directory.Exists(shortcutPath))
        {
            return true;
        }

        return File.Exists(shortcutPath) && IsDeskBoxMappedWidgetShortcut(shortcutPath, widgetId);
    }

    private static bool IsDeskBoxMappedWidgetShortcut(string shortcutPath, string widgetId)
    {
        return string.Equals(
            GetDeskBoxMappedWidgetShortcutId(shortcutPath),
            widgetId,
            StringComparison.Ordinal);
    }

    private static string? GetDeskBoxMappedWidgetShortcutId(string shortcutPath)
    {
        var shortcut = ShortcutHelper.ReadStoredMetadata(shortcutPath);
        if (shortcut?.Description.StartsWith(ManagedShortcutDescriptionPrefix, StringComparison.Ordinal) != true)
        {
            return null;
        }

        return shortcut.Description[ManagedShortcutDescriptionPrefix.Length..];
    }

    private static string BuildMappedWidgetShortcutDescription(string widgetId)
    {
        return $"{ManagedShortcutDescriptionPrefix}{widgetId}";
    }

    private async Task ApplyWidgetRemovalActionAsync(
        WidgetConfig config,
        WidgetRemovalAction removalAction,
        IntPtr ownerWindowHandle = default)
    {
        if (removalAction == WidgetRemovalAction.RemoveWidgetOnly)
        {
            return;
        }

        if (!config.FollowsDefaultStoragePath || !IsDefaultManagedStorageFolder(config.MappedFolderPath))
        {
            throw new InvalidOperationException(_localizationService.T("Widget.Error.ManagedFolderActionOnlyDefault"));
        }

        string folderPath = Path.GetFullPath(config.MappedFolderPath!);
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        if (DeskBox.Platform.StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(folderPath))
        {
            throw new IOException("Refusing to operate on a symbolic link or mount point.");
        }

        if (removalAction == WidgetRemovalAction.MoveManagedFolderContentsToDesktop)
        {
            await MoveManagedFolderContentsToDesktopAsync(folderPath);
            return;
        }

        if (removalAction == WidgetRemovalAction.DeleteManagedFolder)
        {
            // Local volumes recycle silently as before; on a network volume
            // the Recycle Bin cannot catch a mistake, so route through the
            // interactive Shell confirmation when an owner is available.
            IntPtr ownerHandle = ShouldPassOwnerWindowForManagedDelete(folderPath)
                ? ownerWindowHandle
                : IntPtr.Zero;
            if (!await _fileService.DeleteEntryAsync(
                    folderPath,
                    recycle: _recycleManagedFolderDeletes,
                    ownerHandle))
            {
                // A silent "keep the folder, remove the widget anyway" strands
                // the user's files in an orphaned directory with no feedback.
                // Throwing keeps the widget intact and surfaces the failure.
                throw new InvalidOperationException(
                    LocalizeOrKey("Widget.Error.ManagedFolderDeleteFailed"));
            }
        }
    }

    private async Task MoveManagedFolderContentsToDesktopAsync(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        if (DeskBox.Platform.StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(folderPath))
        {
            throw new IOException("Refusing to move contents from a symbolic link or mount point.");
        }

        string desktopPath = _desktopPathProvider();
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plans = Directory.EnumerateFileSystemEntries(folderPath)
            .Select(path => new FileService.FileTransferPlan(
                path,
                FileService.GetAvailablePath(Path.Combine(desktopPath, Path.GetFileName(path)), reservedPaths)))
            .ToList();

        if (plans.Count > 0)
        {
            string operationId = Guid.NewGuid().ToString("N");
            _organizerService?.AutoOrganizationSuppressions.BeginOperation(operationId, plans);
            try
            {
                var results = await _fileService.ExecuteTransferPlanAsync(plans, move: true);
                _organizerService?.AutoOrganizationSuppressions.CompleteOperation(
                    operationId,
                    results.Select(static result => result.DestinationPath));
                if (results.Count > 0 && _organizerService?.DesktopIconPositions is not null)
                {
                    await _organizerService.DesktopIconPositions.RestoreAfterMoveToDesktopAsync(results);
                }
            }
            catch
            {
                _organizerService?.AutoOrganizationSuppressions.CompleteOperation(
                    operationId,
                    plans.Select(static plan => plan.DestinationPath));
                throw;
            }
        }

        if (!Directory.Exists(folderPath) ||
            !Directory.EnumerateFileSystemEntries(folderPath).Any())
        {
            if (Directory.Exists(folderPath))
            {
                Directory.Delete(folderPath, recursive: false);
            }

            return;
        }

        // Transfer failures come back as per-item results, not exceptions:
        // anything still inside the folder means the move-back did not
        // complete. Report it instead of leaving a half-moved state behind
        // an already-removed widget.
        throw new InvalidOperationException(
            LocalizeOrKey("Widget.Error.ManagedFolderMoveIncomplete"));
    }

    private static bool ShouldPassOwnerWindowForManagedDelete(string path) =>
        FileService.IsNetworkVolumePath(path) ||
        !DeskBox.Platform.FileOperationNativeMethods.CanHeadlessRecyclePath(path);

    private string ValidateOrphanManagedStorageFolderPath(string folderPath)
    {
        string normalizedPath = Path.GetFullPath(folderPath);
        if (!IsDefaultManagedStorageFolder(normalizedPath))
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderCleanupOnlyDefault"));
        }

        string rootPath = GetManagedStorageRootPath();
        bool rootIsValid = ManagedStoragePathService
            .ValidateStorageRootCandidate(rootPath, AppDistributionService.Current.IsMicrosoftStore)
            .IsValid;
        ManagedStorageOwnershipSnapshot ownership = ManagedStorageOwnershipFileOps.ReadSnapshot(rootPath);
        if (ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                normalizedPath,
                ManagedStorageMigrationService.TemporaryFolderName) ||
            !IsOwnedOrphanFolderCandidate(normalizedPath, rootIsValid, ownership))
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderCleanupOnlyDefault"));
        }

        if (!Directory.Exists(normalizedPath))
        {
            return normalizedPath;
        }

        var activePaths = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.File &&
                             widget.FollowsDefaultStoragePath &&
                             !IsDeleted(widget.Id))
            .SelectMany(widget => GetPossibleManagedStoragePaths(
                widget,
                SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        activePaths.UnionWith(GetSiblingChannelProtectedFolderPaths());

        if (activePaths.Contains(normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
        {
            throw new InvalidOperationException(LocalizeOrKey("Widget.Error.ManagedFolderStillActive"));
        }

        return normalizedPath;
    }

    private IReadOnlySet<string> GetSiblingChannelProtectedFolderPaths()
    {
        try
        {
            return SiblingChannelActivePathsProvider?.Invoke() ??
                ChannelCoexistenceService.ReadSiblingActiveManagedFolderPaths();
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private bool IsDefaultManagedStorageFolder(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        string rootPath = SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedPath = Path.GetFullPath(folderPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(rootPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? parentPath = Path.GetDirectoryName(normalizedPath);
        return parentPath is not null &&
               string.Equals(
                   parentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   rootPath,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> GetPossibleManagedStoragePaths(WidgetConfig widget, string rootPath)
    {
        if (!string.IsNullOrWhiteSpace(widget.MappedFolderPath))
        {
            yield return Path.GetFullPath(widget.MappedFolderPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        if (!string.IsNullOrWhiteSpace(widget.ManagedFolderName))
        {
            yield return Path.GetFullPath(Path.Combine(rootPath, widget.ManagedFolderName))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static int CountDirectoryEntries(string folderPath)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folderPath).Count();
        }
        catch
        {
            return 0;
        }
    }

    private string BuildManagedFolderPath(string managedFolderName)
    {
        string rootPath = GetManagedStorageRootPath();
        ManagedStorageOwnershipFileOps.RegisterManagedFolders(
            rootPath,
            [managedFolderName],
            ManagedStorageMigrationService.TemporaryFolderName);
        return Path.Combine(
            rootPath,
            managedFolderName);
    }

    private static bool IsOwnedOrphanFolderCandidate(
        string directoryPath,
        bool rootIsValid,
        ManagedStorageOwnershipSnapshot ownership)
    {
        string folderName = Path.GetFileName(
            directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName) ||
            ownership.ForeignFolders.Contains(folderName))
        {
            return false;
        }

        if (!rootIsValid)
        {
            return ownership.HasManifest && ownership.ManagedFolders.Contains(folderName);
        }

        if (ownership.HasManifest)
        {
            return ownership.ManagedFolders.Contains(folderName);
        }

        return true;
    }

    private async Task CreateInitialManagedWidgetWithFallbackAsync(string? name)
    {
        try
        {
            await CreateManagedWidgetCoreAsync(name, placeForFirstRun: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException &&
                                   !InitialFileWidgetSetupPolicy.HasConfiguredFileWidget(_settingsService.Settings))
        {
            string fallbackRoot = SettingsService.GetDefaultManagedStorageRootPath();
            string currentRoot = GetManagedStorageRootPath();
            if (string.Equals(currentRoot, fallbackRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }

            App.Log(
                $"[WidgetManager] Initial storage root '{currentRoot}' rejected folder creation ({ex.Message}); " +
                $"falling back to '{fallbackRoot}'.");
            _settingsService.Settings.FileWidget.DefaultManagedStorageRootPath = fallbackRoot;
            await CreateManagedWidgetCoreAsync(name, placeForFirstRun: true);
        }
    }

    private string GetManagedStorageRootPath()
    {
        return SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath);
    }

    private string CreateManagedFolderName(
        string displayName,
        string? widgetId = null,
        string? reusableFolderPath = null)
    {
        string baseFolderName = FileService.SanitizeFileSystemName(displayName);
        if (string.IsNullOrWhiteSpace(baseFolderName))
        {
            baseFolderName = _localizationService.T("Widget.ManagedFolderBaseName");
        }

        string rootPath = GetManagedStorageRootPath();
        var usedNames = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.File &&
                             widget.FollowsDefaultStoragePath &&
                             !string.IsNullOrWhiteSpace(widget.ManagedFolderName) &&
                             !string.Equals(widget.Id, widgetId, StringComparison.Ordinal))
            .Select(widget => widget.ManagedFolderName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? reusablePath = string.IsNullOrWhiteSpace(reusableFolderPath)
            ? null
            : Path.GetFullPath(reusableFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = baseFolderName;
        int suffix = 2;
        while (usedNames.Contains(candidate) ||
               IsUnavailableManagedFolderPath(Path.Combine(rootPath, candidate), reusablePath))
        {
            candidate = $"{baseFolderName} ({suffix++})";
        }

        return candidate;
    }

    private bool IsManagedWidgetNameInUse(string displayName, string managedFolderName, string widgetId)
    {
        return _settingsService.Settings.Widgets.Any(widget =>
            widget.WidgetKind == WidgetKind.File &&
            widget.FollowsDefaultStoragePath &&
            !IsDeleted(widget.Id) &&
            !string.Equals(widget.Id, widgetId, StringComparison.Ordinal) &&
            (string.Equals(widget.Name.Trim(), displayName.Trim(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(widget.ManagedFolderName, managedFolderName, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsUnavailableManagedFolderPath(string folderPath, string? reusableFolderPath)
    {
        string normalizedPath = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (reusableFolderPath is not null &&
            string.Equals(normalizedPath, reusableFolderPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Directory.Exists(normalizedPath) || File.Exists(normalizedPath);
    }

    private bool ShouldMoveManagedItems()
    {
        return string.Equals(
            _settingsService.Settings.ManagedDropAction,
            SettingsService.ManagedDropActionMove,
            StringComparison.Ordinal);
    }

}
