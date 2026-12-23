using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private WidgetStackHost _stackHost;
    private WidgetManager? _stackManager;
    private bool _stackRefreshQueued;

    // Treat the outside dots as host chrome. Placement, DPI restoration and
    // the saved card use inverse conversions with the SAME physical inset.
    private void QueueStackHostRefresh()
    {
        if (_stackRefreshQueued || IsClosing ||
            (_stackHost.Width == 0 && WidgetShellControl.CurrentGroupPresentation is not
                { IsDotStack: true, StackOptions.Outside: true }))
        {
            return;
        }

        _stackRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _stackRefreshQueued = false;
            RefreshStackHost();
        });
    }

    private void RefreshStackHost()
    {
        if (IsClosing || IsCompactTransitionActive || IsCompactBoundsStateActive ||
            IsDragging || IsResizing || IsBoundsTransitionActive || !RootElement.IsLoaded)
        {
            return;
        }

        var host = GetActualWindowBounds();
        var card = _stackHost.Card(host);
        WidgetStackHost next = default;
        if (WidgetShellControl.CurrentGroupPresentation is { IsDotStack: true, StackOptions.Outside: true } group &&
            Win32Helper.TryGetMonitorWorkArea(card.X + card.Width / 2, card.Y + card.Height / 2,
                out _, out var work))
        {
            next = WidgetStackHost.ForCard(card, work.Left, work.Right,
                Win32Helper.GetDpiScaleForWindow(HWnd, RootElement.XamlRoot), group.StackOptions.Left == true);
            if (next.Width != 0 && _stackManager is not null)
            {
                foreach (var other in _stackManager.GetAllWidgetWindowHandles())
                {
                    if (other != HWnd && Win32Helper.IsWindowVisible(other) &&
                        Win32Helper.GetWindowRect(other, out var rect) &&
                        next.OverlapsSide(card, new RectInt32(rect.Left, rect.Top,
                            rect.Right - rect.Left, rect.Bottom - rect.Top)))
                    {
                        next = default;
                        break;
                    }
                }
            }
        }

        if (next != _stackHost)
        {
            var target = next.Expand(card);
            _stackHost = next;
            ApplyWindowBounds(target.X, target.Y, target.Width, target.Height, persist: false, updateConfig: false);
        }
        SyncStackInsets();
    }

    protected void StackCompactStateChanged(bool collapsed)
    {
        if (collapsed)
        {
            // Capsule geometry never owns a side extension. Re-evaluate after
            // the final expanded card has reached its actual monitor.
            _stackHost = default;
            SyncStackInsets();
        }
        else
        {
            QueueStackHostRefresh();
        }
    }

    private void SyncStackInsets()
    {
        double scale = Math.Max(.01, RootElement.XamlRoot?.RasterizationScale ?? 1);
        double width = _stackHost.Width / scale;
        bool left = (_stackHost.Extension < 0) != (RootElement.FlowDirection == FlowDirection.RightToLeft);
        Thickness margin = left ? new Thickness(width, 0, 0, 0) : new Thickness(0, 0, width, 0);
        WidgetShellControl.SetStackHostInset(margin);
        OnStackHostInsetChanged(margin);
    }

    protected virtual void OnStackHostInsetChanged(Thickness margin) { }

    // The transparent part above/below external dots is not an input surface.
    private bool IsStackGutterGap(IntPtr screenPoint)
    {
        if (_stackHost.Width == 0 || !WidgetShellControl.IsStackVisible) return false;
        long packed = screenPoint.ToInt64();
        var pt = new Win32Helper.POINT
        {
            X = unchecked((short)packed),
            Y = unchecked((short)(packed >> 16))
        };
        if (!Win32Helper.ScreenToClient(HWnd, ref pt)) return false;
        var size = AppWindow.Size;
        bool gutter = _stackHost.Extension < 0 ? pt.X < _stackHost.Width : pt.X >= size.Width - _stackHost.Width;
        return gutter && Math.Abs(pt.Y - size.Height / 2d) >
            WidgetShellControl.StackWheelHalfHeight * (RootElement.XamlRoot?.RasterizationScale ?? 1);
    }
}
