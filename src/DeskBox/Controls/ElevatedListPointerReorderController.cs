using DeskBox.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Controls;

/// <summary>
/// Pure pointer-driven vertical list reorder fallback for elevated / UAC-disabled
/// sessions where WinUI 3's <c>StartDragAsync</c> pipeline is unavailable
/// (<c>CanDragItems = false</c>). Preserves single-click, double-tap, interactive
/// row buttons, blank-area marquee selection, and non-activating desktop-pinned hosts.
/// </summary>
internal sealed class ElevatedListPointerReorderController<TItem> : IDisposable
    where TItem : class
{
    private const double DragThresholdDip = 6.0;
    private const double DragThresholdSquared = DragThresholdDip * DragThresholdDip;
    private const double EdgeScrollZoneHeight = 28.0;
    private const double MaxAutoScrollStepPerTick = 11.0;
    private const double HorizontalCancelMargin = 56.0;
    private const double DraggedRowOpacity = 0.58;

    private readonly ListViewBase _listView;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly string _rowRootBorderName;
    private readonly Func<bool> _canStartReorder;
    private readonly Func<TItem, bool>? _canReorderItem;
    private readonly Func<object?, bool> _isInteractiveSource;
    private readonly Func<TItem, string> _getItemId;
    private readonly Func<TItem, string?>? _getReorderGroupKey;
    private readonly Func<TItem, TItem, bool> _canReorderTogether;
    private readonly Action<Border, bool, bool> _applyDropVisual;
    private readonly Action _clearDropVisual;
    private readonly Action<TItem>? _onDragStarted;
    private readonly Action? _onDragEnded;
    private readonly Func<TItem, TItem, bool, Task> _commitReorderAsync;

    private readonly PointerEventHandler _pointerPressedHandler;
    private readonly PointerEventHandler _pointerMovedHandler;
    private readonly PointerEventHandler _pointerReleasedHandler;
    private readonly PointerEventHandler _pointerCanceledHandler;
    private readonly PointerEventHandler _pointerCaptureLostHandler;

    private DispatcherQueueTimer? _autoScrollTimer;
    private ScrollViewer? _scrollViewer;
    private TItem? _pressedItem;
    private Border? _pressedBorder;
    private Pointer? _capturedPointer;
    private string? _activeDraggedItemId;
    private TItem? _currentTargetItem;
    private bool _currentInsertAfter;
    private bool _hasValidTarget;
    private uint _pointerId;
    private Point _startPointInList;
    private double _lastPointerX;
    private double _lastPointerY;
    private double _autoScrollDeltaPerTick;
    private long _suppressClickUntilTick64;
    private bool _hasPendingPress;
    private bool _isDragging;
    private bool _hasPointerCapture;
    private bool _isTransferringCapture;
    private bool _disposed;

    public ElevatedListPointerReorderController(
        ListViewBase listView,
        DispatcherQueue dispatcherQueue,
        string rowRootBorderName,
        Func<bool> canStartReorder,
        Func<object?, bool> isInteractiveSource,
        Func<TItem, string> getItemId,
        Func<TItem, TItem, bool> canReorderTogether,
        Action<Border, bool, bool> applyDropVisual,
        Action clearDropVisual,
        Func<TItem, TItem, bool, Task> commitReorderAsync,
        Action<TItem>? onDragStarted = null,
        Action? onDragEnded = null,
        Func<TItem, bool>? canReorderItem = null,
        Func<TItem, string?>? getReorderGroupKey = null)
    {
        ArgumentNullException.ThrowIfNull(listView);
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowRootBorderName);
        ArgumentNullException.ThrowIfNull(canStartReorder);
        ArgumentNullException.ThrowIfNull(isInteractiveSource);
        ArgumentNullException.ThrowIfNull(getItemId);
        ArgumentNullException.ThrowIfNull(canReorderTogether);
        ArgumentNullException.ThrowIfNull(applyDropVisual);
        ArgumentNullException.ThrowIfNull(clearDropVisual);
        ArgumentNullException.ThrowIfNull(commitReorderAsync);

        _listView = listView;
        _dispatcherQueue = dispatcherQueue;
        _rowRootBorderName = rowRootBorderName;
        _canStartReorder = canStartReorder;
        _canReorderItem = canReorderItem;
        _isInteractiveSource = isInteractiveSource;
        _getItemId = getItemId;
        _getReorderGroupKey = getReorderGroupKey;
        _canReorderTogether = canReorderTogether;
        _applyDropVisual = applyDropVisual;
        _clearDropVisual = clearDropVisual;
        _commitReorderAsync = commitReorderAsync;
        _onDragStarted = onDragStarted;
        _onDragEnded = onDragEnded;

        _pointerPressedHandler = new PointerEventHandler(OnPointerPressed);
        _pointerMovedHandler = new PointerEventHandler(OnPointerMoved);
        _pointerReleasedHandler = new PointerEventHandler(OnPointerReleased);
        _pointerCanceledHandler = new PointerEventHandler(OnPointerCanceled);
        _pointerCaptureLostHandler = new PointerEventHandler(OnPointerCaptureLost);

        _listView.AddHandler(UIElement.PointerPressedEvent, _pointerPressedHandler, handledEventsToo: true);
        _listView.AddHandler(UIElement.PointerMovedEvent, _pointerMovedHandler, handledEventsToo: true);
        _listView.AddHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler, handledEventsToo: true);
        _listView.AddHandler(UIElement.PointerCanceledEvent, _pointerCanceledHandler, handledEventsToo: true);
        _listView.AddHandler(UIElement.PointerCaptureLostEvent, _pointerCaptureLostHandler, handledEventsToo: true);
    }

    public bool IsDragging => _isDragging;

    public string? ActiveDraggedItemId => _activeDraggedItemId;

    public bool ShouldSuppressItemClick() =>
        _isDragging || Environment.TickCount64 < _suppressClickUntilTick64;

    public void ApplyRealizedRowOpacity(Border border, TItem? item)
    {
        if (border is null)
        {
            return;
        }

        bool isDraggedRow = _isDragging &&
            item is not null &&
            !string.IsNullOrEmpty(_activeDraggedItemId) &&
            string.Equals(_getItemId(item), _activeDraggedItemId, StringComparison.Ordinal);
        border.Opacity = isDraggedRow ? DraggedRowOpacity : 1.0;
    }

    public bool CancelActiveDrag()
    {
        bool wasDragging = _isDragging;
        if (!_hasPendingPress && !_isDragging)
        {
            return false;
        }

        if (wasDragging)
        {
            _suppressClickUntilTick64 = Environment.TickCount64 + 220;
        }

        CompleteOrCancelState(releaseCapture: true, notifyEnded: wasDragging);
        return wasDragging;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_hasPendingPress && !_isDragging)
        {
            CompleteOrCancelState(releaseCapture: false, notifyEnded: false);
        }

        if (_isDragging || !_canStartReorder())
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(_listView);
        PointerPointProperties props = point.Properties;
        if (!props.IsLeftButtonPressed ||
            props.IsRightButtonPressed ||
            props.IsMiddleButtonPressed)
        {
            return;
        }

        if (Win32Helper.IsKeyPressed(VirtualKey.Control) ||
            Win32Helper.IsKeyPressed(VirtualKey.Shift) ||
            Win32Helper.IsKeyPressed(VirtualKey.Menu))
        {
            return;
        }

        if (IsScrollChromeSource(e.OriginalSource) || _isInteractiveSource(e.OriginalSource))
        {
            return;
        }

        Border? rowBorder = FindAncestorRowBorder(e.OriginalSource as DependencyObject);
        if (rowBorder?.DataContext is not TItem item ||
            (_canReorderItem is not null && !_canReorderItem(item)))
        {
            return;
        }

        _pressedItem = item;
        _pressedBorder = rowBorder;
        _pointerId = e.Pointer.PointerId;
        _startPointInList = point.Position;
        _lastPointerX = point.Position.X;
        _lastPointerY = point.Position.Y;
        _hasPendingPress = true;
        _isDragging = false;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_hasPendingPress || e.Pointer.PointerId != _pointerId)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(_listView);
        if (!point.Properties.IsLeftButtonPressed)
        {
            CancelActiveDrag();
            return;
        }

        _lastPointerX = point.Position.X;
        _lastPointerY = point.Position.Y;

        if (!_isDragging)
        {
            if (!_canStartReorder() ||
                _pressedItem is null ||
                !_listView.Items.Contains(_pressedItem) ||
                (_canReorderItem is not null && !_canReorderItem(_pressedItem)))
            {
                CompleteOrCancelState(releaseCapture: false, notifyEnded: false);
                return;
            }

            double dx = point.Position.X - _startPointInList.X;
            double dy = point.Position.Y - _startPointInList.Y;
            if ((dx * dx) + (dy * dy) < DragThresholdSquared)
            {
                return;
            }

            _isDragging = true;
            _activeDraggedItemId = _getItemId(_pressedItem);
            _suppressClickUntilTick64 = Environment.TickCount64 + 350;
            _onDragStarted?.Invoke(_pressedItem);
            RefreshRealizedDraggedRowOpacities();
            _capturedPointer = e.Pointer;
            _isTransferringCapture = true;
            try
            {
                if (_listView.ContainerFromItem(_pressedItem) is UIElement itemContainer)
                {
                    try
                    {
                        itemContainer.ReleasePointerCapture(e.Pointer);
                    }
                    catch
                    {
                    }
                }

                _hasPointerCapture = _listView.CapturePointer(e.Pointer);
            }
            finally
            {
                _isTransferringCapture = false;
            }
        }

        e.Handled = true;
        _suppressClickUntilTick64 = Environment.TickCount64 + 350;
        UpdateAutoScroll(point.Position.Y);
        UpdateDropTarget(point.Position);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_hasPendingPress || e.Pointer.PointerId != _pointerId)
        {
            return;
        }

        if (!_isDragging)
        {
            CompleteOrCancelState(releaseCapture: false, notifyEnded: false);
            return;
        }

        e.Handled = true;
        Point releasePoint = e.GetCurrentPoint(_listView).Position;
        UpdateDropTarget(releasePoint);

        TItem? draggedItem = _pressedItem;
        TItem? targetItem = _hasValidTarget ? _currentTargetItem : null;
        bool insertAfter = _currentInsertAfter;

        _suppressClickUntilTick64 = Environment.TickCount64 + 280;
        CompleteOrCancelState(releaseCapture: true, notifyEnded: true);

        if (draggedItem is not null && targetItem is not null)
        {
            _ = CommitReorderSafeAsync(draggedItem, targetItem, insertAfter);
        }
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_hasPendingPress && e.Pointer.PointerId == _pointerId)
        {
            CancelActiveDrag();
        }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isTransferringCapture || !_hasPendingPress || e.Pointer.PointerId != _pointerId)
        {
            return;
        }

        if (_isDragging &&
            !ReferenceEquals(e.OriginalSource, _listView) &&
            Win32Helper.IsAnyMouseButtonDown())
        {
            _isTransferringCapture = true;
            try
            {
                _hasPointerCapture = _listView.CapturePointer(e.Pointer);
            }
            catch
            {
                _hasPointerCapture = false;
            }
            finally
            {
                _isTransferringCapture = false;
            }

            return;
        }

        CancelActiveDrag();
    }

    private async Task CommitReorderSafeAsync(TItem draggedItem, TItem targetItem, bool insertAfter)
    {
        try
        {
            await _commitReorderAsync(draggedItem, targetItem, insertAfter);
        }
        catch (Exception ex)
        {
            App.Log($"[ElevatedPointerReorder] Commit failed: {ex.Message}");
        }
    }

    private void UpdateDropTarget(Point positionInList)
    {
        if (_pressedItem is null ||
            positionInList.X < -HorizontalCancelMargin ||
            positionInList.X > _listView.ActualWidth + HorizontalCancelMargin)
        {
            _currentTargetItem = null;
            _hasValidTarget = false;
            _clearDropVisual();
            return;
        }

        TItem dragged = _pressedItem;
        if (ListReorderGeometry.TryResolveRealizedListTarget(
                _listView,
                _rowRootBorderName,
                positionInList.Y,
                candidate => _canReorderTogether(dragged, candidate),
                out Border? targetBorder,
                out TItem? targetItem,
                out bool insertAfter,
                _getReorderGroupKey) &&
            targetBorder is not null &&
            targetItem is not null)
        {
            _currentTargetItem = targetItem;
            _currentInsertAfter = insertAfter;
            _hasValidTarget = true;
            _applyDropVisual(targetBorder, true, insertAfter);
            return;
        }

        _currentTargetItem = null;
        _hasValidTarget = false;
        _clearDropVisual();
    }

    private void UpdateAutoScroll(double pointerY)
    {
        _scrollViewer ??= ListReorderGeometry.FindVisualChild<ScrollViewer>(_listView);
        if (_scrollViewer is null ||
            _scrollViewer.ScrollableHeight <= 0 ||
            !double.IsFinite(_listView.ActualHeight) ||
            _listView.ActualHeight <= 0)
        {
            StopAutoScroll();
            return;
        }

        if (pointerY < EdgeScrollZoneHeight && _scrollViewer.VerticalOffset > 0)
        {
            double ratio = Math.Clamp((EdgeScrollZoneHeight - pointerY) / EdgeScrollZoneHeight, 0.15, 1.5);
            _autoScrollDeltaPerTick = -MaxAutoScrollStepPerTick * ratio;
            EnsureAutoScrollTimerRunning();
            return;
        }

        double bottomThreshold = _listView.ActualHeight - EdgeScrollZoneHeight;
        if (pointerY > bottomThreshold && _scrollViewer.VerticalOffset < _scrollViewer.ScrollableHeight)
        {
            double ratio = Math.Clamp((pointerY - bottomThreshold) / EdgeScrollZoneHeight, 0.15, 1.5);
            _autoScrollDeltaPerTick = MaxAutoScrollStepPerTick * ratio;
            EnsureAutoScrollTimerRunning();
            return;
        }

        StopAutoScroll();
    }

    private void EnsureAutoScrollTimerRunning()
    {
        if (_autoScrollTimer is null)
        {
            _autoScrollTimer = _dispatcherQueue.CreateTimer();
            _autoScrollTimer.Interval = TimeSpan.FromMilliseconds(16);
            _autoScrollTimer.IsRepeating = true;
            _autoScrollTimer.Tick += AutoScrollTimer_Tick;
        }

        if (!_autoScrollTimer.IsRunning)
        {
            _autoScrollTimer.Start();
        }
    }

    private void StopAutoScroll()
    {
        _autoScrollDeltaPerTick = 0;
        _autoScrollTimer?.Stop();
    }

    private void AutoScrollTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !_isDragging || _scrollViewer is null || _autoScrollDeltaPerTick == 0)
        {
            StopAutoScroll();
            return;
        }

        if (!Win32Helper.IsAnyMouseButtonDown())
        {
            CancelActiveDrag();
            return;
        }

        if (_pressedItem is null || !_listView.Items.Contains(_pressedItem))
        {
            CancelActiveDrag();
            return;
        }

        double nextOffset = Math.Clamp(
            _scrollViewer.VerticalOffset + _autoScrollDeltaPerTick,
            0,
            _scrollViewer.ScrollableHeight);
        if (Math.Abs(nextOffset - _scrollViewer.VerticalOffset) < 0.1)
        {
            StopAutoScroll();
            return;
        }

        _scrollViewer.ChangeView(null, nextOffset, null, disableAnimation: true);
        RefreshRealizedDraggedRowOpacities();
        UpdateDropTarget(new Point(_lastPointerX, _lastPointerY));
    }

    private void RefreshRealizedDraggedRowOpacities()
    {
        foreach (object? rawItem in _listView.Items)
        {
            if (_listView.ContainerFromItem(rawItem) is not DependencyObject container)
            {
                continue;
            }

            Border? border = container as Border ??
                ListReorderGeometry.FindVisualChildByName<Border>(container, _rowRootBorderName);
            if (border is not null)
            {
                ApplyRealizedRowOpacity(border, rawItem as TItem);
            }
        }
    }

    private void CompleteOrCancelState(bool releaseCapture, bool notifyEnded)
    {
        StopAutoScroll();
        Pointer? pointerToRelease = releaseCapture && _hasPointerCapture ? _capturedPointer : null;

        _hasPendingPress = false;
        _isDragging = false;
        _hasPointerCapture = false;
        _capturedPointer = null;
        _pressedItem = null;
        _pressedBorder = null;
        _activeDraggedItemId = null;
        _currentTargetItem = null;
        _hasValidTarget = false;
        _currentInsertAfter = false;

        RefreshRealizedDraggedRowOpacities();
        _clearDropVisual();

        if (pointerToRelease is not null)
        {
            try
            {
                _listView.ReleasePointerCapture(pointerToRelease);
            }
            catch
            {
            }
        }

        if (notifyEnded)
        {
            _onDragEnded?.Invoke();
        }
    }

    private Border? FindAncestorRowBorder(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, _listView))
        {
            if (current is Border border &&
                string.Equals(border.Name, _rowRootBorderName, StringComparison.Ordinal))
            {
                return border;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private bool IsScrollChromeSource(object? originalSource)
    {
        DependencyObject? current = originalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, _listView))
        {
            if (current is ScrollBar or Thumb)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancelActiveDrag();
        _disposed = true;

        if (_autoScrollTimer is not null)
        {
            _autoScrollTimer.Stop();
            _autoScrollTimer.Tick -= AutoScrollTimer_Tick;
            _autoScrollTimer = null;
        }

        _listView.RemoveHandler(UIElement.PointerPressedEvent, _pointerPressedHandler);
        _listView.RemoveHandler(UIElement.PointerMovedEvent, _pointerMovedHandler);
        _listView.RemoveHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler);
        _listView.RemoveHandler(UIElement.PointerCanceledEvent, _pointerCanceledHandler);
        _listView.RemoveHandler(UIElement.PointerCaptureLostEvent, _pointerCaptureLostHandler);
    }
}
