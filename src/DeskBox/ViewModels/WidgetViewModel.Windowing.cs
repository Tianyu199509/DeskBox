using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

/// <summary>
/// Render-window projection for large folders. The XAML items controls bind
/// <see cref="RenderedItems"/>, a prefix of <see cref="WidgetViewModel.VisibleItems"/>.
/// Folders at or below the activation threshold render everything (identical
/// to the previous full-list binding); larger folders render incrementally so
/// opening them cannot lay out thousands of tiles at once. Metadata hydration
/// follows the same prefix, so icons, folder counts, shortcut targets, and
/// shell kinds are only resolved for items the user can actually see.
///
/// State model: <see cref="_renderWindowBudget"/> is the persistent large-folder
/// window budget and only ever grows (except on an explicit
/// <see cref="ResetRenderWindow"/> for folder navigation). The effective target
/// is computed per reconcile — full below the threshold, clamped to the budget
/// above it. Writing the rendered count of a small folder back into the budget
/// used to freeze a later bulk import at that small prefix with no scrollbar.
/// </summary>
public partial class WidgetViewModel
{
    private const int RenderWindowActivationThreshold = 300;
    private const int RenderWindowInitialSize = 30;
    private const int RenderWindowGrowChunk = 200;
    private const int ProgressiveRematerializationInitialSlice = 24;
    private const int ProgressiveRematerializationSliceChunk = 24;

    public ObservableCollection<WidgetItem> RenderedItems { get; private set; } = [];
    private int _viewportMinimum = RenderWindowInitialSize;
    private bool _publishingDirectory;

    internal Func<IReadOnlyList<WidgetItem>, int, bool>? PublishLargeProjection { get; set; }
    internal Func<IDisposable?>? BeginRenderWindowReorder { get; set; }
    internal Func<WidgetItem[]>? SelectedRowsForSort { get; set; }
    private bool _trackSelectionOnSort;
    internal bool IsApplyingFileSort { get; private set; }

    internal void InstallRenderWindow(ObservableCollection<WidgetItem> rows)
    {
        RenderedItems = rows;
        OnPropertyChanged(nameof(RenderedItems));
    }

    private int _renderWindowBudget = RenderWindowInitialSize;
    private int? _progressiveRematerializationCap;
    private int _progressiveRematerializationGeneration;
    private bool _renderWindowReconcileQueued;
    private bool _pendingPostBatchHydration;
    private bool _pendingHealAfterActiveHydration;
    private string? _openPopoverStackKey;
    private bool _isIconHydrationDormant;
    private bool _activeHydrationSkippedIconsWhileDormant;

    /// <summary>
    /// Hydration snapshots the rendered prefix synchronously at startup. When a
    /// caller starts hydration immediately after mutating <see cref="Items"/>
    /// (such as <see cref="LoadFolderContentsAsync"/> during initial load or the
    /// first cold-start group tab switch), the stack display rebuild and render
    /// window reconcile may still be sitting in the dispatcher queue. Flushing
    /// them synchronously here guarantees the first hydration pass sees the
    /// actual rendered items instead of an empty pre-reconcile prefix.
    /// </summary>
    internal void EnsureProjectionAndRenderWindowSynchronizedForHydration()
    {
        if (_isDisposed ||
            _itemMutationBatchDepth > 0 ||
            _deferredStackRebuildDepth > 0)
        {
            return;
        }

        if (UsesStackProjection && (!_hasBuiltStackDisplay || _stackRebuildQueued))
        {
            RebuildStackDisplayItems();
        }

        if (_renderWindowReconcileQueued || _filterSourceChanged ||
            RenderedItems.Count != EffectiveRenderTarget)
        {
            _renderWindowReconcileQueued = false;
            ReconcileRenderWindow();
            RenderWindowSourceChanged?.Invoke();
        }
    }

