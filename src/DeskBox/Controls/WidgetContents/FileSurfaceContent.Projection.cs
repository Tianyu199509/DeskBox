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
        bool interrupted = false;
        SelectorItem? restored = null;
        double expectedOffset = 0;
        double? previousOffset = null;
        bool superseded = false;
        var handoff = new ProjectionScrollHandoff();

        // An automation client or another control can move the viewer
        // without a pointer or key event in this XAML tree. Notice the
        // destination before a pending correction can overwrite it.
        void OnNewScroll(object? sender, ScrollViewerViewChangingEventArgs args)
        {
            if (interrupted)
            {
                // A further request belongs to its caller, even if it is a
                // short scroll within the original page.
                handoff.Cancel();
                return;
            }

            if (args.NextView is not { } next ||
                !ProjectionScrollPolicy.LeftViewport(previousOffset, next.VerticalOffset, viewer.ViewportHeight))
                return;

            interrupted = superseded = true;
            if (!args.IsInertial && args.FinalView is { } end &&
                Math.Abs(next.VerticalOffset - end.VerticalOffset) < 0.5 &&
                Math.Abs(next.ZoomFactor - viewer.ZoomFactor) < 0.001)
            {
                handoff.Request(viewer.VerticalOffset, next.VerticalOffset);
            }
        }

        void OnScrollCommitted(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            handoff.Observe(viewer.VerticalOffset, viewer.ViewportHeight);
            if (interrupted || restored is null) return;
            if (args.IsIntermediate || !Current() || !OwnsFocus(restored))
            {
                interrupted = true;
                return;
            }

            // WinUI can publish several offsets before the next frame.
            // Follow a short, explicit scroll only while the entire row is
            // still visible. A change in content coordinates is layout.
            double moved = viewer.VerticalOffset - expectedOffset;
            expectedOffset = viewer.VerticalOffset;
            if (Math.Abs(moved) < 0.5) return;
            double y = restored.TransformToVisual(viewer).TransformPoint(default).Y;
            if (Math.Abs(y - top + moved) >= 0.5) return;
            if (y < 0 || y + restored.ActualHeight > viewer.ViewportHeight)
            {
                interrupted = true;
                return;
            }
            top = y;
            if (revision == _viewportRevision) _pendingProjectionFocus = null;
        }

        bool StillInView()
        {
            if (!ProjectionScrollPolicy.LeftViewport(previousOffset, viewer.VerticalOffset, viewer.ViewportHeight))
                return true;

            // Re-estimating a long list can also produce a large offset
            // change. It is still our layout if the same row remains visible.
            if (anchor is not null && view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true } row)
            {
                double y = row.TransformToVisual(viewer).TransformPoint(default).Y;
                if (y < viewer.ViewportHeight && y + row.ActualHeight > 0)
                {
                    previousOffset = viewer.VerticalOffset;
                    return true;
                }
            }
            interrupted = true;
            return false;
        }

        if (anchor is not null && !rows.Contains(anchor)) anchor = null;

        // Replacing the source may temporarily give an ancestor keyboard
        // focus before WinUI realizes the new container. Only return that
        // exact focus to the same selected row. Never take it back from a
        // header, editor, other window or a subsequent input gesture.
        var displacedFocus = focusedItem is not null && view.XamlRoot is { } root
            ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        IntPtr foreground = focusedItem is not null ? Win32Helper.GetForegroundWindow() : IntPtr.Zero;
        bool IsFocusOwner(SelectorItem row)
        {
            // During a virtualized scroll the selected container can already
            // have an item and index while Content is still a placeholder.
            // A different non-null content belongs to a recycled container.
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

        bool StillOwnsFocus()
        {
            if (focusedItem is null) return true;
            if (restored is not null) return OwnsFocus(restored);
            if (Win32Helper.GetForegroundWindow() != foreground || view.XamlRoot is not { } currentRoot)
                return false;

            var owner = FocusManager.GetFocusedElement(currentRoot);
            if (owner is SelectorItem { IsLoaded: true, IsSelected: true } row)
                return IsFocusOwner(row);

            return ReferenceEquals(owner, displacedFocus) && (displacedFocus is null ||
                TransientInputFocusGuard.IsVisualDescendantOf(view, displacedFocus));
        }

        // WinUI first arranges the new source, then can bring the old
        // keyboard index into view. Correct by identity after that commit.
        // Any intervening gesture, navigation or host swap owns the viewport.
        bool SameProjection() => !_isDisposed && IsLoaded && (_isWindowVisible || !_hasBeenWindowVisible) &&
            revision == _viewportRevision && !_isFolderNavigationOperationActive &&
            !_stackProjectionTransitionPending && !ImeCompositionGuard.IsComposingOrWithinGrace() &&
            !HasActiveOutboundDrag && !_isSurfaceReorderDragActive && !IsStackPopoverInteractionActive &&
            !HasActiveSystemContextMenu && !HasBlockingInlineEditorOpen() && !_isBoxSelecting &&
            ReferenceEquals(view, GetMainItemsView()) && ReferenceEquals(view.ItemsSource, rows) &&
            ReferenceEquals(viewer, GetRenderWindowScrollViewer(view)) &&
            StillOwnsFocus();

        bool Current() => !interrupted && SameProjection() && StillInView();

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

                var container = view.ContainerFromItem(anchor);
                if (container is not null) previousOffset = viewer.VerticalOffset;
                if (container is FrameworkElement { IsLoaded: true } current)
                {
                    double delta = current.TransformToVisual(viewer).TransformPoint(default).Y - top;
                    double target = Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight);
                    if (Math.Abs(target - viewer.VerticalOffset) < 0.5) return true;
                    expectedOffset = target;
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

        // Limit automatic scrolling to the current keyboard focus transfer.
        SelectorItem? keyboardRow = null;
        void KeepVisibleRowInPlace(UIElement sender, BringIntoViewRequestedEventArgs args)
        {
            if (args.Handled || sender is not SelectorItem
                { IsLoaded: true, IsSelected: true, FocusState: FocusState.Keyboard } row ||
                !ReferenceEquals(row, keyboardRow) || !ReferenceEquals(args.TargetElement, row) ||
                !SameProjection() || !IsFocusOwner(row))
                return;

            // A queued keyboard reveal can arrive after ViewChanging but
            // before the new scroll commits. The newer destination wins.
            if (superseded)
            {
                superseded = false;
                args.Handled = true;
                return;
            }
            if (interrupted || !StillInView()) return;

            var point = row.TransformToVisual(viewer).TransformPoint(default);
            if (point.Y >= -0.5 && point.Y + row.ActualHeight <= viewer.ViewportHeight + 0.5 &&
                (viewer.ScrollableWidth <= 0.5 ||
                 (point.X >= -0.5 && point.X + row.ActualWidth <= viewer.ViewportWidth + 0.5)))
                args.Handled = true;
        }

        bool RestoreRowFocus()
        {
            if (focusedItem is null || !StillOwnsFocus() || view.XamlRoot is not { } currentRoot ||
                !ReferenceEquals(FocusManager.GetFocusedElement(currentRoot), displacedFocus))
                return true;

            if (view.ContainerFromItem(focusedItem) is not SelectorItem
                { IsLoaded: true, ActualHeight: > 0, IsSelected: true } row ||
                !ReferenceEquals(row.Content, focusedItem) || !IsFocusOwner(row))
                return false;

            double center = row.TransformToVisual(viewer).TransformPoint(default).Y + row.ActualHeight / 2;
            if (center < 0 || center >= viewer.ViewportHeight) return false;
            if (focusState == FocusState.Keyboard && !ReferenceEquals(keyboardRow, row))
            {
                if (keyboardRow is not null) keyboardRow.BringIntoViewRequested -= KeepVisibleRowInPlace;
                keyboardRow = row;
                row.BringIntoViewRequested += KeepVisibleRowInPlace;
            }
            if (!FocusVisibleRow(view, viewer, row, focusState)) return false;
            restored = row;
            expectedOffset = viewer.VerticalOffset;
            return true;
        }

        _endProjectionFocusScroll?.Invoke();
        if (!Current()) return;
        if (anchor is not null) view.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        view.UpdateLayout();
        Align();
        var request = focusedItem is not null && ReferenceEquals(focusedItem, anchor)
            ? new PendingProjectionFocus(focusedItem, top, focusState, Current) : null;
        _pendingProjectionFocus = request;

        // The panel can still revise item positions at the same scroll
        // offset. Count stable frames only once focus has settled.
        async Task SettleAsync()
        {
            bool focusSettled = RestoreRowFocus();
            int settled = 0;
            int frameLimit = focusedItem is null ? 5 : 10;
            for (int frame = 0; frame < frameLimit; frame++)
            {
                await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                if (!Current()) return;
                settled = Align() ? settled + 1 : 0;
                if (interrupted) return;
                if (!focusSettled)
                {
                    focusSettled = RestoreRowFocus();
                    settled = 0;
                }
                // A placeholder can have the final index and accept
                // focus well before the template has its final size.
                if (settled > 0 && focusedItem is not null && ReferenceEquals(focusedItem, anchor) &&
                    (view.ContainerFromItem(focusedItem) is not SelectorItem { IsLoaded: true } row ||
                     !ReferenceEquals(row.Content, focusedItem)))
                    settled = 0;
                if (settled >= 2 && focusSettled) break;
            }

            if (!focusSettled || focusedItem is null || !ReferenceEquals(anchor, focusedItem) ||
                view.ContainerFromItem(focusedItem) is not SelectorItem { IsLoaded: true } target)
                return;

            // Observe just the focused container through the remaining
            // layout transition. A real scroll, focus change, or recycling
            // of this container ends ownership of the viewport.
            expectedOffset = viewer.VerticalOffset;
            bool active = true;
            int corrections = 0;
            bool queued = false;
            void PositionChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
            {
                // Wait until the layout callback has committed both the
                // item position and offset before issuing another change.
                if (!active || queued) return;
                queued = DispatcherQueue.TryEnqueue(() =>
                {
                    queued = false;
                    CheckPosition();
                });
            }

            void CheckPosition()
            {
                if (!active || !Current() || !target.IsLoaded || !target.IsSelected ||
                    !IsFocusOwner(target) ||
                    view.XamlRoot is not { } xamlRoot ||
                    !ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), target))
                {
                    active = false;
                    return;
                }

                double delta = target.TransformToVisual(viewer).TransformPoint(default).Y - top;
                // Re-estimating the height of earlier rows can move the
                // scroll offset without moving this row on screen.
                if (Math.Abs(delta) < 0.5)
                {
                    expectedOffset = viewer.VerticalOffset;
                    return;
                }
                // If the content coordinate is unchanged, the offset
                // was deliberately scrolled. Never undo a scroll command.
                double moved = viewer.VerticalOffset - expectedOffset;
                if (ProjectionScrollPolicy.IsScroll(delta, moved, viewer.ViewportHeight))
                {
                    interrupted = true;
                    active = false;
                    return;
                }

                double adjusted = Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight);
                if (Math.Abs(adjusted - viewer.VerticalOffset) < 0.5) return;
                if (++corrections >= 3) active = false;
                expectedOffset = adjusted;
                viewer.ChangeView(null, adjusted, null, true);
            }

            target.EffectiveViewportChanged += PositionChanged;
            try
            {
                await Task.Delay(300);
                // Moving the scroll offset can realize a different set of
                // containers. Let that layout commit before checking the
                // result. Only a correction warrants waiting for more frames.
                while (active)
                {
                    int before = corrections;
                    CheckPosition();
                    if (!active || corrections == before) break;
                    await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                    if (!Current()) return;
                    await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                }
            }
            finally
            {
                active = false;
                target.EffectiveViewportChanged -= PositionChanged;
            }
        }

        // Session-wide last-input time includes mouse movement in other
        // windows. A press, wheel or key in this XAML root takes ownership
        // even when a child control already handled the routed event.
        App.SafeFireAndForget(async () =>
        {
            var host = view.XamlRoot?.Content ?? view;
            void StopForInput()
            {
                _endProjectionFocusScroll?.Invoke();
                handoff.Cancel();
                superseded = false;
                interrupted = true;
            }

            PointerEventHandler pointer = (_, _) => StopForInput();
            KeyEventHandler key = (_, _) => StopForInput();
            try
            {
                host.AddHandler(UIElement.PointerPressedEvent, pointer, true);
                host.AddHandler(UIElement.PointerWheelChangedEvent, pointer, true);
                host.AddHandler(UIElement.PreviewKeyDownEvent, key, true);
                viewer.ViewChanging += OnNewScroll;
                viewer.ViewChanged += OnScrollCommitted;
                await SettleAsync();

                // An in-flight layout can acknowledge a jump and still
                // commit the old page. Only finish an uncommitted, instant
                // jump while the original row still owns this view.
                if (handoff.Pending)
                {
                    await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
                    if (handoff.Pending && SameProjection() && anchor is not null &&
                        view.ContainerFromItem(anchor) is FrameworkElement { IsLoaded: true } &&
                        handoff.TryComplete(viewer.VerticalOffset, viewer.ViewportHeight,
                            viewer.ScrollableHeight, out double destination))
                        viewer.ChangeView(null, destination, null, true);
                }
            }
            finally
            {
                if (ReferenceEquals(_pendingProjectionFocus, request)) _pendingProjectionFocus = null;
                if (keyboardRow is not null) keyboardRow.BringIntoViewRequested -= KeepVisibleRowInPlace;
                viewer.ViewChanged -= OnScrollCommitted;
                viewer.ViewChanging -= OnNewScroll;
                host.RemoveHandler(UIElement.PointerPressedEvent, pointer);
                host.RemoveHandler(UIElement.PointerWheelChangedEvent, pointer);
                host.RemoveHandler(UIElement.PreviewKeyDownEvent, key);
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

internal static class ProjectionScrollPolicy
{
    // A viewport-sized jump has no overlap with the last anchor. A
    // missing baseline is normal until the panel realizes that item.
    internal static bool LeftViewport(double? previous, double next, double height) =>
        previous is double prior && height > 0 && Math.Abs(next - prior) >= height;

    internal static bool IsScroll(double rowDelta, double offsetDelta, double height) =>
        Math.Abs(rowDelta) >= height ||
        (Math.Abs(offsetDelta) >= 0.5 && Math.Abs(rowDelta + offsetDelta) < 0.5);
}

// Lives in the local restore operation. No references to controls or items.
internal struct ProjectionScrollHandoff
{
    private double _origin;
    private double _destination;
    internal bool Pending { get; private set; }

    internal void Request(double origin, double destination)
    {
        _origin = origin;
        _destination = destination;
        Pending = true;
    }

    internal void Cancel() => Pending = false;

    internal void Observe(double offset, double height)
    {
        if (Pending && (height <= 0 || Math.Abs(offset - _destination) < 0.5 ||
            ProjectionScrollPolicy.LeftViewport(_origin, offset, height)))
            Cancel();
    }

    internal bool TryComplete(double offset, double height, double maximum, out double destination)
    {
        destination = _destination;
        Observe(offset, height);
        bool allowed = Pending && _destination >= 0 && _destination <= maximum &&
            ProjectionScrollPolicy.LeftViewport(offset, _destination, height);
        Cancel();
        return allowed;
    }
}
