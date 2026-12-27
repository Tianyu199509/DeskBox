using System.Diagnostics;
using DeskBox.Controls;
using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;
using static DeskBox.Platform.OleDragSourceNativeMethods;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    // A native child owns the complete mouse sequence on visible QA files.
    // WinUI retains the visual, keyboard, blank area, and drop targets.
    private nint _grip;
    private Win32Helper.SubclassProc? _gripProc;
    private WidgetItem? _gripItem;
    private FileItemSurface? _gripSurface;
    private TrialPress? _gripPress;
    private WidgetItem? _lastNativeClick;
    private Point _lastNativePoint;
    private long _lastNativeTime;
    private bool _gripLabel;
    private bool _nativeDouble;

    private bool IsCurrentSurface(Win32Helper.POINT pt) =>
        !_isDisposed && _isWindowVisible && _gripSurface is { } surface &&
        surface.XamlRoot != null && ReferenceEquals(surface.XamlRoot, XamlRoot) &&
        ReferenceEquals(surface.DataContext, _gripItem) &&
        TryGetScreenPointInElement(surface, pt.X, pt.Y, out var local) &&
        (!surface.IsListMode || surface.IsPointWithinListPrimaryContent(local)) &&
        TryGetScreenPointInElement(GetMainItemsView(), pt.X, pt.Y, out _);

    private void ReleaseGripPress()
    {
        var pressed = _gripPress;
        _gripPress = null;
        if (pressed != null && _grip != 0 && GetCapture() == _grip) ReleaseCapture();
        if (pressed != null) _pressedDragAvailability = null;
    }

    private void CloseTrialGrip()
    {
        ReleaseGripPress();
        _gripItem = null;
        _gripSurface = null;
        ReleaseRight();
        _selectionStart = null;
        _lastNativeClick = null;
        var w = _grip; _grip = 0;
        _currentCells.Clear(); UpdateNativeHover(null);
        if (w != 0 && w != _hostWindowHandle && _gripProc != null && Win32Helper.IsWindow(w))
        {
            Win32Helper.RemoveWindowSubclass(w, _gripProc, 29);
            Win32Helper.DestroyWindow(w);
        }
    }

    private WidgetItem? _rightItem;
    private Win32Helper.POINT _rightOrigin;
    private WidgetItem? _selectionStart;
    private bool _ignoreNativeContact;
    private void ReleaseRight()
    {
        var alive = _rightItem != null;
        _rightItem = null;
        if (alive && _grip != 0 && GetCapture() == _grip) ReleaseCapture();
    }

    private nint GripSubclass(nint hwnd, uint message, nuint keys, nint lparam, nuint id, nuint data)
    {
        try
        {
            if (hwnd == _grip)
            {
                switch (message)
                {
                    case Win32Helper.WM_NCHITTEST:
                        return (_trialStarting || NativeFileOleSession.Current != null || _isDisposed) ? HTTRANSPARENT : Win32Helper.HTCLIENT;
                    case WM_POINTERDOWN:
                        _ignoreNativeContact = GetPointerType((uint)(keys & 0xffff), out uint kind) != 0 && kind is not (4 or 5);
                        if (_ignoreNativeContact) DisarmTrial();
                        break;
                    case Win32Helper.WM_RBUTTONDOWN:
                    case WM_RBUTTONDBLCLK:
                        var right = ScreenFromParam(lparam);
                        if (!_ignoreNativeContact && (keys & 17) == 0 && Win32Helper.ClientToScreen(hwnd, ref right) && CanBeginAt(right))
                        {
                            DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "file-item-select", expectTextInput: false);
                            _rightOrigin = right;
                            _rightItem = _gripItem;
                            _lastNativeClick = null;
                            CancelPendingSlowClickRename();
                            SetCapture(hwnd);
                            if (GetCapture() != hwnd) ReleaseRight();
                        }
                        return 0;
                    case WM_RBUTTONUP:
                        var item = _rightItem;
                        var current = ScreenFromParam(lparam);
                        ReleaseRight();
                        if (item != null && ReferenceEquals(_gripItem, item) && AcceptsNativeItems &&
                            Win32Helper.ClientToScreen(hwnd, ref current) && IsCurrentSurface(current) &&
                            !ReachedTrialThreshold(new Point(_rightOrigin.X, _rightOrigin.Y), new Point(current.X, current.Y),
                                1, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG), Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG)))
                        {
                            EnsureSurfaceKeyboardFocusIfUnfocused(GetMainItemsView());
                            App.Log("[DragC] stage=GripMenu");
                            ShowItemContextMenuForSelection(GetMainItemsView(), item,
                                target => TryGetScreenPointInElement(target, current.X, current.Y, out var pos) ? pos : new Point());
                        }
                        return 0;
                    case Win32Helper.WM_LBUTTONDOWN:
                    case WM_LBUTTONDBLCLK:
                        if (_gripPress != null) DisarmTrial();
                        var start = ScreenFromParam(lparam);
                        if (!_ignoreNativeContact && (keys & 18) == 0 && Win32Helper.ClientToScreen(hwnd, ref start) && CanBeginAt(start))
                        {
                            GripDown(hwnd, message == WM_LBUTTONDBLCLK, start, (keys & 8) != 0, (keys & 4) != 0);
                        }
                        return 0;
                    case Win32Helper.WM_MOUSEMOVE:
                        if (_gripPress is { } press && !press.Awaiting) GripMove(press, keys);
                        else if (_gripPress == null && _rightItem == null && !_trialStarting)
                        {
                            var cursor = ScreenFromParam(lparam);
                            FileItemSurface? hovered = null;
                            foreach (var cell in _currentCells)
                                if (cell.Contains(cursor.X, cursor.Y)) { hovered = cell.Surface; break; }
                            UpdateNativeHover(hovered);
                        }
                        break;
                    case Win32Helper.WM_MOUSELEAVE:
                        UpdateNativeHover(null);
                        break;
                    case WM_LBUTTONUP:
                        var end = ScreenFromParam(lparam);
                        if (Win32Helper.ClientToScreen(hwnd, ref end)) GripUp(end);
                        else ReleaseGripPress();
                        return 0;
                    case WM_CAPTURECHANGED:
                    case WM_CANCELMODE:
                        ReleaseRight();
                        ReleaseGripPress();
                        break;
                    case Win32Helper.WM_NCDESTROY:
                        _grip = 0; _gripItem = null; _gripPress = null; _gripSurface = null; _rightItem = null; _currentCells.Clear();
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            ReleaseRight(); ReleaseGripPress();
            if (hwnd == _grip && GetCapture() == hwnd) ReleaseCapture();
            App.Log($"[DragC] stage=GripError hr={ex.HResult:X8} message={ex.Message}");
        }
        return Win32Helper.DefSubclassProc(hwnd, message, keys, lparam);
    }

    private void ApplyNativeClickSelection(Microsoft.UI.Xaml.Controls.ListViewBase view, WidgetItem item,
        SelectorItem container, bool control, bool shift)
    {
        var selected = view.SelectedItems;
        int origin = _selectionStart == null || !selected.Contains(_selectionStart) ? -1 : view.Items.IndexOf(_selectionStart);
        int clicked = view.Items.IndexOf(item);
        if (clicked < 0) return;
        if (origin < 0 && view.SelectedIndex >= 0) origin = view.SelectedIndex;
        if (shift && origin >= 0)
        {
            if (!control) selected.Clear();
            for (int i = Math.Min(origin, clicked); i <= Math.Max(origin, clicked); i++)
                if (!selected.Contains(view.Items[i])) selected.Add(view.Items[i]);
        }
        else
        {
            _selectionStart = item;
            if (control)
            {
                if (selected.Contains(item)) selected.Remove(item);
                else selected.Add(item);
            }
            else if (selected.Count != 1 || !selected.Contains(item))
            {
                if (selected.Count != 0) selected.Clear();
                selected.Add(item);
            }
        }
        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "file-item-select", expectTextInput: false);
        container.Focus(FocusState.Pointer);
        EnsureSurfaceKeyboardFocusIfUnfocused(view);
    }

    private void GripDown(nint hwnd, bool dbl, Win32Helper.POINT pt, bool control, bool shift)
    {
        if (_gripItem is not { } item || _trialStarting || _gripPress != null || _isDisposed ||
           NativeFileOleSession.Current is not null || _isImportBusy || _itemRenameTarget != null ||
           !IsCurrentSurface(pt)) return;
        var view = GetMainItemsView();
        if (view.ContainerFromItem(item) is not SelectorItem container ||
            !ReferenceEquals(view.ItemFromContainer(container), item)) return;
        long tick = Stopwatch.GetTimestamp();
        var snapshot = view.SelectedItems.OfType<WidgetItem>().ToArray();
        WidgetItem[] items = ResolvePendingPointerDragItemsOnPress(item, snapshot, shift, control);
        if (items.Length == 0) items = [item];
        string[] paths = items.Select(v => v.Path).ToArray();
        if (!FileDragTrial.Eligible(_settingsService.Settings.FileWidget.ManagedDragOutAction, IsCurrentProcessElevatedCached(),
            !_ignoreNativeContact, IsStackPopoverInteractionActive, !AcceptsNativeItems,
            items.Any(x => x is WidgetStackItem), _itemRenameTarget != null,
            FileDragTrial.AllowedPaths(DeskBoxDataPathService.Current.RootPath, paths))) return;
        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "file-item-select", expectTextInput: false);
        ++_trialGeneration;
        _lastItemPointerPressTick64 = Environment.TickCount64;
        CancelPendingSlowClickRename();
        CancelPendingNameExpansion();
        _gripLabel = _gripSurface!.IsListMode || TryGetScreenPointInElement(_gripSurface.ItemNameText, pt.X, pt.Y, out _);
        _nativeDouble = !control && !shift && ReferenceEquals(item, _lastNativeClick) &&
            (dbl || Environment.TickCount64 - _lastNativeTime <= Win32Helper.GetDoubleClickTime() &&
                Math.Abs(pt.X - _lastNativePoint.X) <= Win32Helper.GetSystemMetrics(36) / 2 &&
                Math.Abs(pt.Y - _lastNativePoint.Y) <= Win32Helper.GetSystemMetrics(37) / 2);
        _lastNativeClick = null;
        SetCapture(hwnd);
        if (GetCapture() != hwnd) return;
        string? stamp = null;
        try
        {
            // A failed preflight must not turn a click into a broken drag or
            // let a replacement at the same path take over an old gesture.
            if (FileDragTrial.NormalSelection(paths))
            {
                StartPressedDragAvailabilityCheck(items);
                stamp = FileDragSelectionStamp.Capture(paths);
            }
        }
        catch (Exception ex) { App.Log($"[DragC] stage=PreflightFailed hr={ex.HResult:X8}"); }
        if (GetCapture() != hwnd || _isDisposed || hwnd != _grip)
        {
            _pressedDragAvailability = null;
            return;
        }
        _gripPress = new TrialPress(new Point(pt.X, pt.Y), item, items, paths, view, container,
            ViewModel.CurrentFolderPath, _hostWindowHandle, tick, stamp, control, shift);
        App.Log($"[DragC] stage=Pressed widget={WidgetId} point=mouse grip=1 selected={items.Length} name={Path.GetFileName(item.Path)} ctrl={control} shift={shift} prepUs={Stopwatch.GetElapsedTime(tick).Ticks / 10} down={Win32Helper.IsPrimaryMouseButtonDown()}");
    }

    private async void GripUp(Win32Helper.POINT pt)
    {
        try
        {
            var press = _gripPress;
            ReleaseGripPress();
            if (press == null || press.Awaiting || !AcceptsNativeItems ||
                press.Owner != _hostWindowHandle || !ReferenceEquals(press.View, GetMainItemsView()) ||
                !press.Paths.Contains(press.Anchor.Path, StringComparer.OrdinalIgnoreCase) ||
                !IsCurrentSurface(pt) || !ReferenceEquals(press.View.ItemFromContainer(press.Container), press.Anchor) ||
                ReachedTrialThreshold(press.Down, new Point(pt.X, pt.Y), 1, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG), Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG))) return;
            var item = press.Anchor;
            _lastItemPressOnLabel = _gripLabel;
            bool open = _settingsService.Settings.FileWidget.DoubleClickToOpen ? _nativeDouble : !_nativeDouble;
            if (press.Control || press.Shift) open = false;
            if (_nativeDouble)
            {
                _lastDoubleTapTick = Environment.TickCount64;
                CancelPendingSlowClickRename();
                HideAllNameExpansions();
            }
            else
            {
                _lastNativeClick = press.Control || press.Shift ? null : item;
                _lastNativePoint = press.Down;
                _lastNativeTime = Environment.TickCount64;
                TryStartSlowClickRename(press.View, item, press.Control || press.Shift);
            }
            ApplyNativeClickSelection(press.View, item, press.Container, press.Control, press.Shift);
            App.Log($"[DragC] stage=GripClick open={open} dbl={_nativeDouble} label={_gripLabel}");
            if (open) await ActivateItemAsync(item);
        }
        catch (Exception ex) { App.Log($"[DragC] stage=GripError message={ex.Message}"); }
    }

    private async void GripMove(TrialPress press, nuint keys)
    {
        if ((keys & 1) == 0 || (keys & 18) != 0 || Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape))
        {
            DisarmTrial();
            return;
        }
        if (!Win32Helper.GetCursorPos(out var pt) ||
            !ReachedTrialThreshold(press.Down, new Point(pt.X, pt.Y), 1, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG), Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG))) return;
        int gen = _trialGeneration;
        press.Awaiting = true;
        press.Allowed = FileDragTrial.AllowedEffects(press.Control || (keys & 8) != 0 || Win32Helper.IsKeyPressed(VirtualKey.Control));
        try
        {
            var owner = _grip;
            var ok = press.Stamp != null && await TakeDragAvailability(press.Paths).WaitAsync(_lifetimeCancellation.Token);
            if (!ok || !ReferenceEquals(_gripPress, press) || GetCapture() != owner ||
                !FileDragTrial.CanResume(gen, _trialGeneration, press.Owner, _hostWindowHandle, press.Folder,
                ViewModel.CurrentFolderPath, _isDisposed, Win32Helper.IsPrimaryMouseButtonDown(), Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape)))
            {
                App.Log($"[DragC] stage=PreflightStopped available={ok} down={Win32Helper.IsPrimaryMouseButtonDown()} live={ReferenceEquals(_gripPress, press)}");
                return;
            }
            _trialStarting = true;
            try
            {
                ReleaseGripPress();
                UpdateNativeHover(null);
                _pendingPointerDragItems = [];
                await RunTrialDragAsync(press, gen);
            }
            finally { _trialStarting = false; CheckTrialLayout(null, null); }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception ex) { App.Log($"[DragC] stage=GripError message={ex.Message}"); }
        finally
        {
            if (ReferenceEquals(_gripPress, press)) ReleaseGripPress();
        }
    }
}