    /// <summary>
    /// Fired (coalesced per dispatcher pass, and deferred to the batch
    /// finalization for bulk imports) after the rendered prefix reconciled
    /// against a source change. The view listens to re-check viewport
    /// coverage: bulk imports change the item count without changing any
    /// geometry, so Loaded/SizeChanged alone cannot keep the window covering
    /// the viewport across the activation threshold.
    /// </summary>
    internal event Action? RenderWindowSourceChanged;

    private int VisibleItemCount => _filteredItems?.Length ?? (UsesStackProjection
        ? _stackDisplayItems.Count
        : Items.Count);

    private int EffectiveRenderTarget
    {
        get
        {
            int target = DeriveRenderTarget(_renderWindowBudget, VisibleItemCount);
            return _progressiveRematerializationCap is int cap
                ? Math.Min(cap, target)
                : target;
        }
    }

    /// <summary>
    /// Pure target derivation shared with behavior tests: folders at or below
    /// the activation threshold render in full; larger folders render the
    /// budget, clamped to the item count. Deriving the target per reconcile —
    /// instead of writing the rendered count of a small folder back into the
    /// budget — is what lets a later bulk import grow past that prefix.
    /// </summary>
    internal static int DeriveRenderTarget(int budget, int visibleItemCount)
    {
        if (visibleItemCount <= RenderWindowActivationThreshold)
        {
            return visibleItemCount;
        }

        return Math.Min(budget, visibleItemCount);
    }

    internal bool CanGrowRenderWindow => EffectiveRenderTarget < VisibleItemCount;

    internal void SetOpenPopoverStackKey(string? stackKey)
    {
        if (string.Equals(_openPopoverStackKey, stackKey, StringComparison.Ordinal))
        {
            return;
        }

        _openPopoverStackKey = stackKey;
        _popupFirst = 0;
        _popupLast = RenderWindowInitialSize - 1;
        QueueIconViewportUpdate();
    }

    internal void ResumeIconHydrationFromDormancy() =>
        _isIconHydrationDormant = false;

    private int _firstIconIndex;
    private int _lastIconIndex = RenderWindowInitialSize - 1;
    private int _iconBuffer = 12;
    private int _popupFirst;
    private int _popupLast = RenderWindowInitialSize - 1;
    private bool _viewportUpdateQueued;
    private HashSet<WidgetItem> _recentIconItems = [];
    private HashSet<WidgetItem> _nextIconItems = [];
    private readonly HashSet<WidgetItem> _visibleIconItems = [];

    internal static (int First, int Last) EstimateIconViewport(
        int count, double offset, double height, double extent)
    {
        if (count <= 0 || height <= 0 || extent <= 0 || !double.IsFinite(offset) ||
            !double.IsFinite(height) || !double.IsFinite(extent)) return (-1, -1);
        offset = Math.Clamp(offset, 0, Math.Max(0, extent - height));
        int first = Math.Clamp((int)Math.Floor(count * (offset / extent)), 0, count - 1);
        int last = Math.Clamp((int)Math.Ceiling(count * Math.Min(1, (offset + height) / extent)) - 1, first, count - 1);
        return (first, last);
    }

    internal static IEnumerable<int> PrioritizeViewport(int count, int first, int last, int buffer)
    {
        if (count <= 0) yield break;
        first = Math.Clamp(first, 0, count - 1);
        last = Math.Clamp(last, first, count - 1);
        for (int i = first; i <= last; i++) yield return i;
        for (int distance = 1; distance <= buffer; distance++)
        {
            if (last + distance < count) yield return last + distance;
            if (first >= distance) yield return first - distance;
        }
    }

    internal void SetIconViewport(int first, int last, int buffer)
    {
        if (_isDisposed || first < 0 || last < first || first >= RenderedItems.Count) return;
        buffer = Math.Clamp(buffer, 2, 80);
        if (_firstIconIndex == first && _lastIconIndex == last && _iconBuffer == buffer) return;
        _firstIconIndex = first;
        _lastIconIndex = last;
        _iconBuffer = buffer;
        QueueIconViewportUpdate();
    }

