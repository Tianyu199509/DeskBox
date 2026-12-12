namespace DeskBox.Controls;

/// <summary>
/// A released mouse button does not mean the native drag loop has finished.
/// Keep recovery out of that loop until the source completion callback arrives.
/// </summary>
internal sealed class FileDragSessionState
{
    internal string? SessionId { get; private set; }

    internal bool IsSystemDragInProgress { get; private set; }

    internal bool ReleaseRecoveryPending { get; private set; }

    internal void Prepare(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionId = sessionId;
        IsSystemDragInProgress = false;
        ReleaseRecoveryPending = false;
    }

    internal void Begin(string sessionId)
    {
        Prepare(sessionId);
        IsSystemDragInProgress = true;
    }

    internal bool DeferReleaseRecovery()
    {
        if (!IsSystemDragInProgress)
        {
            return false;
        }

        ReleaseRecoveryPending = true;
        return true;
    }

    internal bool Complete(string? sessionId)
    {
        if (sessionId is null || SessionId != sessionId) return false;
        SessionId = null;
        IsSystemDragInProgress = false;
        ReleaseRecoveryPending = false;
        return true;
    }
}
