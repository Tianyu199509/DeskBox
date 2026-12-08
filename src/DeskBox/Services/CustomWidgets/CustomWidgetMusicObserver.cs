using DeskBox.Services.Media;

namespace DeskBox.Services;

// One worker owns IPC, file writes and the probe schedule. Consumers only project the last accepted snapshot.
internal sealed class CustomWidgetMusicObserver : IDisposable
{
    [Flags]
    private enum Change { None = 0, Full = 1, Playback = 2, Timeline = 4 }
    private static readonly int[] ProbeIntervals = [300, 600, 1100, 2000];
    private const int ReconcileMs = 30_000;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly IMusicSessionController _session;
    private readonly Action<CustomWidgetMusicObserver>? _notify;
    private readonly CustomWidgetMusicCoverCache _covers;
    private readonly MusicTimelineExtrapolator _timeline = new();
    private TaskCompletionSource? _ready = NewCompletion();
    private Change _pending = Change.Full;
    private long _generation;
    private bool _disposed;
    private bool _restartProbes;
    private int _probe;
    private long _nextRead;
    private long _nextTimeline = long.MaxValue;
    private long _metadataDue;
    private long _retryNotBefore;
    private long NowMs => (long)_clock.GetElapsedTime(0, _clock.GetTimestamp()).TotalMilliseconds;
    private MusicSessionInfo? _info;
    private ulong _initialFingerprint;
    private ulong _previousFingerprint;
    private ulong _placeholderFingerprint;
    private long _trackStarted;
    private CustomWidgetMusicSnapshot _current = CustomWidgetMusicSnapshot.Empty;

    internal CustomWidgetMusicObserver(IMusicSessionController session, Func<string> cacheDirectory,
        Action<CustomWidgetMusicObserver>? notify, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => Wake(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _session = session;
        _covers = new(cacheDirectory);
        _notify = notify;
        _session.SessionsChanged += OnFull;
        _session.CurrentSessionChanged += OnFull;
        _session.MediaPropertiesChanged += OnMetadata;
        _session.ConnectionStateChanged += OnFull;
        _session.PlaybackInfoChanged += OnPlayback;
        _session.TimelinePropertiesChanged += OnTimeline;
        _ = Task.Run(RunAsync);
    }

    internal bool IsConnected => _session.ConnectionState == MediaSessionConnectionState.Healthy;
    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void OnFull(object? sender, EventArgs args) => Queue(Change.Full);
    private void OnMetadata(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            if (_disposed || NowMs < _retryNotBefore) return;
            // Bound the settling window even if a player continuously emits metadata events.
            if (_metadataDue == 0) _metadataDue = NowMs + 180;
            _generation++;
            Wake();
        }
    }

    private void Wake()
    {
        lock (_gate)
        {
            if (!_disposed && _wake.CurrentCount == 0) _wake.Release();
        }
    }
    private void OnPlayback(object? sender, EventArgs args) => Queue(Change.Playback);
    private void OnTimeline(object? sender, EventArgs args) => Queue(Change.Timeline);

    private void Queue(Change change)
    {
        lock (_gate)
        {
            if (_disposed || NowMs < _retryNotBefore) return;
            _pending |= change;
            if (change == Change.Full) _generation++;
            Wake();
        }
    }

