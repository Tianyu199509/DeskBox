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
    // A native child owns the complete mouse sequence on eligible visible file cells.
    // WinUI retains the visual, keyboard, blank area, and drop targets.
    private nint _grip;
    private Win32Helper.SubclassProc? _gripProc;
    private WidgetItem? _gripItem;
    private FileItemSurface? _gripSurface;
    private MouseDragPress? _gripPress;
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

    private void CloseNativeMouseGrip()
    {
        ResetContact();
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
    private bool _mousePointer;
    private uint _contactId;

    private bool AllowGripPress()
    {
        // Read at the start of this window message, before any nested
        // dispatch can change GetCurrentInputMessageSource.
        uint device = GetCurrentInputMessageSource(out var input) != 0 ? input.DeviceType : 0;
        nuint extra = GetMessageExtraInfo();
        int digitizer = Win32Helper.GetSystemMetrics(94);
        bool allowed = Win10FileDragPolicy.IsMousePress(device, extra, digitizer, _mousePointer);
        _mousePointer = false;
        _ignoreNativeContact = !allowed;
        if (!allowed) App.LogVerbose($"[DragC] stage=ContactIgnored device={device} digitizer=0x{digitizer:X}");
        if (!allowed)
        {
            DisarmNativeMouse();
            ReleaseRight();
            if (device == 0) RetryViaPlatform();
        }
        return allowed;
    }

    private void ResetContact()
    {
        _ignoreNativeContact = false;
        _mousePointer = false;
        _contactId = 0;
    }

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
                    case Win32Helper.WM_SETCURSOR:
                        // The Win10 child HWND owns its client cursor, bypassing WinUI.
                        if ((nint)keys == hwnd && (ushort)lparam == Win32Helper.HTCLIENT &&
                            AcceptsNativeItems && FileItemPointerFeedback.ShowsOpenCursor(
                                ViewModel.OpensFilesWithSingleClick, !_checkingRegion && !_scrollingGestureView,
                                Win32Helper.IsKeyPressed(VirtualKey.Control) || Win32Helper.IsKeyPressed(VirtualKey.Shift),
                                _gripPress != null || _rightItem != null || _ignoreNativeContact) &&
                            TryShowOpenCursor()) return 1;
                        break;
                    case Win32Helper.WM_NCHITTEST:
                        if (_nativeMouseStarting || NativeFileOleSession.Current != null || _isDisposed ||
                            (!_checkingRegion && _gripPress == null && _rightItem == null &&
                                (_scrollingGestureView || !AcceptsNativeItems || Win32Helper.IsAsyncKeyPressed(VirtualKey.Menu))) ||
                            Win10FileDragPolicy.IsPromotedContact(GetMessageExtraInfo()) ||
                            (GetCurrentInputMessageSource(out var source) != 0 && source.DeviceType is 4 or 8))
                            return HTTRANSPARENT;
                        if (!_checkingRegion && _gripPress == null && _rightItem == null &&
                            !CanBeginAt(ScreenFromParam(lparam), bind: false))
                            return HTTRANSPARENT;
                        return Win32Helper.HTCLIENT;
                    case WM_POINTERDOWN:
                        _contactId = (uint)(keys & 0xffff);
                        _mousePointer = GetPointerType(_contactId, out uint kind) != 0 && kind is 4 or 5;
                        _ignoreNativeContact = !_mousePointer;
                        if (_ignoreNativeContact)
                        {
                            DisarmNativeMouse();
                            ReleaseRight();
                        }
                        break;
                    case WM_POINTERUP:
                    case WM_POINTERCAPTURECHANGED:
                        if (_contactId == (uint)(keys & 0xffff)) ResetContact();
                        break;
                    case Win32Helper.WM_RBUTTONDOWN:
                    case WM_RBUTTONDBLCLK:
                        if (!AllowGripPress()) return 0;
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
                            !ReachedMouseDragThreshold(new Point(_rightOrigin.X, _rightOrigin.Y), new Point(current.X, current.Y),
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
                        if (!AllowGripPress()) return 0;
                        if (_gripPress != null) DisarmNativeMouse();
                        var start = ScreenFromParam(lparam);
                        if (!_ignoreNativeContact && (keys & 18) == 0 && Win32Helper.ClientToScreen(hwnd, ref start) && CanBeginAt(start))
                        {
                            GripDown(hwnd, message == WM_LBUTTONDBLCLK, start, (keys & 8) != 0, (keys & 4) != 0);
                        }
                        return 0;
                    case Win32Helper.WM_MOUSEMOVE:
                        if (_gripPress is { } press && !press.Awaiting)
                        {
                            if (Win10FileDragPolicy.IsPromotedContact(GetMessageExtraInfo()) ||
                                (GetCurrentInputMessageSource(out var motion) != 0 && motion.DeviceType is 4 or 8))
                                DisarmNativeMouse();
                            else GripMove(press, keys);
                        }
                        else if (_gripPress == null && _rightItem == null && !_nativeMouseStarting)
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
                        ResetContact();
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
            RetryViaPlatform();
            App.Log($"[DragC] stage=GripError hr={ex.HResult:X8}");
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
        if (_gripItem is not { } item || _nativeMouseStarting || _gripPress != null || _isDisposed ||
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
        if (!Win10FileDragPolicy.Eligible(_settingsService.Settings.FileWidget.ManagedDragOutAction, IsCurrentProcessElevatedCached(),
            !_ignoreNativeContact, IsStackPopoverInteractionActive, !AcceptsNativeItems,
            items.Any(x => x is WidgetStackItem), _itemRenameTarget != null,
            Win10FileDragPolicy.SameFolder(SurfaceDestination, paths))) return;
        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "file-item-select", expectTextInput: false);
        ++_nativeMouseGeneration;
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
        if (GetCapture() != hwnd)
        {
            RetryViaPlatform(notify: true);
            return;
        }
        FileDragSelectionStamp? stamp = null;
        try
        {
            // A failed preflight must not turn a click into a broken drag or
            // let a replacement at the same path take over an old gesture.
            if (items.All(ReadyForMouse) && Win10FileDragPolicy.SameFolder(SurfaceDestination, paths))
            {
                // Freeze the exact entries that made this cell eligible. Do not
                // open hundreds of paths on every click or trust a refreshed name.
                stamp = FileDragSelectionStamp.Capture(paths,
                    i => _mouseCandidates.GetValueOrDefault(new DragCandidate(items[i])));
            }
        }
        catch (Exception ex) { App.Log($"[DragC] stage=PreflightFailed hr={ex.HResult:X8}"); }
        if (GetCapture() != hwnd || _isDisposed || hwnd != _grip)
        {
            _pressedDragAvailability = null;
            return;
        }
        _gripPress = new MouseDragPress(new Point(pt.X, pt.Y), item, items, paths, view, container,
            ViewModel.CurrentFolderPath, _hostWindowHandle, tick, stamp, control, shift)
        {
            Artwork = stamp != null ? BeginIconCapture(item, items) : null
        };
        App.Log($"[DragC] stage=Pressed widget={WidgetId} point=mouse grip=1 selected={items.Length} ctrl={control} shift={shift} prepUs={Stopwatch.GetElapsedTime(tick).Ticks / 10} down={Win32Helper.IsPrimaryMouseButtonDown()}");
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
                ReachedMouseDragThreshold(press.Down, new Point(pt.X, pt.Y), 1, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG), Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG))) return;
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

    private async void GripMove(MouseDragPress press, nuint keys)
    {
        if ((keys & 1) == 0 || (keys & 18) != 0 || Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape))
        {
            DisarmNativeMouse();
            return;
        }
        if (!Win32Helper.GetCursorPos(out var pt) ||
            !ReachedMouseDragThreshold(press.Down, new Point(pt.X, pt.Y), 1, Win32Helper.GetSystemMetrics(Win32Helper.SM_CXDRAG), Win32Helper.GetSystemMetrics(Win32Helper.SM_CYDRAG))) return;
        int gen = _nativeMouseGeneration;
        press.Awaiting = true;
        press.Allowed = Win10FileDragPolicy.AllowedEffects(press.Control || (keys & 8) != 0 || Win32Helper.IsKeyPressed(VirtualKey.Control));
        try
        {
            var owner = _grip;
            string folder = SurfaceDestination;
            var token = _lifetimeCancellation.Token;
            var ok = press.Stamp != null && await Task.Run(() =>
                Win10FileDragPolicy.NormalSelection(press.Paths, folder) &&
                FileDragSelectionStamp.IsSame(press.Paths, press.Stamp), token)
                .WaitAsync(TimeSpan.FromSeconds(3), token);
            if (!ok && ReferenceEquals(_gripPress, press)) RejectNativePress();
            if (ok && press.Artwork != null)
                await press.Artwork.GiveFirstFrameAsync(_lifetimeCancellation.Token);
            if (!ok || !ReferenceEquals(_gripPress, press) || GetCapture() != owner ||
                !Win10FileDragPolicy.CanResume(gen, _nativeMouseGeneration, press.Owner, _hostWindowHandle, press.Folder,
                ViewModel.CurrentFolderPath, _isDisposed, Win32Helper.IsPrimaryMouseButtonDown(), Win32Helper.IsAsyncKeyPressed(VirtualKey.Escape)))
            {
                App.Log($"[DragC] stage=PreflightStopped available={ok} down={Win32Helper.IsPrimaryMouseButtonDown()} live={ReferenceEquals(_gripPress, press)}");
                return;
            }
            _nativeMouseStarting = true;
            try
            {
                ReleaseGripPress();
                UpdateNativeHover(null);
                _pendingPointerDragItems = [];
                await RunNativeMouseDragAsync(press, gen);
            }
            finally { _nativeMouseStarting = false; CheckNativeMouseLayout(null, null); }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_gripPress, press)) RejectNativePress();
            App.Log($"[DragC] stage=GripError hr={ex.HResult:X8}");
        }
        finally
        {
            if (ReferenceEquals(_gripPress, press)) ReleaseGripPress();
        }
    }
}
