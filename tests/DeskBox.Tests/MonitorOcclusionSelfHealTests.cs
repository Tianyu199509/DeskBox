using DeskBox.Services;
using DeskBox.Services.Display;

namespace DeskBox.Tests;

/// <summary>
/// #685 P0: occlusion state must be re-derivable from a live snapshot (never
/// stuck on a missed WinEvent), the self-heal safety net must be demand-driven,
/// and transient fullscreen display-mode downgrades must park topology
/// restores without ever parking them indefinitely.
/// </summary>
public sealed class MonitorOcclusionSelfHealTests
{
    private static readonly IntPtr MonPrimary = (IntPtr)0x1001;
    private static readonly IntPtr MonSecondary = (IntPtr)0x1002;

    private static Dictionary<IntPtr, MonitorOcclusionTracker.MonitorBounds> TwoMonitors() => new()
    {
        [MonPrimary] = new(MonPrimary, 0, 0, 1920, 1080, 0, 0, 1920, 1040),
        [MonSecondary] = new(MonSecondary, 1920, 0, 3840, 1080, 1920, 0, 3840, 1040)
    };

    private static MonitorOcclusionTracker.WindowOcclusionCandidate Maximized(
        IntPtr hwnd,
        IntPtr monitor,
        bool isMinimized = false,
        bool isCloaked = false,
        bool isVisible = true)
    {
        int left = monitor == MonSecondary ? 1920 : 0;
        return new(
            hwnd,
            monitor,
            IsVisible: isVisible,
            IsMinimized: isMinimized,
            IsCloaked: isCloaked,
            IsZoomed: true,
            IsDeskBoxWindow: false,
            IsToolOverlay: false,
            "Chrome_WidgetWin_1",
            left,
            0,
            left + 1920,
            1040);
    }

    private static HashSet<IntPtr> Evaluate(
        IReadOnlyList<MonitorOcclusionTracker.WindowOcclusionCandidate> candidates,
        string foregroundClassName = "Chrome_WidgetWin_1",
        bool isForegroundDeskBox = false,
        bool isFullscreen = false,
        IntPtr? foregroundMonitor = null) =>
        MonitorOcclusionTracker.EvaluateOccludedMonitors(
            TwoMonitors(),
            candidates,
            foregroundClassName,
            isForegroundDeskBox,
            isFullscreen,
            foregroundMonitor ?? MonPrimary);

    // ── Snapshot evaluation: authoritative, idempotent, history-free ──

    [Fact]
    public void UncoverBeforeNativeShow_ResumesOnceWithoutASecondMonitorChangeOrClick()
    {
        var covered = Evaluate([Maximized((IntPtr)0x2001, MonPrimary)]);
        var uncovered = Evaluate([Maximized((IntPtr)0x2001, MonPrimary, isMinimized: true)]);
        bool suspended = false;
        WidgetOcclusionTransition Observe(HashSet<IntPtr> snapshot, bool nativeVisible)
        {
            var action = WidgetManager.ResolveOcclusionTransition(
                true, suspended, snapshot.Contains(MonPrimary), nativeVisible);
            if (action == WidgetOcclusionTransition.Suspend) suspended = true;
            if (action == WidgetOcclusionTransition.Resume) suspended = false;
            return action;
        }

        Assert.Equal(WidgetOcclusionTransition.Suspend, Observe(covered, true));
        Assert.Equal(WidgetOcclusionTransition.None, Observe(uncovered, false));
        Assert.True(suspended);
        Assert.Equal(WidgetOcclusionTransition.Resume, Observe(uncovered, true));
        Assert.Equal(WidgetOcclusionTransition.None, Observe(uncovered, true));
    }

    [Fact]
    public void NativeShowDoesNotWakeHiddenClosingOrStillCoveredContent()
    {
        Assert.Equal(WidgetOcclusionTransition.None, WidgetManager.ResolveOcclusionTransition(
            visible: false, suspended: true, shouldSuspend: false, nativeVisible: true));
        Assert.Equal(WidgetOcclusionTransition.None, WidgetManager.ResolveOcclusionTransition(
            visible: true, suspended: true, shouldSuspend: true, nativeVisible: true));
        Assert.Equal(WidgetOcclusionTransition.None, WidgetManager.ResolveOcclusionTransition(
            visible: false, suspended: false, shouldSuspend: true, nativeVisible: false));
    }

    [Fact]
    public void SnapshotEvaluation_IsIdempotentForTheSameSnapshot()
    {
        MonitorOcclusionTracker.WindowOcclusionCandidate[] snapshot =
        [
            Maximized((IntPtr)0x2001, MonPrimary),
            Maximized((IntPtr)0x2002, MonSecondary)
        ];

        HashSet<IntPtr> first = Evaluate(snapshot);
        HashSet<IntPtr> second = Evaluate(snapshot);

        Assert.True(first.SetEquals(second));
        Assert.True(first.SetEquals([MonPrimary, MonSecondary]));
    }

