using DeskBox.Platform;
using Microsoft.UI.Dispatching;

namespace DeskBox.Services;

/// <summary>
/// A service whose low-level hook should currently be listening. Windows
/// removes WH_KEYBOARD_LL/WH_MOUSE_LL hooks without any notification once a
/// starved callback misses enough deliveries (LowLevelHooksTimeout), so a
/// healthy-looking handle is not proof the hook is still wired in.
/// </summary>
internal interface IHookHealthProbeTarget
{
    /// <summary>Short diagnostic name for log lines.</summary>
    string ProbeName { get; }

    /// <summary>A low-level hook is expected to be listening right now.</summary>
    bool HookProbeWanted { get; }

    /// <summary>
    /// The hook thread/handle is gone — liveness probing is pointless, recover
    /// directly. Distinct from silent removal, which keeps IsActive true.
    /// </summary>
    bool HookConfirmedDead { get; }

    /// <summary>Environment.TickCount64 of the last delivered callback, or 0.</summary>
    long LastHookCallbackTicks { get; }

    /// <summary>
    /// Injects one tagged synthetic input event and waits for the hook to
    /// echo it. Returns false when nothing came back within the window.
    /// </summary>
    Task<bool> ProbeHookAliveAsync(int echoWaitMilliseconds);

    /// <summary>Re-registers the hook. Always invoked on the UI dispatcher.</summary>
    void RecoverHook();
}

/// <summary>
/// A RegisterHotKey-based registration the watchdog keeps alive with a
/// periodic unregister+register round-trip. winuser exposes no API to query
/// whether a hotkey is still registered (only RegisterHotKey and
/// UnregisterHotKey exist), and field reports (feedback 308/371) show chord
/// registrations silently stop delivering after session transitions, so the
/// only repair is to re-run the registration and let its return value report
/// conflicts. Implementations must skip the round-trip while input recording
/// suspends the registration.
/// </summary>
internal interface IHookRegistrationMaintenanceTarget
{
    /// <summary>Short diagnostic name for log lines.</summary>
    string MaintenanceName { get; }

    /// <summary>A chord registration is expected to be live right now.</summary>
    bool RegistrationMaintenanceWanted { get; }

    /// <summary>
    /// False when the most recent registration round-trip left no live
    /// registration. The watchdog evaluates this one cycle after issuing a
    /// heartbeat.
    /// </summary>
    bool RegistrationHealthy { get; }

    /// <summary>
    /// Re-runs the unregister+register round-trip. Always invoked on the UI
    /// dispatcher.
    /// </summary>
    void RunRegistrationHeartbeat();
}

/// <summary>
/// All timing knobs of <see cref="HookHealthWatchdog"/> in one place so the
/// decision logic can be exercised with synthetic clocks in tests. The
/// defaults encode the production values; every change here must justify
/// itself against the field data (feedback 445/450/502 diagnostics).
/// </summary>
internal sealed record HookWatchdogPolicy
{
    internal static HookWatchdogPolicy Default { get; } = new();

    /// <summary>Watchdog pass cadence; bounds detection latency.</summary>
    internal TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Divergence requires user input this recent (GetLastInputInfo): a
    /// silent hook is only suspicious while somebody is actively using the
    /// machine.
    /// </summary>
    internal uint RecentInputWindowMs { get; init; } = 10_000;

    /// <summary>
    /// Hook-callback silence (while input flows) that makes a target
    /// suspicious enough for a canary. Active-use dead window =
    /// this threshold plus one tick plus the canary echo wait.
    /// </summary>
    internal uint CallbackSilentThresholdMs { get; init; } = 20_000;

    /// <summary>
    /// How long a canary waits for its echo. LowLevelHooksTimeout is capped
    /// at 1000ms by the system (Windows 10 1709+), so 1200ms covers the worst
    /// legal callback latency.
    /// </summary>
    internal int CanaryEchoWaitMs { get; init; } = 1_200;

    /// <summary>
    /// After a canary echo, leave the target alone for this long: input
    /// flowing while a hook stays silent is the normal state of a
    /// keyboard-only (or mouse-only) session, and re-probing would feed
    /// synthetic input into the session once per window.
    /// </summary>
    internal long ProbeSuccessCooldownMs { get; init; } = 3 * 60_000;

