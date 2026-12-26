namespace DeskBox.Helpers;

/// <summary>
/// Liveness watchdog for one synchronous STA Shell operation that may never
/// return (feedback 455: an IFileOperation transfer started and never came
/// back; the caller's await hung forever and only killing the process ended
/// the pending import).
///
/// IFileOperation exposes no cross-thread Abort, and COM STA affinity makes
/// aborting the owning thread unsafe: <see cref="System.Threading.Thread.Abort"/>
/// cannot be delivered while the thread is inside the native call. The only
/// sanctioned move is to stop waiting — declare the operation dead once it
/// has shown no Shell progress for the whole inactivity window, abandon the
/// thread (a counted, logged, bounded leak), and surface a retryable failure.
///
/// Progress is whatever the call site can observe: for shell transfers every
/// <c>IFileOperationProgressSink</c> callback (StartOperations, Pre/Post item,
/// UpdateProgress, FinishOperations) pulses the watchdog, so a legitimate
/// minute-level transfer keeps renewing the deadline and is never abandoned.
/// </summary>
internal sealed class StaOperationWatchdog
{
    private readonly long _inactivityTimeoutMilliseconds;
    private readonly long _startupTimeoutMilliseconds;
    private readonly Func<long> _clockMilliseconds;
    private readonly TimeSpan _pollInterval;
    private long _lastActivityMilliseconds;
    private int _waitingForUser;
    private int _operationStarted;

    /// <param name="inactivityTimeout">
    /// How long without a single <see cref="Pulse"/> the operation may run
    /// before it is declared dead once the underlying Shell operation has
    /// started delivering callbacks. Tier per call site: interactive shell
    /// transfers use a short budget; headless bulk work keeps a far longer
    /// one.
    /// </param>
    /// <param name="clockMilliseconds">
    /// Monotonic millisecond clock. Injectable so tests drive time without
    /// real waits. Defaults to <see cref="Environment.TickCount64"/>.
    /// </param>
    /// <param name="pollInterval">
    /// How often the runner re-checks liveness. Defaults to a quarter of the
    /// minimum configured timeout clamped to [50ms, 500ms].
    /// </param>
    /// <param name="startupTimeout">
    /// Optional shorter liveness budget applied before
    /// <see cref="MarkOperationStarted"/> is called (for example while
    /// <c>CoCreateInstance</c>, <c>SHCreateItemFromParsingName</c>, or entering
    /// <c>PerformOperations</c> before <c>StartOperations</c> / <c>PauseTimer</c>
    /// could wedge silently without ever starting a transfer). Defaults to
    /// <paramref name="inactivityTimeout"/>.
    /// </param>
    internal StaOperationWatchdog(
        TimeSpan inactivityTimeout,
        Func<long>? clockMilliseconds = null,
        TimeSpan? pollInterval = null,
        TimeSpan? startupTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            inactivityTimeout,
            TimeSpan.Zero);
        _inactivityTimeoutMilliseconds =
            (long)inactivityTimeout.TotalMilliseconds;
        if (startupTimeout is { } initialBudget)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
                initialBudget,
                TimeSpan.Zero);
            _startupTimeoutMilliseconds =
                Math.Min((long)initialBudget.TotalMilliseconds, _inactivityTimeoutMilliseconds);
        }
        else
        {
            _startupTimeoutMilliseconds = _inactivityTimeoutMilliseconds;
        }

        _clockMilliseconds = clockMilliseconds ??
            (static () => Environment.TickCount64);
        if (pollInterval is { } interval)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
            _pollInterval = interval;
        }
        else
        {
            long shortestBudget = Math.Min(
                _startupTimeoutMilliseconds,
                _inactivityTimeoutMilliseconds);
            long derived = Math.Max(50, shortestBudget / 4);
            _pollInterval = TimeSpan.FromMilliseconds(Math.Min(derived, 500));
        }

        _lastActivityMilliseconds = _clockMilliseconds();
    }

    internal Services.ShellTransferInteraction? WindowScope { get; init; }

    internal TimeSpan InactivityTimeout =>
        TimeSpan.FromMilliseconds(_inactivityTimeoutMilliseconds);

    internal TimeSpan StartupTimeout =>
        TimeSpan.FromMilliseconds(_startupTimeoutMilliseconds);

    internal TimeSpan EffectiveTimeout =>
        TimeSpan.FromMilliseconds(EffectiveTimeoutMilliseconds);

    private long EffectiveTimeoutMilliseconds =>
        Volatile.Read(ref _operationStarted) != 0
            ? _inactivityTimeoutMilliseconds
            : _startupTimeoutMilliseconds;

    internal TimeSpan PollInterval => _pollInterval;

    /// <summary>Current clock reading; exposed for the runner's poll loop.</summary>
    internal long ReadClockMilliseconds() => _clockMilliseconds();

    /// <summary>
    /// Promotes the watchdog from its pre-start budget to the full active
    /// <see cref="InactivityTimeout"/> once the Shell engine delivers its first
    /// operational callback or resumes after user interaction.
    /// </summary>
    internal void MarkOperationStarted() =>
        Volatile.Write(ref _operationStarted, 1);

    /// <summary>
    /// Records observable progress. Thread-safe: progress sinks pulse from
    /// the STA worker thread while the runner polls from the awaiting side.
    /// </summary>
    internal void Pulse()
    {
        Interlocked.Exchange(
            ref _lastActivityMilliseconds,
            _clockMilliseconds());
    }

    internal void PauseForUser() => Interlocked.Exchange(ref _waitingForUser, 1);

    internal void ResumeAfterUser()
    {
        MarkOperationStarted();
        Pulse();
        Volatile.Write(ref _waitingForUser, 0);
    }

    /// <param name="workerThread">
    /// The STA thread running the operation. A thread that is administratively
    /// suspended shows no progress but is not dead — abandoning it would be
    /// wrong, so suspension suppresses the timeout verdict.
    /// </param>
    internal bool ShouldAbandon(
        long nowMilliseconds,
        Thread? workerThread,
        out TimeSpan idleDuration)
    {
        long lastActivity = Volatile.Read(ref _lastActivityMilliseconds);
        long idleMilliseconds = nowMilliseconds - lastActivity;
        idleDuration = TimeSpan.FromMilliseconds(
            Math.Max(0, idleMilliseconds));
        if (Volatile.Read(ref _waitingForUser) != 0 ||
            idleMilliseconds < EffectiveTimeoutMilliseconds)
        {
            return false;
        }

        return workerThread is null ||
               (workerThread.ThreadState & ThreadState.Suspended) == 0;
    }
}
