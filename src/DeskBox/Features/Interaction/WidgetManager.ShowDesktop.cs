using DeskBox.Platform;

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
        var shell = _settingsService.Settings.WidgetShell;
        if (App.IsShuttingDown || !shell.KeepWidgetsVisibleOnShowDesktop ||
            SettingsService.NormalizeWidgetLayerModeSetting(shell.WidgetLayerMode) != SettingsService.WidgetLayerModeDynamic)
        {
            _showDesktopSession.Reset();
            return;
        }

        _showDesktopSession.Observe(WidgetLayerService.FindDesktopIconView(),
            Win32Helper.GetForegroundWindow(), GetShowDesktopWindows, source, App.Log);
    }

    private IEnumerable<ShowDesktopWidget> GetShowDesktopWindows() =>
        GetLoadedDesktopWindows()
            .Select(window => new ShowDesktopWidget(window.WindowHandle,
                window.Visible && !window.IsTrayHideInputSuppressed && !window.IsHideAnimationRunning &&
                !window.IsBoundsTransitionActive && !window.IsTitleBarDragTransitionActive));
}