    [Fact]
    public void SnapshotEvaluation_MissedMinimizeEvent_HealsFromFreshSnapshot()
    {
        // State accumulated before the missed event: primary occluded.
        HashSet<IntPtr> stale = Evaluate([Maximized((IntPtr)0x2001, MonPrimary)]);
        Assert.Single(stale, MonPrimary);

        // The minimize event was never delivered. The next live snapshot sees
        // the window minimized; the evaluation does not depend on history.
        HashSet<IntPtr> healed = Evaluate([Maximized((IntPtr)0x2001, MonPrimary, isMinimized: true)]);
        Assert.Empty(healed);
        Assert.False(stale.SetEquals(healed));
    }

    [Fact]
    public void SnapshotEvaluation_MissedDestroyOrHideEvent_HealsFromFreshSnapshot()
    {
        Assert.Single(Evaluate([Maximized((IntPtr)0x2001, MonPrimary)]), MonPrimary);

        // Destroyed window: simply absent from the next enumeration.
        Assert.Empty(Evaluate([]));

        // Hidden window that is still enumerated.
        Assert.Empty(Evaluate([Maximized((IntPtr)0x2001, MonPrimary, isVisible: false)]));
    }

    [Fact]
    public void SnapshotEvaluation_VirtualDesktopSwitch_CloakedWindowsDoNotOcclude()
    {
        // After switching virtual desktops the maximized window is DWM-cloaked
        // (still "visible" to IsWindowVisible) and must not occlude.
        Assert.Empty(Evaluate([Maximized((IntPtr)0x2001, MonPrimary, isCloaked: true)]));
    }

    [Fact]
    public void SnapshotEvaluation_ForegroundDesktopOrDeskBox_ClearsAllMonitors()
    {
        MonitorOcclusionTracker.WindowOcclusionCandidate[] snapshot =
        [
            Maximized((IntPtr)0x2001, MonPrimary),
            Maximized((IntPtr)0x2002, MonSecondary)
        ];

        Assert.Empty(Evaluate(snapshot, foregroundClassName: "Progman"));
        Assert.Empty(Evaluate(snapshot, foregroundClassName: "WorkerW"));
        Assert.Empty(Evaluate(snapshot, foregroundClassName: "WinUIDesktopWin32WindowClass", isForegroundDeskBox: true));
    }

    [Fact]
    public void SnapshotEvaluation_IsPerMonitor_UnaffectedMonitorStaysUnoccluded()
    {
        HashSet<IntPtr> occluded = Evaluate([Maximized((IntPtr)0x2002, MonSecondary)], foregroundMonitor: MonSecondary);

        Assert.Single(occluded, MonSecondary);
        Assert.DoesNotContain(MonPrimary, occluded);
    }

    // ── Self-heal policy ──

