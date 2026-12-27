using DeskBox.Services;
using DeskBox.Services.Lyrics;

namespace DeskBox.ViewModels;

public sealed partial class MusicWidgetViewModel
{
    public async Task InitializeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        await RefreshAsync();
        if (_isDisposed)
        {
            return;
        }

        UpdateProgressTimerState();
        UpdateLyricActiveLineAndScheduleTimer();
    }

    public Task RefreshAsync(int? mediaPropertiesGeneration = null)
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        if (_isRefreshing && _activeRefreshTask is { IsCompleted: false } inFlightTask)
        {
            _pendingFullRefreshMediaGeneration = _fullRefreshPending
                ? MergePendingMediaGeneration(_pendingFullRefreshMediaGeneration, mediaPropertiesGeneration)
                : mediaPropertiesGeneration;
            _fullRefreshPending = true;
            return inFlightTask;
        }

        Task refreshTask = RunRefreshLoopAsync(mediaPropertiesGeneration);
        if (!refreshTask.IsCompleted)
        {
            _activeRefreshTask = refreshTask;
        }

        return refreshTask;
    }

    private async Task RunRefreshLoopAsync(int? mediaPropertiesGeneration)
    {
        _isRefreshing = true;
        bool refreshCompleted = false;
        try
        {
            do
            {
                _fullRefreshPending = false;
                int? refreshGeneration = mediaPropertiesGeneration;
                try
                {
                    await _musicSessionService.InitializeAsync();
                    if (_isDisposed)
                    {
                        return;
                    }

                    int sourceVersion = _sourceGeneration;
                    var sessions = await _musicSessionService.ReadSessionsAsync(withLabels: false);
                    if (_isDisposed) return;
                    if (sourceVersion != _sourceGeneration) continue;
                    RefreshSessionList(sessions, resolve: true);
                    MusicSessionInfo? info = WaitingForPin ? null : await _musicSessionService.GetCurrentSessionInfoAsync(
                        _preferredSessionId,
                        _lastCoverFingerprint);
                    if (_isDisposed)
                    {
                        return;
                    }

                    if (sourceVersion != _sourceGeneration) continue;
                    if (info is not null && _preferredSessionId is not null && info.SessionId != _preferredSessionId)
                        info = null;
                    bool isStaleMediaRefresh = refreshGeneration is { } expectedGeneration &&
                        expectedGeneration != Volatile.Read(ref _mediaPropertiesPendingGeneration);
                    if (!isStaleMediaRefresh)
                    {
                        await ApplyInfoAsync(info);
                        refreshCompleted = true;
                    }
                    else if (!CanRunWindowMediaRefresh())
                    {
                        Interlocked.Exchange(ref _hiddenMediaStateDirty, 1);
                    }
                }
                catch (Exception ex)
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    App.Log($"[MusicWidget] Refresh failed: {ex}");
                    await ApplyInfoAsync(null);
                }

                if (_fullRefreshPending)
                {
                    mediaPropertiesGeneration = _pendingFullRefreshMediaGeneration;
                    _pendingFullRefreshMediaGeneration = null;
                }
            }
            while (_fullRefreshPending && !_isDisposed);
        }
        finally
        {
            if (refreshCompleted)
            {
                DateTimeOffset completedUtc = DateTimeOffset.UtcNow;
                _lastLiveReconcileUtc = completedUtc;
                _lastLiveTimelineProbeUtc = completedUtc;
                _ = ConsumeMemoryEpochChanges();
                Interlocked.Exchange(
                    ref _lastFullRefreshCompletedUtcTicks,
                    completedUtc.UtcDateTime.Ticks);
            }

            _isRefreshing = false;
            _activeRefreshTask = null;
        }
    }

    private static int? MergePendingMediaGeneration(int? existing, int? incoming) =>
        existing is null || incoming is null
            ? null
            : Math.Max(existing.Value, incoming.Value);

    public async Task SelectSessionAsync(int index)
    {
        if (_isDisposed)
        {
            return;
        }

        if (index < 0 || index >= SessionIds.Count)
        {
            return;
        }

        await SelectSessionAsync(SessionIds[index]);
    }

    public async Task<IReadOnlyList<MusicSessionOption>> GetAvailableSessionOptionsAsync()
    {
        if (_isDisposed)
        {
            return [];
        }

        await _musicSessionService.InitializeAsync();
        if (_isDisposed)
        {
            return [];
        }

        var options = await _musicSessionService.ReadSessionsAsync(withLabels: true);
        return _isDisposed ? [] : RefreshSessionList(options, resolve: false);
    }

    public async Task<bool> SelectSessionAsync(string? sessionId)
    {
        if (_isDisposed)
        {
            return false;
        }

        ++_playPauseCommandGeneration;
        ClearPendingPlayPauseIntent();

        if (string.IsNullOrWhiteSpace(sessionId) || sessionId == SmartSelection)
        {
            _preferredSessionId = null;
            await ChangeSourcePreferenceAsync(sessionId == SmartSelection ? Contracts.MusicSourceModes.Smart : Contracts.MusicSourceModes.System, "");
            return true;
        }

        var option = _musicSessionService.GetSessionOptions().FirstOrDefault(x => x.SessionId == sessionId);
        if (option is null || string.IsNullOrEmpty(option.SourceAppUserModelId)) return false;
        int intent = ++_selectionIntent;
        bool selected = await _musicSessionService.TrySetPreferredSessionAsync(sessionId);
        if (!selected || _isDisposed || intent != _selectionIntent) return false;
        SetSessionTarget(sessionId);
        await ChangeSourcePreferenceAsync(Contracts.MusicSourceModes.Pinned, option.SourceAppUserModelId);
        return true;
    }

    internal const string SmartSelection = "\u001esmart";
    private int _selectionIntent;

    private async Task ChangeSourcePreferenceAsync(string mode, string pinned)
    {
        ++_selectionIntent;
        ApplySourcePreference(mode, pinned, refresh: false);
        if (_settingsService is not null)
            new FeatureWidgetsSettingsCoordinator(_settingsService).SetMusicSource(mode, pinned);
        RaiseSelectedSessionChanged();
        await RefreshAsync();
    }

    private void ApplySourcePreference(string mode, string pinned, bool refresh = true)
    {
        if (_sourceMode == mode && _pinnedApp == pinned) return;
        ++_sourceGeneration;
        _sourceMode = mode;
        _pinnedApp = pinned;
        OnPropertyChanged(nameof(Title));
        if (mode != Contracts.MusicSourceModes.Pinned || !string.Equals(_sourceAppUserModelId, pinned, StringComparison.OrdinalIgnoreCase) && refresh)
            SetSessionTarget(null);
        if (refresh && (_hasCurrentMediaInfo || _isRefreshing || _isWindowRevealCompleted))
            ScheduleFullRefresh();
    }

    private void SetSessionTarget(string? session)
    {
        if (_preferredSessionId == session) return;
        ++_playPauseCommandGeneration;
        _preferredSessionId = session;
        OnPropertyChanged(nameof(Title));
        ++_timelineRefreshGeneration;
        ++_playbackRefreshGeneration;
        ClearPendingPlayPauseIntent();
        RaiseSelectedSessionChanged();
    }

    private bool RejectOtherSession(string? actual) =>
        !string.IsNullOrEmpty(actual) && !string.IsNullOrEmpty(_preferredSessionId) && _preferredSessionId != actual;

    private void RaiseSelectedSessionChanged()
    {
        OnPropertyChanged(nameof(IsFollowingSystemSession));
        OnPropertyChanged(nameof(PreferredSessionId));
        OnPropertyChanged(nameof(SelectedSessionIndex));
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_isDisposed || WaitingForPin)
        {
            return;
        }

        int commandGeneration = ++_playPauseCommandGeneration;
        bool wantPlay = !IsPlaying;
        MusicPlaybackState targetState = wantPlay
            ? MusicPlaybackState.Playing
            : MusicPlaybackState.Paused;

        bool accepted = wantPlay
            ? await _musicSessionService.TryPlayAsync(_preferredSessionId)
            : await _musicSessionService.TryPauseAsync(_preferredSessionId);
        if (_isDisposed || commandGeneration != _playPauseCommandGeneration)
        {
            return;
        }

        if (!accepted)
        {
            ClearPendingPlayPauseIntent();
            await RefreshAsync();
            return;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        _unchangedPausedProbeCount = 0;
        _pendingCommandTargetState = targetState;
        _pendingCommandTargetUntilUtc = nowUtc + PendingPlayPauseSettleWindow;

        TimeSpan anchoredPos = _timelineExtrapolator.ApplyPlaybackStateChange(
            targetState,
            playbackRate: 1.0,
            nowUtc);
        if (wantPlay)
        {
            CanPause = true;
        }
        else
        {
            CanPlay = true;
        }

        PlaybackState = targetState;
        if (ShouldExposeTimelinePosition() && !_isSeeking)
        {
            Position = anchoredPos;
        }

        await RefreshPlaybackAsync(isUserInitiated: true);
        await RefreshTimelineAsync(isUserInitiated: true);

        await Task.Delay(PostCommandVerificationDelayMs);
        if (_isDisposed || commandGeneration != _playPauseCommandGeneration)
        {
            return;
        }

        await RefreshPlaybackAsync(isUserInitiated: true);
        await RefreshTimelineAsync(isUserInitiated: true);

        if (_pendingCommandTargetState is not null)
        {
            await Task.Delay(PostCommandFinalReconcileDelayMs);
            if (_isDisposed || commandGeneration != _playPauseCommandGeneration)
            {
                return;
            }

            ClearPendingPlayPauseIntent();
            await RefreshPlaybackAsync(isUserInitiated: true);
            await RefreshTimelineAsync(isUserInitiated: true);
        }
    }

    public async Task PreviousAsync()
    {
        if (_isDisposed || WaitingForPin)
        {
            return;
        }

        ++_playPauseCommandGeneration;
        _unchangedPausedProbeCount = 0;
        ClearPendingPlayPauseIntent();
        await _musicSessionService.TryPreviousAsync(_preferredSessionId);
        ScheduleDebouncedMediaRefresh(isUserInitiated: true);
    }

    public async Task NextAsync()
    {
        if (_isDisposed || WaitingForPin)
        {
            return;
        }

        ++_playPauseCommandGeneration;
        _unchangedPausedProbeCount = 0;
        ClearPendingPlayPauseIntent();
        await _musicSessionService.TryNextAsync(_preferredSessionId);
        ScheduleDebouncedMediaRefresh(isUserInitiated: true);
    }

    public async Task CyclePlaybackModeAsync()
    {
        if (_isDisposed || _isChangingPlaybackMode || !CanChangePlaybackMode)
        {
            return;
        }

        _isChangingPlaybackMode = true;
        try
        {
            MusicPlaybackMode requestedMode = GetNextPlaybackMode();
            bool didChange = await _musicSessionService.TryChangePlaybackModeAsync(_preferredSessionId, requestedMode);
            if (!didChange)
            {
                App.Log($"[MusicWidget] Playback mode request was rejected. requested={requestedMode}");
            }

            await RefreshPlaybackAsync(isUserInitiated: true);
            await Task.Delay(180);
            if (!_isDisposed)
            {
                await RefreshPlaybackAsync(isUserInitiated: true);
            }
        }
        finally
        {
            _isChangingPlaybackMode = false;
        }
    }

    public Task RefreshSystemVolumeAsync() => RefreshVolumeAsync();

    internal bool HasReadSystemVolume => _hasReadSystemVolume;

    private int _volumeSourceVersion;

    private void ResetSessionVolume()
    {
        ++_volumeSourceVersion;
        _activeVolumeRefreshTask = null;
        _pendingSessionVolume = null;
        _isChangingSessionVolume = false;
        HasSessionVolume = false;
        _preMuteSessionVolume = 0.8;
    }

    public Task<bool> RefreshVolumeAsync()
    {
        if (_isDisposed)
        {
            return Task.FromResult(false);
        }

        if (_activeVolumeRefreshTask is { IsCompleted: false } activeTask)
        {
            return activeTask;
        }

        Task<bool> refreshTask = RefreshVolumeCoreAsync(_volumeSourceVersion);
        if (!refreshTask.IsCompleted)
        {
            _activeVolumeRefreshTask = refreshTask;
        }

        return refreshTask;
    }

    private async Task<bool> RefreshVolumeCoreAsync(int version)
    {
        try
        {
            MusicVolumeSnapshot snapshot = await _volumeController.GetVolumeAsync(
                _sourceAppUserModelId,
                _sourceDisplayName);

            if (_isDisposed || version != _volumeSourceVersion) return false;

            if (snapshot.HasSystemVolume)
            {
                SystemVolume = snapshot.SystemVolume;
                _hasReadSystemVolume = true;
            }

            HasSessionVolume = snapshot.HasSessionVolume;
            if (snapshot.HasSessionVolume)
            {
                SessionVolume = snapshot.SessionVolume;
            }

            return snapshot.HasSystemVolume;
        }
        catch (Exception ex)
        {
            App.Log($"[MusicWidget] Refresh volume failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (version == _volumeSourceVersion) _activeVolumeRefreshTask = null;
        }
    }

    public async Task SetSystemVolumeAsync(double volume)
    {
        if (_isDisposed)
        {
            return;
        }

        SystemVolume = volume;
        _hasReadSystemVolume = true;
        _pendingSystemVolume = SystemVolume;
        if (_isChangingSystemVolume)
        {
            return;
        }

        _isChangingSystemVolume = true;
        try
        {
            while (_pendingSystemVolume.HasValue)
            {
                double requestedVolume = _pendingSystemVolume.Value;
                _pendingSystemVolume = null;

                bool didChange = await _volumeController.TrySetSystemMasterVolumeAsync(requestedVolume);
                if (!didChange)
                {
                    App.Log("[MusicWidget] System volume request was rejected.");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[MusicWidget] Set system volume failed: {ex.Message}");
        }
        finally
        {
            _isChangingSystemVolume = false;
        }
    }

    public async Task SetSessionVolumeAsync(double volume)
    {
        if (_isDisposed || !HasSessionVolume)
        {
            return;
        }

        SessionVolume = volume;
        _pendingSessionVolume = SessionVolume;
        if (_isChangingSessionVolume)
        {
            return;
        }

        _isChangingSessionVolume = true;
        int version = _volumeSourceVersion;
        string app = _sourceAppUserModelId, name = _sourceDisplayName;
        try
        {
            while (version == _volumeSourceVersion && !_isDisposed && _pendingSessionVolume.HasValue)
            {
                double requestedVolume = _pendingSessionVolume.Value;
                _pendingSessionVolume = null;

                bool didChange = await _volumeController.TrySetSessionVolumeAsync(app, name, requestedVolume);
                if (_isDisposed || version != _volumeSourceVersion) return;
                if (!didChange)
                {
                    App.Log("[MusicWidget] Session volume request was rejected.");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[MusicWidget] Set session volume failed: {ex.Message}");
        }
        finally
        {
            if (version == _volumeSourceVersion) _isChangingSessionVolume = false;
        }
    }

    public Task ToggleSystemMuteAsync()
    {
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        if (SystemVolume <= 0.005)
        {
            double restore = _preMuteSystemVolume > 0.01 ? _preMuteSystemVolume : 0.35;
            return SetSystemVolumeAsync(restore);
        }

        _preMuteSystemVolume = SystemVolume;
        return SetSystemVolumeAsync(0.0);
    }

    public Task ToggleSessionMuteAsync()
    {
        if (_isDisposed || !HasSessionVolume)
        {
            return Task.CompletedTask;
        }

        if (SessionVolume <= 0.005)
        {
            double restore = _preMuteSessionVolume > 0.01 ? _preMuteSessionVolume : 0.8;
            return SetSessionVolumeAsync(restore);
        }

        _preMuteSessionVolume = SessionVolume;
        return SetSessionVolumeAsync(0.0);
    }

    public void ToggleLyricsView()
    {
        if (!ShowLyrics || !HasSession)
        {
            return;
        }

        IsLyricsViewOpen = !IsLyricsViewOpen;
    }

    public void CloseLyricsView()
    {
        IsLyricsViewOpen = false;
    }

    public async Task SeekToLyricLineAsync(LrcLine? line)
    {
        if (_isDisposed || line is null || !CanInteractWithProgress)
        {
            return;
        }

        double shiftedMs = line.Timestamp.TotalMilliseconds + _currentLyrics.TotalOffsetMs;
        TimeSpan target = TimeSpan.FromMilliseconds(Math.Clamp(shiftedMs, 0, Duration.TotalMilliseconds));

        var track = TrackIdentity;
        bool didSeek = await _musicSessionService.TrySeekAsync(_preferredSessionId, target);
        if (!didSeek || _isDisposed || TrackIdentity != track)
        {
            return;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        _unchangedPausedProbeCount = 0;
        _timelineExtrapolator.ApplyManualSeek(target, nowUtc);
        Position = target;
        UpdateLyricActiveLineAndScheduleTimer();
    }

    public async Task AdjustLyricsOffsetAsync(int deltaMs, bool reset = false)
    {
        if (_isDisposed || !_hasCurrentMediaInfo || string.IsNullOrWhiteSpace(_title))
        {
            return;
        }

        if (!_currentLyrics.HasSyncedLines) return;
        string? signature = _lastLyricsTrackSignature;
        var query = _activeLyricsQuery;
        int updatedOffsetMs = await _lyricsService.AdjustUserOffsetAsync(query, deltaMs, reset);
        if (_isDisposed || signature != _lastLyricsTrackSignature || query != _activeLyricsQuery) return;

        _currentLyrics = _currentLyrics.WithUserOffset(updatedOffsetMs);
        OnPropertyChanged(nameof(LyricsOffsetText));
        OnPropertyChanged(nameof(HasNonZeroLyricsOffset));
        UpdateLyricActiveLineAndScheduleTimer();
    }

    public void BeginSeek()
    {
        _isSeeking = true;
    }

    public void CancelSeek()
    {
        if (!_isSeeking)
        {
            return;
        }

        _isSeeking = false;
        if (!_isDisposed)
        {
            SeekValue = Math.Clamp(Position.TotalSeconds, 0, SeekMaximum);
        }
    }

    public async Task CommitSeekAsync()
    {
        if (_isDisposed || !_isSeeking)
        {
            return;
        }

        _isSeeking = false;
        if (!CanInteractWithProgress)
        {
            SeekValue = Math.Clamp(Position.TotalSeconds, 0, SeekMaximum);
            return;
        }

        var targetPosition = TimeSpan.FromSeconds(SeekValue);
        var track = TrackIdentity;
        bool didSeek = await _musicSessionService.TrySeekAsync(_preferredSessionId, targetPosition);
        if (_isDisposed || TrackIdentity != track) return;
        if (!didSeek)
        {
            App.Log("[MusicWidget] Seek request was rejected by the active media session.");
            await RefreshTimelineAsync(isUserInitiated: true);
            return;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        _unchangedPausedProbeCount = 0;
        _timelineExtrapolator.ApplyManualSeek(targetPosition, nowUtc);
        Position = targetPosition;
        UpdateLyricActiveLineAndScheduleTimer();
        await Task.Delay(240);
        if (!_isDisposed)
        {
            await RefreshTimelineAsync(isUserInitiated: true);
        }
    }
}
