using System.Collections.ObjectModel;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private sealed class ProjectionEdit(Action finish) : IDisposable
    {
        public void Dispose() => finish();
    }

    // A following sort can arrive while WinUI temporarily parks keyboard
    // focus on the view. Carry the selected identity through that gap only.
    private sealed record PendingProjectionFocus(
        WidgetItem Item, double Top, FocusState State, Func<bool> IsCurrent);
    private PendingProjectionFocus? _pendingProjectionFocus;
    private Action? _endProjectionFocusScroll;

    // Small reorders keep the native container pool. A large diff may install
    // a fresh collection. WinUI can clear the selection in either case.
    private IDisposable? BeginRenderWindowReorder() =>
        CaptureProjectionState(replacing: false);

    private bool TryPublishLargeProjection(IReadOnlyList<WidgetItem> source, int count)
    {
        using var state = CaptureProjectionState(replacing: true);
        if (state is null) return false;
        // Bind the stock type, which has a native AOT WinRT projection.
        var rows = new ObservableCollection<WidgetItem>(source.Count == count ? source : source.Take(count));
        ViewModel.InstallRenderWindow(rows);
        SyncActiveItemsViewSource();
        return true;
    }

    private WidgetItem[] GetRowsForExplicitSort() =>
        SelectableViewForProjection()?.SelectedItems.OfType<WidgetItem>().ToArray() ?? [];

    private ListViewBase? SelectableViewForProjection()
    {
        if (_isDisposed || !DispatcherQueue.HasThreadAccess || _isSynchronizingSelection ||
            _isFolderNavigationOperationActive || HasActiveOutboundDrag || _isSurfaceReorderDragActive ||
            _isBoxSelecting || _pendingPointerDragItems.Length > 0 || HasActiveSystemContextMenu ||
            IsStackPopoverInteractionActive || HasBlockingInlineEditorOpen() ||
            ImeCompositionGuard.IsComposingOrWithinGrace())
            return null;

        var view = GetMainItemsView();
        return ReferenceEquals(view.ItemsSource, ViewModel.RenderedItems) ? view : null;
    }

    // A repeated sort can change the selector's first selected index. Keep a
    // weak reference so leaving a directory cannot retain the old item.
    private WeakReference<WidgetItem>? _lastVisibleSortSelection;

    private IDisposable? CaptureProjectionState(bool replacing)
    {
        var view = SelectableViewForProjection();
        if (view == null || (!replacing && view.SelectedItems.Count == 0)) return null;
        var originalRows = ViewModel.RenderedItems;
        var focused = view.XamlRoot is { } root
            ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        if (focused is not null && focused is not SelectorItem &&
            FileItemSelectionGeometry.HasAncestor<SelectorItem>(focused))
            return null; // a control inside a row owns the interaction

        var focusedRow = focused as SelectorItem;
        int focusedIndex = focusedRow is null ? -1 : view.IndexFromContainer(focusedRow);
        var focusedItem = (uint)focusedIndex < (uint)ViewModel.RenderedItems.Count
            ? ViewModel.RenderedItems[focusedIndex] : null;
        var focusState = focusedRow?.FocusState ?? FocusState.Unfocused;

        var selection = new HashSet<WidgetItem>(view.SelectedItems.OfType<WidgetItem>(), ReferenceEqualityComparer.Instance);
        var viewer = GetRenderWindowScrollViewer(view);
        double offset = viewer?.VerticalOffset ?? 0;
        bool sorting = ViewModel.IsApplyingFileSort;
        var (anchor, top) = CaptureBatchAnchor(view, viewer, focusedIndex,
            focusedItem is not null && selection.Contains(focusedItem), sorting ? selection : null);
        if (_pendingProjectionFocus is { } pending && selection.Contains(pending.Item) &&
            (focusedItem is null || ReferenceEquals(focusedItem, pending.Item)) && pending.IsCurrent())
        {
            anchor = focusedItem = pending.Item;
            top = pending.Top;
            focusState = pending.State;
        }
        _pendingProjectionFocus = null;
        bool followSelection = sorting && anchor is not null && selection.Contains(anchor);
        if (sorting)
            _lastVisibleSortSelection = followSelection && selection.Count > 1 ? new(anchor!) : null;

        var edit = new ProjectionEdit(() =>
        {
            try
            {
                var rows = ViewModel.RenderedItems;
                if (_isDisposed || !ReferenceEquals(view, GetMainItemsView()) ||
                    !ReferenceEquals(view.ItemsSource, rows) ||
                    (!replacing && !ReferenceEquals(rows, originalRows))) return;
                if (view.SelectedItems.Count != 0 && !selection.SetEquals(view.SelectedItems.OfType<WidgetItem>()))
                    view.SelectedItems.Clear();
                // Restore consecutive ranges together. A large multi-selection
                // must not trigger a second storm of per-row WinRT calls.
                if (selection.Count > 0 && view.SelectedItems.Count == 0)
                {
                    int start = -1;
                    for (int i = 0; i <= rows.Count; i++)
                    {
                        bool selected = i < rows.Count && selection.Contains(rows[i]) &&
                            rows[i] is not WidgetStackItem { IsExpanded: true } &&
                            !IsOpenSelectionSuppressed(rows[i]);
                        if (selected)
                        {
                            if (start < 0) start = i;
                        }
                        else if (start >= 0)
                        {
                            view.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(i - start)));
                            start = -1;
                        }
                    }
                }

                bool restoreFocus = focusedItem is not null && focusState != FocusState.Unfocused &&
                    selection.Contains(focusedItem) && rows.Contains(focusedItem);
                if (restoreFocus && anchor is null) anchor = focusedItem;
            // A deliberate filter/stack change owns its new scroll position.
            if (!_stackProjectionTransitionPending && (offset > 0 || restoreFocus || followSelection) &&
                viewer is not null && rows.Count != 0 &&
                    (_isWindowVisible || !_hasBeenWindowVisible))
                {
                    RestoreBatchViewport(view, viewer, rows, anchor, top, offset,
                        restoreFocus ? focusedItem : null, focusState);
                }
            }
            finally
            {
                _isSynchronizingSelection = false;
            }

            RefreshItemSelectionVisuals();
            UpdateSelectionCommandBar();
            UpdateSoleSelectionSettlement(view);
            QueueRenderWindowViewportCoverage();
        });
        _isSynchronizingSelection = true;
        return edit;
    }

    private (WidgetItem? Item, double Top) CaptureBatchAnchor(
        ListViewBase view, ScrollViewer? viewer, int focusIndex, bool selectedFocus,
        HashSet<WidgetItem>? sortedSelection)
    {
        if (viewer is null || viewer.ViewportHeight <= 0) return default;
        bool VisibleCenter(int i, out double y)
        {
            y = 0;
            if ((uint)i >= (uint)ViewModel.RenderedItems.Count ||
                view.ContainerFromIndex(i) is not FrameworkElement { IsLoaded: true, ActualHeight: > 0 } row)
                return false;
            y = row.TransformToVisual(viewer).TransformPoint(default).Y;
            double center = y + row.ActualHeight / 2;
            return center >= 0 && center < viewer.ViewportHeight;
        }

        // Prefer the selected keyboard row. A fractional pixel of a previous
        // row can otherwise become the new anchor on the return sort.
        if (selectedFocus && VisibleCenter(focusIndex, out double focusY))
            return (ViewModel.RenderedItems[focusIndex], focusY);
        // Clicking a column header leaves keyboard focus outside the rows.
        // A selected row may share the first grid line with an unselected
        // sibling, or be one row below the top at the scroll boundary.
        // Do not pull an off-screen selection back into a scrolled view.
        if (sortedSelection is { Count: > 0 })
        {
            var rows = ViewModel.RenderedItems;
            if (sortedSelection.Count > 1 && _lastVisibleSortSelection is { } remembered &&
                remembered.TryGetTarget(out var previous) && sortedSelection.Contains(previous) &&
                VisibleCenter(rows.IndexOf(previous), out double priorY))
                return (previous, priorY);
            int current = view.SelectedIndex;
            if ((uint)current < (uint)rows.Count && sortedSelection.Contains(rows[current]) &&
                VisibleCenter(current, out double primaryY))
                return (rows[current], primaryY);
            var (start, end) = VisibleItemRange(view, viewer);
            for (int i = start; i >= 0 && i <= end && i < rows.Count; i++)
                if (sortedSelection.Contains(rows[i]) && VisibleCenter(i, out double y))
                    return (rows[i], y);
        }
        if (viewer.VerticalOffset <= 0) return default;
        var (first, last) = VisibleItemRange(view, viewer);
        for (int i = first; i >= 0 && i <= last; i++)
            if (VisibleCenter(i, out double y)) return (ViewModel.RenderedItems[i], y);
        return default;
    }

    private void RestoreBatchViewport(ListViewBase view, ScrollViewer viewer,
        ObservableCollection<WidgetItem> rows, WidgetItem? anchor, double top, double offset,
        WidgetItem? focusedItem, FocusState focusState)
    {
        int revision = ++_viewportRevision;
        bool observedInput = Win32Helper.TryGetLastInputTickCount(out uint input);
        if (anchor is not null && !rows.Contains(anchor)) anchor = null;

        // WinUI first arranges the new source, then can bring the old
        // keyboard index into view. Correct by identity after that commit.
        // Any intervening gesture, navigation or host swap owns the viewport.
        bool Current() => !_isDisposed && IsLoaded && (_isWindowVisible || !_hasBeenWindowVisible) &&
            revision == _viewportRevision && !_isFolderNavigationOperationActive &&
            !_stackProjectionTransitionPending && !ImeCompositionGuard.IsComposingOrWithinGrace() &&
            !HasActiveOutboundDrag && !_isSurfaceReorderDragActive && !IsStackPopoverInteractionActive &&
            !HasActiveSystemContextMenu && !HasBlockingInlineEditorOpen() && !_isBoxSelecting &&
            ReferenceEquals(view, GetMainItemsView()) && ReferenceEquals(view.ItemsSource, rows) &&
            ReferenceEquals(viewer, GetRenderWindowScrollViewer(view)) &&
            (!observedInput || (Win32Helper.TryGetLastInputTickCount(out uint now) && now == input));

        bool Align()
        {
            if (anchor is not null)
            {
                if (!rows.Contains(anchor)) return true;
                if (view.ContainerFromItem(anchor) is not FrameworkElement { IsLoaded: true })
                {
                    view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                    view.UpdateLayout();
                }

                if (view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true } current)
                {
                    double delta = current.TransformToVisual(viewer).TransformPoint(default).Y - top;
                    double target = Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight);
                    if (Math.Abs(target - viewer.VerticalOffset) < 0.5) return true;
                    viewer.ChangeView(null, target, null, true);
                }
            }
            else
            {
                double target = Math.Clamp(offset, 0, viewer.ScrollableHeight);
                if (Math.Abs(target - viewer.VerticalOffset) < 0.5) return true;
                viewer.ChangeView(null, target, null, true);
            }
            return false;
        }

        // Replacing the source may temporarily give an ancestor keyboard
        // focus before WinUI realizes the new container. Only return that
        // exact focus to the same selected row. Never take it back from a
        // header, editor, other window or a subsequent input gesture.
        var displacedFocus = focusedItem is not null && view.XamlRoot is { } root
            ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        IntPtr foreground = focusedItem is not null ? Win32Helper.GetForegroundWindow() : IntPtr.Zero;
        SelectorItem? restored = null;
        double expectedOffset = 0;
        bool positionReleased = false;

        bool IsFocusOwner(SelectorItem row)
        {
            // A virtualized row may still be waiting for its Content.
            // Require both selector mappings, even with a placeholder.
            if (row.Content is { } content && !ReferenceEquals(content, focusedItem)) return false;
            int index = view.IndexFromContainer(row);
            return (uint)index < (uint)rows.Count && ReferenceEquals(rows[index], focusedItem) &&
                ReferenceEquals(view.ItemFromContainer(row), focusedItem);
        }

        bool OwnsFocus(SelectorItem target) =>
            target.IsLoaded && viewer.IsLoaded && target.IsSelected &&
            IsFocusOwner(target) &&
            Win32Helper.GetForegroundWindow() == foreground &&
            view.XamlRoot is { } xamlRoot && ReferenceEquals(target.XamlRoot, xamlRoot) &&
            ReferenceEquals(viewer.XamlRoot, xamlRoot) &&
            ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), target);

        bool CanCarryFocus()
        {
            if (positionReleased || !Current() || focusedItem is null) return false;
            if (restored is not null) return OwnsFocus(restored);
            if (Win32Helper.GetForegroundWindow() != foreground || view.XamlRoot is not { } currentRoot)
                return false;
            var owner = FocusManager.GetFocusedElement(currentRoot);
            if (owner is SelectorItem { IsLoaded: true, IsSelected: true } row)
                return IsFocusOwner(row);
            return ReferenceEquals(owner, displacedFocus) && (displacedFocus is null ||
                TransientInputFocusGuard.IsVisualDescendantOf(view, displacedFocus));
        }

        bool RestoreRowFocus()
        {
            if (focusedItem is null || view.XamlRoot is not { } currentRoot ||
                Win32Helper.GetForegroundWindow() != foreground ||
                !ReferenceEquals(FocusManager.GetFocusedElement(currentRoot), displacedFocus) ||
                (displacedFocus is not null &&
                 !TransientInputFocusGuard.IsVisualDescendantOf(view, displacedFocus)))
                return true;

            // A placeholder can establish which selection a later sort
            // owns, but focusing it now queues a second focus request when
            // the real container replaces it. Wait for the actual item.
            if (view.ContainerFromItem(focusedItem) is not SelectorItem
                { IsLoaded: true, ActualHeight: > 0, IsSelected: true } row ||
                !ReferenceEquals(row.Content, focusedItem) || !IsFocusOwner(row))
                return false;

            double center = row.TransformToVisual(viewer).TransformPoint(default).Y + row.ActualHeight / 2;
            if (center < 0 || center >= viewer.ViewportHeight) return false;

            if (!FocusVisibleRow(view, viewer, row, focusState)) return false;
            restored = row;
            expectedOffset = viewer.VerticalOffset;
            return true;
        }

        if (!Current()) return;
        if (anchor is not null) view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        view.UpdateLayout();
        bool focusSettled = Align() && RestoreRowFocus();

        // Focus can trigger a deferred bring-into-view. A virtualizing
        // panel may subsequently revise item positions at the same offset.
        // Only count stable frames after the focus request has settled.
        App.SafeFireAndForget(async () =>
        {
            // Several ViewChanged notifications can precede one frame.
            // Capture a scroll while its displacement is still observable.
            // Later extent estimates must not bring the old row back.
            var request = focusedItem is not null && ReferenceEquals(anchor, focusedItem)
                ? new PendingProjectionFocus(focusedItem, top, focusState, CanCarryFocus) : null;
            void Scrolling(object? sender, ScrollViewerViewChangedEventArgs args)
            {
                if (positionReleased || restored is null) return;
                if (args.IsIntermediate || !Current() || !OwnsFocus(restored))
                {
                    positionReleased = true;
                    return;
                }

                double scroll = viewer.VerticalOffset - expectedOffset;
                expectedOffset = viewer.VerticalOffset;
                if (Math.Abs(scroll) < 0.5) return;
                double y = restored.TransformToVisual(viewer).TransformPoint(default).Y;
                // Pure scrolling changes the offset and visual position
                // by opposite amounts without moving the row in the content.
                if (Math.Abs(y - top + scroll) >= 0.5) return;
                if (y < 0 || y + restored.ActualHeight > viewer.ViewportHeight)
                {
                    positionReleased = true;
                    return;
                }

                // A synchronous scroll can be followed by another estimate
                // of the panel extent in the same frame. Keep the requested
                // position while this row is still fully visible. Input and
                // animated or off-screen scrolls end restoration altogether.
                top = y;
                if (ReferenceEquals(_pendingProjectionFocus, request)) _pendingProjectionFocus = null;
            }

            if (request is not null) viewer.ViewChanged += Scrolling;
            _pendingProjectionFocus = request;
            try
            {
                int settled = 0;
                int frameLimit = focusedItem is null ? 5 : 10;
                for (int frame = 0; frame < frameLimit; frame++)
                {
                    await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                    if (!Current()) return;
                    if (positionReleased || (restored is not null && !OwnsFocus(restored))) return;
                    settled = Align() ? settled + 1 : 0;
                    if (!focusSettled && settled > 0)
                    {
                        focusSettled = RestoreRowFocus();
                        settled = 0;
                    }
                    if (settled >= 2 && focusSettled) break;
                }
                if (ReferenceEquals(_pendingProjectionFocus, request)) _pendingProjectionFocus = null;
                if (request is not null && restored is { } target && OwnsFocus(target))
                    await WatchFocusedRowAsync(target);
            }
            finally
            {
                positionReleased = true;
                if (ReferenceEquals(_pendingProjectionFocus, request)) _pendingProjectionFocus = null;
                if (request is not null) viewer.ViewChanged -= Scrolling;
            }

            // A new extent can change the offset while keeping the same row
            // in place. Keep measuring offset changes through the last layout
            // pass. Coalesce row notifications until the next frame so the
            // scroll and the corresponding layout are considered together.
            async Task WatchFocusedRowAsync(SelectorItem target)
            {
                expectedOffset = viewer.VerticalOffset;
                int corrections = 0;
                TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                void PositionChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args) =>
                    changed.TrySetResult();

                target.EffectiveViewportChanged += PositionChanged;
                try
                {
                    Task deadline = Task.Delay(380);
                    while (corrections < 3 && !positionReleased)
                    {
                        if (await Task.WhenAny(deadline, changed.Task) == deadline) return;
                        await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                        if (deadline.IsCompleted || positionReleased || !Current() || !OwnsFocus(target)) return;
                        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (Math.Abs(viewer.VerticalOffset - expectedOffset) >= 0.5) continue;
                        if (!Align()) corrections++;
                    }
                }
                finally { target.EffectiveViewportChanged -= PositionChanged; }
            }
        });
    }

    // WinUI can queue GotFocus after Focus returns. The row is already
    // positioned, so prevent this one request from adding another scroll.
    // Use the attached property on the view to preserve the template binding.
    private bool FocusVisibleRow(ListViewBase view, ScrollViewer viewer,
        SelectorItem row, FocusState state)
    {
        // A new sort may overlap the previous two layout frames. End the
        // previous request before it can reset this one during GettingFocus.
        _endProjectionFocusScroll?.Invoke();
        var property = ScrollViewer.BringIntoViewOnFocusChangeProperty;
        if (!viewer.BringIntoViewOnFocusChange ||
            view.ReadLocalValue(property) != DependencyProperty.UnsetValue)
            return row.Focus(state);

        bool active = true;
        void Resume()
        {
            if (!active) return;
            active = false;
            _endProjectionFocusScroll = null;
            view.GettingFocus -= GettingFocus;
            if (view.ReadLocalValue(property) is false) view.ClearValue(property);
        }
        void GettingFocus(UIElement sender, GettingFocusEventArgs args)
        {
            if (!ReferenceEquals(args.NewFocusedElement, row)) Resume();
        }

        bool pending = false;
        try
        {
            view.GettingFocus += GettingFocus;
            _endProjectionFocusScroll = Resume;
            ScrollViewer.SetBringIntoViewOnFocusChange(view, false);
            if (!row.Focus(state)) return false;
            // WinUI can still request the scroll after GotFocus has bubbled.
            // Cover the same two layout frames as position stabilization.
            // A new keyboard target restores normal scrolling immediately.
            pending = true;
            App.SafeFireAndForget(async () =>
            {
                try
                {
                    for (int frame = 0; active && frame < 2; frame++)
                        await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                }
                finally { Resume(); }
            });
            return true;
        }
        finally { if (!pending) Resume(); }
    }
}
