using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Storage;
using DeskBox.Views;
using Microsoft.UI.Dispatching;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private static readonly TimeSpan InternalFolderMoveEchoWindow = TimeSpan.FromSeconds(4);

    private readonly object _externalFolderSyncLock = new();
    private readonly List<(string OldPath, string NewPath, DateTime ExpiresUtc)> _suppressedInternalMoves = [];
    private readonly HashSet<string> _deferredExternalReconcileWidgetIds = new(StringComparer.Ordinal);
    private ManagedStorageRootWatcher? _managedStorageRootWatcher;
    private bool _managedStorageRootWatcherStoppedForTeardown;

    internal IDisposable SuppressExternalRenameEcho(string oldPath, string newPath)
    {
        string normalizedOld = NormalizeComparableFolderKey(oldPath);
        string normalizedNew = NormalizeComparableFolderKey(newPath);
        if (string.IsNullOrEmpty(normalizedOld) || string.IsNullOrEmpty(normalizedNew))
        {
            return EmptyDisposable.Instance;
        }

        lock (_externalFolderSyncLock)
        {
            PruneExpiredInternalMovesUnsafe(DateTime.UtcNow);
            _suppressedInternalMoves.Add((normalizedOld, normalizedNew, DateTime.UtcNow + InternalFolderMoveEchoWindow));
        }

        return new DeferredMoveEchoLease(this, normalizedOld, normalizedNew);
    }

    private void ReleaseMoveEchoLease(string normalizedOld, string normalizedNew)
    {
        // Extend slightly past Directory.Move completion because SHChangeNotify
        // and FileSystemWatcher deliver asynchronously on background/UI queues.
        lock (_externalFolderSyncLock)
        {
            DateTime expiry = DateTime.UtcNow + InternalFolderMoveEchoWindow;
            for (int i = _suppressedInternalMoves.Count - 1; i >= 0; i--)
            {
                var entry = _suppressedInternalMoves[i];
                if (string.Equals(entry.OldPath, normalizedOld, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(entry.NewPath, normalizedNew, StringComparison.OrdinalIgnoreCase))
                {
                    _suppressedInternalMoves[i] = (entry.OldPath, entry.NewPath, expiry);
                }
            }
        }
    }

    private bool IsSuppressedInternalMoveEcho(string? oldPath, string? newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return false;
        }

        string normOld = NormalizeComparableFolderKey(oldPath);
        string normNew = NormalizeComparableFolderKey(newPath);
        lock (_externalFolderSyncLock)
        {
            PruneExpiredInternalMovesUnsafe(DateTime.UtcNow);
            return _suppressedInternalMoves.Any(entry =>
                string.Equals(entry.OldPath, normOld, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.NewPath, normNew, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void PruneExpiredInternalMovesUnsafe(DateTime nowUtc)
    {
        _suppressedInternalMoves.RemoveAll(entry => entry.ExpiresUtc <= nowUtc);
    }

    internal void EnsureManagedStorageRootWatcherStarted()
    {
        if (_isStorageMigrationRunning || _managedStorageRootWatcherStoppedForTeardown || App.IsShuttingDown)
        {
            return;
        }

        if (!HasUiThreadAccess())
        {
            UiDispatch.RunOrDefer(EnsureManagedStorageRootWatcherStarted);
            return;
        }

        DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            return;
        }

        string rootPath = GetManagedStorageRootPath();
        lock (_externalFolderSyncLock)
        {
            if (_managedStorageRootWatcherStoppedForTeardown)
            {
                return;
            }

            _managedStorageRootWatcher ??= new ManagedStorageRootWatcher(
                queue,
                changes => _ = ProcessManagedRootDirectoryChangesAsync(changes));
        }

        _managedStorageRootWatcher.StartOrUpdate(rootPath);
    }

    internal void StopManagedStorageRootWatcher()
    {
        ManagedStorageRootWatcher? watcher;
        lock (_externalFolderSyncLock)
        {
            watcher = _managedStorageRootWatcher;
        }

        watcher?.Stop();
    }

    private void DisposeManagedStorageRootWatcher()
    {
        ManagedStorageRootWatcher? watcher;
        lock (_externalFolderSyncLock)
        {
            _managedStorageRootWatcherStoppedForTeardown = true;
            watcher = _managedStorageRootWatcher;
            _managedStorageRootWatcher = null;
            _deferredExternalReconcileWidgetIds.Clear();
            _suppressedInternalMoves.Clear();
        }

        watcher?.Dispose();
    }

    /// <summary>
    /// Startup / recovery sweep: refreshes object identities for all present
    /// file-widget folders (path-first rule) and heals any missing folders whose
    /// <c>FILE_ID_128</c> moved or was renamed while DeskBox was not running.
    /// </summary>
    public async Task<int> ReconcileAllFileWidgetFoldersFromDiskAsync()
    {
        if (_isStorageMigrationRunning)
        {
            return 0;
        }

        await _widgetRenameGate.WaitAsync();
        try
        {
            if (_isStorageMigrationRunning)
            {
                return 0;
            }

            List<WidgetConfig> fileWidgets = _settingsService.Settings.WidgetLayout.Widgets
                .Where(w => w.WidgetKind == WidgetKind.File &&
                            !IsDeleted(w.Id) &&
                            !string.IsNullOrWhiteSpace(w.MappedFolderPath))
                .ToList();
            if (fileWidgets.Count == 0)
            {
                return 0;
            }

            (List<(string WidgetId, string OldPath, string NewPath)> Rebases, bool IdentityRefreshed) probeResult =
                await Task.Run(() => ProbeAllFileWidgetsForStartupReconcile(fileWidgets));

            int healedCount = 0;
            foreach ((string widgetId, string oldPath, string newPath) in probeResult.Rebases)
            {
                WidgetConfig? config = FindConfig(widgetId);
                if (config is null || IsDeleted(widgetId))
                {
                    continue;
                }

                if (await CommitExternalFolderRebaseUnderGateAsync(
                        config,
                        oldPath,
                        newPath,
                        persistImmediately: false,
                        refreshLiveUi: false))
                {
                    healedCount++;
                }
            }

            if (healedCount > 0)
            {
                await _settingsService.SaveAsync(notifySubscribers: true);
            }
            else if (probeResult.IdentityRefreshed)
            {
                _settingsService.SaveDebounced(notifySubscribers: false);
            }

            return healedCount;
        }
        finally
        {
            _widgetRenameGate.Release();
        }
    }

    private (List<(string WidgetId, string OldPath, string NewPath)> Rebases, bool IdentityRefreshed)
        ProbeAllFileWidgetsForStartupReconcile(IReadOnlyList<WidgetConfig> fileWidgets)
    {
        var claimedPaths = new HashSet<string>(
            GetSiblingChannelProtectedFolderPaths(),
            StringComparer.OrdinalIgnoreCase);

        bool identityRefreshed = false;
        var missingCandidates = new List<(WidgetConfig Widget, string ConfiguredPath, WidgetFolderObjectIdentity Identity)>();

        foreach (WidgetConfig widget in fileWidgets)
        {
            string configuredPath = NormalizeComparableFolderKey(widget.MappedFolderPath);
            if (string.IsNullOrEmpty(configuredPath))
            {
                continue;
            }

            LogicalDirectoryEntryState entryState = WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(configuredPath);
            if (entryState == LogicalDirectoryEntryState.Present)
            {
                claimedPaths.Add(configuredPath);
                if (WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(widget))
                {
                    identityRefreshed = true;
                }

                continue;
            }

            if (entryState == LogicalDirectoryEntryState.Missing &&
                WidgetFolderIdentityService.TryGetPersistedIdentity(widget, out WidgetFolderObjectIdentity expectedId))
            {
                missingCandidates.Add((widget, configuredPath, expectedId));
            }
        }

        var rebases = new List<(string WidgetId, string OldPath, string NewPath)>();
        foreach ((WidgetConfig widget, string configuredPath, WidgetFolderObjectIdentity expectedId) in missingCandidates)
        {
            FolderIdentityResolution resolution = WidgetFolderIdentityService.ResolveMissingFolderByIdentity(
                configuredPath,
                expectedId,
                claimedPaths);
            if (resolution.Kind == FolderIdentityResolutionKind.Found &&
                !string.IsNullOrWhiteSpace(resolution.Path))
            {
                string exactNewPath = GetExactDiskDirectoryPath(resolution.Path);
                claimedPaths.Add(NormalizeComparableFolderKey(exactNewPath));
                rebases.Add((widget.Id, configuredPath, exactNewPath));
            }
            else if (resolution.Kind == FolderIdentityResolutionKind.MovedToRecycleBin)
            {
                App.Log(
                    $"[WidgetFolderSync] Startup skipped Recycle Bin target for widget '{widget.Id}' ('{configuredPath}')");
            }
        }

        return (rebases, identityRefreshed);
    }

    internal async Task ProcessManagedRootDirectoryChangesAsync(
        IReadOnlyList<ManagedRootDirectoryChange> changes)
    {
        if (changes.Count == 0 || _isStorageMigrationRunning)
        {
            return;
        }

        var resolvedMoves = new List<(string WidgetId, string OldPath, string NewPath)>();
        await _widgetRenameGate.WaitAsync();
        try
        {
            if (_isStorageMigrationRunning)
            {
                return;
            }

            // Capture pre-batch snapshot so N-way swaps (A -> tmp, B -> A, tmp -> B)
            // match against each widget's pre-batch path and identity independently.
            List<(WidgetConfig Config, string ConfiguredPath, bool HasIdentity, WidgetFolderObjectIdentity Identity)> snapshot =
                _settingsService.Settings.WidgetLayout.Widgets
                    .Where(w => w.WidgetKind == WidgetKind.File &&
                                !IsDeleted(w.Id) &&
                                !string.IsNullOrWhiteSpace(w.MappedFolderPath))
                    .Select(w =>
                    {
                        bool hasId = WidgetFolderIdentityService.TryGetPersistedIdentity(w, out WidgetFolderObjectIdentity id);
                        return (w, NormalizeComparableFolderKey(w.MappedFolderPath), hasId, id);
                    })
                    .Where(item => !string.IsNullOrEmpty(item.Item2))
                    .ToList();

            if (snapshot.Count == 0)
            {
                return;
            }

            resolvedMoves = await Task.Run(() =>
                ResolveManagedRootBatchMovesOffThread(changes, snapshot));

            foreach ((string widgetId, string oldPath, string newPath) in resolvedMoves)
            {
                WidgetConfig? liveConfig = FindConfig(widgetId);
                if (liveConfig is null || IsDeleted(widgetId))
                {
                    continue;
                }

                if (ShouldDeferExternalFolderRebase(widgetId))
                {
                    QueueDeferredExternalReconcile(widgetId);
                    continue;
                }

                await CommitExternalFolderRebaseUnderGateAsync(
                    liveConfig,
                    oldPath,
                    newPath,
                    persistImmediately: true,
                    refreshLiveUi: true);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetFolderSync] Managed root batch processing failed: {ex}");
        }
        finally
        {
            _widgetRenameGate.Release();
        }
    }

    private List<(string WidgetId, string OldPath, string NewPath)> ResolveManagedRootBatchMovesOffThread(
        IReadOnlyList<ManagedRootDirectoryChange> changes,
        IReadOnlyList<(WidgetConfig Config, string ConfiguredPath, bool HasIdentity, WidgetFolderObjectIdentity Identity)> snapshot)
    {
        var claimedPaths = new HashSet<string>(
            GetSiblingChannelProtectedFolderPaths(),
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in snapshot)
        {
            if (WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(entry.ConfiguredPath) ==
                LogicalDirectoryEntryState.Present &&
                (!entry.HasIdentity ||
                 (WidgetFolderIdentityService.TryCaptureDirectoryIdentity(entry.ConfiguredPath, out WidgetFolderObjectIdentity liveId) &&
                  liveId == entry.Identity)))
            {
                claimedPaths.Add(entry.ConfiguredPath);
            }
        }

        var handledWidgetIds = new HashSet<string>(StringComparer.Ordinal);
        var moves = new List<(string WidgetId, string OldPath, string NewPath)>();

        foreach (ManagedRootDirectoryChange change in changes)
        {
            if (change.ChangeType == WatcherChangeTypes.Renamed && !string.IsNullOrWhiteSpace(change.OldFullPath))
            {
                string oldNorm = NormalizeComparableFolderKey(change.OldFullPath);
                string newNorm = NormalizeComparableFolderKey(change.FullPath);
                if (string.IsNullOrEmpty(oldNorm) ||
                    string.IsNullOrEmpty(newNorm) ||
                    IsSuppressedInternalMoveEcho(oldNorm, newNorm))
                {
                    continue;
                }

                var match = snapshot.FirstOrDefault(item =>
                    !handledWidgetIds.Contains(item.Config.Id) &&
                    string.Equals(item.ConfiguredPath, oldNorm, StringComparison.OrdinalIgnoreCase));
                if (match.Config is null)
                {
                    continue;
                }

                string? resolvedTarget = ResolveVerifiedNewFolderForWidget(
                    match.ConfiguredPath,
                    newNorm,
                    match.HasIdentity ? match.Identity : null,
                    claimedPaths);
                if (!string.IsNullOrWhiteSpace(resolvedTarget) &&
                    !string.Equals(match.ConfiguredPath, resolvedTarget, StringComparison.Ordinal))
                {
                    handledWidgetIds.Add(match.Config.Id);
                    claimedPaths.Add(NormalizeComparableFolderKey(resolvedTarget));
                    moves.Add((match.Config.Id, match.ConfiguredPath, resolvedTarget));
                }
            }
            else if (change.ChangeType == WatcherChangeTypes.Deleted)
            {
                string deletedNorm = NormalizeComparableFolderKey(change.FullPath);
                var match = snapshot.FirstOrDefault(item =>
                    !handledWidgetIds.Contains(item.Config.Id) &&
                    item.HasIdentity &&
                    string.Equals(item.ConfiguredPath, deletedNorm, StringComparison.OrdinalIgnoreCase));
                if (match.Config is null)
                {
                    continue;
                }

                // Moving a managed folder out of the storage root onto another directory
                // on the same volume surfaces as Deleted on the root watcher; FileId128
                // tracks it to its new home while rejecting Recycle Bin deletions.
                string? resolvedTarget = ResolveVerifiedNewFolderForWidget(
                    match.ConfiguredPath,
                    observedNewPath: null,
                    match.Identity,
                    claimedPaths);
                if (!string.IsNullOrWhiteSpace(resolvedTarget) &&
                    !string.Equals(match.ConfiguredPath, resolvedTarget, StringComparison.Ordinal))
                {
                    handledWidgetIds.Add(match.Config.Id);
                    claimedPaths.Add(NormalizeComparableFolderKey(resolvedTarget));
                    moves.Add((match.Config.Id, match.ConfiguredPath, resolvedTarget));
                }
            }
        }

        return moves;
    }

    /// <summary>
    /// Reconciles an external rename or move of a single file widget's root folder,
    /// triggered by <see cref="FolderWatcherService.WatchedRootRenamed"/>,
    /// <see cref="FolderWatcherService.WatchedRootUnavailable"/>, or deferred interaction retry.
    /// </summary>
    public async Task<bool> ReconcileExternalWidgetFolderRenameAsync(
        string widgetId,
        string? observedOldPath,
        string? observedNewPath)
    {
        if (_isStorageMigrationRunning || string.IsNullOrWhiteSpace(widgetId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(observedOldPath) &&
            !string.IsNullOrWhiteSpace(observedNewPath) &&
            IsSuppressedInternalMoveEcho(observedOldPath, observedNewPath))
        {
            return false;
        }

        if (ShouldDeferExternalFolderRebase(widgetId))
        {
            QueueDeferredExternalReconcile(widgetId);
            return false;
        }

        await _widgetRenameGate.WaitAsync();
        try
        {
            if (_isStorageMigrationRunning)
            {
                return false;
            }

            WidgetConfig? config = FindConfig(widgetId);
            if (config is null ||
                config.WidgetKind != WidgetKind.File ||
                IsDeleted(widgetId) ||
                string.IsNullOrWhiteSpace(config.MappedFolderPath))
            {
                return false;
            }

            string configuredPath = NormalizeComparableFolderKey(config.MappedFolderPath);
            if (string.IsNullOrEmpty(configuredPath))
            {
                return false;
            }

            // Idempotency / internal-echo guard: if the config already matches
            // observedNewPath (exact case), DeskBox already processed this rename.
            if (!string.IsNullOrWhiteSpace(observedNewPath))
            {
                string exactObservedNew = GetExactDiskDirectoryPath(observedNewPath);
                if (string.Equals(configuredPath, exactObservedNew, StringComparison.Ordinal))
                {
                    _ = WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
                    return false;
                }
            }

            bool hasIdentity = WidgetFolderIdentityService.TryGetPersistedIdentity(
                config,
                out WidgetFolderObjectIdentity expectedIdentity);

            string? resolvedNewPath = await Task.Run(() =>
            {
                var claimedPaths = BuildOtherWidgetsClaimedPaths(excludedWidgetId: widgetId);
                return ResolveVerifiedNewFolderForWidget(
                    configuredPath,
                    observedNewPath,
                    hasIdentity ? expectedIdentity : null,
                    claimedPaths);
            });

            if (string.IsNullOrWhiteSpace(resolvedNewPath) ||
                string.Equals(configuredPath, resolvedNewPath, StringComparison.Ordinal))
            {
                // Dynamic junction target swap: logical junction still exists in place,
                // so keep Config.MappedFolderPath untouched and refresh runtime traversal only.
                if (WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(configuredPath) ==
                    LogicalDirectoryEntryState.Present)
                {
                    await RefreshLoadedWidgetTraversalOnlyAsync(widgetId);
                }

                return false;
            }

            if (ShouldDeferExternalFolderRebase(widgetId))
            {
                QueueDeferredExternalReconcile(widgetId);
                return false;
            }

            return await CommitExternalFolderRebaseUnderGateAsync(
                config,
                configuredPath,
                resolvedNewPath,
                persistImmediately: true,
                refreshLiveUi: true);
        }
        finally
        {
            _widgetRenameGate.Release();
        }
    }

    private static string? ResolveVerifiedNewFolderForWidget(
        string configuredPath,
        string? observedNewPath,
        WidgetFolderObjectIdentity? expectedIdentity,
        IReadOnlySet<string> claimedPaths)
    {
        bool isCaseOnlyCandidate = !string.IsNullOrWhiteSpace(observedNewPath) &&
            FileService.IsCaseOnlyPathChange(
                configuredPath,
                NormalizeComparableFolderKey(observedNewPath));

        LogicalDirectoryEntryState currentState =
            WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(configuredPath);

        if (currentState is LogicalDirectoryEntryState.AccessDenied or LogicalDirectoryEntryState.VolumeUnavailable)
        {
            return null;
        }

        if (currentState == LogicalDirectoryEntryState.Present && !isCaseOnlyCandidate)
        {
            // If the logical entry still exists on disk with the SAME object identity
            // (for example a version-manager junction whose physical target was renamed),
            // never overwrite the logical mapping path. Only continue when a DIFFERENT
            // folder took over configuredPath during a swap (A -> tmp, B -> A, tmp -> B).
            if (expectedIdentity is not { IsValid: true } id ||
                (WidgetFolderIdentityService.TryCaptureDirectoryIdentity(configuredPath, out WidgetFolderObjectIdentity liveAtOld) &&
                 liveAtOld == id))
            {
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(observedNewPath))
        {
            string normalizedCandidate = NormalizeComparableFolderKey(observedNewPath);
            if (!string.IsNullOrEmpty(normalizedCandidate) &&
                (isCaseOnlyCandidate || !claimedPaths.Contains(normalizedCandidate)) &&
                WidgetFolderIdentityService.IsAcceptableRenameTargetPath(
                    normalizedCandidate,
                    enforceManagedStorageRules: false,
                    out _))
            {
                if (expectedIdentity is { IsValid: true } id)
                {
                    if (WidgetFolderIdentityService.TryCaptureDirectoryIdentity(normalizedCandidate, out WidgetFolderObjectIdentity candidateId) &&
                        candidateId == id)
                    {
                        return GetExactDiskDirectoryPath(normalizedCandidate);
                    }
                }
                else
                {
                    return GetExactDiskDirectoryPath(normalizedCandidate);
                }
            }
        }

        if (expectedIdentity is { IsValid: true } lookupId)
        {
            FolderIdentityResolution resolution = WidgetFolderIdentityService.ResolveMissingFolderByIdentity(
                configuredPath,
                lookupId,
                claimedPaths);
            if (resolution.Kind == FolderIdentityResolutionKind.Found &&
                !string.IsNullOrWhiteSpace(resolution.Path))
            {
                return GetExactDiskDirectoryPath(resolution.Path);
            }
        }

        return null;
    }

    private HashSet<string> BuildOtherWidgetsClaimedPaths(string excludedWidgetId)
    {
        var claimed = new HashSet<string>(
            GetSiblingChannelProtectedFolderPaths(),
            StringComparer.OrdinalIgnoreCase);

        foreach (WidgetConfig other in _settingsService.Settings.WidgetLayout.Widgets)
        {
            if (other.WidgetKind != WidgetKind.File ||
                IsDeleted(other.Id) ||
                string.Equals(other.Id, excludedWidgetId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(other.MappedFolderPath))
            {
                continue;
            }

            string normalized = NormalizeComparableFolderKey(other.MappedFolderPath);
            if (!string.IsNullOrEmpty(normalized))
            {
                claimed.Add(normalized);
            }
        }

        return claimed;
    }

    private async Task<bool> CommitExternalFolderRebaseUnderGateAsync(
        WidgetConfig config,
        string oldFolderPath,
        string newFolderPath,
        bool persistImmediately,
        bool refreshLiveUi)
    {
        string normalizedOld = NormalizeComparableFolderKey(oldFolderPath);
        string normalizedNew = GetExactDiskDirectoryPath(newFolderPath);
        if (string.IsNullOrEmpty(normalizedOld) ||
            string.IsNullOrEmpty(normalizedNew) ||
            string.Equals(normalizedOld, normalizedNew, StringComparison.Ordinal))
        {
            return false;
        }

        string oldFolderName = Path.GetFileName(normalizedOld);
        string newFolderName = Path.GetFileName(normalizedNew);
        if (string.IsNullOrWhiteSpace(newFolderName))
        {
            return false;
        }

        string managedRoot = GetManagedStorageRootPath();
        bool wasManagedStorage = config.FollowsDefaultStoragePath;
        bool staysInManagedRoot = wasManagedStorage &&
            ManagedStoragePathService.IsDirectChildOfRoot(normalizedNew, managedRoot) &&
            !ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                normalizedNew,
                ManagedStorageMigrationService.TemporaryFolderName);

        bool syncMappedShortcut = false;
        MappedFolderRename? previousMapping = null;
        if (wasManagedStorage)
        {
            if (staysInManagedRoot)
            {
                string previousManagedName = string.IsNullOrWhiteSpace(config.ManagedFolderName)
                    ? oldFolderName
                    : config.ManagedFolderName;
                config.ManagedFolderName = newFolderName;
                config.Name = newFolderName;
                config.IsDefaultTitle = false;
                ManagedStorageOwnershipFileOps.RecordManagedFolderRename(
                    managedRoot,
                    previousManagedName,
                    newFolderName,
                    ManagedStorageMigrationService.TemporaryFolderName);
            }
            else
            {
                // User moved the managed folder outside DefaultManagedStorageRootPath:
                // convert cleanly into an external mapped folder widget so future storage
                // migrations or orphan cleanups do not touch the relocated folder.
                string previousManagedName = string.IsNullOrWhiteSpace(config.ManagedFolderName)
                    ? oldFolderName
                    : config.ManagedFolderName;
                config.FollowsDefaultStoragePath = false;
                config.ManagedFolderName = null;
                if (config.IsDefaultTitle ||
                    string.IsNullOrWhiteSpace(config.Name) ||
                    string.Equals(config.Name.Trim(), oldFolderName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(config.Name.Trim(), previousManagedName, StringComparison.OrdinalIgnoreCase))
                {
                    config.Name = newFolderName;
                    config.IsDefaultTitle = false;
                }

                ManagedStorageOwnershipFileOps.UnregisterRemovedOrphanFolder(managedRoot, previousManagedName);
                syncMappedShortcut = true;
            }
        }
        else
        {
            // Keep the identity from before the rebase. Refreshing the
            // widget below must not authorize cleanup of an unrelated link.
            if (config.MappedFolderPath is { } mapped && ManagedPath.Same(mapped, normalizedOld) &&
                !ManagedPath.Same(normalizedOld, normalizedNew) &&
                WidgetFolderIdentityService.TryGetPersistedIdentity(config, out var identity))
                previousMapping = new(normalizedOld, identity);

            // External mapped folder: sync display title when it still mirrors the
            // folder name, while preserving any custom alias the user explicitly set.
            bool hadFolderMatchingTitle =
                string.IsNullOrWhiteSpace(config.Name) ||
                string.Equals(config.Name.Trim(), oldFolderName, StringComparison.OrdinalIgnoreCase);
            if (hadFolderMatchingTitle)
            {
                config.Name = newFolderName;
                config.IsDefaultTitle = false;
            }

            syncMappedShortcut = true;
        }

        WidgetPathRebaseHelper.RebaseFolderTree(
            config,
            normalizedOld,
            normalizedNew,
            rebaseMappedFolderPath: true);
        config.MappedFolderPath = normalizedNew;
        _ = WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);

        if (_settingsService.OrganizationHistory.RebaseWidgetDirectory(
                config.Id,
                normalizedOld,
                normalizedNew,
                refreshCopiedDestinationIdentities: false))
        {
            await _settingsService.OrganizationHistory.SaveCheckedAsync();
        }

        if (_organizerService?.DesktopIconPositions is not null)
        {
            await _organizerService.DesktopIconPositions.RelocateDirectoryPrefixAsync(
                normalizedOld,
                normalizedNew);
        }

        if (syncMappedShortcut)
        {
            await SyncMappedWidgetShortcutAsync(config, previousMapping);
        }

        if (persistImmediately)
        {
            // Notify subscribers (including out-of-process SettingsHost via IPC)
            // and flush immediately to disk so crashes cannot revert the path.
            _settingsService.UpdateWidget(config, notifySubscribers: true);
            await _settingsService.FlushPendingSaveAsync(notifySubscribers: false);
        }
        else
        {
            _settingsService.UpdateWidget(config, notifySubscribers: false);
        }

        App.Log(
            $"[WidgetFolderSync] Rebound widget '{config.Id}' ('{config.Name}') " +
            $"from '{normalizedOld}' to '{normalizedNew}' managed={config.FollowsDefaultStoragePath}");

        if (refreshLiveUi)
        {
            await ApplyExternalRebaseToLoadedSurfaceAsync(config.Id, normalizedOld, normalizedNew);
        }

        return true;
    }

    private async Task ApplyExternalRebaseToLoadedSurfaceAsync(
        string widgetId,
        string oldFolderPath,
        string newFolderPath)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => ApplyExternalRebaseToLoadedSurfaceAsync(widgetId, oldFolderPath, newFolderPath));
            return;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is { } fileAdapter)
        {
            await fileAdapter.ViewModel.ApplyExternalRootRebaseAsync(oldFolderPath, newFolderPath);
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (string.Equals(window.CurrentContent?.WidgetId, widgetId, StringComparison.Ordinal))
            {
                window.RefreshTitlePresentation();
            }
        }

        if (WidgetGroupSettings.FindByMember(_settingsService.Settings, widgetId) is not null)
        {
            RaiseWidgetGroupsChanged();
        }
    }

    private async Task RefreshLoadedWidgetTraversalOnlyAsync(string widgetId)
    {
        if (!HasUiThreadAccess())
        {
            await RunOnUiThreadAsync(() => RefreshLoadedWidgetTraversalOnlyAsync(widgetId));
            return;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is { } fileAdapter)
        {
            await fileAdapter.ViewModel.RefreshFolderContentsAsync();
        }
    }

    private bool ShouldDeferExternalFolderRebase(string widgetId)
    {
        if (ActiveDeskBoxDragRegistry.HasActiveDragForWidget(widgetId))
        {
            return true;
        }

        if (!HasUiThreadAccess())
        {
            return false;
        }

        if (FindLoadedFileWidgetAdapter(widgetId) is { } adapter &&
            adapter.ViewModel.IsSurfaceActivitySuspended)
        {
            return true;
        }

        foreach (ContentWidgetWindow window in _contentWidgets.Values.Distinct())
        {
            if (string.Equals(window.CurrentContent?.WidgetId, widgetId, StringComparison.Ordinal) &&
                window.IsTitleEditorActive)
            {
                return true;
            }
        }

        return false;
    }

    private void QueueDeferredExternalReconcile(string widgetId)
    {
        bool shouldSchedule;
        lock (_externalFolderSyncLock)
        {
            if (_managedStorageRootWatcherStoppedForTeardown)
            {
                return;
            }

            shouldSchedule = _deferredExternalReconcileWidgetIds.Add(widgetId);
        }

        if (!shouldSchedule)
        {
            return;
        }

        _ = DrainDeferredExternalReconcileAsync(widgetId);
    }

    private async Task DrainDeferredExternalReconcileAsync(string widgetId)
    {
        const int maxRetries = 25;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            await Task.Delay(300).ConfigureAwait(false);
            lock (_externalFolderSyncLock)
            {
                if (_managedStorageRootWatcherStoppedForTeardown)
                {
                    _deferredExternalReconcileWidgetIds.Remove(widgetId);
                    return;
                }
            }

            bool stillBusy = HasUiThreadAccess()
                ? ShouldDeferExternalFolderRebase(widgetId)
                : await RunOnUiThreadAsync(() => Task.FromResult(ShouldDeferExternalFolderRebase(widgetId)));
            if (stillBusy)
            {
                continue;
            }

            lock (_externalFolderSyncLock)
            {
                _deferredExternalReconcileWidgetIds.Remove(widgetId);
            }

            WidgetConfig? config = FindConfig(widgetId);
            if (config is not null && !string.IsNullOrWhiteSpace(config.MappedFolderPath))
            {
                await ReconcileExternalWidgetFolderRenameAsync(widgetId, config.MappedFolderPath, null);
            }

            return;
        }

        lock (_externalFolderSyncLock)
        {
            _deferredExternalReconcileWidgetIds.Remove(widgetId);
        }
    }

    internal static string GetExactDiskDirectoryPath(string path)
    {
        string normalized = NormalizeComparableFolderKey(path);
        if (string.IsNullOrEmpty(normalized))
        {
            return string.Empty;
        }

        try
        {
            string? parent = Path.GetDirectoryName(normalized);
            string leaf = Path.GetFileName(normalized);
            if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(leaf) || !Directory.Exists(parent))
            {
                return normalized;
            }

            string exactParent = GetExactDiskDirectoryPathCore(parent);
            foreach (string entry in Directory.EnumerateDirectories(exactParent, leaf, SearchOption.TopDirectoryOnly))
            {
                string entryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(entry));
                if (string.Equals(entryName, leaf, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(exactParent, entryName);
                }
            }
        }
        catch
        {
        }

        return normalized;

        static string GetExactDiskDirectoryPathCore(string candidate)
        {
            try
            {
                var info = new DirectoryInfo(candidate);
                if (!info.Exists || info.Parent is null)
                {
                    return candidate;
                }

                string parentExact = GetExactDiskDirectoryPathCore(info.Parent.FullName);
                FileSystemInfo? exact = info.Parent
                    .EnumerateFileSystemInfos(info.Name, SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(fsi => string.Equals(fsi.Name, info.Name, StringComparison.OrdinalIgnoreCase));
                return exact is not null ? Path.Combine(parentExact, exact.Name) : candidate;
            }
            catch
            {
                return candidate;
            }
        }
    }

    private static string NormalizeComparableFolderKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            string full = Path.GetFullPath(path.Trim());
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }

            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return string.Empty;
        }
    }

    public bool CanAdoptUnclaimedManagedSubfolder(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        string normalized = NormalizeComparableFolderKey(folderPath);
        if (string.IsNullOrEmpty(normalized) ||
            !IsDefaultManagedStorageFolder(normalized) ||
            !Directory.Exists(normalized) ||
            StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(normalized) ||
            ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                normalized,
                ManagedStorageMigrationService.TemporaryFolderName))
        {
            return false;
        }

        var claimed = BuildOtherWidgetsClaimedPaths(excludedWidgetId: string.Empty);
        return !claimed.Contains(normalized) &&
               !TryGetFileWidgetPathConflict(
                   normalized,
                   out _,
                   excludedWidgetId: null,
                   candidateFollowsDefaultStoragePath: true);
    }

    public async Task<bool> AdoptUnclaimedManagedSubfolderAsync(string folderPath)
    {
        if (_isStorageMigrationRunning || !CanAdoptUnclaimedManagedSubfolder(folderPath))
        {
            return false;
        }

        string exactPath = GetExactDiskDirectoryPath(folderPath);
        string folderName = Path.GetFileName(exactPath);
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        var config = new WidgetConfig
        {
            Name = folderName,
            IsDefaultTitle = false,
            WidgetKind = WidgetKind.File,
            MappedFolderPath = exactPath,
            FollowsDefaultStoragePath = true,
            ManagedFolderName = folderName,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            Width = _settingsService.Settings.WidgetShell.DefaultWidgetWidth,
            Height = _settingsService.Settings.WidgetShell.DefaultWidgetHeight,
            IsVisible = true,
            IsDisabled = false
        };

        ApplyNewWidgetPlacement(config);
        _ = WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(config);
        AddPlacedWidget(config);
        ManagedStorageOwnershipFileOps.RegisterManagedFolders(
            GetManagedStorageRootPath(),
            [folderName],
            ManagedStorageMigrationService.TemporaryFolderName);

        await _settingsService.SaveAsync();
        if (CanCreateWidgetWindowOnCurrentThread())
        {
            await CreateWidgetFromConfigAsync(config, revealAfterCreate: true);
        }

        App.Log($"[WidgetFolderSync] Adopted unclaimed managed storage subfolder '{exactPath}' as widget '{config.Id}'");
        return true;
    }

    internal async Task<(FileWidgetPathConflict? Conflict, FileWidgetPathRelation Relation, string StorageRoot)>
        EvaluateExternalMappingConflictAsync(string folderPath)
    {
        // Reconcile any externally renamed widget folders first so picking a
        // renamed folder resolves to its live owner instead of a stale conflict.
        await ReconcileAllFileWidgetFoldersFromDiskAsync();
        string managedStorageRoot = SettingsService.NormalizeManagedStorageRootPath(
            _settingsService.Settings.FileWidget.DefaultManagedStorageRootPath);
        WidgetConfig[] candidates = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget =>
                widget.WidgetKind == WidgetKind.File &&
                !IsDeleted(widget.Id) &&
                !string.IsNullOrWhiteSpace(widget.MappedFolderPath))
            .ToArray();

        return await Task.Run(() =>
        {
            FileWidgetPathConflict? conflict = EvaluateFileWidgetPathConflict(
                folderPath,
                candidateFollowsDefaultStoragePath: false,
                managedStorageRoot,
                candidates);
            if (conflict is null)
            {
                return ((FileWidgetPathConflict?)null, FileWidgetPathRelation.SameDirectory, managedStorageRoot);
            }

            string otherPath = conflict.Kind == FileWidgetPathConflictKind.ExistingWidget &&
                conflict.ConflictingWidget?.MappedFolderPath is { } mappedPath
                    ? mappedPath
                    : managedStorageRoot;
            FileWidgetPathRelation relation = DescribeFileWidgetPathRelation(folderPath, otherPath);
            return (conflict, relation, managedStorageRoot);
        });
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static EmptyDisposable Instance { get; } = new();
        public void Dispose() { }
    }

    private sealed class DeferredMoveEchoLease(
        WidgetManager owner,
        string normalizedOld,
        string normalizedNew) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseMoveEchoLease(normalizedOld, normalizedNew);
            }
        }
    }
}
