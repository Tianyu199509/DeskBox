using System.Diagnostics;
using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private sealed record MouseDragPress(Point Down, WidgetItem Anchor,
        WidgetItem[] Selection, string[] Paths, ListViewBase View, SelectorItem Container,
        string? Folder, nint Owner, long Tick, FileDragSelectionStamp? Stamp, bool Control, bool Shift)
    {
        internal IconCapture? Artwork { get; init; }
        internal bool Awaiting { get; set; }
        internal uint Allowed { get; set; } = NativeFileOleSession.Both;
    }

    private int _nativeMouseGeneration;
    private bool _nativeMouseStarting;
    private bool _useMouseDrag;
    private KeyEventHandler? _nativeMouseKeyDown;

    private void InitializeNativeMouseDrag()
    {
        if (!Win10FileDragPolicy.Enabled || IsCurrentProcessElevatedCached()) return;
        _useMouseDrag = true;
        ItemsList.PointerCanceled += RowPointerCanceled;
        _nativeMouseKeyDown = NativeMouseKeyDown;
        Root.AddHandler(UIElement.PreviewKeyDownEvent, _nativeMouseKeyDown, true);
        App.Log($"[DragC] stage=Enabled widget={WidgetId} mode=Mouse digitizer=0x{Win32Helper.GetSystemMetrics(94):X}");
    }

    private void DisposeNativeMouseDrag()
    {
        _platformCapture = null;
        if (!_useMouseDrag) return;
        ++_nativeMouseGeneration;
        ItemsList.PointerCanceled -= RowPointerCanceled;
        _useMouseDrag = false;
        ClearNativeMouseWindows();
        if (_nativeMouseKeyDown != null) Root.RemoveHandler(UIElement.PreviewKeyDownEvent, _nativeMouseKeyDown);
        _nativeMouseKeyDown = null;
    }

    // A plain list is stretched to the full width. WinUI's SelectorItem
    // can consume the press before the view sees it, then start a second,
    // Move-only drag from the empty space to the right of the label.
    // Capture that space in the list, so its existing marquee owns both
    // buttons from the start. Icon, name and Details cells remain file hits.
    private sealed record RowPress(Microsoft.UI.Xaml.Input.Pointer Pointer, WidgetItem Item, SelectorItem Container,
        bool Right, bool Control, bool Shift);
    private RowPress? _rowPress;

    private bool IsNativeMouseFileContainer(SelectorItem container, WidgetItem item)
    {
        if (!_useMouseDrag || _mapFailed || !_observeLayout || _isDisposed || _currentCells.Count == 0 ||
            item is WidgetStackItem || IsStackPopoverInteractionActive ||
            _settingsService.Settings.FileWidget.ManagedDragOutAction != SettingsService.ManagedDragOutActionMove)
            return false;
        string directory = SurfaceDestination;
        return ReadyForMouse(item) && Win10FileDragPolicy.Matches(item.Path, directory) &&
            ReferenceEquals(GetMainItemsView().ContainerFromItem(item), container) &&
            ReferenceEquals(GetMainItemsView().ItemFromContainer(container), item);
    }

    private bool CaptureRowBackground(object sender, WidgetItem item, PointerRoutedEventArgs e)
    {
        if (!_useMouseDrag || sender is not FileItemSurface { IsListMode: true } surface ||
            _rowPress != null || !AcceptsNativeItems || _scrollingGestureView ||
            !ReferenceEquals(GetMainItemsView(), ItemsList) ||
            !ReferenceEquals(surface.DataContext, item) ||
            ItemsList.ContainerFromItem(item) is not SelectorItem container ||
            !IsNativeMouseFileContainer(container, item)) return false;

        var point = e.GetCurrentPoint(surface);
        if (point.PointerDeviceType is not (Microsoft.UI.Input.PointerDeviceType.Mouse or Microsoft.UI.Input.PointerDeviceType.Touchpad) ||
            point.Properties.IsLeftButtonPressed == point.Properties.IsRightButtonPressed ||
            surface.IsPointWithinListPrimaryContent(point.Position))
            return false;

        _lastNativeClick = null;
        _pendingPointerDragItems = [];
        _pressedDragAvailability = null;
        CancelPendingSlowClickRename();
        CancelPendingNameExpansion();
        HandleItemsPointerPressed(ItemsList, ItemsList, e);
        if (!_selectionPointerPressed || !_selectionPressOnRowBlank) return false;
        e.Handled = true;
        if (!ItemsList.CapturePointer(e.Pointer))
        {
            CancelBoxSelection(ItemsList);
            App.Log("[DragC] stage=RowCaptureStopped");
            return true;
        }
        _rowPress = new(e.Pointer, item, container, point.Properties.IsRightButtonPressed,
            Win32Helper.IsKeyPressed(VirtualKey.Control), Win32Helper.IsKeyPressed(VirtualKey.Shift));
        App.Log($"[DragC] stage=RowBackground right={_rowPress.Right}");
        return true;
    }

    private void ReleaseRowClick(RowPress row, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        ItemsList.ReleasePointerCapture(e.Pointer);
        if (!AcceptsNativeItems ||
            !IsNativeMouseFileContainer(row.Container, row.Item) ||
            !Win10FileDragPolicy.StayedOnRow(e.GetCurrentPoint(row.Container).Position,
                row.Container.ActualWidth, row.Container.ActualHeight)) return;
        if (row.Right)
        {
            _suppressNextRightTap = true;
            ShowContentAreaFlyoutAt(ItemsList, target => e.GetCurrentPoint(target).Position);
        }
        else
        {
            ApplyNativeClickSelection(ItemsList, row.Item, row.Container, row.Control, row.Shift);
        }
        App.Log($"[DragC] stage=RowClick right={row.Right}");
    }

    private void RowPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_rowPress?.Pointer.PointerId == e.Pointer.PointerId) CancelRowGesture();
    }

    private void CancelRowGesture()
    {
        if (_rowPress is not { } row) return;
        _rowPress = null;
        CancelBoxSelection(ItemsList);
        if (ItemsList.IsLoaded) ItemsList.ReleasePointerCapture(row.Pointer);
    }

    private void DisarmNativeMouse()
    {
        CancelRowGesture();
        ReleaseRight();
        ReleaseGripPress();
        _lastNativeClick = null;
    }

    private void NativeMouseKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if ((_rowPress != null || _gripPress != null || _rightItem != null) && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ++_nativeMouseGeneration;
            DisarmNativeMouse();
        }
    }

    internal static bool ReachedMouseDragThreshold(Point from, Point to, double scale, int cx, int cy) =>
        Math.Abs(to.X - from.X) * scale >= Math.Max(1, cx) || Math.Abs(to.Y - from.Y) * scale >= Math.Max(1, cy);

    private void RejectNativePress()
    {
        RetryViaPlatform();
        if (!_isDisposed && _isWindowVisible) ShowUnavailableDropFeedback();
    }

    private async Task RunNativeMouseDragAsync(MouseDragPress press, int generation)
    {
        string id = Guid.NewGuid().ToString("N");
        FileOleOutcome outcome = new(FileOleSource.Cancel, 0, 0, false);
        NativeFileOleSession? native = null;
        var lifetime = _lifetimeCancellation.Token;
        try
        {
            var items = press.Selection;
            var paths = press.Paths;
            if (_isDisposed || !_isWindowVisible || generation != _nativeMouseGeneration || _hostWindowHandle == 0 ||
                _isImportBusy || _isFolderNavigationOperationActive || _isBoxSelecting ||
                _itemRenameTarget is not null || press.Owner != _hostWindowHandle ||
                !string.Equals(press.Folder, ViewModel.CurrentFolderPath, StringComparison.OrdinalIgnoreCase) ||
                _settingsService.Settings.FileWidget.ManagedDragOutAction != SettingsService.ManagedDragOutActionMove ||
                _activeDragSessionId is not null || NativeFileOleSession.Current is not null ||
                !ReferenceEquals(press.View, GetMainItemsView()) ||
                !ReferenceEquals(press.View.ItemFromContainer(press.Container), press.Anchor) ||
                !items.Select(i => i.Path).SequenceEqual(paths, StringComparer.OrdinalIgnoreCase) ||
                items.Any(i => !press.View.Items.Contains(i)) ||
                !Win10FileDragPolicy.SameFolder(SurfaceDestination, paths) ||
                press.Stamp == null || TryBlockTransferMutation(items) ||
                HasActiveTransferSource(paths) || !Win32Helper.IsPrimaryMouseButtonDown() ||
                Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape))
            {
                App.Log($"[DragC] stage=Aborted session={id} reason=revalidate down={Win32Helper.IsPrimaryMouseButtonDown()} owner={_hostWindowHandle != 0} box={_isBoxSelecting} busy={_isImportBusy}");
                return;
            }
            _isSynchronizingSelection = true;
            try
            {
                foreach (var selected in press.View.SelectedItems.OfType<WidgetItem>().ToArray())
                    if (!items.Contains(selected)) press.View.SelectedItems.Remove(selected);
                foreach (var selected in items)
                    if (!press.View.SelectedItems.Contains(selected)) press.View.SelectedItems.Add(selected);
            }
            finally { _isSynchronizingSelection = false; }
            RefreshItemSelectionVisuals();
            HideAllNameExpansions();
            ClearItemPointerFeedback(press.Container, press.Anchor);
            _activeDragHandledAsStackMembership = false;
            ClearInternalLaunchHover();
            ResetSurfaceGestureForDrag();
            _activeDragContext = new DragSessionContext(id, paths, true, (DataPackageOperation)press.Allowed, false);
            _sourceDragSession.Begin(id);
            ActiveDeskBoxDragRegistry.Begin(id, WidgetId, paths, false);
            _dragInteraction = InteractionManager?.BeginWidgetInteraction(
                "file-drag", WidgetInteractionKind.FileDrag, _hostWindowHandle, id);
            App.Log($"[DragC] stage=Start session={id} widget={WidgetId} count={paths.Length} allowed={press.Allowed} pressToStartUs={Stopwatch.GetElapsedTime(press.Tick).Ticks / 10}");
            native = new NativeFileOleSession(id, WidgetId, paths, press.Stamp, press.Allowed)
            {
                OriginFolder = SurfaceDestination,
                Preview = ResolveDragIcons(press.Artwork, items, press.Anchor)
            };
            outcome = native.RunFromOriginalWindow(_grip, lifetime);
            if (outcome.HResult < 0 || (!outcome.EnteredLoop && !lifetime.IsCancellationRequested))
                RetryViaPlatform(notify: !outcome.EnteredLoop && !lifetime.IsCancellationRequested &&
                    Win32Helper.IsPrimaryMouseButtonDown() && !Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape));
            else if (native.SelectionChanged && !_isDisposed && _isWindowVisible)
                RejectNativePress();
        }
        catch (Exception ex)
        {
            // Once the provider could have been exposed, do not suggest a
            // retry on an ambiguous result. A target may already have acted.
            RetryViaPlatform(notify: native == null && !lifetime.IsCancellationRequested);
            App.Log($"[DragC] stage=Failed session={id} hr=0x{ex.HResult:X8}");
        }
        finally
        {
            try
            {
                if (_activeDragSessionId == id)
                    CompleteDragItemsSession(outcome.ReportedOperation, false, outcome);
            }
            catch (Exception ex)
            {
                EndFileDrag(id);
                App.Log($"[DragC] stage=CompleteFailed session={id} message={ex}");
            }
            finally
            {
                App.Log($"[DragC] stage=Ended session={id} native={outcome.EnteredLoop} live={_activeDragSessionId is not null} registry={ActiveDeskBoxDragRegistry.HasActiveDrag}");
            }
        }
        if (native != null) await native.CompleteTargetAsync(outcome, lifetime);
    }
}
