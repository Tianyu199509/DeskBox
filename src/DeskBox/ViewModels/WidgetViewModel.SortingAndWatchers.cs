using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class WidgetViewModel
{
    internal readonly record struct FolderSortStateSnapshot(
        bool IsSubfolder,
        string SubfolderScopeKey,
        bool HadSubfolderOverride,
        WidgetFolderSortOverride PreviousSubfolderOverride,
        WidgetSortMode PreviousRootSortMode,
        bool PreviousRootSortDescending);

    public WidgetSortMode EffectiveSortMode => ResolveEffectiveFolderSortState().SortMode;

    public bool EffectiveSortDescending => ResolveEffectiveFolderSortState().SortDescending;

    private (WidgetSortMode SortMode, bool SortDescending) ResolveEffectiveFolderSortState()
    {
        if (!TryGetCurrentSubfolderScopeKey(out string scopeKey))
        {
            return (Config.SortMode, Config.SortDescending);
        }

        if (_subfolderSortOverrides.TryGetValue(scopeKey, out WidgetFolderSortOverride overrideState))
        {
            return (overrideState.SortMode, overrideState.SortDescending);
        }

        if ((_subfolderManualItemOrders.TryGetValue(scopeKey, out List<string>? manualPaths) &&
             manualPaths.Count > 0) ||
            (_subfolderDisplayOrders.TryGetValue(scopeKey, out List<string>? displayOrder) &&
             displayOrder.Any(key => key.StartsWith(LooseItemOrderKeyPrefix, StringComparison.Ordinal))))
        {
            return (WidgetSortMode.Manual, false);
        }

        if (Config.SortMode != WidgetSortMode.Manual)
        {
            return (Config.SortMode, Config.SortDescending);
        }

        return (WidgetSortMode.Name, false);
    }

    internal bool TryGetCurrentSubfolderScopeKey(out string scopeKey)
    {
        if (IsAtMappedRoot || string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            scopeKey = string.Empty;
            return false;
        }

        scopeKey = WidgetFileStackSettings.NormalizeFolderScopeKey(CurrentFolderPath);
        return !string.IsNullOrWhiteSpace(scopeKey);
    }

    internal FolderSortStateSnapshot CaptureCurrentFolderSortStateAndActivateManual()
    {
        if (TryGetCurrentSubfolderScopeKey(out string scopeKey))
        {
            bool hadOverride = _subfolderSortOverrides.TryGetValue(
                scopeKey,
                out WidgetFolderSortOverride previousOverride);
            var snapshot = new FolderSortStateSnapshot(
                IsSubfolder: true,
                SubfolderScopeKey: scopeKey,
                HadSubfolderOverride: hadOverride,
                PreviousSubfolderOverride: previousOverride,
                PreviousRootSortMode: Config.SortMode,
                PreviousRootSortDescending: Config.SortDescending);
            _subfolderSortOverrides[scopeKey] = new WidgetFolderSortOverride(
                WidgetSortMode.Manual,
                false);
            WidgetFileStackSettings.SetSubfolderSortOverrides(Config, _subfolderSortOverrides);
            NormalizeSortOrder();
            NotifyFolderSortPropertiesChanged();
            return snapshot;
        }

        var rootSnapshot = new FolderSortStateSnapshot(
            IsSubfolder: false,
            SubfolderScopeKey: string.Empty,
            HadSubfolderOverride: false,
            PreviousSubfolderOverride: default,
            PreviousRootSortMode: Config.SortMode,
            PreviousRootSortDescending: Config.SortDescending);
        Config.SortMode = WidgetSortMode.Manual;
        Config.SortDescending = false;
        NormalizeSortOrder();
        NotifyFolderSortPropertiesChanged();
        return rootSnapshot;
    }

    internal void RestoreCurrentFolderSortState(FolderSortStateSnapshot snapshot)
    {
        if (snapshot.IsSubfolder)
        {
            if (snapshot.HadSubfolderOverride)
            {
                _subfolderSortOverrides[snapshot.SubfolderScopeKey] = snapshot.PreviousSubfolderOverride;
            }
            else
            {
                _subfolderSortOverrides.Remove(snapshot.SubfolderScopeKey);
            }

            WidgetFileStackSettings.SetSubfolderSortOverrides(Config, _subfolderSortOverrides);
        }
        else
        {
            Config.SortMode = snapshot.PreviousRootSortMode;
            Config.SortDescending = snapshot.PreviousRootSortDescending;
        }

        SortItems();
        NotifyFolderSortPropertiesChanged();
    }

    private void NotifyFolderSortPropertiesChanged()
    {
        OnPropertyChanged(nameof(EffectiveSortMode));
        OnPropertyChanged(nameof(EffectiveSortDescending));
        OnPropertyChanged(nameof(SortModeLabel));
    }

    public void SetSortMode(WidgetSortMode mode) => SetSortMode(mode, null);

    internal void SetSortMode(WidgetSortMode mode, bool? descending)
    {
        using var _ = BeginInlineLayoutUndoScope();
        if (mode == WidgetSortMode.Manual && GroupBy != FileGrouping.None)
        {
            SetGrouping(FileGrouping.None);
        }
        (WidgetSortMode currentMode, bool currentDescending) = ResolveEffectiveFolderSortState();
        WidgetSortMode nextMode;
        bool nextDescending;
        if (currentMode == mode)
        {
            // Toggle direction only for auto sort modes (not Manual).
            if (mode != WidgetSortMode.Manual)
            {
                nextMode = mode;
                nextDescending = descending ?? !currentDescending;
                if (nextDescending == currentDescending) return;
            }
            else
            {
                // Clicking "Manual" when already manual — no-op.
                return;
            }
        }
        else
        {
            nextMode = mode;
            nextDescending = mode != WidgetSortMode.Manual && descending == true;
        }

        bool isSubfolder = TryGetCurrentSubfolderScopeKey(out string subfolderScopeKey);
        if (isSubfolder)
        {
            _subfolderSortOverrides[subfolderScopeKey] =
                new WidgetFolderSortOverride(nextMode, nextDescending);
            WidgetFileStackSettings.SetSubfolderSortOverrides(Config, _subfolderSortOverrides);
        }
        else
        {
            Config.SortMode = nextMode;
            Config.SortDescending = nextDescending;
        }

        // Manual mode: keep current folder's order, just persist the mode and snapshot.
        if (nextMode == WidgetSortMode.Manual)
        {
            if (UsesStackProjection && _hasBuiltStackDisplay)
            {
                SynchronizeItemsOrderFromStackProjection();
            }
            NormalizeSortOrder();
            SyncCurrentFolderManualItemsOrder();
            _settingsService.UpdateWidget(Config, notifySubscribers: false);
            NotifyFolderSortPropertiesChanged();
            return;
        }

        if (isSubfolder)
        {
            if (_subfolderManualItemOrders.Remove(subfolderScopeKey))
            {
                WidgetFileStackSettings.SetSubfolderManualItemOrders(
                    Config,
                    _subfolderManualItemOrders);
            }

            if (_subfolderDisplayOrders.TryGetValue(subfolderScopeKey, out List<string>? subOrder) &&
                subOrder.RemoveAll(key =>
                    key.StartsWith(LooseItemOrderKeyPrefix, StringComparison.Ordinal)) > 0)
            {
                if (subOrder.Count == 0)
                {
                    _subfolderDisplayOrders.Remove(subfolderScopeKey);
                }

                WidgetFileStackSettings.SetSubfolderDisplayOrders(
                    Config,
                    _subfolderDisplayOrders);
            }
        }
        else
        {
            if (Config.Items.Count > 0)
            {
                Config.Items.Clear();
            }

            if (_stackOrder.RemoveAll(key =>
                    key.StartsWith(LooseItemOrderKeyPrefix, StringComparison.Ordinal)) > 0)
            {
                WidgetFileStackSettings.SetStackOrder(
                    Config,
                    _stackOrder.Count == 0 ? null : _stackOrder);
            }
        }

        var sorted = Items.OrderBy(item => item, Comparer<WidgetItem>.Create(CompareItems)).ToList();
        using (DeferStackDisplayRebuild())
        {
            FileItemReconciler.Apply(Items, sorted);
            NormalizeSortOrder();
        }
        // A previously visible selection can now lie beyond the rendered
        // prefix. Use the settled order (including stack and filter changes).
        if (SelectedRowsForSort != null)
        {
            _trackSelectionOnSort = true;
            QueueRenderWindowReconcile();
        }
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
        NotifyFolderSortPropertiesChanged();
    }

    /// <summary>
    /// Applies a reorder drop on the flat (non-stack-projection) item list.
    /// Single items and multi-selections share one landing primitive: the
    /// computed insertion index already carries the moving-before-target
    /// compensation, so both shapes land exactly on the insertion line. The
    /// rebuild drops the ListView selection; the surface restores it by path
    /// (ScheduleSurfaceReorderSelectionRestore), mirroring the projection
    /// path. Call PersistManualOrder on drop.
    /// </summary>
    public bool MoveItemsForReorder(
        IReadOnlyList<WidgetItem> draggedItems,
        int targetIndex)
    {
        using var _ = BeginInlineLayoutUndoScope();
        if (EffectiveSortMode != WidgetSortMode.Manual ||
            draggedItems.Count == 0)
        {
            return false;
        }

        if (!TryComputeItemBlockReorder(
                Items,
                draggedItems,
                targetIndex,
                out int insertionIndex))
        {
            return false;
        }

        ApplyItemBlockReorder(Items, draggedItems, insertionIndex);
        return true;
    }

    // Compute the entire landing order first. Moving a scattered block
    // directly in drag enumeration order shifts later landing positions.
    internal static void ApplyItemBlockReorder(
        ObservableCollection<WidgetItem> items,
        IReadOnlyList<WidgetItem> draggedItems,
        int insertionIndex)
    {
        var draggedSet = new HashSet<WidgetItem>(draggedItems, ReferenceEqualityComparer.Instance);
        var desired = new List<WidgetItem>(items.Count);
        var block = new List<WidgetItem>(draggedItems.Count);
        foreach (var item in items)
            (draggedSet.Contains(item) ? block : desired).Add(item);
        desired.InsertRange(Math.Clamp(insertionIndex, 0, desired.Count), block);
        FileItemReconciler.Apply(items, desired);
    }

    // Computes where a contiguous block move lands: the insertion index
    // counts how many dragged items already sit ahead of the drop target, so
    // removing them from their old positions cannot shift the landing spot.
    // Returns false for an equivalent drop that would not change the order.
    internal static bool TryComputeItemBlockReorder(
        IReadOnlyList<WidgetItem> items,
        IReadOnlyList<WidgetItem> draggedItems,
        int targetIndex,
        out int insertionIndex)
    {
        insertionIndex = -1;
        HashSet<WidgetItem> draggedSet = new(
            draggedItems,
            ReferenceEqualityComparer.Instance);
        List<int> draggedIndices = new(draggedSet.Count);
        for (int index = 0; index < items.Count; index++)
        {
            if (draggedSet.Contains(items[index]))
            {
                draggedIndices.Add(index);
            }
        }

        if (draggedIndices.Count == 0)
        {
            return false;
        }

        int cappedIndex = Math.Clamp(targetIndex, 0, items.Count);
        int movingBeforeInsertion = draggedIndices
            .Count(index => index < cappedIndex);
        insertionIndex = Math.Clamp(
            cappedIndex - movingBeforeInsertion,
            0,
            items.Count - draggedIndices.Count);

        for (int offset = 0; offset < draggedIndices.Count; offset++)
        {
            if (draggedIndices[offset] != insertionIndex + offset)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Persists the current item order to config and settings.
    /// Called once after real-time reordering is complete (on drop).
    /// </summary>
    public void PersistManualOrder()
    {
        if (EffectiveSortMode != WidgetSortMode.Manual)
        {
            return;
        }

        if (UsesStackProjection && _hasBuiltStackDisplay)
        {
            SynchronizeItemsOrderFromStackProjection();
        }
        else
        {
            SyncFlatReorderWithDormantStackDisplayOrder();
        }
        NormalizeSortOrder();
        SyncCurrentFolderManualItemsOrder();
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
    }

    private bool SyncCurrentFolderManualItemsOrder()
    {
        if (TryGetCurrentSubfolderScopeKey(out string scopeKey))
        {
            return SyncSubfolderManualItemsOrder(scopeKey);
        }

        return SyncConfigItemsOrder();
    }

    private bool SyncSubfolderManualItemsOrder(string scopeKey)
    {
        List<string> desiredPaths = Items
            .Where(item => !string.IsNullOrWhiteSpace(item.Path))
            .Select(item => Path.GetFullPath(item.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (desiredPaths.Count == 0)
        {
            if (!_subfolderManualItemOrders.Remove(scopeKey))
            {
                return false;
            }

            WidgetFileStackSettings.SetSubfolderManualItemOrders(
                Config,
                _subfolderManualItemOrders);
            return true;
        }

        if (_subfolderManualItemOrders.TryGetValue(scopeKey, out List<string>? existing) &&
            existing.SequenceEqual(desiredPaths, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        _subfolderManualItemOrders[scopeKey] = desiredPaths;
        WidgetFileStackSettings.SetSubfolderManualItemOrders(
            Config,
            _subfolderManualItemOrders);
        return true;
    }

    private IReadOnlyList<WidgetItemConfig> GetPersistedManualOrderItemsForCurrentFolder()
    {
        if (!TryGetCurrentSubfolderScopeKey(out string scopeKey))
        {
            return Config.Items;
        }

        if (_subfolderManualItemOrders.TryGetValue(scopeKey, out List<string>? savedPaths) &&
            savedPaths.Count > 0)
        {
            return savedPaths
                .Select((path, index) => new WidgetItemConfig
                {
                    Path = path,
                    SortOrder = index
                })
                .ToList();
        }

        if (_subfolderDisplayOrders.TryGetValue(scopeKey, out List<string>? unitKeys) &&
            unitKeys.Count > 0)
        {
            var expanded = new List<WidgetItemConfig>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in unitKeys)
            {
                if (key.StartsWith(LooseItemOrderKeyPrefix, StringComparison.Ordinal))
                {
                    string loosePath = key[LooseItemOrderKeyPrefix.Length..];
                    if (!string.IsNullOrWhiteSpace(loosePath) && seen.Add(loosePath))
                    {
                        expanded.Add(new WidgetItemConfig
                        {
                            Path = loosePath,
                            SortOrder = expanded.Count
                        });
                    }

                    continue;
                }

                if (key.StartsWith(ManualStackKeyPrefix, StringComparison.Ordinal) &&
                    _stackMemberOverrides.TryGetValue(key, out List<string>? members))
                {
                    foreach (string memberPath in members)
                    {
                        if (!string.IsNullOrWhiteSpace(memberPath) && seen.Add(memberPath))
                        {
                            expanded.Add(new WidgetItemConfig
                            {
                                Path = memberPath,
                                SortOrder = expanded.Count
                            });
                        }
                    }
                }
            }

            return expanded;
        }

        return [];
    }

    /// <summary>
    /// Rebuilds Config.Items to match the current Items collection order.
    /// Called after a manual reorder to persist the new order.
    /// </summary>
    private bool SyncConfigItemsOrder()
    {
        if (!IsAtMappedRoot)
        {
            return false;
        }

        var recovered = _incompleteDesktopPath is not null && PathsEqual(_incompleteDesktopPath, CurrentFolderPath)
            ? DesktopFolderSnapshot.RestoreMissingSlots(Items, Config.Items) : null;
        int count = recovered?.Count ?? Items.Count;
        string PathAt(int i) => recovered?[i] ?? Items[i].Path;
        bool changed = Config.Items.Count != count;
        if (!changed)
        {
            for (int index = 0; index < count; index++)
            {
                WidgetItemConfig persisted = Config.Items[index];
                if (!string.Equals(PathAt(index), persisted.Path, StringComparison.OrdinalIgnoreCase) ||
                    persisted.SortOrder != index)
                {
                    changed = true;
                    break;
                }
            }
        }

        if (!changed)
        {
            return false;
        }

        Config.Items.Clear();
        for (int index = 0; index < count; index++)
        {
            Config.Items.Add(new WidgetItemConfig
            {
                Path = PathAt(index),
                SortOrder = index
            });
        }

        return true;
    }

    private void PersistManualOrderSnapshotIfChanged()
    {
        if (EffectiveSortMode == WidgetSortMode.Manual && SyncCurrentFolderManualItemsOrder())
        {
            _settingsService.UpdateWidget(Config, notifySubscribers: false);
        }
    }

    public string SortModeLabel => EffectiveSortMode switch
    {
        WidgetSortMode.Size => _localizationService.T("Widget.Sort.Size"),
        WidgetSortMode.Type => _localizationService.T("Widget.Sort.Type"),
        WidgetSortMode.DateModified => _localizationService.T("Widget.Sort.DateModified"),
        WidgetSortMode.Manual => _localizationService.T("Widget.Sort.Manual"),
        _ => _localizationService.T("Widget.Sort.Name")
    };

    private void SortItems()
    {
        // Manual mode: never auto-sort; preserve user-defined order.
        if (EffectiveSortMode == WidgetSortMode.Manual)
        {
            NormalizeSortOrder();
            return;
        }

        var sortedItems = Items.ToList();
        var order = ResolveEffectiveFolderSortState();
        sortedItems.Sort((left, right) => CompareItems(left, right, order));
        using (DeferStackDisplayRebuild())
        {
            FileItemReconciler.Apply(Items, sortedItems);
            NormalizeSortOrder();
        }
    }

    private FolderWatcherService EnsurePrimaryFolderWatcher()
    {
        if (_folderWatcher is null)
        {
            _folderWatcher = new FolderWatcherService(_dispatcherQueue!);
            _folderWatcher.FolderChanged += OnFolderChanged;
            _folderWatcher.FolderIconChanged += OnFolderIconChanged;
            _folderWatcher.WatchedRootRenamed += OnWatchedRootRenamed;
            _folderWatcher.WatchedRootUnavailable += OnWatchedRootUnavailable;
        }

        return _folderWatcher;
    }

    private void OnWatchedRootRenamed(string oldWatchedPath, string newWatchedPath)
    {
        _ = HandleWatchedRootRenamedAsync(oldWatchedPath, newWatchedPath);
    }

    private void OnWatchedRootUnavailable(string unavailablePath)
    {
        _ = HandleWatchedRootUnavailableAsync(unavailablePath);
    }

    private async Task HandleWatchedRootRenamedAsync(string oldWatchedPath, string newWatchedPath)
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            if (!IsAtMappedRoot && PathsEqual(CurrentFolderPath, oldWatchedPath))
            {
                string root = GetMappedFolderTraversalPath();
                bool inside = await Task.Run(() =>
                    FileService.TryIsPathUnderDirectoryResolved(newWatchedPath, root, out bool under) && under);
                if (_isDisposed || !PathsEqual(CurrentFolderPath, oldWatchedPath))
                {
                    return;
                }
                if (inside)
                {
                    if (WidgetFileStackSettings.RebaseManagedFolderPaths(Config, oldWatchedPath, newWatchedPath))
                    {
                        ApplyStackSettings();
                        _settingsService.UpdateWidget(Config, notifySubscribers: false);
                    }

                    if (await NavigateToFolderAsync(newWatchedPath, visit: FolderVisit.Recovery))
                    {
                        return;
                    }
                }

                await RecoverFolderLocationAsync(oldWatchedPath);
                return;
            }

            if (!IsAtMappedRoot)
            {
                return;
            }

            if (ExternalRootFolderSignalHandler is { } handler)
            {
                await handler(Config.MappedFolderPath ?? oldWatchedPath, newWatchedPath);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[FolderWatcher] External root rename handling failed for '{Config.Id}': {ex.Message}");
        }
    }

    private async Task HandleWatchedRootUnavailableAsync(string unavailablePath)
    {
        if (!_isDisposed && !IsAtMappedRoot)
        {
            await RecoverFolderLocationAsync(unavailablePath);
        }

        if (_isDisposed || ExternalRootFolderSignalHandler is not { } handler)
        {
            return;
        }

        try
        {
            string? configuredPath = Config.MappedFolderPath;
            if (!string.IsNullOrWhiteSpace(configuredPath) &&
                DeskBox.Services.Storage.WidgetFolderIdentityService.ProbeLogicalDirectoryEntry(configuredPath) ==
                    DeskBox.Services.Storage.LogicalDirectoryEntryState.Missing)
            {
                await handler(configuredPath, null);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[FolderWatcher] External root unavailability check failed for '{Config.Id}': {ex.Message}");
        }
    }

    private FolderWatcherService EnsurePublicFolderWatcher()
    {
        if (_publicFolderWatcher is null)
        {
            _publicFolderWatcher = new FolderWatcherService(_dispatcherQueue!);
            _publicFolderWatcher.FolderChanged += OnFolderChanged;
            _publicFolderWatcher.FolderIconChanged += OnFolderIconChanged;
        }

        return _publicFolderWatcher;
    }

    private async Task ConfigureFolderWatchersAsync(
        string? folderPath,
        CancellationToken cancellationToken = default)
    {
        _deferredFolderRenames = null;
        StopFolderEntryWatcher();
        _folderWatcher?.Stop();
        _publicFolderWatcher?.Stop();

        cancellationToken.ThrowIfCancellationRequested();
        if (_isDisposed || string.IsNullOrEmpty(folderPath) || _dispatcherQueue is null)
        {
            return;
        }

        try
        {
            string watcherPath = folderPath;
            if (!string.IsNullOrWhiteSpace(MappedFolderPath) &&
                PathsEqual(
                    folderPath,
                    _mappedFolderTraversalPath ?? MappedFolderPath))
            {
                // Retain the logical mapping path inside the watcher so a
                // retargeted junction can be resolved on reconnect. The
                // watcher's public WatchedPath remains the physical target.
                watcherPath = MappedFolderPath;
            }

            await EnsurePrimaryFolderWatcher().StartAsync(watcherPath).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await WatchFolderEntryAsync(folderPath);
            cancellationToken.ThrowIfCancellationRequested();

            var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
            if (folderPath.Equals(userDesktop, StringComparison.OrdinalIgnoreCase))
            {
                await EnsurePublicFolderWatcher().StartAsync(publicDesktop).WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop bumps each watcher's generation, preventing a slow probe from
            // attaching after this content switch has already been superseded.
            StopFolderEntryWatcher();
            _folderWatcher?.Stop();
            _publicFolderWatcher?.Stop();
            throw;
        }
    }

    internal void SuspendFolderWatchers()
    {
        if (_isDisposed)
        {
            return;
        }

        StopFolderEntryWatcher();
        _folderWatcher?.Stop();
        _publicFolderWatcher?.Stop();
    }

    internal Task SuspendFolderWatchersForCloseAsync()
    {
        StopFolderEntryWatcher();
        return _isDisposed ? Task.CompletedTask : Task.WhenAll(
            _folderWatcher?.StopForManagedCloseAsync() ?? Task.CompletedTask,
            _publicFolderWatcher?.StopForManagedCloseAsync() ?? Task.CompletedTask);
    }

    internal async Task ResumeFolderWatchersIfStoppedAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        string? activeFolder = CurrentFolderPath ?? MappedFolderPath;
        if (!string.IsNullOrWhiteSpace(activeFolder) &&
            (_folderWatcher is null || string.IsNullOrWhiteSpace(_folderWatcher.WatchedPath)) &&
            await Task.Run(() => Directory.Exists(activeFolder)) &&
            !_isDisposed && activeFolder == (CurrentFolderPath ?? MappedFolderPath) &&
            (_folderWatcher is null || string.IsNullOrWhiteSpace(_folderWatcher.WatchedPath)))
        {
            await ConfigureFolderWatchersAsync(activeFolder);
        }
    }

    internal void SetDesktopOrganizationBusy(bool isBusy)
    {
        if (_isDisposed)
        {
            return;
        }

        if (isBusy)
        {
            SuspendFolderWatchers();
            return;
        }

        _ = ResumeFolderWatchersIfStoppedAsync();
    }

    private void OnFolderChanged(FolderChangeBatch changeBatch)
    {
        // FolderWatcherService uses an Action event and therefore cannot await
        // subscribers directly. Keep the event boundary synchronous and route
        // the async work through a task that owns its exception handling.
        _ = ProcessFolderChangedAsync(changeBatch);
    }

    private async Task ProcessFolderChangedAsync(FolderChangeBatch changeBatch)
    {
        if (_isDisposed ||
            string.IsNullOrEmpty(CurrentFolderPath) ||
            !IsCurrentWatcherBatch(changeBatch, CurrentFolderPath) ||
            !IsCurrentWatcherGeneration(changeBatch))
        {
            return;
        }

        if (_surfaceActivity.TryDeferChange())
        {
            IconHelper.ObserveShortcutChanges(_recentIconItems, changeBatch, defer: true);
            DeferFolderRenames(changeBatch);
            return;
        }

        using var perfScope = PerformanceLogger.Measure(
            "WidgetViewModel.OnFolderChanged",
            $"id={Config.Id} changes={changeBatch.Changes.Count} fullReload={changeBatch.RequiresFullReload}");

        await _folderRefreshGate.WaitAsync();
        try
        {
            if (_isDisposed ||
                string.IsNullOrEmpty(CurrentFolderPath) ||
                !IsCurrentWatcherBatch(changeBatch, CurrentFolderPath) ||
                !IsCurrentWatcherGeneration(changeBatch))
            {
                return;
            }

            if (_surfaceActivity.TryDeferChange())
            {
                IconHelper.ObserveShortcutChanges(_recentIconItems, changeBatch, defer: true);
                DeferFolderRenames(changeBatch);
                return;
            }

            await ApplyAdmittedFolderBatchAsync(changeBatch);
        }
        catch (Exception ex)
        {
            App.Log($"[FolderRefresh] Incremental refresh failed for '{CurrentFolderPath}': {ex}");
            if (!_isDisposed && !string.IsNullOrEmpty(CurrentFolderPath))
            {
                try
                {
                    await LoadFolderContentsAsync(CurrentFolderPath);
                }
                catch (Exception fallbackEx)
                {
                    // A transient network/ACL failure must not escape to the
                    // dispatcher or fault an unobserved refresh task.
                    App.Log($"[FolderRefresh] Fallback refresh failed for '{CurrentFolderPath}': {fallbackEx}");
                }
            }
        }
        finally
        {
            _folderRefreshGate.Release();
        }
    }

    // The generation and current directory were checked inside the gate.
    internal async Task ApplyAdmittedFolderBatchAsync(FolderChangeBatch changeBatch)
    {
        if (_isDisposed || string.IsNullOrEmpty(CurrentFolderPath) ||
            !IsCurrentWatcherBatch(changeBatch, CurrentFolderPath)) return;
        // A changed .ico can be the artwork for several unchanged links.
        bool resourcesChanged = IconHelper.ObserveShortcutChanges(_recentIconItems, changeBatch, defer: false);
        if (_deferredFolderRenames is { WaitingForContinuation: true } pending)
        {
            // Keep the projection intact until all missing destinations
            // either continue, are deleted, or reach the same short deadline.
            pending.Observe(changeBatch);
            if (!pending.WaitingForContinuation) await LoadFolderContentsAsync(CurrentFolderPath);
            return;
        }
        if (ShouldUseFullReload(changeBatch, CurrentFolderPath))
        {
            DeferFolderRenames(changeBatch);
            // An import owns its own final refresh. Keep the rename evidence
            // until that snapshot is available rather than racing the import.
            if (_itemMutationBatchDepth > 0)
            {
                _pendingFolderRefreshAfterBatch = true;
                MarkItemMutationBatchDirty();
                return;
            }
            await LoadFolderContentsAsync(CurrentFolderPath);
            return;
        }

        // Ordinary batches, including independent bulk renames, still pay
        // for only one sort, one hydration and one presentation update.
        using (EnterItemMutationScope())
        {
            if (resourcesChanged) MarkItemMutationBatchDirty();
            foreach (FolderChange change in CoalesceFolderChanges(changeBatch.Changes))
                await ApplyFolderChangeAsync(change);
        }
    }

    /// <summary>
    /// One authoritative refresh deferred out of an open batch mutation
    /// scope: the watcher asked for a full reload while an import was
    /// post-processing. Runs through the folder refresh gate so it cannot
    /// interleave a scheduled incremental pass.
    /// </summary>
    private async Task RunDeferredFolderRefreshAsync()
    {
        try
        {
            await _folderRefreshGate.WaitAsync();
            try
            {
                if (!_isDisposed && !string.IsNullOrEmpty(CurrentFolderPath))
                {
                    await LoadFolderContentsAsync(CurrentFolderPath);
                }
            }
            finally
            {
                _folderRefreshGate.Release();
            }
        }
        catch (Exception ex)
        {
            App.Log(
                $"[FolderRefresh] Deferred post-batch refresh failed for " +
                $"'{CurrentFolderPath}': {ex}");
        }
    }

    /// <summary>
    /// Handles a shell icon change for a direct child folder (e.g. after a
    /// tool like Folder Painter rewrites its desktop.ini).  Clears the cached
    /// icon and re-hydrates just that item.
    /// </summary>
    private void OnFolderIconChanged(string folderPath)
    {
        if (_isDisposed || _surfaceActivity.TryDeferChange())
        {
            return;
        }

        int index = FindItemIndexByPath(folderPath);
        if (index < 0)
        {
            return;
        }

        Items[index].IsProvisionalIcon = Items[index].Icon is not null;
        Items[index].HydratedIconRequestSignature = 0;
        Items[index].ResolvedIconPath = null;
        _fileService.ClearIconCache(folderPath, _hideShortcutArrowOverlay, _showImageFilesAsIcons);
        StartItemHydration();
    }

    /// <summary>
    /// Decides whether a watcher batch must pay a full reload. This includes
    /// interacting rename paths and the watcher's overflow/error/query
    /// channels (ReadDirectoryChangesW provides just a blanket notification
    /// once its buffer overflows, so <c>RequiresFullReload</c> batches cannot
    /// trust their change list), an empty change list, the combined desktop
    /// roots (the incremental path applies single-root changes), and batches
    /// from a folder this widget no longer displays. Batch SIZE is
    /// deliberately not a criterion: a large batch with a known change set
    /// runs as a coalesced incremental pass inside one mutation scope, so a
    /// multi-folder drag storm no longer triggers reload-per-batch.
    /// </summary>
    internal static bool ShouldUseFullReload(FolderChangeBatch changeBatch, string mappedFolderPath)
    {
        if (changeBatch.RequiresFullReload || changeBatch.Changes.Count == 0)
        {
            return true;
        }

        var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
        if (mappedFolderPath.Equals(userDesktop, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!changeBatch.WatchedPath.Equals(mappedFolderPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return DeferredFolderRenames.NeedsFinalSnapshot(changeBatch.Changes) ||
            (mappedFolderPath.Equals(publicDesktop, StringComparison.OrdinalIgnoreCase) &&
             changeBatch.Changes.Any(change => !FileService.IsPathUnderDirectory(change.FullPath, mappedFolderPath)));
    }

    internal static bool IsCurrentWatcherBatch(
        FolderChangeBatch changeBatch,
        string mappedFolderPath)
    {
        if (changeBatch.WatchedPath.Equals(
                mappedFolderPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
        return mappedFolderPath.Equals(userDesktop, StringComparison.OrdinalIgnoreCase) &&
               changeBatch.WatchedPath.Equals(publicDesktop, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsCurrentWatcherGeneration(FolderChangeBatch changeBatch)
    {
        FolderWatcherService? watcher =
            string.Equals(
                changeBatch.WatchedPath,
                CurrentFolderPath,
                StringComparison.OrdinalIgnoreCase)
                ? _folderWatcher
                : _publicFolderWatcher;
        return watcher is not null && changeBatch.Generation == watcher.Generation;
    }

    /// <summary>
    /// Collapse redundant updates per path while keeping the surviving
    /// events in batch order. A Changed event after a deletion may be late
    /// metadata. Keep the deletion until a create supersedes it, because
    /// a missing leaf alone does not let an update remove a displayed item.
    /// The final disk classification still protects replacements and offline
    /// roots. Renamed events are exempt: a rename carries its own old-path
    /// removal, and a later event against the renamed path (the copy engine
    /// writing the moved file) must not swallow that removal.
    /// </summary>
    internal static IReadOnlyList<FolderChange> CoalesceFolderChanges(
        IReadOnlyList<FolderChange> changes)
    {
        if (changes.Count <= 1)
        {
            return changes;
        }

        var lastEventIndexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < changes.Count; index++)
        {
            FolderChange change = changes[index];
            if (change.ChangeType == WatcherChangeTypes.Renamed)
            {
                continue;
            }

            if (change.ChangeType == WatcherChangeTypes.Changed &&
                lastEventIndexByPath.TryGetValue(change.FullPath, out int previous) &&
                changes[previous].ChangeType == WatcherChangeTypes.Deleted)
            {
                continue;
            }

            lastEventIndexByPath[change.FullPath] = index;
        }

        if (lastEventIndexByPath.Count == changes.Count)
        {
            // No renames and every path distinct - nothing to collapse.
            return changes;
        }

        var coalesced = new List<FolderChange>(changes.Count);
        for (int index = 0; index < changes.Count; index++)
        {
            FolderChange change = changes[index];
            if (change.ChangeType == WatcherChangeTypes.Renamed ||
                lastEventIndexByPath[change.FullPath] == index)
            {
                coalesced.Add(change);
            }
        }

        return coalesced;
    }

    private async Task ApplyFolderChangeAsync(FolderChange change)
    {
        if (change.ChangeType == WatcherChangeTypes.Renamed && !string.IsNullOrWhiteSpace(change.OldFullPath))
        {
            int previousManualIndex = EffectiveSortMode == WidgetSortMode.Manual
                ? FindItemIndexByPath(change.OldFullPath)
                : -1;
            FolderEntryRefreshStatus oldState =
                await FileService.ClassifyDirectChildAsync(change.OldFullPath);
            FolderEntryRefreshStatus newState =
                await FileService.ClassifyDirectChildAsync(change.FullPath);
            if (oldState == FolderEntryRefreshStatus.NotFound && newState == FolderEntryRefreshStatus.NotFound &&
                Config.FileAddedAtByPath.ContainsKey(change.OldFullPath) &&
                !Config.FileAddedAtByPath.ContainsKey(change.FullPath) && CurrentFolderPath is { } root)
            {
                DeferFolderRenames(new(root, [change], false));
                if (_deferredFolderRenames is { } pending && pending.MarkMissing(change.FullPath))
                {
                    WaitForRenameContinuation(pending);
                    return;
                }
            }
            if (ShouldRemoveExistingItem(WatcherChangeTypes.Renamed, oldState))
            {
                if (newState == FolderEntryRefreshStatus.Available &&
                    Config.FileAddedAtByPath.ContainsKey(change.OldFullPath) &&
                    !Config.FileAddedAtByPath.ContainsKey(change.FullPath))
                {
                    RebaseWatchedItem(change.OldFullPath, change.FullPath);
                }

                RemoveItemByPath(
                    change.OldFullPath,
                    persistManualOrder: previousManualIndex < 0);
            }

            if (newState == FolderEntryRefreshStatus.Available)
            {
                await UpsertFolderItemAsync(
                    change.FullPath,
                    previousManualIndex >= 0 ? previousManualIndex : null);
            }
            else if (newState == FolderEntryRefreshStatus.Filtered)
            {
                RemoveItemByPath(change.FullPath);
            }

            PersistManualOrderSnapshotIfChanged();
            return;
        }

        FolderEntryRefreshStatus state =
            await FileService.ClassifyDirectChildAsync(change.FullPath);
        if (ShouldRemoveExistingItem(change.ChangeType, state))
        {
            RemoveItemByPath(change.FullPath);
            return;
        }

        if (state == FolderEntryRefreshStatus.Available)
        {
            await UpsertFolderItemAsync(change.FullPath);
        }
    }

    private DeferredFolderRenames? _deferredFolderRenames;
    private DeferredFolderRenames? _waitingForRename;

    private void WaitForRenameContinuation(DeferredFolderRenames pending)
    {
        if (_waitingForRename == pending) return;
        _waitingForRename = pending;
        _ = ExpireAsync();

        async Task ExpireAsync()
        {
            // One watcher debounce window, including its final timer tick.
            // Do not hold the refresh gate across the wait.
            await Task.Delay(FolderWatcherService.MaxDebounceWaitMs + FolderWatcherService.DebounceDelayMs);
            if (_waitingForRename != pending) return;
            _waitingForRename = null;
            if (_isDisposed || _deferredFolderRenames != pending || !pending.WaitingForContinuation) return;
            pending.ExpireMissingTargets();
            if (!_surfaceActivity.TryDeferChange()) await RunDeferredFolderRefreshAsync();
        }
    }

    internal void DeferFolderRenames(FolderChangeBatch batch)
    {
        if (_deferredFolderRenames is null && !batch.Changes.Any(c => c.ChangeType == WatcherChangeTypes.Renamed))
            return;
        (_deferredFolderRenames ??= new()).Observe(batch);
    }

    private void RebaseWatchedItem(string source, string destination)
    {
        TransferFileAddedAt(source, destination);
        UpdateStackMemberOverridePath(source, destination);
    }

    internal static bool ShouldRemoveExistingItem(
        WatcherChangeTypes changeType,
        FolderEntryRefreshStatus state)
    {
        if (state == FolderEntryRefreshStatus.Filtered)
        {
            return true;
        }

        return state == FolderEntryRefreshStatus.NotFound &&
               (changeType == WatcherChangeTypes.Deleted ||
                changeType == WatcherChangeTypes.Renamed);
    }

    private async Task<bool> UpsertFolderItemAsync(
        string path,
        int? preferredManualIndex = null)
    {
        var item = await _fileService.TryCreateWidgetItemAsync(
            path,
            hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
            showImageFilesAsIcons: _showImageFilesAsIcons,
            showFileExtensions: _showFileExtensions,
            hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
            loadIcon: false,
            loadFolderItemCount: false,
            loadShortcutTarget: false);
        if (item is null)
        {
            // A null result can also mean an ACL/provider race. Incremental
            // callers classify explicit deletion before reaching this method,
            // so preserving the current item is the only safe fallback.
            return false;
        }

        // A file can leave and return to the same managed path without its
        // timestamp changing. Drop every source-scoped icon variant on a real
        // watcher event so an earlier generic/failed shortcut icon cannot be
        // reused after the item is reintroduced.
        _fileService.ClearIconCache(
            path,
            _hideShortcutArrowOverlay,
            _showImageFilesAsIcons,
            resetTransientFailures: true);

        int existingIndex = FindItemIndexForManagedMutation(path);
        if (EffectiveSortMode == WidgetSortMode.Manual && existingIndex >= 0)
        {
            AssignAddedAt(item);
            if (preferredManualIndex is { } requestedIndex)
            {
                // A file can leave the widget and later be dropped back in
                // before the watcher has removed its old item. In that race
                // the normal replacement path used to preserve the stale
                // index, ignoring the insertion line the user just chose.
                // Replace the object and move it as one operation so a
                // re-import always honors the current drop position.
                Items.RemoveAt(existingIndex);
                int adjustedIndex = requestedIndex;
                if (existingIndex < adjustedIndex)
                {
                    adjustedIndex--;
                }

                adjustedIndex = Math.Clamp(
                    adjustedIndex,
                    0,
                    Items.Count);
                item.SortOrder = adjustedIndex;
                Items.Insert(adjustedIndex, item);
            }
            else
            {
                item.SortOrder = existingIndex;
                Items[existingIndex] = item;
            }

            TrackManagedItemByPath(path, item);
            FinishItemUpsert();
            return true;
        }

        if (existingIndex >= 0)
        {
            Items.RemoveAt(existingIndex);
        }

        AssignAddedAt(item);

        int insertIndex = EffectiveSortMode == WidgetSortMode.Manual && preferredManualIndex.HasValue
            ? Math.Clamp(preferredManualIndex.Value, 0, Items.Count)
            : GetSortedInsertIndex(item);
        item.SortOrder = insertIndex;
        Items.Insert(insertIndex, item);
        TrackManagedItemByPath(path, item);
        FinishItemUpsert();
        return true;
    }

    /// <summary>
    /// Per-upsert derived work: sort-order normalization, manual-order
    /// persistence, metadata hydration. A batch mutation scope defers these
    /// to its single end-of-batch finalization, so a 2000-file import runs
    /// them once instead of once per file.
    /// </summary>
    private void FinishItemUpsert()
    {
        if (_itemMutationBatchDepth > 0)
        {
            MarkItemMutationBatchDirty();
            return;
        }

        NormalizeSortOrder();
        PersistManualOrderSnapshotIfChanged();
        StartItemHydration();
    }

    private void RemoveItemByPath(string path, bool persistManualOrder = true)
    {
        int index = FindItemIndexForManagedMutation(path);
        if (index < 0)
        {
            return;
        }

        _fileService.ClearIconCache(
            path,
            _hideShortcutArrowOverlay,
            _showImageFilesAsIcons,
            resetTransientFailures: true);
        Items.RemoveAt(index);
        UntrackManagedItemByPath(path);
        RemoveFileAddedAt(path);
        if (_itemMutationBatchDepth > 0)
        {
            MarkItemMutationBatchDirty();
            return;
        }

        NormalizeSortOrder();
        if (persistManualOrder)
        {
            PersistManualOrderSnapshotIfChanged();
        }
    }

    private int FindItemIndexByPath(string path)
    {
        for (int index = 0; index < Items.Count; index++)
        {
            if (string.Equals(Items[index].Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private int GetSortedInsertIndex(WidgetItem candidate)
    {
        // Manual mode: always append to the end.
        if (EffectiveSortMode == WidgetSortMode.Manual)
        {
            return Items.Count;
        }

        // Items is kept sorted under the active sort mode, so the linear
        // first-strictly-greater scan is an upper-bound search: a 2000-file
        // import pays ~11 comparisons per insert instead of ~1000.
        return BinarySearchSortedInsertIndex(
            Items.Count,
            index => Items[index],
            candidate,
            CompareItems);
    }

    /// <summary>
    /// Upper-bound insert search shared with behavior tests: the first index
    /// whose item compares strictly greater than the candidate (equal keys
    /// land after the equal run), mirroring the linear scan it replaced.
    /// Requires the sequence to be sorted under the same comparison.
    /// </summary>
    internal static int BinarySearchSortedInsertIndex(
        int count,
        Func<int, WidgetItem> itemAt,
        WidgetItem candidate,
        Comparison<WidgetItem> compare)
    {
        int low = 0;
        int high = count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (compare(candidate, itemAt(middle)) < 0)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
    }

    private void NormalizeSortOrder()
    {
        for (int index = 0; index < Items.Count; index++)
        {
            Items[index].SortOrder = index;
        }
    }

    /// <summary>
    /// Pure shortcut-target freshness decision shared with behavior tests:
    /// refresh snapshots never read shortcut targets, so a stored target
    /// only goes stale when the .lnk itself changed (icon-ledger mismatch).
    /// An unstamped ledger (-1, extraction never succeeded) means "no
    /// information" and preserves the stored target.
    /// </summary>
    internal static bool ShouldDropStaleHydratedShortcutTarget(
        bool targetIsShortcut,
        long targetHydratedIconFileSize,
        DateTime targetHydratedIconStamp,
        bool sourceIsShortcut,
        long sourceFileSize,
        DateTime sourceLastModified)
    {
        return targetIsShortcut &&
               sourceIsShortcut &&
               targetHydratedIconFileSize >= 0 &&
               (targetHydratedIconFileSize != sourceFileSize ||
                targetHydratedIconStamp != sourceLastModified);
    }

    /// <summary>
    /// Pure icon-ledger decision shared with behavior tests: an icon
    /// reference is stale when the file's size or timestamp moved since
    /// extraction. This is the invalidation point that replaces
    /// lifecycle-triggered blanket icon clears: the merge drops exactly the
    /// changed items, the content-versioned cache key self-heals on the
    /// re-fetch, and unchanged items keep their icons untouched.
    /// </summary>
    internal static bool ShouldDropStaleHydratedIcon(
        bool hasIcon,
        long hydratedFileSize,
        DateTime hydratedStamp,
        long sourceFileSize,
        DateTime sourceStamp)
    {
        return hasIcon &&
               (hydratedFileSize != sourceFileSize ||
                hydratedStamp != sourceStamp);
    }

    /// <summary>
    /// Pure folder-count freshness decision shared with behavior tests.
    /// Refresh snapshots enumerate with folder counts unloaded, so the merge
    /// must not unconditionally copy the unloaded flag: a folder's
    /// visible-child count survives a refresh only when the folder's own
    /// LastWriteTime did not change and it was already loaded. Unconditional
    /// copying made every activation reconciliation re-enumerate every
    /// subfolder — a serial full directory scan each (the "mapped folder
    /// loads slowly" metadata churn).
    /// </summary>
    internal static bool DeriveFolderItemCountLoaded(
        bool targetIsFolder,
        bool targetIsLoaded,
        DateTime targetLastModified,
        bool sourceIsFolder,
        bool sourceIsLoaded,
        DateTime sourceLastModified)
    {
        return (targetIsFolder &&
                sourceIsFolder &&
                targetIsLoaded &&
                targetLastModified == sourceLastModified) ||
               sourceIsLoaded;
    }

    private static void ApplyRuntimeItemData(
        WidgetItem target,
        WidgetItem source,
        bool preserveExistingIconWhenMissing = false)
    {
        if (!string.Equals(target.Path, source.Path, StringComparison.OrdinalIgnoreCase))
        {
            target.ResolvedIconPath = source.ResolvedIconPath;
        }
        else if (!string.IsNullOrWhiteSpace(source.ResolvedIconPath))
        {
            target.ResolvedIconPath = source.ResolvedIconPath;
        }

        if (!string.Equals(target.Path, source.Path, StringComparison.OrdinalIgnoreCase) ||
            target.CaptureThumbnailStamp() != source.CaptureThumbnailStamp() ||
            target.CreatedAt != source.CreatedAt || target.LastModified != source.LastModified)
        {
            target.IsShellKindLoaded = false;
            target.ShellKind = string.Empty;
        }
        target.Name = source.Name;
        target.Path = source.Path;
        if (target.IsShortcut && (target.CreatedAt != source.CreatedAt ||
            target.CaptureThumbnailStamp() != source.CaptureThumbnailStamp()))
            IconHelper.ResetShortcutTarget(target);
        if (!string.IsNullOrWhiteSpace(source.TargetPath) ||
            string.IsNullOrWhiteSpace(target.TargetPath))
        {
            target.TargetPath = source.TargetPath;
        }
        else if (ShouldDropStaleHydratedShortcutTarget(
                     target.IsShortcut,
                     target.HydratedIconFileSize,
                     target.HydratedIconStamp,
                     source.IsShortcut,
                     source.FileSize,
                     source.LastModified))
        {
            // The .lnk itself changed since its target was read: drop the
            // stored target and the loaded flag so hydration re-reads it.
            // Snapshots never read targets, so without this guard every
            // refresh merge wiped the hydrated value.
            IconHelper.ResetShortcutTarget(target);
        }
        if (!preserveExistingIconWhenMissing || source.Icon is not null)
        {
            target.Icon = source.Icon;
            target.IconResourcePath = source.IconResourcePath;
            target.IsSharedTypeIcon = source.IsSharedTypeIcon;
            target.IsProvisionalIcon = source.IsProvisionalIcon;
            target.HydratedIconRequestSignature = source.HydratedIconRequestSignature;
        }
        else if (target.IsCloudUnhydrated != source.IsCloudUnhydrated ||
                 (!source.IsFolder && target.CreatedAt != source.CreatedAt) ||
                 ShouldDropStaleHydratedIcon(
                     target.Icon is not null,
                     target.HydratedIconFileSize,
                     target.HydratedIconStamp,
                     source.FileSize,
                     source.LastModified))
        {
            // Ledger mismatch: the file's size, timestamp, or cloud hydration
            // state moved since its icon was extracted (sleep-time replacements,
            // external edits, OneDrive downloads). Drop the reference so the
            // hydration universe re-fetches under the new, content-versioned
            // cache key; matches keep the icon without touching the cache at all.
            target.Icon = null;
            target.IsSharedTypeIcon = false;
            target.IsProvisionalIcon = false;
            target.HydratedIconRequestSignature = 0;
            target.ResolvedIconPath = null;
            target.IconResourcePath = null;
        }
        target.FileSize = source.FileSize;
        target.LastWriteTimeUtcTicks = source.LastWriteTimeUtcTicks;
        target.IsCloudUnhydrated = source.IsCloudUnhydrated;
        if (source.IsFolderItemCountLoaded)
        {
            target.FolderItemCount = source.FolderItemCount;
        }
        // Computed before LastModified is overwritten below: the comparison
        // needs the target's previous timestamp.
        target.IsFolderItemCountLoaded = DeriveFolderItemCountLoaded(
            target.IsFolder,
            target.IsFolderItemCountLoaded,
            target.LastModified,
            source.IsFolder,
            source.IsFolderItemCountLoaded,
            source.LastModified);
        target.CreatedAt = source.CreatedAt;
        target.LastModified = source.LastModified;
        if (source.IsShellKindLoaded)
        {
            target.ShellKind = source.ShellKind;
            target.IsShellKindLoaded = true;
        }
        target.IsShortcut = source.IsShortcut;
        target.IsFolder = source.IsFolder;
    }

    private int CompareItems(WidgetItem left, WidgetItem right) =>
        CompareItems(left, right, ResolveEffectiveFolderSortState());

    private static int CompareItems(WidgetItem left, WidgetItem right,
        (WidgetSortMode SortMode, bool SortDescending) order)
    {
        if (left.IsFolder != right.IsFolder)
        {
            return left.IsFolder ? -1 : 1;
        }

        var (sortMode, sortDescending) = order;
        int result = sortMode switch
        {
            WidgetSortMode.Size => left.FileSize.CompareTo(right.FileSize),
            WidgetSortMode.Type => string.Compare(
                Path.GetExtension(left.Path),
                Path.GetExtension(right.Path),
                StringComparison.OrdinalIgnoreCase),
            WidgetSortMode.DateModified => left.LastModified.CompareTo(right.LastModified),
            WidgetSortMode.Manual => left.SortOrder.CompareTo(right.SortOrder),
            _ => NaturalStringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name)
        };

        if (result == 0)
        {
            result = NaturalStringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
        }

        if (result == 0)
        {
            result = NaturalStringComparer.CurrentCultureIgnoreCase.Compare(left.Path, right.Path);
        }

        return sortDescending ? -result : result;
    }
}