    [Fact]
    public void SafetyNetDelay_BacksOffExponentiallyAndCaps()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(-1));
        Assert.Equal(TimeSpan.FromSeconds(2), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(4), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(8), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(16), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(30), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(30), MonitorOcclusionSelfHealPolicy.ResolveSafetyNetDelay(int.MaxValue));
    }

    [Theory]
    [InlineData(1, false, false, false, true)]   // occluded → watch
    [InlineData(0, false, false, false, false)]  // idle desktop → zero wakeups
    [InlineData(0, true, false, false, true)]    // forced reconcile → one confirmation
    [InlineData(1, false, true, false, false)]   // paused
    [InlineData(1, true, false, true, false)]    // disposed
    public void SafetyNet_IsDemandDriven(
        int occludedCount,
        bool confirmationPending,
        bool paused,
        bool disposed,
        bool expected)
    {
        Assert.Equal(
            expected,
            MonitorOcclusionSelfHealPolicy.ShouldArmSafetyNet(occludedCount, confirmationPending, paused, disposed));
    }

    [Theory]
    [InlineData(false, true, false, false, true)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, true, false, true, false)]
    public void DeadHookThread_IsRestartedOnlyWhileActive(
        bool hookRunning,
        bool started,
        bool paused,
        bool disposed,
        bool expected)
    {
        Assert.Equal(
            expected,
            MonitorOcclusionSelfHealPolicy.ShouldRestartHookThread(hookRunning, started, paused, disposed));
    }

    [Theory]
    [InlineData("session-unlocked", true)]
    [InlineData("display-power-on", true)]
    [InlineData("session-locked", false)]
    [InlineData("display-power-off", false)]
    [InlineData(null, false)]
    public void LifecycleEdges_ThatDropWinEvents_ForceReconcile(string? eventName, bool expected)
    {
        Assert.Equal(expected, MonitorOcclusionSelfHealPolicy.IsReconcileLifecycleEvent(eventName));
    }

    // ── Transient display-mode detection ──

    [Fact]
    public void TransientDowngrade_DetectsFullscreenLowerModeOnly()
    {
        Assert.False(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 2560, 1440, 2560, 1440)));
        Assert.True(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 1280, 720, 2560, 1440)));
        Assert.True(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 1280, 1024, 1920, 1080)));

        // Orientation swap and upgrades are not downgrades.
        Assert.False(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 1080, 1920, 1920, 1080)));
        Assert.False(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 3840, 2160, 2560, 1440)));

        // Unreadable modes never hold the gate.
        Assert.False(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 1280, 720, 0, 0)));
        Assert.False(TransientDisplayModePolicy.IsTransientDowngrade(new("\\\\.\\DISPLAY1", 0, 0, 2560, 1440)));
    }

    [Fact]
    public void TransientDowngrade_AnyMonitorInMultiMonitorSetCounts()
    {
        DisplayModeSample[] samples =
        [
            new("\\\\.\\DISPLAY1", 2560, 1440, 2560, 1440),
            new("\\\\.\\DISPLAY2", 1024, 768, 1920, 1080)
        ];

        Assert.True(TransientDisplayModePolicy.HasTransientDowngrade(samples));
        Assert.False(TransientDisplayModePolicy.HasTransientDowngrade([samples[0]]));
        Assert.False(TransientDisplayModePolicy.HasTransientDowngrade([]));
        Assert.False(TransientDisplayModePolicy.HasTransientDowngrade(null));
    }

    [Fact]
    public void TransientHold_HoldsWhileFullscreenAndForBoundedTimeAfterwards()
    {
        var now = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
        var hold = new TransientDisplayModeHold(() => now, TimeSpan.FromSeconds(90));

        // Game running: unconditional hold, even far beyond the limit.
        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: true));
        now += TimeSpan.FromHours(2);
        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: true));

        // Fullscreen ended but the low mode lingers: keep holding briefly.
        now += TimeSpan.FromSeconds(60);
        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));

        // Stale registry / stuck mode: never park restores indefinitely.
        now += TimeSpan.FromSeconds(31);
        Assert.False(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));
        Assert.False(hold.IsHolding);
    }

    [Fact]
    public void TransientHold_ReleasesImmediatelyWhenOriginalModeReturns()
    {
        var now = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
        var hold = new TransientDisplayModeHold(() => now, TimeSpan.FromSeconds(90));

        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));
        now += TimeSpan.FromSeconds(5);
        Assert.False(hold.Observe(hasTransientDowngrade: false, isFullscreenActive: false));

        // A new downgrade starts a fresh bounded window.
        now += TimeSpan.FromMinutes(10);
        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));
        now += TimeSpan.FromSeconds(89);
        Assert.True(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));
        now += TimeSpan.FromSeconds(1);
        Assert.False(hold.Observe(hasTransientDowngrade: true, isFullscreenActive: false));
    }

    [Fact]
    public void TransientDisplayModeGateReason_ParksAndResumesIndependently()
    {
        var gate = new DisplayTopologyGate();
        int opened = 0;
        gate.GateOpened += _ => opened++;

        gate.Close(DisplayTopologyGateReason.FullscreenApp);
        gate.Close(DisplayTopologyGateReason.TransientDisplayMode);

        // Fullscreen exits while the low mode lingers: still parked.
        gate.Open(DisplayTopologyGateReason.FullscreenApp);
        Assert.True(gate.IsClosed);

        gate.Open(DisplayTopologyGateReason.TransientDisplayMode);
        Assert.False(gate.IsClosed);
        Assert.Equal(2, opened);
    }

    // ── Wiring contracts ──

    [Fact]
    public void Wiring_LifecycleTopologyAndGateSyncUseSelfHealPaths()
    {
        string app = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.xaml.cs"));
        Assert.Contains("MonitorOcclusionSelfHealPolicy.IsReconcileLifecycleEvent(eventName)", app, StringComparison.Ordinal);
        Assert.Contains("_monitorOcclusionTracker?.ReconcileNow(eventName);", app, StringComparison.Ordinal);
        Assert.Contains("_monitorOcclusionTracker?.ReconcileNow(\"display-topology\");", app, StringComparison.Ordinal);
        Assert.DoesNotContain("gate.Close(DisplayTopologyGateReason.FullscreenApp);", app, StringComparison.Ordinal);

        string tracker = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/MonitorOcclusionTracker.cs"));
        Assert.Contains("public void ReconcileNow(string reason)", tracker, StringComparison.Ordinal);
        Assert.Contains("EvaluateAndPublish(fromSafetyNet: true);", tracker, StringComparison.Ordinal);
        Assert.Contains("StopSafetyNetOnUiThread();", tracker, StringComparison.Ordinal);
    }
}
