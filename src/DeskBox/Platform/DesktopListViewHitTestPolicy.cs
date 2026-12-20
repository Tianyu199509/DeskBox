namespace DeskBox.Platform;

internal readonly record struct DesktopAccessibleHit(int HResult, bool IsBlank, string Stage);

/// <summary>
/// Only an unavailable accessibility provider justifies an independent hit test.
/// An icon, a child object, a miss or an ambiguous result must never become a
/// blank click. Remember failures briefly, never the position of any icon.
/// </summary>
internal sealed class DesktopListViewHitTestPolicy(
    Func<nint, int?> readCount,
    Func<nint, int, int, DesktopAccessibleHit> accessibility,
    Func<nint, int, int, int, long, bool?> shell,
    Action<string> log)
{
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int RetryMs = 10_000;
    private const int FailureDelayMs = 1_000;
    private const int LogIntervalMs = 60_000;

    // The STA runner serializes requests, but an abandoned worker can finish late.
    private sealed record Pause(nint Window, long Until);
    private volatile Pause? _skipAccessibility;
    private volatile Pause? _skipAll;
    private long _nextErrorLog;
    private long _nextShellLog;

    internal bool IsBlank(nint window, int x, int y, long now)
    {
        if (_skipAll is { } stalled && stalled.Window == window && now < stalled.Until)
        {
            return false;
        }

        int? count = readCount(window);
        bool blocked = _skipAccessibility is { } pause && pause.Window == window && now < pause.Until;
        if (count != 0 && !blocked)
        {
            DesktopAccessibleHit hit = accessibility(window, x, y);
            if (hit.HResult >= 0)
            {
                return hit.HResult == 0 && hit.IsBlank;
            }

            ReportFailure(hit.Stage, hit.HResult, now);
            if (hit.HResult is not (OutOfMemory or AccessDenied))
            {
                return false;
            }

            _skipAccessibility = new(window, now + RetryMs);
        }

        // A failed/timed-out item count is unknown, never an empty desktop.
        bool? blank = count is >= 0 ? shell(window, x, y, count.Value, now) : null;
        if (blank.HasValue)
        {
            return blank.Value;
        }

        BackOff(window, now);
        if (CanLog(ref _nextShellLog, now))
        {
            log("[DesktopHitTest] Shell could not verify the desktop layout. Ignoring the click.");
        }

        return false;
    }

    internal void BackOff(nint window, long now) =>
        _skipAll = new(window, now + FailureDelayMs);

    internal void ReportFailure(string stage, int hr, long now)
    {
        if (CanLog(ref _nextErrorLog, now))
        {
            log($"[DesktopHitTest] {stage} failed hr=0x{hr:X8}");
        }
    }

    private static bool CanLog(ref long deadline, long now)
    {
        long next = Volatile.Read(ref deadline);
        return now >= next &&
               Interlocked.CompareExchange(ref deadline, now + LogIntervalMs, next) == next;
    }
}
