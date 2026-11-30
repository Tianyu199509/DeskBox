using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Performance;

namespace DeskBox;

public partial class App
{
    private void InitializeMonitorOcclusionAndCompositorHooks()
    {
        _monitorOcclusionTracker = new MonitorOcclusionTracker(
            UiDispatcherQueue,
            IsInProcessDeskBoxWindow);
        _monitorOcclusionTracker.OccludedMonitorsChanged += OnOccludedMonitorsChanged;
        _monitorOcclusionTracker.ForegroundWindowChanged += OnDesktopForegroundWindowChanged;
        _monitorOcclusionTracker.Start();
        if (WidgetManager is { } manager)
        {
            manager.AttachMonitorOcclusionRefresh(
                RefreshMonitorOcclusionNow,
                paused => _monitorOcclusionTracker?.SetPaused(paused),
                IsInProcessDeskBoxWindow);
            bool hasVisibleWidgets = manager.CaptureMemoryCleanupVisibilitySnapshot().HasNativeVisibleWidgets;
            _monitorOcclusionTracker.SetPaused(!hasVisibleWidgets);
            manager.ApplyMonitorOcclusionState(_monitorOcclusionTracker.OccludedMonitors);
            NotifyMultiWindowAcrylicIfNeeded();
        }
    }

    private void OnDesktopForegroundWindowChanged()
    {
        if (IsShuttingDown)
        {
            return;
        }

        WidgetManager?.RefreshCompositorPressureSnapshot();
    }

    private void NotifyCompositorAndMaterialCapabilitiesChanged()
    {
        UiDispatcherQueue?.TryEnqueue(() =>
        {
            if (IsShuttingDown)
            {
                return;
            }

            WidgetManager?.RefreshCompositorPressureSnapshot();
            MaterialCapabilityAdvisor.WarnIfMaterialDegraded(
                SettingsService.Settings.WidgetShell.WidgetMaterialType,
                (titleKey, bodyKey) => ShowSettingsNotification(
                    titleKey,
                    bodyKey,
                    TrayBalloonIconKind.Warning,
                    "AppearanceMaterialSettings"));
            NotifyMultiWindowAcrylicIfNeeded();
        });
    }

    private void NotifyMultiWindowAcrylicIfNeeded()
    {
        int visibleWindows = CompositorPressureCoordinator.Current.VisibleIndependentWindowCount;
        MaterialCapabilityAdvisor.WarnIfMultiWindowAcrylicLoad(
            SettingsService.Settings.WidgetShell.WidgetMaterialType,
            SettingsService.Settings.WidgetShell.WidgetBackgroundMode,
            visibleWindows,
            (titleKey, bodyKey) => ShowSettingsNotification(
                titleKey,
                bodyKey,
                TrayBalloonIconKind.Info,
                "AppearanceMaterialSettings"));
    }

    internal static TimeSpan ResolveDeepReclaimCooldownRetryDelay(
        TimeSpan remainingCooldown,
        int backoffAttempt,
        int baseRetryDelaySeconds,
        int maxRetryDelaySeconds)
    {
        if (remainingCooldown > TimeSpan.Zero)
        {
            // Sleep directly past the remaining 120-second cooldown window in a
            // single wait instead of waking every 5 seconds to log SkippedCooldown.
            return remainingCooldown + TimeSpan.FromMilliseconds(250);
        }

        return MemoryCleanupPolicy.GetCappedBackgroundRetryDelay(
            backoffAttempt,
            baseRetryDelaySeconds,
            maxRetryDelaySeconds);
    }
}