    internal async Task<CustomWidgetMusicSnapshot> ReadAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        Task? wait;
        lock (_gate)
        {
            if (_disposed) return CustomWidgetMusicSnapshot.Empty;
            if (forceRefresh && NowMs >= _retryNotBefore)
            {
                _ready ??= NewCompletion();
                _restartProbes = true;
                Queue(Change.Full);
            }
            wait = _ready?.Task;
        }
        if (wait is not null) await wait.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || !_current.HasSession) return CustomWidgetMusicSnapshot.Empty;
            TimeSpan pos = _timeline.GetPosition(_clock.GetUtcNow());
            TimeSpan duration = _timeline.EffectiveDuration;
            return _current with
            {
                PositionSeconds = (int)Math.Round(pos.TotalSeconds), DurationSeconds = (int)Math.Round(duration.TotalSeconds),
                PositionText = CustomWidgetHostSnapshotService.FormatMediaClock(pos),
                DurationText = CustomWidgetHostSnapshotService.FormatMediaClock(duration),
                ProgressPercent = duration > TimeSpan.Zero ? Math.Clamp((int)Math.Round(pos / duration * 100), 0, 100) : 0
            };
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                // A timer or native signal may already have released a permit
                // while the preceding IPC request was failing.
                long remaining;
                lock (_gate)
                {
                    remaining = _retryNotBefore - NowMs;
                    if (remaining > 0)
                        _timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
                }
                if (remaining > 0)
                {
                    await _wake.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await _session.InitializeAsync().ConfigureAwait(false);
                    await RefreshPendingAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    App.LogVerbose($"[CustomWidgetMusic] Refresh failed: {ex.Message}");
                    lock (_gate)
                    {
                        _ready?.TrySetResult();
                        _ready = null;
                        _metadataDue = 0;
                        _pending = Change.Full;
                        _retryNotBefore = _nextRead = NowMs + ReconcileMs;
                        _nextTimeline = long.MaxValue;
                    }
                }

                lock (_gate)
                {
                    if (_disposed) return;
                    long next = Math.Min(_nextRead, _nextTimeline);
                    if (_metadataDue != 0) next = Math.Min(next, _metadataDue);
                    _timer.Change(TimeSpan.FromMilliseconds(Math.Max(0, next - NowMs)), Timeout.InfiniteTimeSpan);
                }
                await _wake.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { App.LogVerbose($"[CustomWidgetMusic] Observer stopped: {ex.Message}"); }
        finally
        {
            lock (_gate)
            {
                _disposed = true;
                _ready?.TrySetResult();
                _ready = null;
            }
            _session.SessionsChanged -= OnFull;
            _session.CurrentSessionChanged -= OnFull;
            _session.MediaPropertiesChanged -= OnMetadata;
            _session.ConnectionStateChanged -= OnFull;
            _session.PlaybackInfoChanged -= OnPlayback;
            _session.TimelinePropertiesChanged -= OnTimeline;
            _session.Dispose();
            _timer.Dispose();
            _wake.Dispose();
            _stop.Dispose();
        }
    }

    private async Task RefreshPendingAsync()
    {
        long generation;
        Change pending;
        lock (_gate)
        {
            long now = NowMs;
            generation = _generation;
            pending = _pending;
            _pending = Change.None;
            if (now >= _nextRead || (_metadataDue != 0 && now >= _metadataDue))
                pending |= Change.Full;
            if (now >= _nextTimeline)
                pending |= _timeline.HasExceededNativeDuration(_clock.GetUtcNow(), TimeSpan.FromSeconds(1.5))
                    ? Change.Full : Change.Timeline;
            if (pending.HasFlag(Change.Full)) _metadataDue = 0;
        }
        if (pending.HasFlag(Change.Full))
            await ReadFullAsync(generation).ConfigureAwait(false);
        else if (pending != Change.None)
            await ReadDeltaAsync(pending, generation).ConfigureAwait(false);
    }

    private async Task ReadFullAsync(long generation)
    {
        ulong known = _covers.KnownFingerprint;
        MusicSessionInfo? info = await _session.GetCurrentSessionInfoAsync(knownCoverFingerprint: known).ConfigureAwait(false);
        string path = info is null ? string.Empty : await _covers.ResolveAsync(info).ConfigureAwait(false);
        bool retriedMissingFile = info?.ThumbnailUnchanged == true && path.Length == 0;
        if (retriedMissingFile)
        {
            // A cache purge raced the IPC call. Fetch metadata and artwork together so a skip stays attributable.
            info = await _session.GetCurrentSessionInfoAsync().ConfigureAwait(false);
            path = info is null ? string.Empty : await _covers.ResolveAsync(info).ConfigureAwait(false);
        }
        bool publish;
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            long now = NowMs;
            var old = _current;
            path = ChooseCover(info, path, now);
            bool repair = (known == 0 || retriedMissingFile) && path.Length > 0 && path == old.CoverPath;
            ApplySnapshot(info, path, repair);
            // Keep the published metadata, not multi-megabyte decoded IPC payloads.
            _info = info is null ? null : info with { ThumbnailBytes = null };
            _nextTimeline = _current.IsPlaying ? now + 10_000 : long.MaxValue;
            _nextRead = now + (_probe < ProbeIntervals.Length ? ProbeIntervals[_probe++] : ReconcileMs);
            _ready?.TrySetResult();
            _ready = null;
            publish = old != _current;
        }
        if (publish) _notify?.Invoke(this);
    }

    private string ChooseCover(MusicSessionInfo? info, string path, long now)
    {
        bool changedTrack = _info?.SessionId != info?.SessionId || _info?.Title != info?.Title ||
                            _info?.Artist != info?.Artist || _info?.Album != info?.Album;
        if (changedTrack || _restartProbes)
        {
            _probe = 0;
            _restartProbes = false;
        }
        if (changedTrack)
        {
            _timeline.Reset();
            _trackStarted = now;
            _previousFingerprint = _info?.ThumbnailFingerprint ?? 0;
            _initialFingerprint = info?.ThumbnailFingerprint ?? 0;
        }
        bool sameSession = _info is not null && _info.SessionId == info?.SessionId;
        if (!sameSession) _placeholderFingerprint = 0;
        ulong fp = info?.ThumbnailFingerprint ?? 0;
        if (!changedTrack && fp != 0 && fp != _initialFingerprint && path.Length > 0)
        {
            if (_initialFingerprint != _previousFingerprint) _placeholderFingerprint = _initialFingerprint;
            _probe = ProbeIntervals.Length;
        }
        if (sameSession && ((fp != 0 && fp == _placeholderFingerprint && now - _trackStarted < 950) ||
                            (info?.ThumbnailReadFailed == true && (!changedTrack || now - _trackStarted < 950))))
            path = _current.CoverPath;
        return path;
    }

    private void ApplySnapshot(MusicSessionInfo? info, string path, bool repair)
    {
        if (info is null || (info.Title.Length == 0 && info.Artist.Length == 0 &&
                             info.PlaybackState is MusicPlaybackState.Stopped or MusicPlaybackState.Unknown))
        {
            _current = CustomWidgetMusicSnapshot.Empty;
            _timeline.Reset();
            _probe = ProbeIntervals.Length;
        }
        else
        {
            _timeline.ApplyFullSnapshot(info.SourceAppUserModelId, info.Title, info.Artist, info.PlaybackState,
                info.Position, info.Duration, info.PositionUpdatedUtc, info.PlaybackRate, _clock.GetUtcNow());
            _current = new(true, info.PlaybackState == MusicPlaybackState.Playing, Status(info.PlaybackState),
                info.Title.Trim(), info.Artist.Trim(), info.Album.Trim(), info.SourceDisplayName.Trim(), path,
                0, 0, "00:00", "00:00", 0)
            {
                CoverRevision = repair ? _current.CoverRevision + 1 : _current.CoverRevision
            };
        }
    }

    private async Task ReadDeltaAsync(Change change, long generation)
    {
        if (_info is null || !_current.HasSession) { Queue(Change.Full); return; }
        // Read the system-selected session. A delta from a different session requires fresh metadata.
        MusicTimelineSnapshot? timeline = change.HasFlag(Change.Timeline)
            ? await _session.GetCurrentTimelineAsync().ConfigureAwait(false) : null;
        MusicPlaybackSnapshot? playback = timeline is null && change.HasFlag(Change.Playback)
            ? await _session.GetCurrentPlaybackAsync().ConfigureAwait(false) : null;
        if (timeline is null && playback is null) { Queue(Change.Full); return; }
        string? source = timeline?.SessionId ?? playback?.SessionId;
        if (source != _info.SessionId) { Queue(Change.Full); return; }
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            var now = _clock.GetUtcNow();
            var state = timeline?.PlaybackState ?? playback!.PlaybackState;
            if (timeline is not null)
                _timeline.ApplyTimelineSnapshot(state, timeline.Position, timeline.Duration, timeline.PositionUpdatedUtc, timeline.PlaybackRate, now);
            else
                _timeline.ApplyPlaybackStateChange(state, playback!.PlaybackRate, now);
            _nextTimeline = state == MusicPlaybackState.Playing ? NowMs + 10_000 : long.MaxValue;
            _current = _current with { IsPlaying = state == MusicPlaybackState.Playing, Status = Status(state) };
        }
        _notify?.Invoke(this);
    }

    private static string Status(MusicPlaybackState state) => state switch
    {
        MusicPlaybackState.Playing => "playing", MusicPlaybackState.Paused => "paused", _ => "idle"
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            _ready?.TrySetResult();
        }
    }
}