    internal void SetPopoverIconViewport(int first, int last)
    {
        if (_openPopoverStackKey is null || first < 0 || last < first ||
            (first == _popupFirst && last == _popupLast)) return;
        _popupFirst = first;
        _popupLast = last;
        QueueIconViewportUpdate();
    }

    private void QueueIconViewportUpdate()
    {
        if (_viewportUpdateQueued || _dispatcherQueue is null || _isIconHydrationDormant) return;
        _viewportUpdateQueued = _dispatcherQueue.TryEnqueue(() =>
        {
            _viewportUpdateQueued = false;
            if (_isDisposed || _isIconHydrationDormant) return;
            TryApplyWarmIconsSynchronously();
            if (HasMissingTargetIcons() || HasMissingDisplayedItemMetadata())
                StartItemHydration();
        });
    }

    private IEnumerable<WidgetItem> ViewportItems(int buffer)
    {
        foreach (int index in PrioritizeViewport(RenderedItems.Count, _firstIconIndex, _lastIconIndex, buffer))
            yield return RenderedItems[index];
    }

    private IEnumerable<WidgetItem> IconCandidates(bool visibleOnly = false)
    {
        if (_isIconHydrationDormant) yield break;
        if (!string.IsNullOrWhiteSpace(_openPopoverStackKey) &&
            FindStackByKey(_openPopoverStackKey) is { } popover)
        {
            foreach (int index in PrioritizeViewport(popover.Members.Count, _popupFirst, _popupLast, visibleOnly ? 0 : 12))
                yield return popover.Members[index];
        }
        foreach (var item in ViewportItems(visibleOnly ? 0 : _iconBuffer))
        {
            if (item is WidgetStackItem stack)
            {
                foreach (var member in stack.Members.Take(StackPreviewMemberKeepCount)) yield return member;
            }
            else yield return item;
        }
    }

    // A model must not hold a strong reference after its tile and our
    // adjacent buffer leave the viewport. Shared type bitmaps cost one
    // surface per extension and are safe to keep.
    private void AdvanceIconWindow()
    {
        _visibleIconItems.Clear();
        _visibleIconItems.UnionWith(IconCandidates(visibleOnly: true));
        var current = _nextIconItems;
        current.UnionWith(IconCandidates());
        foreach (var previous in _recentIconItems)
        {
            if (current.Contains(previous) || previous.IsSharedTypeIcon && !previous.IsProvisionalIcon) continue;
            previous.Icon = null;
            previous.IsSharedTypeIcon = false;
            previous.IsProvisionalIcon = false;
            previous.HydratedIconRequestSignature = 0;
        }
        _recentIconItems.Clear();
        (_recentIconItems, _nextIconItems) = (current, _recentIconItems);
    }

    internal bool HasMissingTargetIcons() =>
        IconCandidates().Any(item => item.Icon is null || item.IsProvisionalIcon);

    internal bool HasMissingDisplayedItemMetadata() =>
        IconCandidates()
            .Any(item =>
                (item.IsFolder && !item.IsFolderItemCountLoaded) ||
                (item.IsShortcut && !item.PendingShortcutArtwork &&
                 !item.IsCloudUnhydrated && !item.IsShortcutTargetLoaded));

    private void AttachRenderWindowTracking()
    {
        Items.CollectionChanged += OnItemsChangedForRenderWindow;
    }

