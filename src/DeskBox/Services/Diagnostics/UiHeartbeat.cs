namespace DeskBox.Services;

/// <summary>One in-flight UI probe, shared by the timer and the UI dispatcher.</summary>
internal sealed class UiHeartbeat
{
    internal const int IntervalMs = 15_000;
    private readonly object _gate = new();
    private long? _postedAt;
    private long _lastTick;
    private int _misses;

    internal readonly record struct Sample(bool Post, bool Report, int Misses, long DelayMs);

    internal Sample Tick(long now)
    {
        lock (_gate)
        {
            if (_postedAt is not long posted)
            {
                _postedAt = _lastTick = now;
                return new Sample(true, false, 0, 0);
            }

            // A suspended machine or stalled timer is not evidence of a UI
            // hang. Give the pending callback a full interval after resume.
            if (now - _lastTick > 2 * IntervalMs && _misses == 0)
            {
                _postedAt = _lastTick = now;
                return default;
            }

            if (now - _lastTick < IntervalMs - 500)
            {
                return default;
            }

            _lastTick = now;
            _misses++;
            bool report = _misses is 1 or 5 || _misses % 20 == 0;
            return new Sample(false, report, _misses, now - posted);
        }
    }

    internal long? Acknowledge(long now)
    {
        lock (_gate)
        {
            long? elapsed = _misses > 0 ? now - _postedAt : null;
            _postedAt = null;
            _misses = 0;
            return elapsed;
        }
    }
}
