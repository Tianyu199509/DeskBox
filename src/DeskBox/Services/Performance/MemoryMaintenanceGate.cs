namespace DeskBox.Services;

/// <summary>
/// One process-wide operation at a time. The owner is the main App instance.
/// UI activity invalidates work which has left the dispatcher but has not
/// reached the destructive step yet. Never block the UI waiting for the pool.
/// </summary>
internal sealed class MemoryMaintenanceGate
{
    private long _revision;
    private int _running;
    private long _lastInputTick;

    internal bool IsRunning => Volatile.Read(ref _running) != 0;

    internal void Invalidate() => Interlocked.Increment(ref _revision);

    // Scroll callbacks are high-frequency. Avoid dispatching, enumerating
    // windows or stopping/restarting timers on every intermediate frame.
    internal void NoteInput()
    {
        Volatile.Write(ref _lastInputTick, Environment.TickCount64);
        Invalidate();
    }

    internal long LastInputTick => Volatile.Read(ref _lastInputTick);

    internal bool HasRecentInput
    {
        get
        {
            long input = LastInputTick;
            return input != 0 && Environment.TickCount64 - input < 1500;
        }
    }

    internal Task<T> RunAsync<T>(
        Func<Task<bool>> confirmOnDispatcher,
        Func<Func<bool>, T> work,
        T busy,
        T cancelled)
    {
        long revision = Volatile.Read(ref _revision);
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return Task.FromResult(busy);

        bool IsCurrent() => Volatile.Read(ref _revision) == revision;
        return Task.Run(async () =>
        {
            try
            {
                if (!IsCurrent() || !await confirmOnDispatcher().ConfigureAwait(false) || !IsCurrent())
                    return cancelled;

                return work(IsCurrent);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });
    }
}