    private void OnItemsChangedForRenderWindow(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, Items) && e.Action != NotifyCollectionChangedAction.Move)
            InvalidateClassification();
        QueueRenderWindowReconcile();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(VisibleItems))
        {
            QueueRenderWindowReconcile();
        }
    }

    private void QueueRenderWindowReconcile()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_itemMutationBatchDepth > 0)
        {
            // A bulk import defers this to the batch finalization; per-insert
            // reconciles would re-mirror the prefix once per dispatcher pass
            // and log a line each.
            MarkItemMutationBatchDirty();
            return;
        }

        // A directory commit publishes its own complete prefix synchronously.
        if (_publishingDirectory) return;
        if (_renderWindowReconcileQueued)
        {
            return;
        }

        _renderWindowReconcileQueued = true;
        void ApplyRenderWindowReconcile()
        {
            // Synchronous hydration may already have consumed this request.
            if (!_renderWindowReconcileQueued && !_pendingPostBatchHydration) return;
            _renderWindowReconcileQueued = false;
            if (_isDisposed)
            {
                return;
            }

            ReconcileRenderWindow();
            RenderWindowSourceChanged?.Invoke();
            if (_pendingPostBatchHydration)
            {
                // Hydration snapshots visible items synchronously at
                // startup, so the batch finalization defers its start to here
                // — after this callback has applied the settled prefix —
                // instead of starting it against the stale one at scope exit.
                _pendingPostBatchHydration = false;
                StartItemHydration();
            }
            else if (!_isIconHydrationDormant)
            {
                // Acquisition half of the release/acquire pairing: icons
                // released while nothing displayed them come back as their
                // items re-enter the display set. Stack expansion folds
                // members into the projection here, which is the model-level
                // equivalent of a recycled container being realized again.
                HealReleasedItemIconsIfIdle();
            }
        }

        if (_dispatcherQueue is null)
        {
            ApplyRenderWindowReconcile();
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(() => ApplyRenderWindowReconcile()))
        {
            // The queued flag (and a deferred hydration start with it) must
            // not survive a failed enqueue, or the widget would never
            // reconcile or hydrate again. Only reachable at dispatcher
            // shutdown.
            _renderWindowReconcileQueued = false;
            _pendingPostBatchHydration = false;
        }
    }

    /// <summary>
    /// Defers a hydration start to the queued render reconcile callback. The
    /// queues are enqueue-only and hydration snapshots the rendered prefix
    /// synchronously, so starting hydration at the call site would read the
    /// prefix the reconcile has not applied yet.
    /// </summary>
    private void QueuePostBatchHydration()
    {
        if (_isDisposed)
        {
            return;
        }

        _pendingPostBatchHydration = true;
        QueueRenderWindowReconcile();
    }

    /// <summary>
    /// Called when the browsed folder itself changes (navigating into or out
    /// of a folder) so a window grown in a previous folder does not carry
    /// over. Folder refreshes intentionally keep the grown window.
    /// </summary>
    internal void ResetRenderWindow()
    {
        ResetViewportState();
        ReconcileRenderWindow();
    }

    private void ResetViewportState()
    {
        _trackSelectionOnSort = false;
        CancelProgressiveRematerialization();
        _firstIconIndex = 0;
        _lastIconIndex = _viewportMinimum - 1;
        _recentIconItems.Clear();
        _visibleIconItems.Clear();
        _renderWindowBudget = _viewportMinimum;
    }

    internal void SetViewportMinimum(int count)
    {
        // Only a measured viewport survives navigation, never the expanded scroll range.
        _viewportMinimum = Math.Max(RenderWindowInitialSize, count);
        if (!_publishingDirectory) EnsureRenderWindowCoversViewport(_viewportMinimum);
    }

    /// <summary>
    /// Caps the initial synchronous <see cref="RenderedItems"/> layout pass when a
    /// hibernated capsule view rematerializes on the UI thread, then streams the
    /// remaining tiles across low-priority dispatcher frames so post-expand reveal
    /// animations never drop frames on folders with 25–300 items.
    /// </summary>
    internal void BeginProgressiveRematerialization()
    {
        if (_isDisposed || _dispatcherQueue is null)
        {
            return;
        }

        int fullTarget = DeriveRenderTarget(_renderWindowBudget, VisibleItemCount);
        if (fullTarget <= ProgressiveRematerializationInitialSlice)
        {
            CancelProgressiveRematerialization();
            return;
        }

        int generation = ++_progressiveRematerializationGeneration;
        _progressiveRematerializationCap = ProgressiveRematerializationInitialSlice;
        ReconcileRenderWindow();
        EnqueueNextProgressiveRematerializationSlice(generation);
    }

    internal void CompleteProgressiveRematerializationNow()
    {
        if (_progressiveRematerializationCap is null)
        {
            return;
        }

        CancelProgressiveRematerialization();
        if (!_isDisposed)
        {
            ReconcileRenderWindow();
            if (!_isIconHydrationDormant)
            {
                HealReleasedItemIconsIfIdle();
            }
        }
    }

    private void CancelProgressiveRematerialization()
    {
        _progressiveRematerializationGeneration++;
        _progressiveRematerializationCap = null;
    }

    private void EnqueueNextProgressiveRematerializationSlice(int generation)
    {
        if (_isDisposed || _dispatcherQueue is null || _progressiveRematerializationCap is null)
        {
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => AdvanceProgressiveRematerializationSlice(generation)))
        {
            CancelProgressiveRematerialization();
        }
    }

    private void AdvanceProgressiveRematerializationSlice(int generation)
    {
        if (_isDisposed ||
            generation != _progressiveRematerializationGeneration ||
            _progressiveRematerializationCap is not int currentCap)
        {
            return;
        }

        int fullTarget = DeriveRenderTarget(_renderWindowBudget, VisibleItemCount);
        int nextCap = currentCap + ProgressiveRematerializationSliceChunk;
        if (nextCap >= fullTarget)
        {
            _progressiveRematerializationCap = null;
            ReconcileRenderWindow();
            RenderWindowSourceChanged?.Invoke();
            if (!_isIconHydrationDormant)
            {
                HealReleasedItemIconsIfIdle();
            }
            return;
        }

        _progressiveRematerializationCap = nextCap;
        ReconcileRenderWindow();
        if (!_isIconHydrationDormant)
        {
            HealReleasedItemIconsIfIdle();
        }
        EnqueueNextProgressiveRematerializationSlice(generation);
    }

    /// <summary>
    /// Raises the budget so the rendered prefix covers a viewport-sized page.
    /// Strictly monotonic: a request below the current budget (including a
    /// page computed before any items loaded) never shrinks it, and only
    /// <see cref="ResetRenderWindow"/> may lower the budget.
    /// </summary>
    internal void EnsureRenderWindowCoversViewport(int minimumCount)
    {
        if (_isDisposed || minimumCount <= _renderWindowBudget)
        {
            return;
        }

        _renderWindowBudget = minimumCount;
        ReconcileRenderWindow();
        StartItemHydration();
    }

    /// <summary>
    /// The smallest render window that fills a viewport: enough columns for
    /// the width, enough rows for the height plus two buffer rows so the
    /// scrollbar has extent to grow from. Pure so tests can pin it.
    /// </summary>
    internal static int ComputeViewportRenderMinimum(
        double viewportWidth,
        double viewportHeight,
        double itemWidth,
        double itemHeight,
        int bufferRows)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0 ||
            itemWidth <= 0 || itemHeight <= 0)
        {
            return RenderWindowInitialSize;
        }

        int columns = (int)Math.Ceiling(viewportWidth / itemWidth);
        int rows = (int)Math.Ceiling(viewportHeight / itemHeight) + bufferRows;
        return Math.Max(RenderWindowInitialSize, columns * Math.Max(1, rows));
    }

    // Keep the first layout small. When a user continues past the rendered
    // edge, amortize scroll range changes without paying for the entire
    // directory on the first wheel tick. Explicit keyboard steps stay exact.
    internal static int NextScrollTarget(int current, int count, int? step = null)
    {
        if (current >= count) return count;
        int chunk = step is int requested ? Math.Max(1, requested)
            : Math.Clamp(current, RenderWindowGrowChunk, 1600);
        return current + Math.Min(count - current, chunk);
    }

    internal void GrowRenderWindow(int? chunk = null)
    {
        if (_isDisposed || !CanGrowRenderWindow) return;
        int count = VisibleItemCount;
        int previous = EffectiveRenderTarget;
        _renderWindowBudget = NextScrollTarget(previous, count, chunk);
        if (_filterSourceChanged || _renderWindowReconcileQueued || _stackRebuildQueued ||
            _progressiveRematerializationCap is not null || RenderedItems.Count != previous ||
            DisplayedItems is not IReadOnlyList<WidgetItem> source || source.Count != count)
        {
            ReconcileRenderWindow();
        }
        else
        {
            // Growth alone never changes the existing prefix. Keep the
            // WinUI-bound collection and all live container identities.
            AppendRenderedRange(source, RenderedItems, EffectiveRenderTarget);
        }

        // The visible range changes after layout. Let that single request
        // own the icon pass instead of cancelling work for the previous page.
        QueueIconViewportUpdate();
    }

    internal static void AppendRenderedRange(IReadOnlyList<WidgetItem> source,
        ObservableCollection<WidgetItem> rendered, int limit)
    {
        int end = Math.Min(source.Count, limit);
        for (int i = rendered.Count; i < end; ++i) rendered.Add(source[i]);
    }

    /// <summary>
    /// Expands the window just far enough to cover <paramref name="item"/>
    /// (used before scrolling an item into view), aligned up to a grow chunk.
    /// The window size, not the whole folder, bounds the layout cost: a reveal
    /// into a thousand-item folder must not realize every tile.
    /// </summary>
    internal void EnsureItemRendered(WidgetItem item)
    {
        CompleteProgressiveRematerializationNow();
        if (_isDisposed || RenderedItems.Contains(item) || !CanGrowRenderWindow)
        {
            return;
        }

        int targetIndex = IndexInVisibleItems(item);
        if (targetIndex < 0)
        {
            // Reachable in the stack projection when the item is folded into a
            // collapsed stack; there is nothing to render until it expands.
            return;
        }

        _renderWindowBudget = Math.Max(
            _renderWindowBudget,
            ComputeRenderWindowTargetCount(
                targetIndex,
                EffectiveRenderTarget,
                VisibleItemCount));
        ReconcileRenderWindow();
        StartItemHydration();
    }

    private int IndexInVisibleItems(WidgetItem item)
    {
        int index = 0;
        foreach (WidgetItem candidate in DisplayedItems)
        {
            if (ReferenceEquals(candidate, item))
            {
                return index;
            }

            index++;
        }

        return -1;
    }

    /// <summary>
    /// Window size that just covers <paramref name="itemIndex"/>, aligned up
    /// to a grow chunk so nearby reveals do not re-trigger growth. Unknown
    /// indices (<c>-1</c>) keep the current window.
    /// </summary>
    internal static int ComputeRenderWindowTargetCount(
        int itemIndex,
        int currentCount,
        int visibleCount)
    {
        if (itemIndex < 0)
        {
            return currentCount;
        }

        int requiredCount = itemIndex + 1;
        int aligned =
            ((requiredCount + RenderWindowGrowChunk - 1) / RenderWindowGrowChunk) *
            RenderWindowGrowChunk;
        return Math.Min(
            visibleCount,
            Math.Max(currentCount + 1, aligned));
    }

    private bool _filterSourceChanged;

    // The old page stays bound during I/O. On a directory switch none of its
    // identities are reusable. Build the new projection before notifying XAML.
    private void PublishDirectory(IReadOnlyList<WidgetItem> snapshot, Action? beforeItemsReplaced)
    {
        bool leavingRoot = IsAtMappedRoot;
        _publishingDirectory = true;
        try
        {
            beforeItemsReplaced?.Invoke();
            ResetViewportState();
            EnterStackScope(leavingRoot);
            var ordered = OrderFolderSnapshot(snapshot, entering: true);
            for (int i = 0; i < ordered.Count; i++) ordered[i].SortOrder = i;
            _items.ReplaceDirectory(ordered);
            RebuildStackDisplayItems();
            _renderWindowReconcileQueued = false;
            ReconcileRenderWindow(replaceDirectory: true);
        }
        finally
        {
            _publishingDirectory = false;
        }
        RenderWindowSourceChanged?.Invoke();
    }

    // Only a deliberate sort may grow the prefix to follow the selection.
    // Do not retain removed items, hidden stack members or a replacement
    // instance with the same path. The XAML panel virtualizes the new list.
    internal static int SortedSelectionMinimum(IReadOnlyList<WidgetItem> page,
        IReadOnlyList<WidgetItem> selected, int prefix)
    {
        if (selected.Count == 0 || prefix >= page.Count) return prefix;
        var missing = new HashSet<WidgetItem>(selected, ReferenceEqualityComparer.Instance);
        int last = prefix - 1;
        for (int i = 0; i < page.Count && missing.Count != 0; i++)
        {
            if (missing.Remove(page[i])) last = Math.Max(last, i);
        }
        return last + 1;
    }

    private void ReconcileRenderWindow(bool replaceDirectory = false)
    {
        bool sorted = _trackSelectionOnSort;
        _trackSelectionOnSort = false;
        _filterSourceChanged = false;
        var source = ProjectSections();
        if (replaceDirectory)
        {
            var page = source as IReadOnlyList<WidgetItem> ?? source.ToArray();
            if (CurrentFolderPath is { } path && FolderSession.Position(path) is { } saved)
                _renderWindowBudget = Math.Max(_viewportMinimum, saved.RequiredPrefix(page, _viewportMinimum));
            // Native AOT projects the exact ObservableCollection<T> type to
            // WinUI. Populate off the binding, then switch the source once.
            InstallRenderWindow(new ObservableCollection<WidgetItem>(page.Take(EffectiveRenderTarget)));
        }
        else
        {
            if (sorted && _progressiveRematerializationCap is null && CanGrowRenderWindow &&
                source is IReadOnlyList<WidgetItem> indexed &&
                SelectedRowsForSort?.Invoke() is { Length: > 0 } selected)
            {
                _renderWindowBudget = Math.Max(_renderWindowBudget,
                    SortedSelectionMinimum(indexed, selected, EffectiveRenderTarget));
            }
            bool previousSort = IsApplyingFileSort;
            IsApplyingFileSort = sorted;
            try
            {
                ReconcileRenderWindowPrefix(
                    source,
                    RenderedItems,
                    EffectiveRenderTarget,
                    VisibleItemCount,
                    _progressiveRematerializationCap is null ? PublishLargeProjection : null,
                    _progressiveRematerializationCap is null ? BeginRenderWindowReorder : null);
            }
            finally { IsApplyingFileSort = previousSort; }
        }
        if (GroupBy != FileGrouping.None) OnPropertyChanged(nameof(Sections));
        if (VisibleItemCount > RenderWindowActivationThreshold)
        {
            // Verbose since 1.5.4: one line per reconcile on large folders
            // dominated the log during the batch-operation memory work.
            // Set DESKBOX_VERBOSE_LOG=1 to bring back the dead-end
            // ("files exist but nothing scrolls") diagnostics.
            App.LogVerbose(
                $"[RenderWindow] visible={VisibleItemCount} " +
                $"rendered={RenderedItems.Count} budget={_renderWindowBudget}");
        }
    }

    /// <summary>
    /// Apply the bounded projection in place for ordinary changes. When
    /// the actual edit count is large a surface may opt into a single
    /// replacement. The current budget is never inferred from the old count.
    /// </summary>
    internal static void ReconcileRenderWindowPrefix(
        IEnumerable<WidgetItem> visibleItems,
        ObservableCollection<WidgetItem> renderedItems,
        int renderTarget,
        int visibleItemCount,
        Func<IReadOnlyList<WidgetItem>, int, bool>? publishBatch = null,
        Func<IDisposable?>? beginReorder = null)
    {
        int limit = Math.Max(0, Math.Min(renderTarget, visibleItemCount));
        var desired = visibleItems as IReadOnlyList<WidgetItem> ?? visibleItems.Take(limit).ToList();
        FileItemReconciler.Apply(renderedItems, desired, limit, publishBatch, beginReorder);
    }
}
