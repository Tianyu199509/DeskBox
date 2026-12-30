using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private ScrollViewer? _gridRenderWindowScrollViewer;
    private ScrollViewer? _listRenderWindowScrollViewer;
    private bool _coverageQueued;
    private int _lastLayoutGrowRenderedCount = -1;
    private double _lastLayoutGrowExtentHeight = -1;

    /// <summary>
    /// Grows the view model's render window as the user approaches the end of
    /// the rendered prefix, so a folder with thousands of items scrolls
    /// continuously without ever laying out its full contents at once.
    /// </summary>
    private void RegisterRenderWindowScrollTracking()
    {
        ViewModel.PublishLargeProjection = TryPublishLargeProjection;
        ViewModel.BeginRenderWindowReorder = BeginRenderWindowReorder;
        ViewModel.SelectedRowsForSort = GetRowsForExplicitSort;
        ItemsGrid.ContainerContentChanging += OnViewportContainerChanging;
        ItemsList.ContainerContentChanging += OnViewportContainerChanging;
        ItemsGrid.Loaded += ItemsView_LoadedForRenderWindow;
        ItemsList.Loaded += ItemsView_LoadedForRenderWindow;
        ItemsGrid.SizeChanged += ItemsView_SizeChangedForRenderWindow;
        ItemsList.SizeChanged += ItemsView_SizeChangedForRenderWindow;
        ViewModel.PropertyChanged += ViewModel_PropertyChangedForRenderWindow;
        // Bulk imports change the item count without any geometry change, so
        // the view model reports each (coalesced) source reconcile and the
        // view re-checks viewport coverage — crossing the activation
        // threshold must not strand unrendered items with no scrollbar.
        ViewModel.RenderWindowSourceChanged += ViewModel_RenderWindowSourceChanged;
        SyncRenderWindowLayoutTracking();
    }

    private void SyncRenderWindowLayoutTracking()
    {
        ItemsGrid.LayoutUpdated -= ItemsView_LayoutUpdatedForRenderWindow;
        ItemsList.LayoutUpdated -= ItemsView_LayoutUpdatedForRenderWindow;
        if (_isDisposed || !ViewModel.CanGrowRenderWindow)
        {
            return;
        }

        ListViewBase activeView = GetMainItemsView();
        ScrollViewer? scrollViewer = GetRenderWindowScrollViewer(activeView);
        if (scrollViewer is not null &&
            scrollViewer.ViewportHeight > 0 &&
            scrollViewer.ExtentHeight > scrollViewer.ViewportHeight)
        {
            return;
        }

        if (ReferenceEquals(activeView, ItemsGrid))
        {
            ItemsGrid.LayoutUpdated += ItemsView_LayoutUpdatedForRenderWindow;
        }
        else
        {
            ItemsList.LayoutUpdated += ItemsView_LayoutUpdatedForRenderWindow;
        }
    }

    /// <summary>
    /// Releases the render-window event hooks. LayoutUpdated fires on every
    /// layout pass of a live surface, so the tracking must not outlive it.
    /// </summary>
    internal void UnregisterRenderWindowTracking()
    {
        if (ViewModel.PublishLargeProjection == TryPublishLargeProjection)
            ViewModel.PublishLargeProjection = null;
        if (ViewModel.BeginRenderWindowReorder == BeginRenderWindowReorder)
            ViewModel.BeginRenderWindowReorder = null;
        if (ViewModel.SelectedRowsForSort == GetRowsForExplicitSort)
            ViewModel.SelectedRowsForSort = null;
        ItemsGrid.ContainerContentChanging -= OnViewportContainerChanging;
        ItemsList.ContainerContentChanging -= OnViewportContainerChanging;
        ItemsGrid.Loaded -= ItemsView_LoadedForRenderWindow;
        ItemsList.Loaded -= ItemsView_LoadedForRenderWindow;
        ItemsGrid.LayoutUpdated -= ItemsView_LayoutUpdatedForRenderWindow;
        ItemsList.LayoutUpdated -= ItemsView_LayoutUpdatedForRenderWindow;
        ItemsGrid.LayoutUpdated -= RetryRenderWindowScrollHook;
        ItemsList.LayoutUpdated -= RetryRenderWindowScrollHook;
        ItemsGrid.SizeChanged -= ItemsView_SizeChangedForRenderWindow;
        ItemsList.SizeChanged -= ItemsView_SizeChangedForRenderWindow;
        ViewModel.PropertyChanged -= ViewModel_PropertyChangedForRenderWindow;
        ViewModel.RenderWindowSourceChanged -= ViewModel_RenderWindowSourceChanged;
        if (_gridRenderWindowScrollViewer is { } gridScrollViewer)
        {
            gridScrollViewer.ViewChanged -= ItemsView_ViewChangedForRenderWindow;
            _gridRenderWindowScrollViewer = null;
        }
        if (_listRenderWindowScrollViewer is { } listScrollViewer)
        {
            listScrollViewer.ViewChanged -= ItemsView_ViewChangedForRenderWindow;
            _listRenderWindowScrollViewer = null;
        }
    }

    private void ViewModel_RenderWindowSourceChanged() =>
        QueueRenderWindowViewportCoverage();

    internal void QueueRenderWindowViewportCoverage()
    {
        if (_isDisposed || _coverageQueued) return;
        _coverageQueued = true;

        // Scattered item changes coalesce once per dispatcher pass; a batched
        // import defers all of them to its single end-of-batch reconcile, so
        // this check runs once after the batch settles.
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _coverageQueued = false;
            if (!_isDisposed) EnsureRenderWindowCoversViewport(GetMainItemsView());
        })) _coverageQueued = false;
    }

    private void ItemsView_SizeChangedForRenderWindow(
        object sender,
        Microsoft.UI.Xaml.SizeChangedEventArgs e) =>
        EnsureRenderWindowCoversViewport(sender as ListViewBase);

    private void ViewModel_PropertyChangedForRenderWindow(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WidgetViewModel.IconCellWidth) or
            nameof(WidgetViewModel.IconCellHeight))
        {
            EnsureRenderWindowCoversViewport(ItemsGrid);
        }
    }

    /// <summary>
    /// Raises the render window to cover the current viewport directly from
    /// its dimensions and item size — the extent-based fallback below only
    /// reacts after a layout pass, so a fixed small prefix that never
    /// overflows could leave unrendered items with no scrollbar at all.
    /// </summary>
    private void EnsureRenderWindowCoversViewport(ListViewBase? itemsView)
    {
        if (_isDisposed || itemsView is null || itemsView.ItemsSource is null)
        {
            return;
        }

        ScrollViewer? scrollViewer = GetRenderWindowScrollViewer(itemsView);
        // The ScrollViewer content viewport is what actually bounds visible
        // items; the items control frame is only a fallback estimate.
        double viewportWidth = scrollViewer?.ViewportWidth > 0
            ? scrollViewer.ViewportWidth
            : itemsView.ActualWidth;
        double viewportHeight = scrollViewer?.ViewportHeight > 0
            ? scrollViewer.ViewportHeight
            : itemsView.ActualHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            SyncRenderWindowLayoutTracking();
            return;
        }

        UpdateIconViewport(itemsView);
        if (ReferenceEquals(itemsView, ItemsGrid))
        {
            ViewModel.SetViewportMinimum(
                WidgetViewModel.ComputeViewportRenderMinimum(
                    viewportWidth,
                    viewportHeight,
                    ViewModel.IconCellWidth,
                    ViewModel.IconCellHeight,
                    bufferRows: 2));
        }
        else
        {
            // List rows size to content, not to the icon cell: measure the
            // first realized container and fall back to a conservative small
            // row height (over-rendering beats stranding items).
            double rowHeight = EstimateListRowHeight(itemsView);
            ViewModel.SetViewportMinimum(
                WidgetViewModel.ComputeViewportRenderMinimum(
                    viewportWidth,
                    viewportHeight,
                    Math.Max(1, viewportWidth),
                    rowHeight,
                    bufferRows: 2));
        }

        SyncRenderWindowLayoutTracking();
    }

    private double EstimateListRowHeight(ListViewBase itemsView)
    {
        if (itemsView.ContainerFromIndex(0) is FrameworkElement { ActualHeight: > 0 } firstRow)
        {
            return firstRow.ActualHeight;
        }

        // No realized container yet: prefer a deliberately small estimate so
        // the first page over-renders rather than leaves the viewport empty.
        return Math.Max(24, Math.Min(ViewModel.IconCellHeight, 48));
    }

    private void ItemsView_LoadedForRenderWindow(object sender, RoutedEventArgs e)
    {
        HookRenderWindowScrollViewer(sender as ListViewBase, retry: true);
    }

    private void HookRenderWindowScrollViewer(ListViewBase? itemsView, bool retry)
    {
        if (_isDisposed || itemsView is null)
        {
            return;
        }

        if (FindDescendantScrollViewer(itemsView) is { } scrollViewer)
        {
            StoreRenderWindowScrollViewer(itemsView, scrollViewer);
            if ((_gridRenderWindowScrollViewer is not null || !ItemsGrid.IsLoaded) &&
                (_listRenderWindowScrollViewer is not null || !ItemsList.IsLoaded))
            {
                ItemsGrid.LayoutUpdated -= RetryRenderWindowScrollHook;
                ItemsList.LayoutUpdated -= RetryRenderWindowScrollHook;
            }
            else
            {
                itemsView.LayoutUpdated -= RetryRenderWindowScrollHook;
            }

            scrollViewer.ViewChanged -= ItemsView_ViewChangedForRenderWindow;
            scrollViewer.ViewChanged += ItemsView_ViewChangedForRenderWindow;
            EnsureRenderWindowCoversViewport(itemsView);
            TryGrowRenderWindowToFillViewport(scrollViewer);
            SyncRenderWindowLayoutTracking();
            return;
        }

        if (retry)
        {
            // The templated ScrollViewer may not exist during the first
            // Loaded pass; retry once layout has produced it.
            itemsView.LayoutUpdated -= RetryRenderWindowScrollHook;
            itemsView.LayoutUpdated += RetryRenderWindowScrollHook;
        }
    }

    private void RetryRenderWindowScrollHook(object? sender, object e)
    {
        ItemsGrid.LayoutUpdated -= RetryRenderWindowScrollHook;
        ItemsList.LayoutUpdated -= RetryRenderWindowScrollHook;
        if (_isDisposed)
        {
            return;
        }

        if (_gridRenderWindowScrollViewer is null && ItemsGrid.IsLoaded)
        {
            HookRenderWindowScrollViewer(ItemsGrid, retry: false);
        }

        if (_listRenderWindowScrollViewer is null && ItemsList.IsLoaded)
        {
            HookRenderWindowScrollViewer(ItemsList, retry: false);
        }
    }

    private bool _iconRangeQueued;
    private bool _popoverRangeQueued;

    private void OnViewportContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && !_isDisposed)
            QueueIconViewport(ReferenceEquals(sender, _stackPopoverItemsView));
    }

    // ViewChanged can precede realization. Read once after layout, including
    // programmatic ScrollIntoView, automation and recycled stack containers.
    private void QueueIconViewport(bool popover)
    {
        if (_isDisposed || (popover ? _popoverRangeQueued : _iconRangeQueued)) return;
        if (popover) _popoverRangeQueued = true;
        else _iconRangeQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (popover) _popoverRangeQueued = false;
            else _iconRangeQueued = false;
            if (_isDisposed) return;
            var view = popover ? _stackPopoverItemsView : GetMainItemsView();
            if (view is not null && view.IsLoaded) UpdateIconViewport(view);
        }))
        {
            if (popover) _popoverRangeQueued = false;
            else _iconRangeQueued = false;
        }
    }

    private void UpdateIconViewport(ListViewBase view)
    {
        bool popup = ReferenceEquals(view, _stackPopoverItemsView);
        if (_isDisposed || (!popup && !ReferenceEquals(view, GetMainItemsView()))) return;
        int columns = Math.Max(1, (int)(view.ActualWidth / Math.Max(1, ViewModel.IconCellWidth)));
        var (first, last) = VisibleItemRange(view, GetRenderWindowScrollViewer(view));
        if (first < 0) return;
        if (popup) ViewModel.SetPopoverIconViewport(first, last);
        else ViewModel.SetIconViewport(first, last, ReferenceEquals(view, ItemsGrid) ? columns * 2 : 4);
    }

    // Native AOT can expose the items host as its base Panel. Work with
    // realized containers and their viewport coordinates; no dependency on
    // a particular projected ItemsWrapGrid/ItemsStackPanel runtime type.
    private static (int First, int Last) VisibleItemRange(ListViewBase view, ScrollViewer? viewer)
    {
        int count = view.Items.Count;
        if (count == 0) return (-1, -1);
        double height = viewer?.ViewportHeight > 0 ? viewer.ViewportHeight : view.ActualHeight;
        if (height <= 0) return (-1, -1);
        int first = int.MaxValue, last = -1;
        if (view.ItemsPanelRoot is { } panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (child is not FrameworkElement { IsLoaded: true, ActualHeight: > 0 } element) continue;
                int index = view.IndexFromContainer(element);
                if ((uint)index >= (uint)count) continue;
                double top = element.TransformToVisual(view).TransformPoint(default).Y;
                if (top >= height || top + element.ActualHeight <= 0) continue;
                first = Math.Min(first, index);
                last = Math.Max(last, index);
            }
        }
        if (last >= first) return (first, last);
        if (viewer is null) return (-1, -1);
        return WidgetViewModel.EstimateIconViewport(count, viewer.VerticalOffset, height, viewer.ExtentHeight);
    }

    private void ItemsView_ViewChangedForRenderWindow(
        object? sender,
        ScrollViewerViewChangedEventArgs e)
    {
        if (_isDisposed || sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        App.NoteMemorySensitiveInput();
        QueueIconViewport(popover: false);
        // The expanded-label overlay is positioned against the viewport;
        // scrolling invalidates that position, so collapse it rather than
        // chase the item.
        HideNameExpansion(isPopoverView: false);
        if (_observeLayout && ReferenceEquals(scrollViewer, GetRenderWindowScrollViewer(GetMainItemsView())))
        {
            // A scroll animation can move all the hit regions every frame.
            // Keep them out of the way until the stable viewport is known.
            _scrollingGestureView = e.IsIntermediate;
            if (!e.IsIntermediate || _currentCells.Count != 0) CheckNativeMouseLayout(null, null);
        }

        // Grow while unrendered content remains and the user is within two
        // viewports of the rendered end, so scrolling never hits a wall.
        if (scrollViewer.VerticalOffset + (scrollViewer.ViewportHeight * 2) >=
            scrollViewer.ExtentHeight)
        {
            ViewModel.GrowRenderWindow();
            SyncRenderWindowLayoutTracking();
        }
    }

    /// <summary>
    /// A rendered prefix that fits entirely inside the viewport has no
    /// overflow to scroll, so <see cref="ScrollViewer.ViewChanged"/> never
    /// fires and the window would stay stuck at its initial size. After every
    /// layout pass (initial load, item changes, viewport resizes) grow while
    /// the prefix still does not overflow.
    /// </summary>
    private void ItemsView_LayoutUpdatedForRenderWindow(object? sender, object e)
    {
        if (_isDisposed || !IsLoaded || (!_isWindowVisible && _hasBeenWindowVisible))
        {
            return;
        }

        if (!ViewModel.CanGrowRenderWindow)
        {
            SyncRenderWindowLayoutTracking();
            return;
        }

        ListViewBase itemsView = sender as ListViewBase ?? GetMainItemsView();
        if (itemsView.ItemsSource is null)
        {
            return;
        }

        ScrollViewer? scrollViewer = GetRenderWindowScrollViewer(itemsView);
        if (scrollViewer is null ||
            (ViewModel.RenderedItems.Count == _lastLayoutGrowRenderedCount &&
             scrollViewer.ExtentHeight == _lastLayoutGrowExtentHeight))
        {
            return;
        }

        double extentBefore = scrollViewer.ExtentHeight;
        TryGrowRenderWindowToFillViewport(scrollViewer);
        _lastLayoutGrowRenderedCount = ViewModel.RenderedItems.Count;
        _lastLayoutGrowExtentHeight = extentBefore;
        SyncRenderWindowLayoutTracking();
    }

    private void TryGrowRenderWindowToFillViewport(ScrollViewer? scrollViewer)
    {
        if (_isDisposed || scrollViewer is null || !ViewModel.CanGrowRenderWindow)
        {
            return;
        }

        if (scrollViewer.ViewportHeight > 0 &&
            scrollViewer.ExtentHeight <= scrollViewer.ViewportHeight)
        {
            ViewModel.GrowRenderWindow();
        }
    }

    private void StoreRenderWindowScrollViewer(ListViewBase itemsView, ScrollViewer scrollViewer)
    {
        if (ReferenceEquals(itemsView, ItemsGrid))
        {
            _gridRenderWindowScrollViewer = scrollViewer;
        }
        else if (ReferenceEquals(itemsView, ItemsList))
        {
            _listRenderWindowScrollViewer = scrollViewer;
        }
    }

    private ScrollViewer? GetRenderWindowScrollViewer(ListViewBase itemsView) =>
        ReferenceEquals(itemsView, ItemsGrid) ? _gridRenderWindowScrollViewer :
        ReferenceEquals(itemsView, ItemsList) ? _listRenderWindowScrollViewer :
        FindDescendantScrollViewer(itemsView);

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            if (FindDescendantScrollViewer(child) is { } descendant)
            {
                return descendant;
            }
        }

        return null;
    }
}
