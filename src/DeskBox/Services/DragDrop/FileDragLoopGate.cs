using DeskBox.Platform;

namespace DeskBox.Services.DragDrop;

// Only an OLE callback can authorize a drop. Out-of-band button state can
// cancel a stale gesture or a second press, never start a transfer.
internal sealed class FileDragLoopGate
{
    internal const int ReleaseGraceMs = 200;
    private enum Phase { Held, Released, Cancelled, HandedToOle, Finished }
    private readonly object _gate = new();
    private Phase _phase;
    private long _released;

    internal void Observe(long now, bool down, bool escapeOrOwnerGone)
    {
        lock (_gate)
        {
            if (_phase is not (Phase.Held or Phase.Released)) return;
            if (escapeOrOwnerGone || _phase == Phase.Released && (down || now - _released >= ReleaseGraceMs))
                _phase = Phase.Cancelled;
            else if (_phase == Phase.Held && !down)
            {
                _released = now;
                _phase = Phase.Released;
            }
        }
    }

    internal int Decide(long now, int action, bool physicalDown)
    {
        lock (_gate)
        {
            if (_phase is not (Phase.Held or Phase.Released)) return FileOleSource.Cancel;
            if (action == FileOleSource.Cancel ||
                (_phase == Phase.Released && (physicalDown || now - _released >= ReleaseGraceMs)) ||
                (action == FileOleSource.Drop && physicalDown))
            {
                _phase = Phase.Cancelled;
                return FileOleSource.Cancel;
            }
            if (action == FileOleSource.Drop) _phase = Phase.HandedToOle;
            return action;
        }
    }

    internal void Finish()
    {
        lock (_gate) _phase = Phase.Finished;
    }
}

internal sealed class FileDragWatch : IDisposable
{
    private readonly CancellationToken _shutdown;
    private readonly Timer _timer;
    private readonly FileDragLoopGate _gate = new();
    private int _stopped;

    internal FileDragWatch(CancellationToken shutdown)
    {
        _shutdown = shutdown;
        _timer = new Timer(Check, null, 16, 16);
    }

    internal int Decide(int action)
    {
        if (ShouldCancel()) action = FileOleSource.Cancel;
        int decision = _gate.Decide(Environment.TickCount64, action, Win32Helper.IsPrimaryMouseButtonDown());
        if (decision != 0) Dispose();
        return decision;
    }

    private bool ShouldCancel() =>
        _shutdown.IsCancellationRequested || Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Escape);

    private void Check(object? _)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        try
        {
            _gate.Observe(Environment.TickCount64, Win32Helper.IsPrimaryMouseButtonDown(), ShouldCancel());
        }
        catch { _gate.Observe(Environment.TickCount64, false, true); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _gate.Finish();
        _timer.Dispose();
    }
}
