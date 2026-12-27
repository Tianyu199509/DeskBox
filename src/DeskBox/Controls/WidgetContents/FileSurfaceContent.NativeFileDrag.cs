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
    private sealed record TrialPress(Point Down, WidgetItem Anchor,
        WidgetItem[] Selection, string[] Paths, ListViewBase View, SelectorItem Container,
        string? Folder, nint Owner, long Tick, string? Stamp, bool Control, bool Shift)
    {
        internal bool Awaiting { get; set; }
        internal uint Allowed { get; set; } = NativeFileOleSession.Both;
    }

    private int _trialGeneration;
    private bool _trialStarting;
    private bool _useMouseDrag;
    private KeyEventHandler? _trialKeyDown;

    private void InitializeTrialDrag()
    {
        if (!FileDragTrial.Enabled || IsCurrentProcessElevatedCached()) return;
        _useMouseDrag = true;
        ItemsList.PointerCanceled += RowPointerCanceled;
        _trialKeyDown = TrialKeyDown;
        Root.AddHandler(UIElement.PreviewKeyDownEvent, _trialKeyDown, true);
        App.Log($"[DragC] stage=Enabled widget={WidgetId} mode={FileDragTrial.Mode}");
    }

    private void DisposeTrialDrag()
    {
        if (!_useMouseDrag) return;
        ++_trialGeneration;
        ItemsList.PointerCanceled -= RowPointerCanceled;
        _useMouseDrag = false;
        ClearTrialWindows();
        if (_trialKeyDown != null) Root.RemoveHandler(UIElement.PreviewKeyDownEvent, _trialKeyDown);
        _trialKeyDown = null;
    }

    // A plain list is stretched to the full width. WinUI's SelectorItem
    // can consume the press before the view sees it, then start a second,
    // Move-only drag from the empty space to the right of the label.
    // Capture that space in the list, so its existing marquee owns both
    // buttons from the start. Icon, name and Details cells remain file hits.
    private sealed record RowPress(Microsoft.UI.Xaml.Input.Pointer Pointer, WidgetItem Item, SelectorItem Container,
        bool Right, bool Control, bool Shift);
    private RowPress? _rowPress;

    private bool IsTrialFileContainer(SelectorItem container, WidgetItem item)
    {
        if (!_useMouseDrag || _mapFailed || !_observeLayout || _isDisposed ||
            item is WidgetStackItem || IsStackPopoverInteractionActive ||
            _settingsService.Settings.FileWidget.ManagedDragOutAction != SettingsService.ManagedDragOutActionMove)
            return false;
        string directory = SurfaceDestination;
        return FileDragTrial.IsTrialDirectory(DeskBoxDataPathService.Current.RootPath, directory) &&
            FileDragTrial.IsTrialItem(item.Path, directory, _trialSuffix) &&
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
            !IsTrialFileContainer(container, item)) return false;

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
            !IsTrialFileContainer(row.Container, row.Item) ||
            !FileDragTrial.StayedOnRow(e.GetCurrentPoint(row.Container).Position,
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

    private void DisarmTrial()
    {
        CancelRowGesture();
        ReleaseRight();
        ReleaseGripPress();
        _lastNativeClick = null;
    }

    private void TrialKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if ((_rowPress != null || _gripPress != null || _rightItem != null) && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ++_trialGeneration;
            DisarmTrial();
        }
    }

    internal static bool ReachedTrialThreshold(Point from, Point to, double scale, int cx, int cy) =>
        Math.Abs(to.X - from.X) * scale >= Math.Max(1, cx) || Math.Abs(to.Y - from.Y) * scale >= Math.Max(1, cy);

    private async Task RunTrialDragAsync(TrialPress press, int generation)
    {
        string id = Guid.NewGuid().ToString("N");
        FileOleOutcome outcome = new(FileOleSource.Cancel, 0, 0, false);
        NativeFileOleSession? native = null;
        var lifetime = _lifetimeCancellation.Token;
        try
        {
            var items = press.Selection;
            var paths = press.Paths;
            if (_isDisposed || !_isWindowVisible || generation != _trialGeneration || _hostWindowHandle == 0 ||
                _isImportBusy || _isFolderNavigationOperationActive || _isBoxSelecting ||
                _itemRenameTarget is not null || press.Owner != _hostWindowHandle ||
                !string.Equals(press.Folder, ViewModel.CurrentFolderPath, StringComparison.OrdinalIgnoreCase) ||
                _settingsService.Settings.FileWidget.ManagedDragOutAction != SettingsService.ManagedDragOutActionMove ||
                _activeDragSessionId is not null || NativeFileOleSession.Current is not null ||
                !ReferenceEquals(press.View, GetMainItemsView()) ||
                !ReferenceEquals(press.View.ItemFromContainer(press.Container), press.Anchor) ||
                !items.Select(i => i.Path).SequenceEqual(paths, StringComparer.OrdinalIgnoreCase) ||
                items.Any(i => !press.View.Items.Contains(i)) ||
                !FileDragTrial.NormalSelection(paths) ||
                !FileDragSelectionStamp.IsSame(paths, press.Stamp) || TryBlockTransferMutation(items) ||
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
            App.Log($"[DragC] stage=Start session={id} widget={WidgetId} count={paths.Length} allowed={press.Allowed} pressToStartUs={Stopwatch.GetElapsedTime(press.Tick).Ticks / 10} names={string.Join("|", paths.Select(Path.GetFileName))}");
            native = new NativeFileOleSession(id, WidgetId, paths, press.Stamp, press.Allowed);
            outcome = native.RunFromOriginalWindow(_grip, lifetime);
        }
        catch (Exception ex)
        {
            App.Log($"[DragC] stage=Failed session={id} hr=0x{ex.HResult:X8} message={ex}");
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
                App.Log($"[DragC] stage=Ended session={id} live={_activeDragSessionId is not null} registry={ActiveDeskBoxDragRegistry.HasActiveDrag}");
            }
        }
        if (native != null) await native.CompleteTargetAsync(outcome, lifetime);
    }
}
