using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class WidgetViewModel
{
    public OrganizationHistoryEntry? GetLatestUndoableHistory() =>
        _settingsService.OrganizationHistory.Entries
            .Where(entry => FileHistoryScope.Includes(entry, Config.Id, CurrentFolderPath) &&
                entry.Items.All(item => item.IsRestored || item.DestinationIdentity is not null))
            .MaxBy(entry => entry.TimestampUtc);

    public Task<OrganizationHistoryEntry?> RecordSubfolderMoveUndoAsync(
        IReadOnlyList<FileService.FileTransferResult> results,
        IReadOnlyDictionary<string, HashSet<string>?> preExistingMergeSnapshots,
        string? sourceWidgetId = null) =>
        _organizerService.RecordCompletedMoveHistoryAsync(
            Config,
            Name,
            results,
            preExistingMergeSnapshots,
            sourceWidgetId);

    public async Task<int> UndoHistoryEntryAsync(string historyId)
    {
        OrganizationHistoryEntry? entry = _settingsService.OrganizationHistory.Entries
            .FirstOrDefault(h => string.Equals(h.Id, historyId, StringComparison.Ordinal));
        if (entry is null || !entry.CanUndo || entry.IsUndone)
        {
            return 0;
        }

        int previouslyRestored = entry.Items.Count(static item => item.IsRestored);
        // OrganizerService updates DestinationPath to the actual restored path.
        // Redo must retain the original destination even if restore chose a new name.
        string[] destinations = entry.Items.Select(item => item.DestinationPath).ToArray();
        await _organizerService.UndoAsync(entry.Id);
        int nowRestored = entry.Items.Count(static item => item.IsRestored);
        if (nowRestored > previouslyRestored && nowRestored == entry.Items.Count && previouslyRestored == 0)
        {
            await RememberRestoredMoveAsync(entry, destinations);
        }
        return Math.Max(0, nowRestored - previouslyRestored);
    }

    public Task InitializeAsync()
    {
        return InitializeAsync(CancellationToken.None);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_isDisposed)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        IsLoading = true;
        try
        {
            EnsureFolderBackedConfig();
            cancellationToken.ThrowIfCancellationRequested();
            MappedFolderPath = Config.MappedFolderPath;
            _mappedFolderTraversalPath = ResolveMappedFolderTraversalPath();
            if (!string.IsNullOrWhiteSpace(MappedFolderPath) &&
                !string.IsNullOrWhiteSpace(_mappedFolderTraversalPath) &&
                !PathsEqual(MappedFolderPath, _mappedFolderTraversalPath) &&
                WidgetPathRebaseHelper.RebaseFolderTree(
                    Config,
                    MappedFolderPath,
                    _mappedFolderTraversalPath,
                    rebaseMappedFolderPath: false))
            {
                ApplyStackSettings();
                _settingsService.UpdateWidget(Config, notifySubscribers: false);
            }
            SetCurrentFolderPath(_mappedFolderTraversalPath);
            await ConfigureFolderWatchersAsync(CurrentFolderPath, cancellationToken);
            await ReloadFolderContentsAsync(
                CurrentFolderPath!,
                cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            IsInitialized = !_isDisposed;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Add file or folder items to the widget, or move/copy them into a mapped folder.
    /// </summary>
    public async Task<IReadOnlyList<string>> ImportPathsAsync(
        IEnumerable<string> paths,
        bool? moveWhenMapped = null,
        bool useShellProgress = false,
        IntPtr ownerWindowHandle = default,
        IProgress<FileService.FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int? preferredManualIndex = null,
        bool activateManualSortOnSuccess = false,
        WidgetVisibleInsertionAnchor? preferredStackAnchor = null,
        FileTransferSources? capturedSources = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = new FileImportTarget(Config.Id, CurrentFolderPath, Config.MappedFolderPath);
        LastImportSkippedConflictCount = 0;
        LastImportUndoHistoryId = null;
        LastImportDestinationPaths = [];
        var normalizedPaths = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedPaths.Count == 0)
        {
            LastImportSkippedUndisplayableCount = 0;
            return [];
        }

        // Entries the widget item list can never represent (hidden files)
        // must not be moved into managed storage: the folder would hold an
        // invisible file no tile can show. The probe does filesystem I/O, so
        // partition off the dispatcher thread.
        var (displayablePaths, skippedUndisplayableCount, sources) = await Task.Run(() =>
        {
            var originals = capturedSources ?? FileTransferSources.Capture(normalizedPaths, cancellationToken);
            var (visible, skipped) = FileImportPolicy.PartitionDisplayableImportPaths(normalizedPaths, cancellationToken);
            // A missing path is also "not displayable". Don't let that silently
            // turn an explicit selection into a smaller transfer.
            if (skipped > 0)
                originals.Verify(normalizedPaths, move: false, cancellationToken);
            return (visible, skipped, originals);
        }, cancellationToken).WaitAsync(cancellationToken);
        if (_isDisposed || !requested.Matches(Config.Id, CurrentFolderPath, Config.MappedFolderPath))
            throw new OperationCanceledException(cancellationToken);
        LastImportSkippedUndisplayableCount = skippedUndisplayableCount;
        if (skippedUndisplayableCount > 0)
        {
            App.Log(
                $"[Import] Refused undisplayable entries widget={Config.Id} " +
                $"skipped={skippedUndisplayableCount} " +
                $"requested={normalizedPaths.Count}");
        }

        if (displayablePaths.Count == 0)
        {
            return [];
        }

        EnsureFolderBackedConfig();
        MappedFolderPath = Config.MappedFolderPath;
        if (string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            _mappedFolderTraversalPath = ResolveMappedFolderTraversalPath();
            SetCurrentFolderPath(_mappedFolderTraversalPath);
        }
        else
        {
            if (await RefreshMappedRootTraversalPathAsync(cancellationToken) is null)
                throw new OperationCanceledException(cancellationToken);
        }

        string destinationFolderPath = CurrentFolderPath!;
        string? previousMappedPath = Config.MappedFolderPath ?? MappedFolderPath;
        if (!string.IsNullOrWhiteSpace(previousMappedPath) &&
            ExternalRootFolderSignalHandler is { } healHandler &&
            !await Task.Run(() => Directory.Exists(destinationFolderPath), cancellationToken).WaitAsync(cancellationToken) &&
            !_isDisposed && destinationFolderPath == CurrentFolderPath &&
            previousMappedPath == Config.MappedFolderPath &&
            await healHandler(previousMappedPath, null))
        {
            if (!string.IsNullOrWhiteSpace(Config.MappedFolderPath) &&
                !string.Equals(MappedFolderPath, Config.MappedFolderPath, StringComparison.Ordinal))
            {
                await ApplyExternalRootRebaseAsync(previousMappedPath, Config.MappedFolderPath);
            }

            destinationFolderPath = CurrentFolderPath ?? Config.MappedFolderPath ?? destinationFolderPath;
        }

        // A confirmed root rename may legitimately change the path above.
        // A user navigation while checking the sources must never retarget a move.
        string? expectedMapping = Config.MappedFolderPath;
        string dropAction = _settingsService.Settings.FileWidget.ManagedDropAction;
        bool shouldMove = moveWhenMapped ?? await Task.Run(() =>
            FileImportPolicy.ShouldMoveManagedItems(dropAction, displayablePaths.ToArray(), destinationFolderPath),
            cancellationToken).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_isDisposed || destinationFolderPath != CurrentFolderPath || expectedMapping != Config.MappedFolderPath)
            throw new OperationCanceledException(cancellationToken);
        OrganizerOperationResult operation;
        try
        {
            operation = await TrackFolderTransferAsync(
                destinationFolderPath,
                _organizerService.OrganizeDropAsync(
                    Config,
                    Name,
                    displayablePaths,
                    shouldMove,
                    useShellProgress,
                    ownerWindowHandle,
                    progress,
                    cancellationToken,
                    destinationFolderPath,
                    capturedSources: sources),
                static result => result.CompletedItems.Count);
        }
        catch (Exception ex) when (
            ex is FileService.IFileTransferWithCompletedResults partial)
        {
            LastImportDestinationPaths = partial.CompletedResults
                .Select(static item => Path.GetFullPath(item.DestinationPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await ApplyImportedTransferResultsAsync(
                partial.CompletedResults,
                shouldMove,
                destinationFolderPath,
                preferredManualIndex,
                activateManualSortOnSuccess,
                preferredStackAnchor);
            if (ex.Data[OrganizerService.PartialHistoryEntryIdDataKey] is string partialHistoryId)
            {
                LastImportUndoHistoryId = partialHistoryId;
            }

            throw;
        }

        LastImportSkippedConflictCount = operation.SkippedItemCount;
        if (!shouldMove && operation.CompletedItems.Count != 0 && operation.NewCopies.Count != 0)
            await RememberCopiesAsync(operation.NewCopies);
        LastImportUndoHistoryId =
            operation.History is { CanUndo: true, IsUndone: false } undoableHistory
                ? undoableHistory.Id
                : null;
        LastImportDestinationPaths = operation.CompletedItems
            .Select(static item => Path.GetFullPath(item.DestinationPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // CompletedItems (not the persisted History entry) carries this
        // run's receipts: oversized batches are compacted to a summary
        // before the entry is returned.
        await ApplyImportedTransferResultsAsync(
            operation.CompletedItems.Select(item => new FileService.FileTransferResult(
                item.SourcePath,
                item.DestinationPath)),
            shouldMove,
            destinationFolderPath,
            preferredManualIndex,
            activateManualSortOnSuccess,
            preferredStackAnchor);

        return operation.CompletedItems
            .Select(item => Path.GetFullPath(item.SourcePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Number of paths the most recent <see cref="ImportPathsAsync"/> call
    /// refused because the widget item list can never display them. Import
    /// surfaces read this to explain a short count instead of reporting
    /// success for files that were never transferred.
    /// </summary>
    internal int LastImportSkippedUndisplayableCount { get; private set; }
    internal int LastImportSkippedConflictCount { get; private set; }

    /// <summary>
    /// The exact undoable history-entry id produced by the most recent
    /// <see cref="ImportPathsAsync"/> run (null for copies, unsafe merges, and
    /// failed imports). HUD undo receipts bind THIS id — the global
    /// "latest undoable entry" can belong to another widget or batch.
    /// </summary>
    internal string? LastImportUndoHistoryId { get; private set; }

    /// <summary>
    /// Normalized destination paths written, created, or overwritten during the
    /// most recent <see cref="ImportPathsAsync"/> run so stack-drop commit paths
    /// can include overwritten same-name files instead of relying solely on set
    /// difference against pre-drop items.
    /// </summary>
    internal IReadOnlyList<string> LastImportDestinationPaths { get; private set; } = [];

    private async Task ApplyImportedTransferResultsAsync(
        IEnumerable<FileService.FileTransferResult> results,
        bool shouldMove,
        string destinationFolderPath,
        int? preferredManualIndex = null,
        bool activateManualSortOnSuccess = false,
        WidgetVisibleInsertionAnchor? preferredStackAnchor = null)
    {
        FileService.FileTransferResult[] materialized = results
            .Where(result =>
                !string.IsNullOrWhiteSpace(result.SourcePath) &&
                !string.IsNullOrWhiteSpace(result.DestinationPath))
            .GroupBy(
                result => result.SourcePath,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();

        FolderSortStateSnapshot? originalSortState = null;
        bool insertedAny = false;
        var importedDestinationPaths = new List<string>();
        int nextManualIndex = preferredManualIndex ?? -1;

        // One scope for the whole batch: removals, the manual-mode switch and
        // every per-file upsert defer normalization, persistence, hydration
        // and the render/stack rebuild queues to the single finalization at
        // scope exit. The stack-anchor insertion and sort-mode commit below
        // deliberately run after that finalization so they observe the
        // normalized, settled item list.
        IDisposable batchScope = EnterItemMutationScope();
        var upsertStopwatch = Stopwatch.StartNew();
        try
        {
            if (shouldMove)
            {
                foreach (string sourcePath in materialized.Select(
                             result => result.SourcePath))
                {
                    if (Path.GetDirectoryName(sourcePath)?.Equals(
                            destinationFolderPath,
                            StringComparison.OrdinalIgnoreCase) == true)
                    {
                        RemoveItemByPath(sourcePath);
                    }
                }
            }

            if (activateManualSortOnSuccess &&
                (preferredManualIndex.HasValue ||
                 preferredStackAnchor.HasValue) &&
                EffectiveSortMode != WidgetSortMode.Manual)
            {
                originalSortState = CaptureCurrentFolderSortStateAndActivateManual();
            }

            var seenTopLevelDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawDestinationPath in materialized.Select(
                         result => result.DestinationPath))
            {
                string? destinationPath = ResolveDirectChildDestinationPath(
                    rawDestinationPath,
                    destinationFolderPath);
                if (string.IsNullOrWhiteSpace(destinationPath) ||
                    !seenTopLevelDestinations.Add(destinationPath))
                {
                    continue;
                }

                if (!File.Exists(destinationPath) &&
                    !Directory.Exists(destinationPath))
                {
                    continue;
                }

                RecordFileAddedAt(destinationPath, DateTimeOffset.Now);
                bool inserted = await UpsertFolderItemAsync(
                    destinationPath,
                    nextManualIndex >= 0 ? nextManualIndex : null);
                if (inserted && nextManualIndex >= 0)
                {
                    nextManualIndex++;
                }

                insertedAny |= inserted;
                if (inserted)
                {
                    importedDestinationPaths.Add(destinationPath);
                }
            }
        }
        finally
        {
            upsertStopwatch.Stop();
            var finalizeStopwatch = Stopwatch.StartNew();
            batchScope.Dispose();
            finalizeStopwatch.Stop();
            if (materialized.Length > 0)
            {
                // upsertLoopMs and finalizeSyncMs together bound the
                // post-processing this widget runs on the UI thread; neither
                // alone is the before/after number.
                App.Log(
                    $"[OrganizerPerf] importBatch attempted={materialized.Length} " +
                    $"inserted={importedDestinationPaths.Count} " +
                    $"upsertLoopMs={upsertStopwatch.ElapsedMilliseconds} " +
                    $"finalizeSyncMs={finalizeStopwatch.ElapsedMilliseconds}");
            }
        }

        if (insertedAny &&
            preferredStackAnchor is { } stackAnchor)
        {
            ApplyImportedStackInsertion(
                importedDestinationPaths,
                stackAnchor);
        }

        if (originalSortState is { } capturedSortState)
        {
            if (insertedAny)
            {
                // UpsertFolderItemAsync persists a manual snapshot after the
                // first successful result. Keep the explicit mode/order
                // write here as a final idempotent commit for an empty or
                // already-present destination path batch.
                PersistManualOrder();
            }
            else
            {
                RestoreCurrentFolderSortState(capturedSortState);
            }
        }
    }

    /// <summary>
    /// Returns the normalized destination path only when it is a direct child
    /// of <paramref name="destinationFolderPath"/>. Nested leaf paths returned
    /// by partial directory merges (e.g. <c>Box\Sub\file.txt</c>) must never be
    /// upserted as phantom top-level tiles in <c>Box</c> (FL-12).
    /// </summary>
    internal static string? ResolveDirectChildDestinationPath(
        string? destinationPath,
        string? destinationFolderPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath) ||
            string.IsNullOrWhiteSpace(destinationFolderPath))
        {
            return null;
        }

        try
        {
            string normalizedDestination = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(destinationPath));
            string normalizedFolder = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(destinationFolderPath));
            string? parent = Path.GetDirectoryName(normalizedDestination);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return null;
            }

            string normalizedParent = Path.TrimEndingDirectorySeparator(parent);
            return string.Equals(
                normalizedParent,
                normalizedFolder,
                StringComparison.OrdinalIgnoreCase)
                ? normalizedDestination
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Applies a previously created destination batch (for example shortcut
    /// files) at the external-drop insertion point. The automatic sort mode is
    /// committed only when at least one destination can be represented in the
    /// widget; an ACL/provider race therefore cannot leave a phantom Manual
    /// mode behind.
    /// </summary>
    internal async Task<int> ApplyManualInsertionAsync(
        IEnumerable<string> destinationPaths,
        int preferredManualIndex,
        bool activateManualSortOnSuccess,
        WidgetVisibleInsertionAnchor? preferredStackAnchor = null)
    {
        string[] paths = destinationPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (paths.Length == 0)
        {
            return 0;
        }

        FolderSortStateSnapshot? originalSortState = null;
        if (activateManualSortOnSuccess &&
            EffectiveSortMode != WidgetSortMode.Manual)
        {
            originalSortState = CaptureCurrentFolderSortStateAndActivateManual();
        }

        int insertedCount = 0;
        var importedDestinationPaths = new List<string>();
        int nextManualIndex = Math.Max(0, preferredManualIndex);
        using (EnterItemMutationScope())
        {
            foreach (string path in paths)
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    continue;
                }

                RecordFileAddedAt(path, DateTimeOffset.Now);
                if (await UpsertFolderItemAsync(path, nextManualIndex))
                {
                    insertedCount++;
                    nextManualIndex++;
                    importedDestinationPaths.Add(path);
                }
            }
        }

        if (insertedCount > 0 &&
            preferredStackAnchor is { } stackAnchor)
        {
            ApplyImportedStackInsertion(
                importedDestinationPaths,
                stackAnchor);
        }

        if (originalSortState is { } capturedSortState)
        {
            if (insertedCount > 0)
            {
                PersistManualOrder();
            }
            else
            {
                RestoreCurrentFolderSortState(capturedSortState);
            }
        }

        return insertedCount;
    }

    internal async Task<IReadOnlyList<string>> GetConfirmedMissingPathsAsync(
        IEnumerable<string> paths)
    {
        var confirmedMissing = new List<string>();
        foreach (IGrouping<string, string> group in paths
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(Path.GetFullPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(path => !string.IsNullOrWhiteSpace(Path.GetDirectoryName(path)))
                     .GroupBy(path => Path.GetDirectoryName(path)!, StringComparer.OrdinalIgnoreCase))
        {
            FolderPathSnapshot snapshot =
                await FileService.CaptureDirectChildSnapshotAsync(group.Key);
            if (!FolderSnapshotStatusPolicy.IsSuccessful(snapshot.Status))
            {
                continue;
            }

            confirmedMissing.AddRange(group.Where(path =>
                FileService.ClassifyDirectChild(snapshot, path) ==
                FolderEntryRefreshStatus.NotFound));
        }

        return confirmedMissing;
    }

    /// <summary>
    /// Toggle between icon and list views.
    /// </summary>
    [RelayCommand]
    public void ToggleViewMode()
    {
        ApplyFileView(ViewMode == ViewMode.Icon ? ViewMode.List : ViewMode.Icon);
    }

    /// <summary>
    /// Open an item using the host window as the owner of any Shell UI.
    /// </summary>
    public FileService.OpenItemResult OpenItem(WidgetItem item, IntPtr ownerHwnd)
    {
        var result = FileService.OpenItem(item, ownerHwnd);
        if (result == FileService.OpenItemResult.ShortcutDeleted)
        {
            RemoveItemByPath(item.Path);
        }

        return result;
    }

    /// <summary>
    /// Opens an item on the bounded Shell worker and applies any collection
    /// change back on the caller's context.
    /// </summary>
    public async Task<FileService.OpenItemResult> OpenItemAsync(
        WidgetItem item,
        IntPtr ownerHwnd,
        CancellationToken cancellationToken = default)
    {
        string itemPath = item.Path;
        var result = await FileService.OpenItemAsync(
            item,
            ownerHwnd,
            cancellationToken);
        if (result == FileService.OpenItemResult.ShortcutDeleted)
        {
            RemoveItemByPath(itemPath);
        }

        return result;
    }

    /// <summary>
    /// Reveal an item in Explorer.
    /// </summary>
    [RelayCommand]
    public void ShowInExplorer(WidgetItem item)
    {
        FileService.ShowInExplorer(item);
    }

    public async Task<int> MoveItemBackToDesktopAsync(
        WidgetItem item,
        bool useShellProgress = false,
        IntPtr ownerWindowHandle = default)
    {
        if (string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return 0;
        }

        if (!await CanUseFilterTargetsAsync([item])) return 0;
        var operation = await _organizerService.MoveItemBackToDesktopAsync(
            Config,
            Name,
            item,
            useShellProgress,
            ownerWindowHandle);
        if (operation.CompletedItems.Any(entry => string.Equals(entry.SourcePath, item.Path, StringComparison.OrdinalIgnoreCase)))
        {
            RemoveItemByPath(item.Path);
            RemoveStackMemberOverridePaths([item.Path]);
            return 1;
        }

        return 0;
    }

    public async Task<int> MoveItemsBackToDesktopAsync(
        IEnumerable<WidgetItem> items,
        bool useShellProgress = false,
        IntPtr ownerWindowHandle = default)
    {
        if (string.IsNullOrWhiteSpace(MappedFolderPath))
        {
            return 0;
        }

        var targets = items
            .Where(item => item is not null)
            .Distinct()
            .ToList();
        if (targets.Count == 0)
        {
            return 0;
        }

        if (!await CanUseFilterTargetsAsync(targets)) return 0;
        OrganizerOperationResult operation;
        try
        {
            operation = await _organizerService.MoveItemsBackToDesktopAsync(
                Config,
                Name,
                targets.Select(item => item.Path),
                useShellProgress,
                ownerWindowHandle);
        }
        catch (FileService.FileTransferCanceledException ex)
        {
            // A shell transfer the user cancelled mid-way: the organizer
            // already recorded the completed set's history, so reconcile
            // the view and return the count — the surface turns it into the
            // same moved-N/none-moved feedback the retired legacy bridge's
            // silent partial return used to produce.
            var canceledMovedPaths = ex.CompletedResults
                .Select(result => result.SourcePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in targets.Where(item => canceledMovedPaths.Contains(item.Path)))
            {
                RemoveItemByPath(item.Path);
            }

            RemoveStackMemberOverridePaths(canceledMovedPaths);
            return canceledMovedPaths.Count;
        }

        // CompletedItems (not the persisted History entry) carries this
        // run's receipts: oversized batches are compacted to a summary
        // before the entry is returned.
        var movedSourcePaths = operation.CompletedItems
            .Select(item => item.SourcePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var item in targets.Where(item => movedSourcePaths.Contains(item.Path)))
        {
            RemoveItemByPath(item.Path);
        }

        RemoveStackMemberOverridePaths(movedSourcePaths);

        return movedSourcePaths.Count;
    }

    public async Task RefreshFromConfigAsync(
        bool clearIconCacheBeforeHydration = true)
    {
        using var perfScope = PerformanceLogger.Measure(
            "WidgetViewModel.RefreshFromConfig",
            $"id={Config.Id} name={Name}");

        Config.WidgetKind = WidgetKind.File;
        Config.IsDisabled = false;
        EnsureFolderBackedConfig();

        Name = Config.Name;
        MappedFolderPath = Config.MappedFolderPath;
        SetCurrentFolderPath(ResolveCurrentFolderForMappedRoot());
        OnPropertyChanged(nameof(FollowsDefaultStoragePath));
        ApplyStackSettings();

        if (!clearIconCacheBeforeHydration)
        {
            // The freshness ledger at the refresh merge owns icon
            // invalidation now; a recovery refresh additionally resets
            // retry-state markers so timed-out sources get a fresh attempt —
            // the wake-recovery property the blanket clear used to carry,
            // minus the visible placeholder churn on mapped folders.
            _fileService.ResetIconTransientFailures();
        }

        await ConfigureFolderWatchersAsync(CurrentFolderPath);
        await ReloadFolderContentsAsync(
            CurrentFolderPath!,
            clearIconCacheBeforeHydration);
        UpdateDependentProperties();
    }

    /// <summary>
    /// Atomically transitions a live file widget after its root directory was
    /// renamed or moved externally, preserving subfolder navigation without
    /// flickering the navigation header or losing cached icons unnecessarily.
    /// </summary>
    internal async Task ApplyExternalRootRebaseAsync(string oldRootPath, string newRootPath)
    {
        if (_isDisposed)
        {
            return;
        }

        Name = Config.Name;
        string normalizedOld = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldRootPath));
        string normalizedNew = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newRootPath));

        string oldTraversalRoot = _mappedFolderTraversalPath ?? normalizedOld;
        string newTraversalRoot = FileService.TryResolveExistingPathForTraversal(normalizedNew, out string resolvedNew)
            ? resolvedNew
            : normalizedNew;

        string nextCurrentFolder = newTraversalRoot;
        if (!string.IsNullOrWhiteSpace(_currentFolderPath) &&
            !PathsEqual(_currentFolderPath, oldTraversalRoot) &&
            !PathsEqual(_currentFolderPath, normalizedOld))
        {
            string rebasedSubfolder = WidgetPathRebaseHelper.RebasePath(
                _currentFolderPath,
                oldTraversalRoot,
                newTraversalRoot);
            if (string.Equals(rebasedSubfolder, _currentFolderPath, StringComparison.Ordinal))
            {
                rebasedSubfolder = WidgetPathRebaseHelper.RebasePath(
                    _currentFolderPath,
                    normalizedOld,
                    normalizedNew);
            }

            if (Directory.Exists(rebasedSubfolder))
            {
                nextCurrentFolder = Path.GetFullPath(rebasedSubfolder);
            }
        }

        // Update backing fields together before firing dependent notifications so
        // IsAtMappedRoot and FolderNavigationVisibility never observe a torn state.
        _mappedFolderPath = Config.MappedFolderPath;
        _mappedFolderTraversalPath = newTraversalRoot;
        _currentFolderPath = nextCurrentFolder;

        // Rebase existing item paths in-place first so icons survive the reload merge.
        foreach (WidgetItem existingItem in Items)
        {
            if (!string.IsNullOrWhiteSpace(existingItem.Path))
            {
                existingItem.Path = WidgetPathRebaseHelper.RebasePath(
                    existingItem.Path,
                    oldTraversalRoot,
                    newTraversalRoot);
            }
        }

        ApplyStackSettings();
        OnPropertyChanged(nameof(MappedFolderPath));
        OnPropertyChanged(nameof(FollowsDefaultStoragePath));
        UpdateFolderNavigationPresentation();
        UpdateDependentProperties();

        await ConfigureFolderWatchersAsync(CurrentFolderPath);
        if (!string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            await ReloadFolderContentsAsync(
                CurrentFolderPath,
                clearIconCacheBeforeHydration: false);
        }

        UpdateDependentProperties();
    }

    /// <summary>
    /// Lightweight folder refresh that only reloads the contents without
    /// restarting the folder watcher.  Use this when the watcher is already
    /// running and you just need to re-read the current disk state — e.g.
    /// after a drag-out operation where the Shell may still be moving files.
    /// Uses the same semaphore as <see cref="OnFolderChanged"/> to avoid
    /// concurrent <see cref="LoadFolderContentsAsync"/> calls.
    /// </summary>
    public async Task RefreshFolderContentsAsync()
    {
        if (_isDisposed || string.IsNullOrEmpty(CurrentFolderPath))
        {
            return;
        }

        if (IsFolderReturnPending && await RefreshFolderOpenBehaviorAsync())
        {
            return;
        }

        string? refreshPath = await RefreshMappedRootTraversalPathAsync();
        if (string.IsNullOrWhiteSpace(refreshPath))
        {
            return;
        }

        bool refreshed = await ReloadFolderContentsAsync(refreshPath);
        if (!refreshed && _folderUnavailable && CanNavigateUp)
        {
            await RecoverFolderLocationAsync(refreshPath);
        }
        if (!_isDisposed)
        {
            UpdateDependentProperties();
        }
    }

    private async Task<bool> ReloadFolderContentsAsync(
        string expectedFolderPath,
        bool clearIconCacheBeforeHydration = false,
        CancellationToken cancellationToken = default,
        Action? beforeItemsReplaced = null,
        bool allowFolderPathTransition = false)
    {
        if (_isDisposed)
        {
            return false;
        }

        var gateStopwatch = System.Diagnostics.Stopwatch.StartNew();
        await _folderRefreshGate.WaitAsync(cancellationToken);
        gateStopwatch.Stop();
        if (gateStopwatch.ElapsedMilliseconds > 300)
        {
            // A long gate wait means another load (usually a watcher-triggered
            // full reload) still owned the folder while the user navigated.
            App.Log(
                $"[FolderLoad] Refresh gate waitMs={gateStopwatch.ElapsedMilliseconds} " +
                $"path='{expectedFolderPath}'");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposed ||
                string.IsNullOrEmpty(CurrentFolderPath) ||
                (!allowFolderPathTransition && !string.Equals(
                    Path.GetFullPath(CurrentFolderPath),
                    Path.GetFullPath(expectedFolderPath),
                    StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return await LoadFolderContentsAsync(
                expectedFolderPath,
                clearIconCacheBeforeHydration,
                cancellationToken,
                beforeItemsReplaced);
        }
        finally
        {
            _folderRefreshGate.Release();
        }
    }

    public Task HandleItemsMovedOutAsync(IEnumerable<string> sourcePaths)
    {
        var normalizedPaths = sourcePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (normalizedPaths.Count == 0)
        {
            return Task.CompletedTask;
        }

        // The mirror of the import batch: an external drag-out of 2000 files
        // used to pay the per-removal derived work 2000 times - most
        // visibly one UpdateWidget/SaveDebounced reschedule per departing
        // item through the AddedAt persistence (convicted by allocation
        // tracing in the 2026-09-17 memory investigation). The mutation
        // scope folds them into one end-of-batch finalization; each real
        // departure still runs RemoveItemByPath itself.
        using (EnterItemMutationScope())
        {
            foreach (var path in normalizedPaths)
            {
                RemoveItemByPath(path);
            }

            RemoveStackMemberOverridePaths(normalizedPaths);
        }

        return Task.CompletedTask;
    }

    public async Task RenameItemAsync(WidgetItem item, string newName)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (!await CanUseFilterTargetsAsync([item]))
            throw new IOException(_localizationService.T("FileFilter.Changed"));
        string sanitizedName = FileService.SanitizeFileSystemName(newName);
        if (string.IsNullOrWhiteSpace(sanitizedName))
        {
            throw new InvalidOperationException(_localizationService.T("Widget.Validation.NameRequired"));
        }

        string sourcePath = Path.GetFullPath(item.Path);
        string? parentDirectory = Path.GetDirectoryName(sourcePath);
        if (string.IsNullOrWhiteSpace(parentDirectory))
        {
            throw new InvalidOperationException(_localizationService.T("Widget.Validation.FolderUnknown"));
        }

        string destinationName = FileService.ResolveRenameDestination(
            Path.GetFileName(sourcePath),
            sanitizedName,
            item.IsFolder,
            ShortcutHelper.IsShortcutPath(sourcePath),
            _showFileExtensions,
            out bool requiresExtensionChangeConfirmation);
        string destinationPath = Path.Combine(parentDirectory, destinationName);
        if (string.Equals(sourcePath, destinationPath, StringComparison.Ordinal))
        {
            return;
        }

        // Ask before any other validation so a declined extension change never
        // surfaces follow-up errors (e.g. a name collision with the new name).
        if (requiresExtensionChangeConfirmation &&
            ConfirmExtensionChangeHandler?.Invoke(sourcePath, destinationPath) != true)
        {
            App.Log(
                $"[Widget] Rename extension change declined " +
                $"source='{sourcePath}' destination='{destinationPath}'");
            return;
        }

        bool isCaseOnlyRename = FileService.IsCaseOnlyPathChange(
            sourcePath,
            destinationPath);
        if (!isCaseOnlyRename &&
            (File.Exists(destinationPath) || Directory.Exists(destinationPath)))
        {
            throw new IOException(_localizationService.T("Widget.Validation.TargetExists"));
        }

        bool refreshGateHeld = false;
        bool restartWatchers = false;
        try
        {
            if (isCaseOnlyRename)
            {
                await _folderRefreshGate.WaitAsync();
                refreshGateHeld = true;
                StopFolderEntryWatcher();
                _folderWatcher?.Stop();
                _publicFolderWatcher?.Stop();
                restartWatchers = true;
            }

            var originalIdentity = await Task.Run(() => FileService.TryCaptureSourceIdentity(sourcePath));
            await _fileService.RenameEntryAsync(sourcePath, destinationPath);
            await RememberRenameAsync(sourcePath, destinationPath, originalIdentity);
            TransferFileAddedAt(sourcePath, destinationPath);
            var refreshedItem = await _fileService.CreateWidgetItemAsync(
                destinationPath,
                hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
                showImageFilesAsIcons: _showImageFilesAsIcons,
                showFileExtensions: _showFileExtensions,
                hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
                loadIcon: false,
                loadFolderItemCount: false,
                loadShortcutTarget: false);
            ApplyRuntimeItemData(item, refreshedItem);
            UpdateStackMemberOverridePath(
                sourcePath,
                destinationPath);
            StartItemHydration();

            int originalIndex = Items.IndexOf(item);
            if (originalIndex >= 0)
            {
                if (EffectiveSortMode != WidgetSortMode.Manual)
                {
                    Items.RemoveAt(originalIndex);
                    Items.Insert(GetSortedInsertIndex(item), item);
                }

                NormalizeSortOrder();
                PersistManualOrderSnapshotIfChanged();
            }
        }
        finally
        {
            try
            {
                if (restartWatchers &&
                    !_isDisposed &&
                    !string.IsNullOrWhiteSpace(CurrentFolderPath))
                {
                    await ConfigureFolderWatchersAsync(CurrentFolderPath);
                }
            }
            finally
            {
                if (refreshGateHeld)
                {
                    _folderRefreshGate.Release();
                }
            }
        }
    }

    public async Task<FileDeleteBatchResult> DeleteItemsAsync(
        IEnumerable<WidgetItem> items,
        bool recycle = true,
        IntPtr ownerHandle = default)
    {
        var targets = items
            .Where(item => item is not null)
            .Distinct()
            .ToList();

        if (targets.Count == 0)
        {
            return new FileDeleteBatchResult(0, []);
        }

        if (!await CanUseFilterTargetsAsync(targets))
            return new FileDeleteBatchResult(0, targets.Select(item => new FileDeleteFailure(
                item.Path, item.Name, _localizationService.T("FileFilter.Changed"))).ToArray());
        var verifyTag = TagDeleteGuard(targets);
        int deletedCount = 0;
        var failures = new List<FileDeleteFailure>();
        var successfulPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (ownerHandle != IntPtr.Zero)
        {
            int permanentlyDeletedCount = 0;
            try
            {
                FileService.ShellDeleteOutcome? shellOutcome = null;
                IReadOnlySet<string> deletedPaths =
                    await _fileService.DeleteEntriesWithShellAsync(
                        targets.Select(item => item.Path),
                        recycle,
                        ownerHandle,
                        outcome => shellOutcome = outcome,
                        requireAllSources: verifyTag is not null,
                        verifyBeforeRecycle: verifyTag);

                var failedByPath = shellOutcome?.Failures
                    .ToDictionary(f => f.Path, f => f.HResult, StringComparer.OrdinalIgnoreCase);
                if (recycle && shellOutcome is { RecycleLocations.Count: > 0 })
                    await RememberRecycledAsync(shellOutcome);
                if (deletedPaths.Count > 0) ClearFolderRedo(CurrentFolderPath);
                foreach (WidgetItem item in targets)
                {
                    string normalizedPath = Path.GetFullPath(item.Path);
                    if (deletedPaths.Contains(normalizedPath))
                    {
                        Items.Remove(item);
                        RemoveFileAddedAt(item.Path);
                        successfulPaths.Add(normalizedPath);
                        deletedCount++;
                        if (shellOutcome?.PermanentlyDeletedPaths.Contains(normalizedPath) == true)
                        {
                            permanentlyDeletedCount++;
                        }

                        continue;
                    }

                    if (failedByPath is not null &&
                        failedByPath.TryGetValue(normalizedPath, out int hr))
                    {
                        string errorMessage = System.Runtime.InteropServices.Marshal.GetExceptionForHR(hr)?.Message
                            ?? $"0x{hr:X8}";
                        failures.Add(new FileDeleteFailure(
                            item.Path,
                            item.Name,
                            errorMessage));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A Shell failure can happen after a subset of a batch has
                // completed. Keep the model in sync with the filesystem and
                // report only entries that still exist as failures.
                foreach (WidgetItem item in targets)
                {
                    string normalizedPath = Path.GetFullPath(item.Path);
                    if (!File.Exists(normalizedPath) &&
                        !Directory.Exists(normalizedPath))
                    {
                        Items.Remove(item);
                        RemoveFileAddedAt(item.Path);
                        successfulPaths.Add(normalizedPath);
                        deletedCount++;
                        continue;
                    }

                    failures.Add(new FileDeleteFailure(
                        item.Path,
                        item.Name,
                        ex.Message));
                }
            }

            NormalizeSortOrder();
            RemoveStackMemberOverridePaths(
                targets
                    .Where(item => successfulPaths.Contains(Path.GetFullPath(item.Path)))
                    .Select(item => item.Path));
            return new FileDeleteBatchResult(deletedCount, failures, permanentlyDeletedCount);
        }

        foreach (var item in targets)
        {
            if (!File.Exists(item.Path) && !Directory.Exists(item.Path))
            {
                Items.Remove(item);
                RemoveFileAddedAt(item.Path);
                successfulPaths.Add(Path.GetFullPath(item.Path));
                deletedCount++;
                continue;
            }

            try
            {
                if (verifyTag is not null && !await Task.Run(() => verifyTag(item.Path)))
                    throw new IOException(_localizationService.T("FileFilter.Changed"));
                bool deleted = await _fileService.DeleteEntryAsync(
                    item.Path,
                    recycle,
                    ownerHandle);
                if (!deleted)
                {
                    // The user answered "No" to the Shell confirmation; keep
                    // the item and do not count it as deleted or failed.
                    continue;
                }

                Items.Remove(item);
                RemoveFileAddedAt(item.Path);
                successfulPaths.Add(Path.GetFullPath(item.Path));
                deletedCount++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new FileDeleteFailure(
                    item.Path,
                    item.Name,
                    ex.Message));
            }
        }

        if (recycle && deletedCount > 0)
        {
            RecycleBinEmptyStateCache.Shared.MarkKnownState(isEmpty: false);
        }

        NormalizeSortOrder();
        RemoveStackMemberOverridePaths(
            targets
                .Where(item => successfulPaths.Contains(Path.GetFullPath(item.Path)))
                .Select(item => item.Path));
        return new FileDeleteBatchResult(deletedCount, failures);
    }

    /// <summary>
    /// Recycles dropped paths for the Recycle Bin namespace tile — the
    /// bin-drop entry point, where the payload is a list of paths (external
    /// desktop/Explorer files) rather than <see cref="WidgetItem"/>s. The
    /// Shell delete carries its own confirmation per the user's Explorer
    /// settings, exactly like the item delete pipeline. Model entries whose
    /// paths were actually deleted are removed in the same pass.
    /// </summary>
    internal async Task<(FileDeleteBatchResult Result, string[] DeletedPaths)> DeleteDroppedPathsForBinAsync(
        RecycleDropSnapshot batch,
        IntPtr ownerHandle)
    {
        var paths = batch.Paths;
        if (paths.Count == 0 || ownerHandle == IntPtr.Zero)
            return (new FileDeleteBatchResult(0, []), []);

        var failures = new List<FileDeleteFailure>();
        int permanentlyDeletedCount = 0;
        string[] completed = [];
        try
        {
            var shellOutcome = await _fileService.RecycleDroppedEntriesAsync(batch, ownerHandle);
            var deletedPaths = shellOutcome.DeletedPaths;
            completed = deletedPaths.ToArray();
            if (shellOutcome is { RecycleLocations.Count: > 0 })
                await RememberRecycledAsync(shellOutcome);
            permanentlyDeletedCount = shellOutcome.PermanentlyDeletedPaths.Count;
            if (shellOutcome is { Failures.Count: > 0 })
            {
                foreach (FileService.ShellDeleteItemFailure failure in shellOutcome.Failures)
                {
                    string message = System.Runtime.InteropServices.Marshal.GetExceptionForHR(failure.HResult)?.Message
                        ?? $"0x{failure.HResult:X8}";
                    failures.Add(new FileDeleteFailure(
                        failure.Path,
                        Path.GetFileName(failure.Path),
                        message));
                }
            }

            // Keep the model in sync: same-widget drops arrive as paths, and
            // the watcher refresh alone would leave a stale tile visible
            // until the next folder pass.
            foreach (WidgetItem item in Items.ToList())
            {
                if (deletedPaths.Contains(Path.GetFullPath(item.Path)))
                {
                    Items.Remove(item);
                    RemoveFileAddedAt(item.Path);
                }
            }

            if (completed.Length > permanentlyDeletedCount)
            {
                RecycleBinEmptyStateCache.Shared.MarkKnownState(isEmpty: false);
            }

            NormalizeSortOrder();
            RemoveStackMemberOverridePaths(completed);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or FileNotFoundException))
        {
            failures.Add(new FileDeleteFailure(
                paths[0],
                Path.GetFileName(paths[0]),
                ex.Message));
        }

        return (new FileDeleteBatchResult(completed.Length, failures, permanentlyDeletedCount), completed);
    }

    public void UpdateBounds(double x, double y, double width, double height, bool persist)
    {
        Config.X = x;
        Config.Y = y;
        Config.Width = width;
        Config.Height = height;

        if (persist)
        {
            _settingsService.UpdateWidget(Config, notifySubscribers: false);
        }
    }

    /// <summary>
    /// Rename the widget.
    /// </summary>
    public async Task RenameAsync(string newName)
    {
        if (App.Current?.WidgetManager is { } widgetManager)
        {
            await widgetManager.RenameWidgetAsync(Config.Id, newName);
            Name = Config.Name;
            MappedFolderPath = Config.MappedFolderPath;
            SetCurrentFolderPath(ResolveCurrentFolderForMappedRoot());
            OnPropertyChanged(nameof(FollowsDefaultStoragePath));
            return;
        }

        Name = newName;
        Config.Name = newName;
        Config.IsDefaultTitle = false;
        _settingsService.UpdateWidget(Config);
    }

    public void SetPositionLocked(bool value)
    {
        if (IsPositionLocked == value)
        {
            return;
        }

        IsPositionLocked = value;
        Config.IsPositionLocked = value;
        _settingsService.UpdateWidget(Config);
    }

    public void SetSizeLocked(bool value)
    {
        if (IsSizeLocked == value)
        {
            return;
        }

        IsSizeLocked = value;
        Config.IsSizeLocked = value;
        _settingsService.UpdateWidget(Config);
    }
}
