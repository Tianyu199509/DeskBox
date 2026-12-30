using Microsoft.UI.Dispatching;

namespace DeskBox.Services;

/// <summary>
/// Coalesces native per-window display messages and global topology polling into
/// one stable, generation-based restore operation.
/// </summary>
internal sealed class DisplayTopologyTransitionCoordinator : IDisposable
{
    internal static readonly TimeSpan ObservationInterval = TimeSpan.FromMilliseconds(180);
    internal static readonly TimeSpan VerificationDelay = TimeSpan.FromMilliseconds(140);
    private const int MaxRestoreRetryCount = 8;

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<string> _signatureProvider;
    private readonly Func<long, string, Task<bool>> _restoreAction;
    private readonly Action? _recoverBackdrops;
    private bool _backdropRecoveryPending;
    private readonly DisplayTopologyStabilityTracker _stabilityTracker = new(requiredObservations: 2);

    private long _generation;
    private string _pendingReasons = string.Empty;
    private int _restoreRetryCount;
    private bool _verificationPending;
    private bool _isExecuting;
    private bool _isDisposed;
    private string _lastBlockedReasons = string.Empty;

    // A held topology gate (display off, fullscreen, locked session) can
    // last for hours. Only the actual layout transaction is active UI work.
    internal bool IsApplyingLayout => _isExecuting;

    /// <summary>
    /// Application gate (spec 5.6). While closed, restore requests are
    /// parked: the latest reasons are recorded, no observation runs, and no
    /// retry budget is spent. Opening the gate re-requests automatically.
    /// </summary>
    internal DisplayTopologyGate Gate { get; } = new();

    public DisplayTopologyTransitionCoordinator(
        DispatcherQueue dispatcherQueue,
        Func<string> signatureProvider,
        Func<long, string, Task<bool>> restoreAction,
        Action? recoverBackdrops = null)
    {
        _dispatcherQueue = dispatcherQueue;
        _signatureProvider = signatureProvider;
        _restoreAction = restoreAction;
        _recoverBackdrops = recoverBackdrops;
        _timer = dispatcherQueue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += Timer_Tick;
        Gate.GateClosed += _ => OnGateClosed();
        Gate.GateOpened += OnGateOpened;
    }

    private void OnGateClosed()
    {
        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(OnGateClosed);
            return;
        }

        if (_isDisposed)
        {
            return;
        }

