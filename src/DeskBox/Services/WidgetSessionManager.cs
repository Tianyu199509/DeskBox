namespace DeskBox.Services;

public enum WidgetSessionState
{
    DesktopResting,
    RaisedSession,
    InteractionActive,
    Hidden
}

internal enum WidgetInteractionKind { Control, FileDrag, Shell, Launch, Choice }

/// <summary>A lifetime belongs to one operation, even across hide / show or cancellation.</summary>
public sealed class WidgetInteraction : IDisposable
{
    private Action<WidgetInteraction>? _release;
    internal WidgetInteraction(long id, long epoch, string reason, WidgetInteractionKind kind,
        IntPtr origin, string? dragId, Action<WidgetInteraction> release)
    {
        Id = id;
        Epoch = epoch;
        Reason = reason;
        Kind = kind;
        Origin = origin;
        DragId = dragId;
        _release = release;
    }

    internal long Id { get; }
    internal long Epoch { get; }
    internal string Reason { get; }
    internal WidgetInteractionKind Kind { get; }
    internal IntPtr Origin { get; }
    internal string? DragId { get; }
    internal bool IsCurrent => Volatile.Read(ref _release) is not null;
    internal void Retire() => Interlocked.Exchange(ref _release, null);
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(this);
}

/// <summary>
/// UI-thread state for one presentation. Releasing an old operation can never
/// decrement another operation, including late finally blocks after a hide.
/// </summary>
public sealed class WidgetSessionManager
{
    private readonly Action<string>? _log;
    private readonly Action<string>? _logImportant;
    private readonly Dictionary<long, WidgetInteraction> _active = [];
    private WidgetSessionState _resting = WidgetSessionState.DesktopResting;
    private long _nextId;
    private long _epoch;

    public WidgetSessionManager(Action<string>? log = null, Action<string>? logImportant = null)
    {
        _log = log;
        _logImportant = logImportant;
    }

    public WidgetSessionState State => IsInteractionActive ? WidgetSessionState.InteractionActive : _resting;
    public bool IsRaised => State is WidgetSessionState.RaisedSession or WidgetSessionState.InteractionActive;
    public bool IsInteractionActive => _active.Count != 0;
    internal long Epoch => _epoch;
    internal long LastOperationId => _nextId;
    internal bool HasFileDrag => _active.Values.Any(static op => op.Kind == WidgetInteractionKind.FileDrag);
    internal bool HasExternalOperation => _active.Values.Any(static op => op.Kind != WidgetInteractionKind.Control);
    internal bool HasPendingDialog => _active.Values.Any(static op =>
        op.Kind is WidgetInteractionKind.Shell or WidgetInteractionKind.Launch or WidgetInteractionKind.Choice);

    public event Action? InteractionActiveChanged;
    internal event Action<WidgetInteraction>? InteractionCompleted;

    public void ForceResetInteractions(string reason)
    {
        if (HasExternalOperation || !IsInteractionActive) return;
        InvalidateInteractions(reason);
        _logImportant?.Invoke($"[WidgetSession] stale controls released reason={reason}");
    }

    internal void InvalidateInteractions(string reason)
    {
        _epoch++;
        if (_active.Count == 0) return;
        foreach (var token in _active.Values) token.Retire();
        _active.Clear();
        NotifyChanged();
        _log?.Invoke($"[WidgetSession] retired epoch={_epoch} reason={reason}");
    }

    public void MarkDesktopResting(string reason) => SetRestingState(WidgetSessionState.DesktopResting, reason);
    public void MarkRaisedSession(string reason) => SetRestingState(WidgetSessionState.RaisedSession, reason);

    public void MarkHidden(string reason)
    {
        SetRestingState(WidgetSessionState.Hidden, reason);
        InvalidateInteractions(reason);
    }

    public WidgetInteraction BeginInteraction(string reason) =>
        BeginInteraction(reason, WidgetInteractionKind.Control, IntPtr.Zero);

    internal void ReconcileAbandonedDrags(Func<string, bool> isLive)
    {
        if (HasPendingDialog || !HasFileDrag) return;
        foreach (var op in _active.Values.Where(op => op.Kind == WidgetInteractionKind.FileDrag &&
                     op.DragId is { } id && !isLive(id)).ToArray())
            op.Dispose();
    }

    internal void HandoffDrag(string dragId)
    {
        // Payload ownership outlives the gesture. Only the matching transfer
        // may release that gesture's layer hold. Shell UI has its own ticket.
        _active.Values.FirstOrDefault(op => op.Kind == WidgetInteractionKind.FileDrag &&
            op.DragId == dragId)?.Dispose();
    }

    internal WidgetInteraction BeginInteraction(string reason, WidgetInteractionKind kind, IntPtr origin,
        string? dragId = null)
    {
        var token = new WidgetInteraction(++_nextId, _epoch, reason, kind, origin, dragId, Complete);
        _active.Add(token.Id, token);
        if (_active.Count == 1) NotifyChanged();
        _log?.Invoke($"[WidgetSession] begin id={token.Id} epoch={_epoch} kind={kind} origin=0x{origin:X} reason={reason}");
        return token;
    }

    private void Complete(WidgetInteraction token)
    {
        if (_epoch != token.Epoch || !_active.Remove(token.Id)) return;
        _log?.Invoke($"[WidgetSession] end id={token.Id} epoch={_epoch} reason={token.Reason} active={_active.Count}");
        if (_active.Count == 0) NotifyChanged();
        if (_epoch == token.Epoch) InteractionCompleted?.Invoke(token);
    }

    private void NotifyChanged()
    {
        try { InteractionActiveChanged?.Invoke(); }
        catch (Exception ex) { _logImportant?.Invoke($"[WidgetSession] listener failed: {ex.Message}"); }
    }

    private void SetRestingState(WidgetSessionState state, string reason)
    {
        _resting = state;
        _log?.Invoke($"[WidgetSession] state={State} resting={state} reason={reason} interactions={_active.Count}");
    }
}