    /// <summary>
    /// Minimum quiet time after a recovery before another recovery may run.
    /// Feedback 445/450 showed the old flat 5-minute cooldown itself became
    /// the dead window (the hook died again right after recovery and stayed
    /// dead for the whole cooldown), so the base is short and only escalates
    /// on rapid re-death.
    /// </summary>
    internal long RecoveryCooldownBaseMs { get; init; } = 90_000;

    /// <summary>Escalation ceiling for the recovery cooldown backoff.</summary>
    internal long RecoveryCooldownMaxMs { get; init; } = 8 * 60_000;

    /// <summary>
    /// A hook that dies again within this window after a recovery marks that
    /// recovery as a failure and escalates the cooldown — the signature of a
    /// starved process rather than an aggressive environment (feedback 445
    /// died every 15-45 minutes, which must NOT escalate).
    /// </summary>
    internal long RapidRedeathWindowMs { get; init; } = 2 * 60_000;

    /// <summary>Chord heartbeat cadence (RegisterHotKey round-trip).</summary>
    internal long MaintenanceIntervalMs { get; init; } = 90_000;

    /// <summary>Escalation ceiling for the heartbeat backoff.</summary>
    internal long MaintenanceMaxIntervalMs { get; init; } = 8 * 60_000;

    /// <summary>
    /// Grace before a heartbeat attempt is judged by the target's health —
    /// the round-trip runs asynchronously on the UI dispatcher and a busy UI
    /// thread may take a few ticks to get there.
    /// </summary>
    internal long MaintenanceEvaluationGraceMs { get; init; } = 30_000;
}

/// <summary>
/// Periodic health check for the low-level input hooks.
/// </summary>
internal sealed class HookHealthWatchdog : IDisposable
{
    private readonly HookWatchdogPolicy _policy;
    private readonly DispatcherQueue? _dispatcherQueue;
    private readonly Action<string> _log;
    private readonly Action<string> _logRoutine;
    private readonly List<WatchSlot> _slots = new();
    private readonly List<MaintenanceSlot> _maintenanceSlots = new();
    private readonly object _slotsLock = new();
    private WatchSlot[] _cachedWatchSlots = [];
    private MaintenanceSlot[] _cachedMaintenanceSlots = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private bool _disposed;

    private sealed class WatchSlot
    {
        internal required Func<IHookHealthProbeTarget?> Resolve { get; init; }
        internal bool HasRecovered;
        internal long LastRecoveryTicks;
        internal long LastProbeSuccessTicks;
        internal int ConsecutiveRecoveryFailures;
    }

    private sealed class MaintenanceSlot
    {
        internal required Func<IHookRegistrationMaintenanceTarget?> Resolve { get; init; }
        internal long LastAttemptTicks;
        internal bool HasAttempted;
        internal int ConsecutiveFailures;
        internal bool AttemptInFlight;

        internal void StopMaintenance(IHookRegistrationMaintenanceTarget? target)
        {
            AttemptInFlight = false;
            // A recovered reserved gesture stops requesting heartbeats. A
            // later registration loss must not inherit this outage's delay.
            if (HasAttempted && target?.RegistrationHealthy == true)
            {
                HasAttempted = false;
                ConsecutiveFailures = 0;
            }
        }
    }

    internal HookHealthWatchdog(
        DispatcherQueue? dispatcherQueue,
        Action<string>? log = null,
        Action<string>? logRoutine = null,
        HookWatchdogPolicy? policy = null)
    {
        _policy = policy ?? HookWatchdogPolicy.Default;
        _dispatcherQueue = dispatcherQueue;
        _log = log ?? (_ => { });
        _logRoutine = logRoutine ?? _log;
        _loop = Task.Run(LoopAsync);
    }

    internal void Watch(Func<IHookHealthProbeTarget?> resolve)
    {
        lock (_slotsLock)
        {
            _slots.Add(new WatchSlot { Resolve = resolve });
            _cachedWatchSlots = _slots.ToArray();
        }
    }

