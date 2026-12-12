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
    private void EnsureFolderBackedConfig()
    {
        if (!string.IsNullOrWhiteSpace(Config.MappedFolderPath))
        {
            Config.MappedFolderPath = Path.GetFullPath(Config.MappedFolderPath);
            if (DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(Config))
            {
                _settingsService.SaveDebounced(notifySubscribers: false);
            }

            return;
        }

        Config.FollowsDefaultStoragePath = true;
        Config.ManagedFolderName = string.IsNullOrWhiteSpace(Config.ManagedFolderName)
            ? CreateAvailableManagedFolderName(Config.Name, Config.Id)
            : Config.ManagedFolderName;
        Config.MappedFolderPath = Path.Combine(
            SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath),
            Config.ManagedFolderName);
        Directory.CreateDirectory(Config.MappedFolderPath);
        _ = DeskBox.Services.Storage.WidgetFolderIdentityService.RefreshPersistedIdentityIfPresent(Config);
        Config.Items.Clear();
        ResetAddedAtTracking();
        _settingsService.SaveDebounced();
    }

    internal string EnsureManagedFolderForDrop()
    {
        EnsureFolderBackedConfig();
        MappedFolderPath = Config.MappedFolderPath;
        if (string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            _mappedFolderTraversalPath = ResolveMappedFolderTraversalPath();
            SetCurrentFolderPath(_mappedFolderTraversalPath);
        }

        return CurrentFolderPath ?? Config.MappedFolderPath ?? string.Empty;
    }

    private string CreateAvailableManagedFolderName(string displayName, string widgetId)
    {
        string baseFolderName = FileService.SanitizeFileSystemName(displayName);
        if (string.IsNullOrWhiteSpace(baseFolderName))
        {
            baseFolderName = _localizationService.T("Widget.ManagedFolderBaseName");
        }

        string rootPath = SettingsService.NormalizeManagedStorageRootPath(_settingsService.Settings.DefaultManagedStorageRootPath);
        var usedNames = _settingsService.Settings.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.File &&
                             widget.FollowsDefaultStoragePath &&
                             !string.IsNullOrWhiteSpace(widget.ManagedFolderName) &&
                             !string.Equals(widget.Id, widgetId, StringComparison.Ordinal))
            .Select(widget => widget.ManagedFolderName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string candidate = baseFolderName;
        int suffix = 2;
        while (usedNames.Contains(candidate) || Directory.Exists(Path.Combine(rootPath, candidate)))
        {
            candidate = $"{baseFolderName} ({suffix++})";
        }

        return candidate;
    }

    private async Task<bool> LoadFolderContentsAsync(
        string folderPath,
        bool clearIconCacheBeforeHydration = false,
        CancellationToken cancellationToken = default,
        Action? beforeItemsReplaced = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var perfScope = PerformanceLogger.Measure(
            "WidgetViewModel.LoadFolderContents",
            $"id={Config.Id} path={folderPath}");
        var loadStopwatch = System.Diagnostics.Stopwatch.StartNew();
        long enumerateMs = -1;

        IReadOnlyList<WidgetItem> items;
        var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
        if (folderPath.Equals(userDesktop, StringComparison.OrdinalIgnoreCase))
        {
            FolderEnumerationResult userResult = await Task.Run(
                () => _fileService.EnumerateDirectoryForRefreshAsync(
                    userDesktop,
                    hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
                    showImageFilesAsIcons: _showImageFilesAsIcons,
                    showFileExtensions: _showFileExtensions,
                    hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
                    loadIcons: false,
                    loadFolderItemCounts: false),
                cancellationToken).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            FolderEnumerationResult publicResult = await Task.Run(
                () => _fileService.EnumerateDirectoryForRefreshAsync(
                    publicDesktop,
                    hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
                    showImageFilesAsIcons: _showImageFilesAsIcons,
                    showFileExtensions: _showFileExtensions,
                    hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
                    loadIcons: false,
                    loadFolderItemCounts: false),
                cancellationToken).WaitAsync(cancellationToken);

            if (!FolderSnapshotStatusPolicy.IsSuccessful(userResult.Status) ||
                !FolderSnapshotStatusPolicy.IsSuccessful(publicResult.Status))
            {
                App.Log(
                    $"[FolderRefresh] Desktop snapshot incomplete; retaining existing items " +
                    $"user={userResult.Status} public={publicResult.Status}");
                return false;
            }

            items = userResult.Items.Concat(publicResult.Items)
                .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(item => !item.IsFolder)
                .ThenBy(item => item.Name, NaturalStringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        else
        {
            var enumerateStopwatch = System.Diagnostics.Stopwatch.StartNew();
            FolderEnumerationResult result = await Task.Run(
                () => _fileService.EnumerateDirectoryForRefreshAsync(
                    folderPath,
                    hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
                    showImageFilesAsIcons: _showImageFilesAsIcons,
                    showFileExtensions: _showFileExtensions,
                    hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
                    loadIcons: false,
                    loadFolderItemCounts: false),
                cancellationToken).WaitAsync(cancellationToken);
            enumerateStopwatch.Stop();
            enumerateMs = enumerateStopwatch.ElapsedMilliseconds;
            if (!FolderSnapshotStatusPolicy.IsSuccessful(result.Status))
            {
                App.Log(
                    $"[FolderRefresh] Snapshot {result.Status}; retaining existing items for '{folderPath}'");
                return false;
            }

            items = result.Items;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_itemMutationBatchDepth > 0)
        {
            // Commit-point race guard. This reload may have started before an
            // import batch opened, and the enumeration above awaited seconds
            // on the thread pool while the Shell transfer finished and the
            // batch began. The snapshot is stale relative to files the
            // in-flight batch has already upserted; applying it mid-batch
            // would delete live items (files stay on disk, the UI just loses
            // them until the next refresh). Drop the snapshot and defer one
            // authoritative refresh to the batch finalization. No await may
            // appear between this check and the Items mutation below.
            _pendingFolderRefreshAfterBatch = true;
            MarkItemMutationBatchDirty();
            App.Log(
                "[FolderRefresh] Snapshot deferred to batch finalization " +
                $"'{folderPath}'");
            return false;
        }

        long afterEnumerateMs = loadStopwatch.ElapsedMilliseconds;
        _activeAddedAtDirectories = folderPath.Equals(userDesktop, StringComparison.OrdinalIgnoreCase)
            ? [NormalizeAddedAtDirectoryKey(userDesktop), NormalizeAddedAtDirectoryKey(publicDesktop)]
            : [NormalizeAddedAtDirectoryKey(folderPath)];
        ApplyPersistedAddedTimes(items);
        cancellationToken.ThrowIfCancellationRequested();
        beforeItemsReplaced?.Invoke();
        long afterAddedMs = loadStopwatch.ElapsedMilliseconds;
        long afterSyncMs;
        long afterSortMs;
        using (DeferStackDisplayRebuild())
        {
            SyncFolderItems(items);
            afterSyncMs = loadStopwatch.ElapsedMilliseconds;
            SortItems();
            afterSortMs = loadStopwatch.ElapsedMilliseconds;
        }
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            EnsureProjectionAndRenderWindowSynchronizedForHydration();
        }
        if (clearIconCacheBeforeHydration)
        {
            ClearCurrentItemIconCache();
        }

        StartItemHydration();
        if (loadStopwatch.ElapsedMilliseconds > 300)
        {
            // Folder entry is the one interaction users expect to be instant;
            // log slow loads by default so big-folder regressions surface
            // without opting into performance logging. enumMs includes
            // thread-pool queueing, addedMs covers persisted-time merge and
            // the pre-replace callback, syncMs the Items collection sync,
            // sortMs the final sort pass.
            App.Log(
                $"[FolderLoad] Slow load items={items.Count} " +
                $"totalMs={loadStopwatch.ElapsedMilliseconds} " +
                $"enumMs={(enumerateMs < 0 ? afterEnumerateMs : enumerateMs)} " +
                $"addedMs={afterAddedMs - afterEnumerateMs} " +
                $"syncMs={afterSyncMs - afterAddedMs} " +
                $"sortMs={afterSortMs - afterSyncMs} " +
                $"path='{folderPath}'");
        }

        return true;
    }

    private void SyncFolderItems(IReadOnlyList<WidgetItem> refreshedItems)
    {
        var existingByPath = Items
            .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var refreshedPaths = refreshedItems
            .Select(item => item.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (EffectiveSortMode == WidgetSortMode.Manual)
        {
            List<string> liveOrderPaths = Items.Select(item => item.Path).ToList();
            List<WidgetItem> snapshotItems = refreshedItems
                .Select(refreshedItem =>
                {
                    if (existingByPath.TryGetValue(refreshedItem.Path, out WidgetItem? existingItem))
                    {
                        ApplyRuntimeItemData(
                            existingItem,
                            refreshedItem,
                            preserveExistingIconWhenMissing: true);
                        return existingItem;
                    }

                    return refreshedItem;
                })
                .ToList();
            IReadOnlyList<WidgetItem> reconciled = WidgetManualOrderPolicy.Reconcile(
                snapshotItems,
                liveOrderPaths,
                GetPersistedManualOrderItemsForCurrentFolder(),
                item => item.Path);

            ApplyReconciledManualOrder(reconciled);
            NormalizeSortOrder();
            PersistManualOrderSnapshotIfChanged();
            return;
        }

        IReadOnlyList<WidgetItem> orderedItems = refreshedItems;
        if (Items.Count == 0 && refreshedItems.Count > 1)
        {
            // Pre-sorting the initial folder snapshot lets SyncFolderItems
            // append in final order instead of inserting unsorted items and
            // turning the trailing SortItems() into an O(N^2) Move storm.
            var preSorted = refreshedItems.ToList();
            preSorted.Sort(CompareItems);
            orderedItems = preSorted;
        }

        for (int index = Items.Count - 1; index >= 0; index--)
        {
            if (!refreshedPaths.Contains(Items[index].Path))
            {
                Items.RemoveAt(index);
            }
        }

        for (int targetIndex = 0; targetIndex < orderedItems.Count; targetIndex++)
        {
            var refreshedItem = orderedItems[targetIndex];
            if (!existingByPath.TryGetValue(refreshedItem.Path, out var existingItem))
            {
                Items.Insert(targetIndex, refreshedItem);
                continue;
            }

            ApplyRuntimeItemData(
                existingItem,
                refreshedItem,
                preserveExistingIconWhenMissing: true);
            int currentIndex = Items.IndexOf(existingItem);
            if (currentIndex < 0)
            {
                Items.Insert(targetIndex, existingItem);
            }
            else if (currentIndex != targetIndex)
            {
                Items.Move(currentIndex, targetIndex);
            }
        }

        NormalizeSortOrder();
    }

    private void ApplyReconciledManualOrder(IReadOnlyList<WidgetItem> reconciled)
    {
        var retained = reconciled.ToHashSet();
        for (int index = Items.Count - 1; index >= 0; index--)
        {
            if (!retained.Contains(Items[index]))
            {
                Items.RemoveAt(index);
            }
        }

        for (int targetIndex = 0; targetIndex < reconciled.Count; targetIndex++)
        {
            WidgetItem item = reconciled[targetIndex];
            int currentIndex = Items.IndexOf(item);
            if (currentIndex < 0)
            {
                Items.Insert(targetIndex, item);
            }
            else if (currentIndex != targetIndex)
            {
                Items.Move(currentIndex, targetIndex);
            }
        }
    }

    internal int ComputeCurrentIconRequestSignature() =>
        HashCode.Combine(
            IconHelper.QuantizeShellIconRequestSize(_iconDecodePixelWidth),
            _iconDecodePixelWidth,
            _hideShortcutArrowOverlay,
            _showImageFilesAsIcons);

    internal int TryApplyWarmIconsSynchronously()
    {
        if (_isDisposed || _isIconHydrationDormant)
        {
            return 0;
        }

        if (_dispatcherQueue is not null && !_dispatcherQueue.HasThreadAccess)
        {
            return 0;
        }

        int signature = ComputeCurrentIconRequestSignature();
        int applied = 0;
        foreach (WidgetItem item in ResolveIconHydrationItems(HydrationUniverseItems))
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            if (item.Icon is not null &&
                !item.IsProvisionalIcon &&
                item.HydratedIconRequestSignature != 0 &&
                item.HydratedIconRequestSignature != signature)
            {
                item.IsProvisionalIcon = true;
                item.HydratedIconRequestSignature = 0;
            }

            if (item.Icon is not null)
            {
                continue;
            }

            if (_fileService.TryGetWarmIcon(
                    item,
                    _hideShortcutArrowOverlay,
                    _showImageFilesAsIcons,
                    _iconDecodePixelWidth,
                    out var warmIcon,
                    out bool isFinal,
                    out bool isSharedTypeIcon) &&
                warmIcon is not null)
            {
                item.Icon = warmIcon;
                item.IsSharedTypeIcon = isSharedTypeIcon;
                item.IsProvisionalIcon = !isFinal;
                item.HydratedIconFileSize = item.FileSize;
                item.HydratedIconStamp = item.LastModified;
                item.HydratedIconRequestSignature = signature;

                applied++;
            }
        }

        return applied;
    }

    private void StartItemHydration()
    {
        if (_isDisposed || _dispatcherQueue is null)
        {
            return;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            EnsureProjectionAndRenderWindowSynchronizedForHydration();
            TryApplyWarmIconsSynchronously();
        }

        _pendingHealAfterActiveHydration = false;
        if (!_isIconHydrationDormant)
        {
            _activeHydrationSkippedIconsWhileDormant = false;
        }

        int generation = Interlocked.Increment(ref _itemHydrationGeneration);
        var cancellation = new CancellationTokenSource();
        CancelItemHydration(
            Interlocked.Exchange(
                ref _itemHydrationCancellation,
                cancellation));
        Interlocked.Increment(ref _itemHydrationActiveCount);
        _ = RunItemHydrationAsync(generation, cancellation);
    }

    /// <summary>
    /// Re-extracts the icons of specific items, bypassing the icon caches.
    /// For state-aware namespace icons (the Recycle Bin renders its empty or
    /// full graphic for the same PIDL) the file never changes, so neither
    /// the freshness ledger nor the cache key ever invalidates on its own —
    /// emptying the bin must drop the cached bytes explicitly.
    /// </summary>
    internal async Task RefreshItemIconsAsync(
        IEnumerable<WidgetItem> items)
    {
        if (_isDisposed)
        {
            return;
        }

        List<WidgetItem> targets = items
            .Where(item => item is not null &&
                !string.IsNullOrWhiteSpace(item.Path) &&
                Items.Contains(item))
            .Distinct()
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        foreach (WidgetItem item in targets)
        {
            await _fileService.ClearIconCacheAsync(
                item.Path,
                _hideShortcutArrowOverlay,
                _showImageFilesAsIcons,
                resetTransientFailures: true);
            item.IsProvisionalIcon = item.Icon is not null;
            item.HydratedIconRequestSignature = 0;
            item.ResolvedIconPath = null;
            // Unstamped icons compare stale in the refresh merge, so a
            // redundant re-fetch after this extraction is the steady state.
            item.HydratedIconFileSize = -1;
            item.HydratedIconStamp = default;
        }

        StartItemHydration();
    }

    /// <summary>
    /// True while an item-hydration pass (icons, folder counts, shortcut
    /// targets, shell kinds) is still running for the current items.
    /// Callers that treat "no icon loaded yet" as a failure must wait for
    /// this to turn false first: on a cold cache the pass legitimately runs
    /// for seconds before the first batch resolves.
    /// </summary>
    internal bool IsItemHydrationActive => Volatile.Read(ref _itemHydrationActiveCount) > 0;

    private static void CancelItemHydration(
        CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The previous generation completed and disposed its source while
            // a new snapshot was being scheduled.
        }
    }

    private async Task RunItemHydrationAsync(
        int generation,
        CancellationTokenSource cancellation)
    {
        try
        {
            var cooling = new Dictionary<WidgetItem, long>();
            await Task.WhenAll(
                HydrateIconsWithRetryAsync(generation, cooling, cancellation.Token),
                HydrateFolderItemCountsAsync(generation, cancellation.Token),
                HydrateShortcutTargetsThenShellKindsAsync(
                    generation,
                    cancellation.Token));

            // A thumbnail cooldown must not keep the UI "busy" or consume
            // the short retry budget. Coalesce one late pass per generation.
            if (cooling.Count > 0 && !_pendingHealAfterActiveHydration)
            {
                long remaining = cooling.Values.Max() - Environment.TickCount64;
                if (remaining > 0)
                {
                    Interlocked.Decrement(ref _itemHydrationActiveCount);
                    try { await Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellation.Token); }
                    finally { Interlocked.Increment(ref _itemHydrationActiveCount); }
                }
                cancellation.Token.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref _itemHydrationGeneration)) return;
                await HydrateIconsAsync(generation, false, cooling, cancellation.Token, retryCooling: true);
            }
        }
        catch (OperationCanceledException) when (
            cancellation.IsCancellationRequested)
        {
            // A newer folder snapshot owns hydration now. Cancellation is
            // expected and avoids retaining stale item batches during rapid
            // stack/folder navigation.
        }
        catch (Exception ex)
        {
            App.Log(
                $"[ItemHydration] Generation failed for widget '{Name}' " +
                $"({Config.Id}): {ex.Message}");
        }
        finally
        {
            int remainingActive = Interlocked.Decrement(ref _itemHydrationActiveCount);
            Interlocked.CompareExchange(
                ref _itemHydrationCancellation,
                null,
                cancellation);
            cancellation.Dispose();
            if (remainingActive == 0 &&
                _pendingHealAfterActiveHydration &&
                !_isDisposed &&
                !_isIconHydrationDormant)
            {
                _pendingHealAfterActiveHydration = false;
                if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
                {
                    HealReleasedItemIconsIfIdle();
                }
                else
                {
                    _dispatcherQueue.TryEnqueue(HealReleasedItemIconsIfIdle);
                }
            }
        }
    }

    private void ClearCurrentItemIconCache()
    {
        foreach (var item in Items)
        {
            if (!string.IsNullOrWhiteSpace(item.Path))
            {
                item.IsProvisionalIcon = item.Icon is not null;
                item.HydratedIconRequestSignature = 0;
                item.ResolvedIconPath = null;
                _fileService.ClearIconCache(item.Path, _hideShortcutArrowOverlay, _showImageFilesAsIcons);
            }
        }
    }

    /// <summary>
    /// Nulls decoded icon references a hidden surface no longer displays.
    /// The keep-set is every item a realized UI element still shows: the
    /// rendered prefix plus the collapsed stack preview members (the tile
    /// binds Members[0..3] directly), so release and re-acquire stay paired
    /// on display-state transitions — released items come back through the
    /// render-window reconcile heal, the growth triggers, and the
    /// reveal/reuse/popover transitions. Without this the item models pin
    /// every LRU-evicted bitmap for their whole lifetime, so a large grid
    /// can hold tens of MB the icon cache believes it released.
    /// </summary>
    internal int ReleaseUnrenderedItemIcons()
    {
        if (_isDisposed)
        {
            return 0;
        }

        var displayed = ComputeDisplayedIconKeepSet(RenderedItems);
        int released = 0;
        foreach (var item in Items)
        {
            if (item.Icon is not null && !displayed.Contains(item))
            {
                if (item.IsSharedTypeIcon && !item.IsProvisionalIcon)
                {
                    continue;
                }

                item.Icon = null;
                item.IsSharedTypeIcon = false;
                item.IsProvisionalIcon = false;
                item.HydratedIconRequestSignature = 0;
                released++;
            }
        }

        return released;
    }

    internal int ReleaseAllItemIcons(
        bool resetRenderWindow = false,
        bool preserveSharedTypeIcons = false)
    {
        if (_isDisposed)
        {
            return 0;
        }

        _isIconHydrationDormant = true;
        Interlocked.Increment(ref _itemHydrationGeneration);
        CancelItemHydration(
            Interlocked.Exchange(ref _itemHydrationCancellation, null));
        if (resetRenderWindow)
        {
            ResetRenderWindow();
        }

        int released = 0;
        foreach (WidgetItem item in Items)
        {
            if (item.Icon is not null)
            {
                if (preserveSharedTypeIcons &&
                    item.IsSharedTypeIcon &&
                    !item.IsProvisionalIcon)
                {
                    continue;
                }

                item.Icon = null;
                item.IsSharedTypeIcon = false;
                item.IsProvisionalIcon = false;
                released++;
            }
        }

        return released;
    }

    /// <summary>
    /// Pure keep-set shared with behavior tests: the items whose icons a
    /// realized UI element currently displays. Stack projection renders
    /// <see cref="WidgetStackItem"/> wrappers whose collapsed tiles bind the
    /// first four members' icons, so those members are displayed even though
    /// they never enter <see cref="RenderedItems"/> themselves.
    /// </summary>
    internal static HashSet<WidgetItem> ComputeDisplayedIconKeepSet(
        IEnumerable<WidgetItem> renderedItems)
    {
        var displayed = new HashSet<WidgetItem>(renderedItems);
        foreach (WidgetItem renderedUnit in displayed.ToArray())
        {
            if (renderedUnit is not WidgetStackItem stack)
            {
                continue;
            }

            int previewCount = Math.Min(StackPreviewMemberKeepCount, stack.Members.Count);
            for (int index = 0; index < previewCount; index++)
            {
                displayed.Add(stack.Members[index]);
            }
        }

        return displayed;
    }

    /// <summary>
    /// Idempotent acquisition half of the release/acquire pairing: starts a
    /// hydration pass when icons released while nothing displayed them now
    /// have consumers again (stack expansion folded members into the
    /// projection, the popover opened, the window revealed, a parked member
    /// was reused). No-op while a hydration generation is already running —
    /// its snapshot was taken after whatever change queued this call.
    /// </summary>
    internal void HealReleasedItemIconsIfIdle()
    {
        if (_isDisposed)
        {
            return;
        }

        ResumeIconHydrationFromDormancy();
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            EnsureProjectionAndRenderWindowSynchronizedForHydration();
            TryApplyWarmIconsSynchronously();
        }

        if (IsItemHydrationActive && !_activeHydrationSkippedIconsWhileDormant)
        {
            _pendingHealAfterActiveHydration = true;
            return;
        }

        foreach (WidgetItem item in ResolveIconHydrationItems(HydrationUniverseItems))
        {
            if (item.Icon is null || item.IsProvisionalIcon)
            {
                StartItemHydration();
                return;
            }
        }

        if (HasMissingDisplayedItemMetadata())
        {
            StartItemHydration();
        }
    }

    private void RefreshAllIcons()
    {
        ClearCurrentItemIconCache();
        StartItemHydration();
    }

    private IEnumerable<WidgetItem> PendingIcons(
        Dictionary<WidgetItem, long> cooling, bool retryCooling = false) =>
        ResolveIconHydrationItems(HydrationUniverseItems).Where(item =>
            (item.Icon is null || item.IsProvisionalIcon) && cooling.ContainsKey(item) == retryCooling);

    private async Task HydrateIconsWithRetryAsync(
        int generation,
        Dictionary<WidgetItem, long> cooling,
        CancellationToken cancellationToken)
    {
        await HydrateIconsAsync(generation, true, cooling, cancellationToken);
        foreach (TimeSpan delay in s_iconHydrationRetryDelays)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration) ||
                !await RunOnHydrationCollectionThreadAsync(() => PendingIcons(cooling).Any()))
                return;

            await Task.Delay(delay, cancellationToken);
            await HydrateIconsAsync(generation, false, cooling, cancellationToken);
        }
    }

    private async Task HydrateIconsAsync(
        int generation,
        bool tryWarmIcons,
        Dictionary<WidgetItem, long> cooling,
        CancellationToken cancellationToken,
        bool retryCooling = false)
    {
        if (_isIconHydrationDormant)
        {
            _activeHydrationSkippedIconsWhileDormant = true;
            return;
        }

        List<WidgetItem> items = await RunOnHydrationCollectionThreadAsync(() =>
            PendingIcons(cooling, retryCooling)
                .OrderByDescending(item => item.IsShortcut)
                .ThenBy(item => item.SortOrder)
                .ToList());

        for (int start = 0; start < items.Count; start += IconHydrationBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration))
            {
                return;
            }

            int batchStart = start;
            WidgetItem[] activeItems = await RunOnHydrationCollectionThreadAsync(() =>
            {
                if (tryWarmIcons && batchStart > 0)
                {
                    TryApplyWarmIconsSynchronously();
                }

                return items
                    .Skip(batchStart)
                    .Take(IconHydrationBatchSize)
                    .Where(item =>
                        Items.Contains(item) &&
                        !string.IsNullOrWhiteSpace(item.Path) &&
                        (item.Icon is null || item.IsProvisionalIcon))
                    .ToArray();
            });
            var batch = activeItems
                .Select(item => HydrateIconAsync(
                    item,
                    generation,
                    cancellationToken))
                .ToArray();
            if (batch.Length > 0)
            {
                var hydratedResults = await Task.WhenAll(batch);
                await WaitForCompactTransitionHydrationPauseAsync(generation, cancellationToken);
                if (generation == Volatile.Read(ref _itemHydrationGeneration))
                {
                    foreach (var (item, _, result) in hydratedResults)
                        if (item is not null && result.RetryAt > 0 && result.Icon is not null)
                            cooling[item] = result.RetryAt;
                    ApplyHydratedIconBatch(hydratedResults, generation);
                }

                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private Task<T> RunOnHydrationCollectionThreadAsync<T>(Func<T> selector)
    {
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            return Task.FromResult(selector());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    tcs.TrySetResult(selector());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    private void ApplyHydratedIconBatch(
        IReadOnlyList<(WidgetItem? Item, string ExpectedPath, IconHelper.ResolvedWidgetIconResult Result)> batchResults,
        int generation)
    {
        void ApplyAll()
        {
            for (int i = 0; i < batchResults.Count; i++)
            {
                var (resolvedItem, expectedPath, result) = batchResults[i];
                if (resolvedItem is null)
                {
                    continue;
                }

                SetItemIconOnCurrentThread(
                    resolvedItem,
                    result,
                    expectedPath,
                    generation);
            }
        }

        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            ApplyAll();
            return;
        }

        _dispatcherQueue.TryEnqueue(ApplyAll);
    }

    /// <summary>
    /// A compact bounds-transition animation owns the UI thread's frame
    /// budget. Holding a resolved batch here also holds the next batch's
    /// bitmap decode, which the icon pipeline dispatches onto the UI thread.
    /// </summary>
    private async Task WaitForCompactTransitionHydrationPauseAsync(
        int generation,
        CancellationToken cancellationToken)
    {
        while (!_isDisposed &&
            Volatile.Read(ref _compactTransitionHydrationPauseCount) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration))
            {
                return;
            }

            await Task.Delay(
                CompactTransitionHydrationPausePollMilliseconds,
                cancellationToken);
        }
    }

    internal void PauseIconHydrationForCompactTransition()
    {
        Interlocked.Increment(ref _compactTransitionHydrationPauseCount);
    }

    internal void ResumeIconHydrationAfterCompactTransition()
    {
        Interlocked.Decrement(ref _compactTransitionHydrationPauseCount);
    }

    private async Task<(WidgetItem? Item, string ExpectedPath, IconHelper.ResolvedWidgetIconResult Result)> HydrateIconAsync(
        WidgetItem item,
        int generation,
        CancellationToken cancellationToken)
    {
        string path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, path, default);
        }

        try
        {
            // Retryable images are not cached as final. A retry must retain the
            // proxy cooldown and confirmed no-thumbnail evidence for this file.
            IconHelper.ResolvedWidgetIconResult resolved = await _fileService.GetIconDetailedAsync(
                    path,
                    _hideShortcutArrowOverlay,
                    _showImageFilesAsIcons,
                    _iconDecodePixelWidth)
                .WaitAsync(cancellationToken);
            return (item, path, resolved);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log($"[IconHydration] Failed to load icon for '{path}' in widget '{Name}' ({Config.Id}): {ex.Message}");
            return (item, path, new(null, false, path, IconHelper.IconLoadStatus.RetryLater));
        }
    }

    private async Task HydrateFolderItemCountsAsync(
        int generation,
        CancellationToken cancellationToken)
    {
        var folders = ResolveFolderCountHydrationItems(HydrationUniverseItems)
            .Where(item => item.IsFolder && !item.IsFolderItemCountLoaded)
            .ToList();
        int processed = 0;

        foreach (var item in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration) ||
                !Items.Contains(item) ||
                !Directory.Exists(item.Path))
            {
                return;
            }

            string path = item.Path;
            try
            {
                int count = await _fileService
                    .CountVisibleChildrenAsync(path)
                    .WaitAsync(cancellationToken);
                SetFolderItemCount(item, count, path, generation);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Keep the last known count and leave the item retryable. A
                // transient UNC/provider failure must not become a cached zero.
                MarkFolderItemCountUnavailable(item, path, generation, ex);
            }
            processed++;

            if (processed % FolderCountHydrationBatchSize == 0)
            {
                await Task.Delay(
                    FolderCountHydrationYieldMs,
                    cancellationToken);
            }
        }
    }

    private async Task HydrateShortcutTargetsThenShellKindsAsync(
        int generation,
        CancellationToken cancellationToken)
    {
        await HydrateShortcutTargetsAsync(generation, cancellationToken);
        await HydrateShellKindsAsync(generation, cancellationToken);
    }

    private async Task HydrateShortcutTargetsAsync(
        int generation,
        CancellationToken cancellationToken)
    {
        // Loaded flags keep this proportional: without them every
        // generation re-read the shell link of every shortcut in the
        // universe — the stack-projection scroll amplifier.
        var shortcuts = ResolveShortcutHydrationItems(HydrationUniverseItems)
            .Where(item => item.IsShortcut && !item.IsShortcutTargetLoaded)
            .OrderBy(item => item.SortOrder)
            .ToList();

        for (int start = 0; start < shortcuts.Count; start += ShortcutTargetHydrationBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration))
            {
                return;
            }

            var batch = shortcuts
                .Skip(start)
                .Take(ShortcutTargetHydrationBatchSize)
                .Where(item => Items.Contains(item) && !string.IsNullOrWhiteSpace(item.Path))
                .Select(async item =>
                {
                    string expectedPath = item.Path;
                    string targetPath = await _fileService
                        .GetStoredShortcutTargetAsync(expectedPath)
                        .WaitAsync(cancellationToken);
                    return (Item: item, ExpectedPath: expectedPath, TargetPath: targetPath);
                })
                .ToArray();
            var results = await Task.WhenAll(batch);

            SetShortcutTarget(results, generation);

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task HydrateShellKindsAsync(
        int generation,
        CancellationToken cancellationToken)
    {
        var items = ResolveShellKindHydrationItems(HydrationUniverseItems)
            .Where(item => !item.IsShellKindLoaded)
            .OrderBy(item => item.SortOrder)
            .ToList();

        for (int start = 0; start < items.Count; start += ShellKindHydrationBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _itemHydrationGeneration))
            {
                return;
            }

            var batch = items
                .Skip(start)
                .Take(ShellKindHydrationBatchSize)
                .Where(item => Items.Contains(item) && !string.IsNullOrWhiteSpace(item.Path))
                .Select(async item =>
                {
                    string expectedPath = item.Path;
                    string kind = await _fileService
                        .GetShellKindAsync(item)
                        .WaitAsync(cancellationToken);
                    return (Item: item, ExpectedPath: expectedPath, Kind: kind);
                })
                .ToArray();
            var results = await Task.WhenAll(batch);

            ApplyShellKindsBatch(results, generation);

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private void SetItemIconOnCurrentThread(
        WidgetItem item,
        IconHelper.ResolvedWidgetIconResult result,
        string expectedPath,
        int generation)
    {
        if (!CanApplyHydrationResult(item, expectedPath, generation)) return;
        if (!string.IsNullOrWhiteSpace(result.ResolvedPath)) item.ResolvedIconPath = result.ResolvedPath;
        if (result.Icon is null || (result.Retryable && item.Icon is not null && !item.IsSharedTypeIcon))
        {
            item.IsProvisionalIcon = item.Icon is not null;
            return;
        }

        item.Icon = result.Icon;
        item.IsSharedTypeIcon = result.IsSharedTypeIcon;
        item.IsProvisionalIcon = result.Retryable;
        if (!result.Retryable)
        {
            item.HydratedIconFileSize = item.FileSize;
            item.HydratedIconStamp = item.LastModified;
            item.HydratedIconRequestSignature = ComputeCurrentIconRequestSignature();
        }
    }

    private void SetFolderItemCount(WidgetItem item, int count, string expectedPath, int generation)
    {
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            if (CanApplyHydrationResult(item, expectedPath, generation))
            {
                item.FolderItemCount = count;
                item.IsFolderItemCountLoaded = true;
            }

            return;
        }

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (CanApplyHydrationResult(item, expectedPath, generation))
            {
                item.FolderItemCount = count;
                item.IsFolderItemCountLoaded = true;
            }
        });
    }

    private void SetShortcutTarget(
        (WidgetItem Item, string ExpectedPath, string TargetPath)[] results,
        int generation)
    {
        if (results.Length == 0)
        {
            return;
        }

        void Apply()
        {
            foreach (var (item, expectedPath, targetPath) in results)
            {
                if (!CanApplyHydrationResult(item, expectedPath, generation))
                {
                    continue;
                }

                item.TargetPath = targetPath;
                if (!string.IsNullOrEmpty(targetPath))
                {
                    // An empty read is a failed read: leave it unloaded so
                    // a later generation retries.
                    item.IsShortcutTargetLoaded = true;
                }

                // Prewarm the namespace classification here, on the UI
                // thread's STA apartment: the drop-target policy resolves it
                // inside drag callbacks, and a first-drag cold resolve (the
                // shell-link CoClass load plus the vtable IDList read) can
                // consume the entire hover-over-tile window, leaving the
                // recycle-bin tile unarmed for that gesture's release. The
                // stored-metadata read is cache-hot at this point, so only
                // PIDL-only links pay the vtable pass, once per item.
                NamespaceShortcutHelper.ResolveKind(item);
                if (item.NamespaceShortcutKind == NamespaceShortcutKind.RecycleBin)
                {
                    RecycleBinEmptyStateCache.Shared.EnsureWarm(
                        _dispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                }
            }
        }

        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(Apply);
        }
    }

    private void MarkFolderItemCountUnavailable(
        WidgetItem item,
        string expectedPath,
        int generation,
        Exception exception)
    {
        App.LogVerbose(
            $"[FolderRefresh] Folder count unavailable for '{expectedPath}': " +
            exception.Message);

        void Apply()
        {
            if (!CanApplyHydrationResult(item, expectedPath, generation))
            {
                return;
            }

            // Preserve the previous value and deliberately keep the loaded
            // flag false so the next hydration generation retries it.
            item.IsFolderItemCountLoaded = false;
        }

        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(Apply);
        }
    }

    private void ApplyShellKindsBatch(
        (WidgetItem Item, string ExpectedPath, string Kind)[] results,
        int generation)
    {
        if (results.Length == 0)
        {
            return;
        }

        void Apply()
        {
            bool anyCategoryMayChange = false;
            foreach (var (item, expectedPath, kind) in results)
            {
                if (!CanApplyHydrationResult(item, expectedPath, generation))
                {
                    continue;
                }

                bool categoryMayChange = !string.Equals(
                    item.ShellKind,
                    kind,
                    StringComparison.OrdinalIgnoreCase);
                item.ShellKind = kind;
                item.IsShellKindLoaded = true;
                anyCategoryMayChange |= categoryMayChange;
            }

            if (anyCategoryMayChange && FileStackGroupBy == SettingsService.FileStackGroupByKind)
            {
                QueueStackDisplayRebuild();
            }
        }

        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(Apply);
        }
    }

    private bool CanApplyHydrationResult(WidgetItem item, string expectedPath, int generation)
    {
        return generation == Volatile.Read(ref _itemHydrationGeneration) &&
               Items.Contains(item) &&
               string.Equals(item.Path, expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshShortcutIcons()
    {
        foreach (var item in Items.Where(item => item.IsShortcut))
        {
            item.IsProvisionalIcon = item.Icon is not null;
            item.HydratedIconRequestSignature = 0;
        }
        if (!_isIconHydrationDormant) StartItemHydration();
    }

    private void OnIconProxyRecovered()
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (!_isDisposed && !_isIconHydrationDormant && HasMissingTargetIcons())
                HealReleasedItemIconsIfIdle();
        });
    }

    private void RefreshItemDisplayNames()
    {
        foreach (var item in Items)
        {
            item.Name = FileService.GetDisplayName(
                item.Path,
                item.IsFolder,
                _showFileExtensions,
                _hideShortcutExtensionWhenShowingFileExtensions);
        }

        SortItems();
    }
}
