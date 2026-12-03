namespace DeskBox.Services;

/// <summary>
/// Trips after <see cref="TripThreshold"/> unanswered user commands inside
/// <see cref="WindowMs"/> and, for the next <see cref="OpenMs"/>, lets those commands fail
/// fast so callers fall back locally instead of blocking their (UI) thread for the full
/// per-command timeout on every attempt. Any reply, a reconnect, or a disconnect proves
/// the helper is responsive again and resets it.
/// </summary>
internal sealed class UIAccessNoResponseCircuitBreaker
{
    internal const int TripThreshold = 3;
    internal const long WindowMs = 10_000;
    internal const long OpenMs = 30_000;

    private readonly object _gate = new();
    private readonly long[] _timeoutTicks = new long[TripThreshold];
    private int _timeoutCount;
    private long _openUntilTicks;

    internal bool IsOpen(long nowTicks) => Volatile.Read(ref _openUntilTicks) > nowTicks;

    /// <summary>Records one unanswered command; returns true when this record trips the breaker.</summary>
    internal bool RecordTimeout(long nowTicks)
    {
        lock (_gate)
        {
            if (_openUntilTicks > nowTicks)
            {
                return false;
            }

            int kept = 0;
            for (int i = 0; i < _timeoutCount; i++)
            {
                if (nowTicks - _timeoutTicks[i] < WindowMs)
                {
                    _timeoutTicks[kept++] = _timeoutTicks[i];
                }
            }

            _timeoutTicks[kept] = nowTicks;
            _timeoutCount = kept + 1;
            if (_timeoutCount < TripThreshold)
            {
                return false;
            }

            _openUntilTicks = nowTicks + OpenMs;
            _timeoutCount = 0;
            return true;
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _timeoutCount = 0;
            Volatile.Write(ref _openUntilTicks, 0);
        }
    }
}