        _timer.Stop();
        _verificationPending = false;
        _stabilityTracker.Reset();
        if (!string.IsNullOrEmpty(_pendingReasons) && Gate.IsClosed)
        {
            LogBlockedGateIfChanged();
        }
    }

    private void OnGateOpened(DisplayTopologyGateReason reason)
    {
        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(() => OnGateOpened(reason));
            return;
        }

        if (_isDisposed)
        {
            return;
        }

        _backdropRecoveryPending |= reason == DisplayTopologyGateReason.FullscreenApp;
        if (Gate.IsClosed)
        {
            return;
        }

        if (string.IsNullOrEmpty(_pendingReasons))
        {
            // A game can relinquish the desktop without changing the display mode.
            if (_backdropRecoveryPending)
            {
                Schedule(ObservationInterval);
            }
            return;
        }

        App.Log("[DisplayTopology] gate opened; resuming parked restore");
        RequestRestore("gate-open");
    }

    internal void RequestBackdropRecovery()
    {
        if (_isDisposed) return;
        _backdropRecoveryPending = true;
        if (!Gate.IsClosed && string.IsNullOrEmpty(_pendingReasons))
        {
            Schedule(ObservationInterval);
        }
    }

    private void LogBlockedGateIfChanged()
    {
        string reasons = string.Join("|", Gate.ClosedReasons);
        if (!string.Equals(reasons, _lastBlockedReasons, StringComparison.Ordinal))
        {
            App.Log($"[DisplayTopology] gate closed reason={reasons}; parking restore");
            _lastBlockedReasons = reasons;
        }
    }

    public void RequestRestore(string reason)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(() => RequestRestore(reason));
            return;
        }

        // Do not postpone an observation indefinitely during a native event storm.
        bool observing = _timer.IsRunning && !_isExecuting && !_verificationPending &&
            !string.IsNullOrEmpty(_pendingReasons);
        _pendingReasons = CombineReasons(_pendingReasons, reason);
        if (observing) return;
        _generation++;
        _restoreRetryCount = 0;
        _verificationPending = false;
        _stabilityTracker.Reset();
        if (Gate.IsClosed)
        {
            LogBlockedGateIfChanged();
            return;
        }

        _lastBlockedReasons = string.Empty;
        Schedule(ObservationInterval);
    }

    private async void Timer_Tick(DispatcherQueueTimer sender, object args)
    {
        _timer.Stop();
        if (_isDisposed || Gate.IsClosed)
        {
            return;
        }

        if (_isExecuting) return;

        long generation = _generation;
        string signature = CaptureSignature();
        bool signatureChanged = !string.Equals(
            signature,
            _stabilityTracker.LastSignature,
            StringComparison.Ordinal);
        if (signatureChanged && _verificationPending)
        {
            // The topology moved again after the first apply. Treat the new
            // stable signature as a fresh apply before scheduling verification.
            _verificationPending = false;
        }

        if (!_stabilityTracker.Observe(signature))
        {
            Schedule(_stabilityTracker.ObservationDelay);
            return;
        }

        if (_backdropRecoveryPending && string.IsNullOrEmpty(_pendingReasons))
        {
            RecoverBackdrops();
            return;
        }

        bool isVerification = _verificationPending;
        bool completed = true;
        _isExecuting = true;
        try
        {
            completed = await _restoreAction(generation, _pendingReasons);
        }
        catch (Exception ex)
        {
            completed = false;
            App.Log($"[DisplayTopology] Restore generation={generation} failed: {ex}");
        }
        finally
        {
            _isExecuting = false;
        }

        // A newer native or polling signal owns the next pass. RequestRestore
        // has already reset the tracker and scheduled its observation timer.
        if (_isDisposed || Gate.IsClosed) return;
        if (generation != _generation)
        {
            Schedule(ObservationInterval);
            return;
        }

        if (!completed && _restoreRetryCount < MaxRestoreRetryCount)
        {
            _restoreRetryCount++;
            Schedule(ObservationInterval);
            return;
        }

        if (completed && !isVerification)
        {
            _verificationPending = true;
            Schedule(VerificationDelay);
            return;
        }

        string outcome = completed ? "completed" : "failed after retry limit";
        if (!completed) Interlocked.Increment(ref BackgroundWorkDiagnostics.ExhaustedDisplayRestores);
        App.Log(
            $"[DisplayTopology] Restore {outcome} generation={generation} " +
            $"reasons={_pendingReasons} signature={signature}");
        _pendingReasons = string.Empty;
        _verificationPending = false;
        _restoreRetryCount = 0;
        RecoverBackdrops();
    }

    private void RecoverBackdrops()
    {
        _backdropRecoveryPending = false;
        try
        {
            _recoverBackdrops?.Invoke();
        }
        catch (Exception ex)
        {
            App.Log($"[Backdrop] Recovery after display transition failed: {ex.Message}");
        }
    }

    private string CaptureSignature()
    {
        try
        {
            return _signatureProvider() ?? string.Empty;
        }
        catch (Exception ex)
        {
            App.Log($"[DisplayTopology] Signature capture failed: {ex.Message}");
            return string.Empty;
        }
    }

    private void Schedule(TimeSpan delay)
    {
        if (_isDisposed)
        {
            return;
        }

        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    internal static string CombineReasons(string current, string? next)
    {
        string normalized = string.IsNullOrWhiteSpace(next) ? "unspecified" : next.Trim();
        if (string.IsNullOrWhiteSpace(current))
        {
            return normalized;
        }

        return current.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(normalized, StringComparer.Ordinal)
                ? current
                : current + "," + normalized;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
    }
}

internal sealed class DisplayTopologyStabilityTracker
{
    private readonly int _requiredObservations;
    private string? _lastSignature;
    private int _observationCount;
    private int _unstableSamples;
    internal TimeSpan ObservationDelay => _unstableSamples < 12
        ? DisplayTopologyTransitionCoordinator.ObservationInterval
        : TimeSpan.FromSeconds(2);

    public DisplayTopologyStabilityTracker(int requiredObservations)
    {
        _requiredObservations = Math.Max(1, requiredObservations);
    }

    public string? LastSignature => _lastSignature;

    public bool Observe(string? signature)
    {
        string normalized = signature ?? string.Empty;
        if (!string.Equals(normalized, _lastSignature, StringComparison.Ordinal))
        {
            _lastSignature = normalized;
            _observationCount = 1;
        }
        else
        {
            _observationCount++;
        }

        bool stable = _observationCount >= _requiredObservations;
        _unstableSamples = stable ? 0 : Math.Min(12, _unstableSamples + 1);
        return stable;
    }

    public void Reset()
    {
        _lastSignature = null;
        _observationCount = 0;
        _unstableSamples = 0;
    }
}