    internal void WatchMaintenance(Func<IHookRegistrationMaintenanceTarget?> resolve)
    {
        lock (_slotsLock)
        {
            _maintenanceSlots.Add(new MaintenanceSlot { Resolve = resolve });
            _cachedMaintenanceSlots = _maintenanceSlots.ToArray();
        }
    }

    internal static bool IsDivergent(
        uint lastInputTick,
        long lastCallbackTicks,
        long nowTicks,
        uint recentInputWindowMs,
        uint callbackSilentThresholdMs)
    {
        uint inputAgeMs = unchecked((uint)nowTicks - lastInputTick);
        long callbackSilentMs = nowTicks - lastCallbackTicks;
        return inputAgeMs <= recentInputWindowMs &&
               callbackSilentMs >= callbackSilentThresholdMs;
    }

    private void SnapshotActiveSlotTargets(
        out WatchSlot[] watchSlots,
        out MaintenanceSlot[] maintenanceSlots,
        out bool anyWatchProbeWanted,
        out bool anyMaintenanceWanted)
    {
        watchSlots = Volatile.Read(ref _cachedWatchSlots);
        maintenanceSlots = Volatile.Read(ref _cachedMaintenanceSlots);
        anyWatchProbeWanted = false;
        anyMaintenanceWanted = false;

        for (int i = 0; i < watchSlots.Length; i++)
        {
            try
            {
                if (watchSlots[i].Resolve()?.HookProbeWanted == true)
                {
                    anyWatchProbeWanted = true;
                    break;
                }
            }
            catch
            {
                anyWatchProbeWanted = true;
                break;
            }
        }

        for (int i = 0; i < maintenanceSlots.Length; i++)
        {
            MaintenanceSlot slot = maintenanceSlots[i];
            try
            {
                var target = slot.Resolve();
                if (target?.RegistrationMaintenanceWanted == true)
                {
                    anyMaintenanceWanted = true;
                }
                else
                {
                    slot.StopMaintenance(target);
                }
            }
            catch
            {
                anyMaintenanceWanted = true;
            }
        }
    }

    internal Task RunCycleOnceAsync()
    {
        SnapshotActiveSlotTargets(
            out WatchSlot[] watchSlots,
            out MaintenanceSlot[] maintenanceSlots,
            out bool anyWatchProbeWanted,
            out bool anyMaintenanceWanted);
        if (!anyWatchProbeWanted && !anyMaintenanceWanted)
        {
            return Task.CompletedTask;
        }

        long nowTicks = Environment.TickCount64;
        if (!anyWatchProbeWanted)
        {
            RunMaintenanceSlots(maintenanceSlots, nowTicks);
            return Task.CompletedTask;
        }

        bool inputKnown = Win32Helper.TryGetLastInputTickCount(out uint lastInputTick);
        bool? lazyForegroundUipiBlocked = null;
        return RunCycleOnceCoreAsync(
            watchSlots,
            maintenanceSlots,
            inputKnown,
            lastInputTick,
            nowTicks,
            () => lazyForegroundUipiBlocked ??=
                inputKnown &&
                (Win32Helper.IsForegroundHigherIntegrityThanCurrentProcess() ||
                 Win32Helper.IsFullscreenAppActive()));
    }

    /// <summary>
    /// One watchdog pass with an externally supplied clock/input snapshot so
    /// the decision logic can be exercised without real user input.
    /// </summary>
    internal Task RunCycleOnceAsync(
        bool inputKnown,
        uint lastInputTick,
        long nowTicks,
        bool foregroundUipiBlocked = false)
    {
        WatchSlot[] watchSlots = Volatile.Read(ref _cachedWatchSlots);
        MaintenanceSlot[] maintenanceSlots = Volatile.Read(ref _cachedMaintenanceSlots);
        return RunCycleOnceCoreAsync(
            watchSlots,
            maintenanceSlots,
            inputKnown,
            lastInputTick,
            nowTicks,
            () => foregroundUipiBlocked);
    }

