namespace DeskBox.Services;

/// <summary>
/// A transfer may copy in the background for hours but only needs the UI at
/// admission and while the Shell is waiting for input. STA callbacks post
/// changes without waiting on the dispatcher or moving a window.
/// </summary>
internal sealed class ShellTransferInteraction : IDisposable
{
    private readonly Action<Action> _dispatch;
    private readonly Func<WidgetInteraction?> _acquire;
    private WidgetInteraction? _ticket;
    private const int Finished = -1, Running = 0, Starting = 1, Asking = 2;
    private int _state = Starting;

    internal ShellTransferInteraction(Action<Action> dispatch, Func<WidgetInteraction?> acquire)
    {
        _dispatch = dispatch;
        _acquire = acquire;
        _dispatch(Reconcile);
    }

    internal void Progress()
    {
        if (Interlocked.CompareExchange(ref _state, Running, Starting) == Starting)
            _dispatch(Reconcile);
    }

    internal void Waiting(bool waiting)
    {
        int value = waiting ? Asking : Running;
        int old;
        do
        {
            old = Volatile.Read(ref _state);
            if (old == Finished || old == value) return;
        } while (Interlocked.CompareExchange(ref _state, value, old) != old);
        _dispatch(Reconcile);
    }

    private void Reconcile()
    {
        if (Volatile.Read(ref _state) > Running) _ticket ??= _acquire();
        else Interlocked.Exchange(ref _ticket, null)?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, Finished) != Finished) _dispatch(Reconcile);
    }
}
