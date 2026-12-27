using DeskBox.Services.Lyrics;

namespace DeskBox.ViewModels;

public sealed partial class MusicWidgetViewModel
{
    private LyricsQuery _activeLyricsQuery;
    private bool _showLyricsLoading;
    private bool _lyricsNetworkError;
    private long _lastFolderRetry;
    private readonly HashSet<string> _checkedMusicPlayers = new(StringComparer.OrdinalIgnoreCase);
    private int _capsuleTrackGeneration;
    private bool _isAnnouncingTrack;
    internal bool IsAnnouncingTrack
    {
        get => _isAnnouncingTrack;
        private set => SetProperty(ref _isAnnouncingTrack, value);
    }

    private async void AnnounceCapsuleTrack()
    {
        int version = ++_capsuleTrackGeneration;
        IsAnnouncingTrack = _isCompactCollapsed && _isWindowVisible && HasPlayableMedia &&
            ShowLyrics && ShowCapsuleLyrics && !string.IsNullOrWhiteSpace(_artist);
        if (!IsAnnouncingTrack) return;
        await Task.Delay(2200);
        if (!_isDisposed && version == _capsuleTrackGeneration) IsAnnouncingTrack = false;
    }

    private void DetectNewPlayerFolders(string app)
    {
        if (_settingsService is null || !ShowLyrics || string.IsNullOrWhiteSpace(app) ||
            _checkedMusicPlayers.Count >= 32 || !_checkedMusicPlayers.Add(app)) return;
        _ = MusicLyricsDiscovery.RefreshAsync(_settingsService,
            static () => LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(),
            () => !_isDisposed && ShowLyrics);
    }

    internal bool CanRetryLyrics => ShowLyrics && HasPlayableMedia && !_isLoadingLyrics &&
        !_currentLyrics.HasSyncedLines && !_currentLyrics.IsInstrumental;

    internal void RematchLyrics()
    {
        if (_isDisposed || !ShowLyrics || !_hasCurrentMediaInfo) return;
        _lastLyricsTrackSignature = null;
        ScheduleLyricsLookupForCurrentTrack(rematch: true);
    }

    internal async Task<bool> SelectLyricsFileAsync(string path, string? identity)
    {
        if (_isDisposed || identity is null || identity != TrackIdentity || !ShowLyrics || !_activeLyricsQuery.IsValid)
            return false;

        var query = _activeLyricsQuery;
        CancelPendingLyricsLookup();
        _lyricsFetchCts = new CancellationTokenSource();
        var token = _lyricsFetchCts.Token;
        try
        {
            var result = await Task.Run(() => _lyricsService.SelectFileAsync(query, path, token), token);
            if (_isDisposed || token.IsCancellationRequested || identity != TrackIdentity) return false;
            if (result is not null)
            {
                _lyricsNetworkError = false;
                ApplyResolvedLyrics(result);
                return true;
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) { App.LogVerbose($"[Music] Selected file unavailable: {ex.GetType().Name}"); }
        if (!token.IsCancellationRequested && !_isDisposed && _isLoadingLyrics)
        {
            _lastLyricsTrackSignature = null;
            ScheduleLyricsLookupForCurrentTrack();
        }
        return false;
    }

    private void ScheduleLyricsLookupForCurrentTrack(bool rematch = false)
    {
        if (!_hasCurrentMediaInfo || !ShowLyrics || string.IsNullOrWhiteSpace(_title))
        {
            if (_lastLyricsTrackSignature is not null) ClearLyricsState();
            return;
        }

        string signature = $"{_sourceAppUserModelId}\u001f{_title.Trim()}\u001f{_artist.Trim()}\u001f{_album.Trim()}\u001f{_localLyricsFolder}";
        if (_lastLyricsTrackSignature == signature) return;
        _lastLyricsTrackSignature = signature;
        CancelPendingLyricsLookup();
        _lyricsFetchCts = new CancellationTokenSource();
        _lastLyricsQueryDuration = _timelineExtrapolator.HasNativeDuration && !_currentTrackDurationUntrusted
            ? Duration : TimeSpan.Zero;
        _activeLyricsQuery = MusicTrackMetadata.ForLyrics(_sourceAppUserModelId, _title, _artist, _album,
            _lastLyricsQueryDuration);
        _showLyricsLoading = _lyricsNetworkError = false;
        ApplyResolvedLyrics(LrcDocument.Empty, isLoading: true);
        _ = ResolveTrackLyricsAsync(_activeLyricsQuery, _localLyricsFolder, rematch, _lyricsFetchCts.Token);
    }

    private async Task ResolveTrackLyricsAsync(LyricsQuery query, string folders, bool rematch, CancellationToken token)
    {
        // Resume on the UI context. Directory enumeration, parsing and cache I/O stay off it.
        bool Current() => !_isDisposed && !token.IsCancellationRequested && ShowLyrics && query == _activeLyricsQuery;
        try
        {
            if (!rematch) await Task.Delay(LyricsLookupDebounceMs, token);
            if (!Current()) return;
            Task<LyricsResult> lookup = Task.Run(() => _lyricsService.LookupAsync(query, folders, rematch, token), token);
            if (await Task.WhenAny(lookup, Task.Delay(rematch ? 500 : 500 - LyricsLookupDebounceMs, token)) != lookup && Current())
            {
                _showLyricsLoading = true;
                OnPropertyChanged(nameof(LyricsPlaceholderText));
                RefreshSubtitleState();
            }

            LyricsResult result = await lookup;
            if (!Current()) return;
            _lyricsNetworkError = result.NetworkError;
            ApplyResolvedLyrics(result.Document);
            if (result.Document.HasSyncedLines || result.Document.IsInstrumental || !_isWindowVisible) return;

            // Some players write the sidecar only after playback starts. One local-only retry
            // per track, cancelled on change. No directory watcher or background polling.
            await Task.Delay(3200, token);
            if (!Current() || !CanRunWindowMediaRefresh() || !IsPlaying) return;
            if (_settingsService is not null &&
                (_lastFolderRetry == 0 || Environment.TickCount64 - _lastFolderRetry > 60_000) &&
                Contracts.MusicPlayerCatalog.KnownName(_sourceAppUserModelId)
                    is "QQ音乐" or "酷狗音乐" or "网易云音乐" or "foobar2000" or "MusicBee" or "AIMP")
            {
                _lastFolderRetry = Environment.TickCount64;
                if (await MusicLyricsDiscovery.RefreshAsync(_settingsService,
                    static () => LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(), Current)) return;
            }
            if (!Current() || string.IsNullOrEmpty(folders)) return;
            var local = await Task.Run(() => _lyricsService.RetryLocalAsync(query, folders, token), token);
            if (Current() && local is not null) ApplyResolvedLyrics(local);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            App.LogVerbose($"[Music] Lyric lookup unavailable: {ex.GetType().Name}");
            if (_isLoadingLyrics) ApplyResolvedLyrics(LrcDocument.Empty);
        }
    }
}
