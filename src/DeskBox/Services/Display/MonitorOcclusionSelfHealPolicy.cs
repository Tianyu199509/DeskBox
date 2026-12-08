namespace DeskBox.Services.Display;

/// <summary>
/// Pure decisions for the monitor-occlusion self-heal loop (#685).
/// <para>
/// The tracker is event-driven (WinEvent hooks + debounce). A single missed
/// minimize/destroy/cloak event — or a hook thread that silently died, or
/// events dropped while the session was locked — would leave a monitor marked
/// occluded forever, freezing every desktop widget on it. The self-heal loop
/// re-derives the occluded set from a full live snapshot instead of trusting
/// the accumulated event stream:
/// </para>
/// <list type="bullet">
/// <item>a demand-driven safety-net timer runs only while at least one monitor
/// is marked occluded, backing off exponentially while the state is confirmed
/// unchanged (idle unoccluded desktops pay zero periodic wakeups);</item>
/// <item>lifecycle edges (session unlock, display power-on, topology change)
/// force an immediate reconcile plus one short confirmation pass;</item>
/// <item>a hook thread that is no longer running is restarted.</item>
/// </list>
/// </summary>
internal static class MonitorOcclusionSelfHealPolicy
{
    internal static readonly TimeSpan InitialSafetyNetDelay = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaxSafetyNetDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Follow-up pass after a forced reconcile: windows restored after unlock
    /// or display wake settle asynchronously, so the first snapshot can still
    /// observe the pre-lock arrangement.
    /// </summary>
    internal static readonly TimeSpan ConfirmationDelay = TimeSpan.FromMilliseconds(600);

    private const int MaxBackoffShift = 5;

    /// <summary>
    /// 2s, 4s, 8s, 16s, then capped at 30s while consecutive safety-net
    /// checks confirm the occluded set unchanged.
    /// </summary>
    internal static TimeSpan ResolveSafetyNetDelay(int unchangedChecks)
    {
        if (unchangedChecks <= 0)
        {
            return InitialSafetyNetDelay;
        }

        int shift = Math.Min(unchangedChecks, MaxBackoffShift);
        double milliseconds = InitialSafetyNetDelay.TotalMilliseconds * (1 << shift);
        return milliseconds >= MaxSafetyNetDelay.TotalMilliseconds
            ? MaxSafetyNetDelay
            : TimeSpan.FromMilliseconds(milliseconds);
    }

    internal static bool ShouldArmSafetyNet(
        int occludedMonitorCount,
        bool confirmationPending,
        bool isPaused,
        bool isDisposed) =>
        !isPaused &&
        !isDisposed &&
        (occludedMonitorCount > 0 || confirmationPending);

    internal static bool ShouldRestartHookThread(
        bool isHookThreadRunning,
        bool isStarted,
        bool isPaused,
        bool isDisposed) =>
        isStarted &&
        !isPaused &&
        !isDisposed &&
        !isHookThreadRunning;

    /// <summary>
    /// Lifecycle signals (from <c>AppLifecycleRecoveryWatcher</c>) after which
    /// the accumulated occlusion state cannot be trusted: WinEvents are not
    /// delivered to a locked session or while displays are off.
    /// </summary>
    internal static bool IsReconcileLifecycleEvent(string? eventName) =>
        eventName is "session-unlocked" or "display-power-on";
}