    private async Task RunCycleOnceCoreAsync(
        WatchSlot[] slots,
        MaintenanceSlot[] maintenanceSlots,
        bool inputKnown,
        uint lastInputTick,
        long nowTicks,
        Func<bool> isForegroundUipiBlocked)
    {

        foreach (WatchSlot slot in slots)
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            IHookHealthProbeTarget? target;
            try
            {
                target = slot.Resolve();
            }
            catch (Exception ex)
            {
                _log($"[HookWatchdog] Target resolution failed: {ex.Message}");
                continue;
            }

            if (target is null)
            {
                continue;
            }

            try
            {
                await CheckTargetAsync(slot, target, inputKnown, lastInputTick, nowTicks, isForegroundUipiBlocked)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"[HookWatchdog] Probe of {target.ProbeName} failed: {ex.Message}");
            }
        }

        RunMaintenanceSlots(maintenanceSlots, nowTicks);
    }

    private async Task CheckTargetAsync(
        WatchSlot slot,
        IHookHealthProbeTarget target,
        bool inputKnown,
        uint lastInputTick,
        long nowTicks,
        Func<bool> isForegroundUipiBlocked)
    {
        if (!target.HookProbeWanted)
        {
            return;
        }

        if (slot.HasRecovered &&
            nowTicks - slot.LastRecoveryTicks < CurrentRecoveryCooldownMs(slot))
        {
            return;
        }

        bool dead;
        if (target.HookConfirmedDead)
        {
            dead = true;
        }
        else if (
            !inputKnown ||
            !IsDivergent(
                lastInputTick,
                target.LastHookCallbackTicks,
                nowTicks,
                _policy.RecentInputWindowMs,
                _policy.CallbackSilentThresholdMs) ||
            isForegroundUipiBlocked())
        {
            return;
        }
        else if (
            slot.LastProbeSuccessTicks != 0 &&
            nowTicks - slot.LastProbeSuccessTicks < _policy.ProbeSuccessCooldownMs)
        {
            return;
        }
        else
        {
            _log($"[HookWatchdog] {target.ProbeName} silent while input flows; issuing tagged canary");
            dead = !await target.ProbeHookAliveAsync(_policy.CanaryEchoWaitMs).ConfigureAwait(false);
        }

        if (!dead)
        {
            slot.LastProbeSuccessTicks = nowTicks;
            return;
        }

        bool rapidRedeath = slot.HasRecovered &&
            nowTicks - slot.LastRecoveryTicks < _policy.RapidRedeathWindowMs;
        slot.ConsecutiveRecoveryFailures = rapidRedeath
            ? slot.ConsecutiveRecoveryFailures + 1
            : 0;

        slot.HasRecovered = true;
        slot.LastRecoveryTicks = nowTicks;
        if (slot.ConsecutiveRecoveryFailures > 0)
        {
            _log(
                $"[HookWatchdog] {target.ProbeName} hook unresponsive; re-registering " +
                $"(died within {_policy.RapidRedeathWindowMs / 1000}s of recovery; " +
                $"cooldown escalated to {CurrentRecoveryCooldownMs(slot) / 1000}s)");
        }
        else
        {
            _log($"[HookWatchdog] {target.ProbeName} hook unresponsive; re-registering");
        }

        if (_disposed)
        {
            return;
        }

        if (_dispatcherQueue is null)
        {
            InvokeRecovery(target);
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed)
            {
                InvokeRecovery(target);
            }
        }))
        {
            _log(
                "[HookWatchdog] Recovery enqueue for " +
                $"{target.ProbeName} failed; dispatcher is gone");
        }
    }

    private void RunMaintenanceSlots(MaintenanceSlot[] slots, long nowTicks)
    {
        foreach (MaintenanceSlot slot in slots)
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            IHookRegistrationMaintenanceTarget? target;
            try
            {
                target = slot.Resolve();
            }
            catch (Exception ex)
            {
                _log($"[HookWatchdog] Maintenance target resolution failed: {ex.Message}");
                continue;
            }

            if (target is null)
            {
                continue;
            }

            try
            {
                CheckMaintenanceTarget(slot, target, nowTicks);
            }
            catch (Exception ex)
            {
                _log($"[HookWatchdog] Maintenance of {target.MaintenanceName} failed: {ex.Message}");
            }
        }
    }

    private void CheckMaintenanceTarget(
        MaintenanceSlot slot,
        IHookRegistrationMaintenanceTarget target,
        long nowTicks)
    {
        if (!target.RegistrationMaintenanceWanted)
        {
            slot.StopMaintenance(target);
            return;
        }

        if (slot.AttemptInFlight)
        {
            if (nowTicks - slot.LastAttemptTicks < _policy.MaintenanceEvaluationGraceMs)
            {
                return;
            }

            slot.AttemptInFlight = false;
            if (target.RegistrationHealthy)
            {
                if (slot.ConsecutiveFailures > 0)
                {
                    _log(
                        $"[HookWatchdog] {target.MaintenanceName} heartbeat restored " +
                        "registration; resetting backoff");
                }

                slot.ConsecutiveFailures = 0;
            }
            else
            {
                slot.ConsecutiveFailures++;
                _log(
                    $"[HookWatchdog] {target.MaintenanceName} heartbeat left registration " +
                    $"unhealthy; backing off (failures={slot.ConsecutiveFailures}, next in " +
                    $"{CurrentMaintenanceIntervalMs(slot.ConsecutiveFailures) / 1000}s)");
            }

            return;
        }

        if (slot.HasAttempted &&
            nowTicks - slot.LastAttemptTicks < CurrentMaintenanceIntervalMs(slot.ConsecutiveFailures))
        {
            return;
        }

        slot.HasAttempted = true;
        slot.LastAttemptTicks = nowTicks;
        slot.AttemptInFlight = true;
        _logRoutine($"[HookWatchdog] {target.MaintenanceName} issuing registration heartbeat");
        if (_disposed)
        {
            return;
        }

        if (_dispatcherQueue is null)
        {
            InvokeHeartbeat(target);
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed)
            {
                InvokeHeartbeat(target);
            }
        }))
        {
            slot.AttemptInFlight = false;
            _log(
                "[HookWatchdog] Heartbeat enqueue for " +
                $"{target.MaintenanceName} failed; dispatcher is gone");
        }
    }

    private long CurrentRecoveryCooldownMs(WatchSlot slot)
    {
        long cooldown = _policy.RecoveryCooldownBaseMs;
        for (int i = 0;
             i < slot.ConsecutiveRecoveryFailures && cooldown < _policy.RecoveryCooldownMaxMs;
             i++)
        {
            cooldown = Math.Min(cooldown * 2, _policy.RecoveryCooldownMaxMs);
        }

        return cooldown;
    }

    private long CurrentMaintenanceIntervalMs(int consecutiveFailures)
    {
        long interval = _policy.MaintenanceIntervalMs;
        for (int i = 0;
             i < consecutiveFailures && interval < _policy.MaintenanceMaxIntervalMs;
             i++)
        {
            interval = Math.Min(interval * 2, _policy.MaintenanceMaxIntervalMs);
        }

        return interval;
    }

    private void InvokeRecovery(IHookHealthProbeTarget target)
    {
        try
        {
            target.RecoverHook();
        }
        catch (Exception ex)
        {
            _log($"[HookWatchdog] Recovery of {target.ProbeName} failed: {ex.Message}");
        }
    }

    private void InvokeHeartbeat(IHookRegistrationMaintenanceTarget target)
    {
        try
        {
            target.RunRegistrationHeartbeat();
        }
        catch (Exception ex)
        {
            _log($"[HookWatchdog] Heartbeat of {target.MaintenanceName} failed: {ex.Message}");
        }

        // The heartbeat is the only periodic maintenance pass in the process, so it is where
        // an idle UIAccess relay gets its retry. The relay's own state gates the attempt
        // (support check, permanent-disable flag, a cooldown that doubles per failed start up
        // to ten minutes, in-flight start); an active relay is left alone here because its
        // rehook is driven by lifecycle recovery.
        try
        {
            if (UIAccessRelayService.Current is { IsActive: false } idleRelay)
            {
                idleRelay.OnLifecycleRecoveryRequested();
            }
        }
        catch (Exception ex)
        {
            _log($"[HookWatchdog] Relay recovery alongside {target.MaintenanceName} failed: {ex.Message}");
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(_policy.TickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    await RunCycleOnceAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log($"[HookWatchdog] Cycle failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
    }
}
