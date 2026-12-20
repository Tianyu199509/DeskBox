using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private readonly ShowDesktopLayerSession _showDesktopSession = new();
    private bool _showDesktopObservationQueued;

    // WM_WINDOWPOSCHANGING is pre-commit. Coalesce callbacks from sibling
    // widgets and read the whole group after USER32 has committed its order.
    internal void QueueShowDesktopLayerObservation()
    {
        if (_showDesktopObservationQueued || App.UiDispatcherQueue is not { } dispatcher)
        {
            return;
        }

        _showDesktopObservationQueued = dispatcher.TryEnqueue(() =>
        {
            _showDesktopObservationQueued = false;
            ObserveShowDesktopLayer("widget-message");
        });
    }

    internal void ObserveShowDesktopLayer(string source)
    {
        if (App.IsShuttingDown) return;
        if (DeferShowDesktopForIme()) return;
        if (!RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(_settingsService.Settings.WidgetShell))
        {
            _showDesktopSession.Reset();
            return;
        }

        _showDesktopSession.Observe(WidgetLayerService.FindDesktopIconView(),
            Win32Helper.GetForegroundWindow(), GetShowDesktopWindows, source, App.Log);
    }

    private IEnumerable<ShowDesktopWidget> GetShowDesktopWindows()
    {
        foreach (var window in GetLoadedDesktopWindows())
        {
            IntPtr handle = window.WindowHandle;
            bool eligible = window.Visible && !window.IsTrayHideInputSuppressed && !window.IsHideAnimationRunning &&
                !window.IsBoundsTransitionActive && !window.IsTitleBarDragTransitionActive &&
                window is not WidgetWindowBase { IsDesktopLayerRepairBlocked: true };
            // A released group can still have IsRaisedAboveDesktopLayer set
            // (PreservePeerOrder). Only a live raise owns the next descent.
            bool leased = _widgetsRaisedFromTray || _temporaryRaiseLease.ActiveWindowHandles.Contains(handle) ||
                _expandedWidgetLayerLease.WindowHandle == handle || _dynamicBlankDesktopPromotedHandles.Contains(handle);
            yield return new ShowDesktopWidget(handle, eligible, leased);
        }
    }
}
