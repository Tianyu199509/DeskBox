namespace DeskBox.Services;

public sealed record TextShadowDiagnostic(long Attempts, long Attached, long TransitionSkips,
    long RetriesScheduled, long StoppedAfterFailure, long CleanupFailures);

internal static class TextShadowDiagnostics
{
    private static long _attempts, _attached, _skipped, _retries, _stopped, _cleanupFailures;

    internal static void Attempted() => Interlocked.Increment(ref _attempts);
    internal static void Attached() => Interlocked.Increment(ref _attached);
    internal static void SkippedTransition() => Interlocked.Increment(ref _skipped);
    internal static void Retried() => Interlocked.Increment(ref _retries);
    internal static void Stopped() => Interlocked.Increment(ref _stopped);
    internal static void CleanupFailed() => Interlocked.Increment(ref _cleanupFailures);

    internal static TextShadowDiagnostic Snapshot() => new(
        Interlocked.Read(ref _attempts), Interlocked.Read(ref _attached), Interlocked.Read(ref _skipped),
        Interlocked.Read(ref _retries), Interlocked.Read(ref _stopped), Interlocked.Read(ref _cleanupFailures));
}
