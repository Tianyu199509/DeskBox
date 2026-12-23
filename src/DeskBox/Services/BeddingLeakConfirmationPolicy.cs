using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Tracks the consecutive-observation state for the desktop-pinned bedding
/// watchdog. A repair may only run after the same leak pattern (identified by
/// the foreign window found below the group) persists across consecutive
/// observations, so transient activation states never trigger a re-bed.
/// </summary>
internal static class BeddingLeakConfirmationPolicy
{
    public const long UnrebeddableWitnessCooldownMs = 10 * 60_000;

    /// <summary>
    /// Persistent leak-tracking state: the foreign window that witnessed the
    /// previous observation, and how many consecutive observations it has
    /// been seen in.
    /// </summary>
    public readonly record struct LeakTracking(
        IntPtr LastWitness,
        int Confirmations,
        IntPtr LastRepairedWitness = default,
        int ConsecutiveRepairsForWitness = 0,
        long NextAllowedRepairTickMs = 0)
    {
        public static LeakTracking Empty { get; } = new(IntPtr.Zero, 0);
    }

    /// <summary>
    /// Returns true for visible HWNDs that carry zero visual footprint (0x0
    /// helper/watermark hosts such as water_mask_wnd) or layered click-through
    /// desktop overlays (WS_EX_TRANSPARENT | WS_EX_LAYERED). They cannot be
    /// interacted with as foreground app windows and must not trigger
    /// repeated desktop-pinned re-bedding (GH#667).
    /// </summary>
    public static bool IsVisuallyInsignificantWindow(
        int width,
        int height,
        int extendedStyle,
        int transparentStyleBit,
        int layeredStyleBit)
    {
        if (width <= 0 || height <= 0)
        {
            return true;
        }

        bool isTransparent = (extendedStyle & transparentStyleBit) != 0;
        bool isLayered = (extendedStyle & layeredStyleBit) != 0;
        // A 1x1 no-activate tool helper (e.g. WeCom's Flutter host) has
        // no user surface. Keep small but interactive application windows.
        const int helper = Win32Helper.WS_EX_TOOLWINDOW | Win32Helper.WS_EX_NOACTIVATE;
        return (isTransparent && isLayered) ||
               (width == 1 && height == 1 && (extendedStyle & helper) == helper);
    }

    public static bool IsRepairThrottled(
        LeakTracking tracking,
        IntPtr witness,
        long nowTickMs) =>
        witness != IntPtr.Zero &&
        witness == tracking.LastRepairedWitness &&
        tracking.ConsecutiveRepairsForWitness > 0 &&
        nowTickMs < tracking.NextAllowedRepairTickMs;

    public static LeakTracking RecordRepairAttempt(
        LeakTracking tracking,
        IntPtr witness,
        long nowTickMs)
    {
        int consecutive = witness == tracking.LastRepairedWitness
            ? Math.Min(tracking.ConsecutiveRepairsForWitness + 1, 6)
            : 1;
        long cooldownMs = consecutive switch
        {
            <= 1 => 0,
            2 => 30_000,
            3 => 60_000,
            _ => 120_000
        };
        return new LeakTracking(
            LastWitness: IntPtr.Zero,
            Confirmations: 0,
            LastRepairedWitness: witness,
            ConsecutiveRepairsForWitness: consecutive,
            NextAllowedRepairTickMs: nowTickMs + cooldownMs);
    }

    public static LeakTracking ClearPendingObservation(LeakTracking tracking) =>
        tracking with
        {
            LastWitness = IntPtr.Zero,
            Confirmations = 0
        };

    public static LeakTracking RecordUnrebeddableWitness(
        LeakTracking tracking,
        IntPtr witness,
        long nowTickMs) =>
        new(
            LastWitness: IntPtr.Zero,
            Confirmations: 0,
            LastRepairedWitness: witness,
            ConsecutiveRepairsForWitness: Math.Max(tracking.ConsecutiveRepairsForWitness + 1, 6),
            NextAllowedRepairTickMs: nowTickMs + UnrebeddableWitnessCooldownMs);

    /// <summary>
    /// Observes one leak witness. A different witness restarts the count at
    /// one; the same witness seen <paramref name="requiredConfirmations"/>
    /// times in a row confirms the leak.
    /// </summary>
    public static (LeakTracking Tracking, bool Confirmed) Observe(
        LeakTracking tracking,
        IntPtr witness,
        int requiredConfirmations)
    {
        if (requiredConfirmations <= 1)
        {
            return (tracking with { LastWitness = witness, Confirmations = 1 }, true);
        }

        int confirmations = witness == tracking.LastWitness
            ? tracking.Confirmations + 1
            : 1;
        LeakTracking updated = tracking with { LastWitness = witness, Confirmations = confirmations };
        return (updated, confirmations >= requiredConfirmations);
    }
}

/// <summary>UI-thread scoped to one desktop host. Pending confirmation
/// follows the current witness, but cooldown survives a different witness.</summary>
internal sealed class DesktopRepairHistory
{
    internal readonly record struct Identity(nint Window, uint Process);
    private readonly Dictionary<Identity, (BeddingLeakConfirmationPolicy.LeakTracking State, long At)> _entries = [];
    private nint _host;
    private long _groupUntil;
    private int _stalled;
    private const int Capacity = 64;

    internal void Reset(nint host = default)
    {
        _host = host;
        _entries.Clear();
        _stalled = 0;
        _groupUntil = 0;
    }

    internal bool ChangeHost(nint host)
    {
        if (host == _host) return false;
        Reset(host);
        return true;
    }

    internal bool ShouldDelay(Identity id, long now) =>
        now < _groupUntil || (_entries.TryGetValue(id, out var entry) &&
            BeddingLeakConfirmationPolicy.IsRepairThrottled(entry.State, id.Window, now));

    internal void Record(Identity id, long now, bool sameWitness, bool stillDisplaced)
    {
        if (id.Window == 0) return;
        var prior = _entries.GetValueOrDefault(id);
        var state = now - prior.At > BeddingLeakConfirmationPolicy.UnrebeddableWitnessCooldownMs
            ? BeddingLeakConfirmationPolicy.LeakTracking.Empty : prior.State;
        state = sameWitness
            ? BeddingLeakConfirmationPolicy.RecordUnrebeddableWitness(state, id.Window, now)
            : BeddingLeakConfirmationPolicy.RecordRepairAttempt(state, id.Window, now);
        if (_entries.Count >= Capacity && !_entries.ContainsKey(id))
            _entries.Remove(_entries.MinBy(e => e.Value.At).Key);
        _entries[id] = (state, now);
        _stalled = stillDisplaced ? Math.Min(5, _stalled + 1) : 0;
        _groupUntil = _stalled >= 3 ? now + (15_000L << (_stalled - 3)) : 0;
    }
}
