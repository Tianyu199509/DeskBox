namespace DeskBox.Helpers;

// Scheduling and lifecycle changes are owned by the UI thread. A rejected
// dispatcher post can retire its own ticket on the delay continuation.
internal sealed class ShadowAttachRetry
{
    private static readonly int[] DelaysMs = [100, 300, 1000];
    private int _attempts;
    private long _nextTicket;
    private long _pending;
    private bool _stopped;

    public bool CanAttempt => !_stopped && Volatile.Read(ref _pending) == 0;

    public bool TrySchedule(out long ticket, out int delayMs)
    {
        ticket = 0;
        delayMs = 0;
        if (!CanAttempt)
        {
            return false;
        }

        if (_attempts == DelaysMs.Length)
        {
            Stop();
            return false;
        }

        delayMs = DelaysMs[_attempts++];
        ticket = ++_nextTicket;
        Volatile.Write(ref _pending, ticket);
        return true;
    }

    public bool Retire(long ticket) =>
        ticket != 0 && Interlocked.CompareExchange(ref _pending, 0, ticket) == ticket;

    public void Stop()
    {
        _stopped = true;
        Interlocked.Exchange(ref _pending, 0);
    }

    public void Reset()
    {
        Stop();
        _attempts = 0;
        _stopped = false;
    }
}
