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
        _monitorOcclusionTracker.WindowMinimizing += LiquidGlassScene.OnWindowMinimizing;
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
        _monitorOcclusionTracker.WindowMinimizing -= LiquidGlassScene.OnWindowMinimizing;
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
    private bool? _lastGlassEffectsAllowed;
    private int _materialVerificationGeneration;

    private void RecoverDesktopMaterials()
    {
        if (IsShuttingDown || WidgetManager is null) return;
        WidgetManager.RecoverWidgetBackdrops();
        ScheduleMaterialVerification();
    }

    private void ScheduleMaterialVerification()
    {
        int generation = ++_materialVerificationGeneration;
        var shell = SettingsService.Settings.WidgetShell;
        if (!IsShuttingDown && Contracts.WidgetMaterialKinds.UsesGlassBackground(
                shell.WidgetMaterialType, shell.WidgetBackgroundMode))
            _ = VerifyDesktopMaterialsAsync(generation);
    }

    private async Task VerifyDesktopMaterialsAsync(int generation)
    {
        // The Shell can settle before DWM is ready. A recovery request alone
        // is not success: inspect the actual controllers and their brushes.
        // A new transition supersedes these bounded checks, including on exit.
        try
        {
            foreach (int delayMs in new[] { 1100, 4000, 10000 })
            {
                await Task.Delay(delayMs);
                if (IsShuttingDown || generation != _materialVerificationGeneration) return;
                if (_displayTopologyTransitionCoordinator?.Gate.IsClosed != false ||
                    Helpers.ImeCompositionGuard.IsComposingOrWithinGrace()) continue;
                WidgetManager?.RecoverWidgetBackdrops(verifyOnly: true);
            }
        }
        catch (Exception ex)
        {
            Log($"[Backdrop] Verification failed: {ex.Message}");
        }
    }

    private bool _fileContrastQueued;

    private void QueueFileContrastRefresh()
    {
        if (_fileContrastQueued || IsShuttingDown || UiDispatcherQueue is not { } queue) return;
        _fileContrastQueued = queue.TryEnqueue(() =>
        {
            _fileContrastQueued = false;
            WidgetManager?.RefreshFileContrasts();
        });
    }

    private void OnWallpaperChanged()
    {
        MicaWallpaper.Current.Invalidate();
        QueueFileContrastRefresh();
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
        bool exitedSaver = MaterialCapabilityAdvisor.ObserveEnergySaverExit(ref _lastEnergySaverActive, active);
        if (MaterialCapabilityAdvisor.ShouldRefreshGlass(_lastGlassEffectsAllowed, allowed, exitedSaver,
                shell.WidgetMaterialType, shell.WidgetBackgroundMode))
        {
            _displayTopologyTransitionCoordinator?.RequestBackdropRecovery();
            QueueFileContrastRefresh();
            Log($"[Material] Glass effects changed allowed={allowed} exitedSaver={exitedSaver}.");
        }
        _lastGlassEffectsAllowed = allowed;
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
