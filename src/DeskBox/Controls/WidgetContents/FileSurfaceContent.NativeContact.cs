using DeskBox.Platform;
using DeskBox.ViewModels;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using DeskBox.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;
using static DeskBox.Platform.OleDragSourceNativeMethods;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private bool _observeLayout, _checkingRegion;
    private bool _mapFailed;
    private bool _scrollingGestureView;
    private (int x, int y, int w, int h) _gripBounds;
    private readonly record struct NativeCell(int X1, int Y1, int X2, int Y2, FileItemSurface Surface, WidgetItem Item)
    {
        public bool Contains(int x, int y) => x >= X1 && x < X2 && y >= Y1 && y < Y2;
    }
    private readonly List<NativeCell> _nextCells = new(), _currentCells = new();
    private FileItemSurface? _hoveredCell;

    private static Win32Helper.POINT ScreenFromParam(nint l) => new()
    {
        X = unchecked((short)(long)l),
        Y = unchecked((short)((long)l >> 16))
    };

    private bool AcceptsNativeItems => !_isDisposed && !_isImportBusy && !_isBoxSelecting && _rowPress == null &&
        !_isFolderNavigationOperationActive && !IsStackPopoverInteractionActive &&
        _itemRenameTarget == null && !_nativeMouseStarting && _activeDragSessionId == null &&
        NativeFileOleSession.Current == null && _hostWindowHandle != 0 && _isWindowVisible &&
        XamlRoot != null && _settingsService.Settings.FileWidget.ManagedDragOutAction == SettingsService.ManagedDragOutActionMove &&
        Environment.TickCount64 >= _nativeRetryAfter &&
        Win10FileDragPolicy.LocalForm(SurfaceDestination);

    private bool CanBeginAt(Win32Helper.POINT point, bool bind = true)
    {
        if (!_useMouseDrag || !AcceptsNativeItems || _grip == 0 || _gripPress != null || _rightItem != null) return false;
        var client = point;
        if (!Win32Helper.ScreenToClient(_grip, ref client)) return false;
        var view = GetMainItemsView();
        foreach (var cell in _currentCells)
        {
            if (!cell.Contains(client.X, client.Y)) continue;
            var surface = cell.Surface;
            var item = cell.Item;
            if (!ReferenceEquals(surface.DataContext, item) || !surface.IsLoaded ||
                !ReferenceEquals(surface.XamlRoot, XamlRoot) ||
                !TryGetScreenPointInElement(surface.InteractiveBorder, point.X, point.Y, out _) ||
                !TryGetScreenPointInElement(surface, point.X, point.Y, out var local) ||
                (surface.IsListMode && !surface.IsPointWithinListPrimaryContent(local)) ||
                view.ContainerFromItem(item) is not SelectorItem { CanDrag: true } container ||
                !ReferenceEquals(view.ItemFromContainer(container), item) ||
                !ReadyForMouse(item) || !Win10FileDragPolicy.Matches(item.Path, SurfaceDestination) ||
                !TryGetScreenPointInElement(view, point.X, point.Y, out _)) return false;
            // Layout notifications can lag a selection change. Decline the
            // initial hit before taking the mouse, while WinUI can still
            // own this gesture. Never synthesize a second press.
            if (!bind)
            {
                var selected = view.SelectedItems;
                if (selected.Count > Win10FileDragPolicy.SelectionLimit) return false;
                if (selected.Count > 1)
                    foreach (var chosen in selected)
                        if (chosen is not WidgetItem file || !ReadyForMouse(file) ||
                            !Win10FileDragPolicy.Matches(file.Path, SurfaceDestination)) return false;
                return true;
            }
            _gripSurface = surface; _gripItem = item;
            return true;
        }
        return false;
    }

    private void ObserveNativeMouseWindows()
    {
        if (_hostWindowHandle == 0 || !_useMouseDrag ||
            _isDisposed || _observeLayout) return;
        _mapFailed = false;
        _observeLayout = true;
        Root.LayoutUpdated += CheckNativeMouseLayout;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_observeLayout) return;
            try { NativeFileOleSession.PrepareOnOwnerThread(); }
            catch (Exception ex)
            {
                _mapFailed = true;
                HideGestureCells();
                App.Log($"[DragC] stage=PrepareError hr={ex.HResult:X8}");
                return;
            }
            CheckNativeMouseLayout(null, null);
        });
    }

    private void HideGestureCells()
    {
        UpdateNativeHover(null);
        if (_grip != 0 && _currentCells.Count != 0)
        {
            _currentCells.Clear();
            _gripItem = null;
            _gripSurface = null;
            Win32Helper.ShowWindow(_grip, 0);
        }
    }

    private void CheckNativeMouseLayout(object? sender, object? args)
    {
        if (!_observeLayout || _checkingRegion || _mapFailed || _gripPress != null || _rightItem != null) return;
        _checkingRegion = true;
        try
        {
            if (!IsLoaded || _scrollingGestureView || !AcceptsNativeItems)
            {
                if (!_nativeMouseStarting && NativeFileOleSession.Current == null) HideGestureCells();
                return;
            }
            var view = GetMainItemsView();
            if (view.XamlRoot == null || view.ActualWidth < 4 || view.ActualHeight < 4)
            {
                HideGestureCells();
                return;
            }
            double s = view.XamlRoot.RasterizationScale;
            var vr = HostRect(view);
            var x = Win10FileDragPolicy.PixelBoundary(vr.Left, s);
            var y = Win10FileDragPolicy.PixelBoundary(vr.Top, s);
            var w = Win10FileDragPolicy.PixelBoundary(vr.Right, s) - x;
            var h = Win10FileDragPolicy.PixelBoundary(vr.Bottom, s) - y;
            _nextCells.Clear();
            string mappedFolder = SurfaceDestination;
            // Rebuild only from realized, visible elements. No shell or disk
            // calls may run as part of layout, scrolling or hit testing.
            if (w > 0 && h > 0 && _itemSurfaces.Count <= 512)
            {
                foreach (var border in _itemSurfaces)
                {
                    if (!border.IsLoaded || !border.IsHitTestVisible || border.Visibility != Visibility.Visible ||
                        border.DataContext is not WidgetItem item || item is WidgetStackItem ||
                        !Win10FileDragPolicy.Matches(item.Path, mappedFolder) ||
                        border.ActualWidth <= 0 || border.ActualHeight <= 0 ||
                        !ReferenceEquals(border.XamlRoot, view.XamlRoot) ||
                        FileItemSurface.FindOwner(border) is not { } surface ||
                        !ReferenceEquals(surface.DataContext, item) || IsHostedInStackPopover(surface) ||
                        view.ContainerFromItem(item) is not SelectorItem { CanDrag: true, Visibility: Visibility.Visible } container ||
                        !ReferenceEquals(view.ItemFromContainer(container), item)) continue;
                    var r = HostRect(border);
                    r.Intersect(HostRect(container));
                    if (surface.IsListMode)
                    {
                        var primary = surface.NativePrimaryZone();
                        if (primary is { } zone)
                            r.Intersect(surface.TransformToVisual(null).TransformBounds(zone));
                    }
                    if (r.IsEmpty) continue;
                    int left = Math.Max(0, Win10FileDragPolicy.PixelBoundary(r.Left, s) - x);
                    int top = Math.Max(0, Win10FileDragPolicy.PixelBoundary(r.Top, s) - y);
                    int right = Math.Min(w - (int)Math.Ceiling(5 * s), Win10FileDragPolicy.PixelBoundary(r.Right, s) - x);
                    int bottom = Math.Min(h, Win10FileDragPolicy.PixelBoundary(r.Bottom, s) - y);
                    if (right > left && bottom > top)
                        _nextCells.Add(new(left, top, right, bottom, surface, item));
                }
            }
            if (_nextCells.Count > 0) FilterNativeCells(view, mappedFolder);
            if (_nextCells.Count == 0) { HideGestureCells(); return; }
            var bounds = (x, y, w, h);
            if (_grip != 0 && bounds == _gripBounds && _currentCells.SequenceEqual(_nextCells)) return;
            if (_grip == 0)
            {
                _grip = Win32Helper.CreateWindowEx(Win32Helper.WS_EX_LAYERED, "STATIC", "", Win32Helper.WS_CHILD | SS_NOTIFY,
                    x, y, w, h, _hostWindowHandle, 0, 0, 0);
                _gripProc ??= GripSubclass;
                if (_grip == 0 || !Win32Helper.SetWindowSubclass(_grip, _gripProc, 29, 0) ||
                    !Win32Helper.SetLayeredWindowAttributes(_grip, 0, 1, Win32Helper.LWA_ALPHA))
                {
                    _mapFailed = true;
                    CloseNativeMouseGrip();
                    App.Log("[DragC] stage=GripFailed reason=create");
                    return;
                }
            }
            if (!ApplyNativeRegion(_grip, _nextCells)) throw new InvalidOperationException("SetWindowRgn");
            _gripBounds = bounds;
            _currentCells.Clear();
            _currentCells.AddRange(_nextCells);
            bool moved = Win32Helper.SetWindowPos(_grip, Win32Helper.HWND_TOP, x, y, w, h,
                Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_SHOWWINDOW);
            if (!moved) throw new InvalidOperationException("SetWindowPos");
            if (sender == null) App.Log($"[DragC] stage=GripMap mode=Mouse hwnd={_grip:X} items={_currentCells.Count} rect={x},{y},{w},{h}");
        }
        catch (Exception ex)
        {
            _mapFailed = true;
            CloseNativeMouseGrip();
            App.Log($"[DragC] stage=GripFailed reason=layout hr={ex.HResult:X8} message={ex.Message}");
        }
        finally { _checkingRegion = false; _nextCells.Clear(); }
        static Rect HostRect(FrameworkElement basis) => basis.TransformToVisual(null)
            .TransformBounds(new Rect(0, 0, basis.ActualWidth, basis.ActualHeight));
    }

    private static bool ApplyNativeRegion(nint window, List<NativeCell> cells)
    {
        nint region = MonitorAndBackdropInterop.CreateRectRgn(0, 0, 0, 0);
        if (region == 0) return false;
        try
        {
            foreach (var cell in cells)
            {
                nint rect = MonitorAndBackdropInterop.CreateRectRgn(cell.X1, cell.Y1, cell.X2, cell.Y2);
                if (rect == 0) return false;
                try { if (CombineRgn(region, region, rect, RGN_OR) == 0) return false; }
                finally { MonitorAndBackdropInterop.DeleteObject(rect); }
            }
            if (SetWindowRgn(window, region, 1) == 0) return false;
            // A successful SetWindowRgn transfers the region to Windows.
            region = 0;
            return true;
        }
        finally { if (region != 0) MonitorAndBackdropInterop.DeleteObject(region); }
    }

    private void UpdateNativeHover(FileItemSurface? over)
    {
        if (ReferenceEquals(over, _hoveredCell)) return;
        var old = _hoveredCell;
        _hoveredCell = over;
        if (old?.IsLoaded == true) old.SetNativeHover(false);
        if (over != null)
        {
            over.SetNativeHover(true);
            Win32Helper.TryTrackMouseLeave(_grip);
        }
    }

    private void ClearNativeMouseWindows()
    {
        if (_observeLayout) { Root.LayoutUpdated -= CheckNativeMouseLayout; _observeLayout = false; }
        CancelRowGesture();
        _scrollingGestureView = false;
        ResetMouseCandidates();
        CloseNativeMouseGrip();
    }
}
