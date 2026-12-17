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
        _monitorOcclusionTracker.DesktopLayerEventsSettled += OnDesktopWindowEventsSettled;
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

    private void StopMonitorOcclusionAndCompositorHooks()
    {
        if (_monitorOcclusionTracker is null) return;
        _monitorOcclusionTracker.OccludedMonitorsChanged -= OnOccludedMonitorsChanged;
        _monitorOcclusionTracker.ForegroundWindowChanged -= OnDesktopForegroundWindowChanged;
        _monitorOcclusionTracker.DesktopLayerEventsSettled -= OnDesktopWindowEventsSettled;
        _monitorOcclusionTracker.Dispose();
        _monitorOcclusionTracker = null;
    }

    private void OnDesktopForegroundWindowChanged()
    {
        if (IsShuttingDown)
        {
            return;
        }

        WidgetManager?.ObserveShowDesktopLayer("foreground");
        WidgetManager?.RefreshCompositorPressureSnapshot();
    }

    private void OnDesktopWindowEventsSettled()
    {
        if (!IsShuttingDown) WidgetManager?.ObserveShowDesktopLayer("shell-settled");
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
            RefreshMaterialCapabilityAdvisory();
            NotifyMultiWindowAcrylicIfNeeded();
        });
    }

    private bool? _lastEnergySaverActive;
    private bool? _lastMicaEffectsAllowed;

    private void OnWallpaperChanged()
    {
        MicaWallpaper.Current.Invalidate();
        var shell = SettingsService.Settings.WidgetShell;
        if (!IsShuttingDown && SettingsService.IsMicaMaterial(shell.WidgetMaterialType) &&
            Contracts.WidgetBackgroundModeKinds.Normalize(shell.WidgetBackgroundMode) == Contracts.WidgetBackgroundModeKinds.Material &&
            Contracts.MicaSourceKinds.Normalize(shell.WidgetMicaSource) == Contracts.MicaSourceKinds.Auto)
            _displayTopologyTransitionCoordinator?.RequestBackdropRecovery();
    }

    private void RefreshMaterialCapabilityAdvisory()
    {
        bool? active = MaterialCapabilityAdvisor.ReadEnergySaverActive();
        var shell = SettingsService.Settings.WidgetShell;
        bool allowed = MicaWallpaper.EffectsAllowed(WindowsCompatibilityService.IsHighContrast,
            WindowsCompatibilityService.AreAdvancedEffectsEnabled, active);
        if (_lastMicaEffectsAllowed is { } previous && previous != allowed &&
            SettingsService.IsMicaMaterial(shell.WidgetMaterialType) &&
            shell.WidgetMicaSource != Contracts.MicaSourceKinds.System)
            _displayTopologyTransitionCoordinator?.RequestBackdropRecovery();
        _lastMicaEffectsAllowed = allowed;
        if (MaterialCapabilityAdvisor.ObserveEnergySaverExit(ref _lastEnergySaverActive, active) &&
            Contracts.WidgetMaterialKinds.UsesGlassBackground(shell.WidgetMaterialType, shell.WidgetBackgroundMode))
        {
            _displayTopologyTransitionCoordinator?.RequestBackdropRecovery();
            Log("[Material] Energy saver turned off; requested widget backdrop recovery.");
        }
        MaterialCapabilityAdvisor.WarnIfMaterialDegraded(
            shell.WidgetMaterialType, shell.WidgetBackgroundMode, active,
            (title, body) => ShowSettingsNotification(title, body, TrayBalloonIconKind.Warning,
                active == true ? "Appearance" : "AppearanceMaterialSettings"));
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
