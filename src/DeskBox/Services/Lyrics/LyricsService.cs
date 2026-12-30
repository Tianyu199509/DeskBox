using DeskBox.Platform;

namespace DeskBox.Services.Lyrics;

internal readonly record struct LyricsResult(LrcDocument Document, bool NetworkError = false)
{
    internal static LyricsResult Missing => new(LrcDocument.Empty);
}

/// <summary>
/// Orchestrates local <c>.lrc</c> files, two-tier cache, and public LRCLIB lookup without background polling.
/// Identical across Microsoft Store and open-source Direct builds.
/// </summary>
public sealed class LyricsService
{
    public static LyricsService Shared { get; } = new();

    private readonly LyricsCacheStore _cacheStore;
    private readonly LrclibLyricsProvider _lrclibProvider;
    private readonly Lock _localCacheGate = new();
    private string? _lastLocalCacheKey;
    private string? _lastLocalFolder;
    private int _lastLocalOffsetMs;
    private LrcDocument? _lastLocalDocument;

    public LyricsService(
        LyricsCacheStore? cacheStore = null,
        LrclibLyricsProvider? lrclibProvider = null)
    {
        _cacheStore = cacheStore ?? new LyricsCacheStore();
        _lrclibProvider = lrclibProvider ?? new LrclibLyricsProvider();
    }

    public void ClearMemoryCache()
    {
        lock (_localCacheGate)
        {
            _lastLocalCacheKey = null;
            _lastLocalFolder = null;
            _lastLocalDocument = null;
        }

        _cacheStore.ClearMemoryCache();
        LocalFileLyricsProvider.ClearDirectoryIndexCache();
    }

    public async Task<LrcDocument> ResolveLyricsAsync(LyricsQuery query, string? localLyricsFolder,
        CancellationToken cancellationToken = default) =>
        (await LookupAsync(query, localLyricsFolder, false, cancellationToken).ConfigureAwait(false)).Document;

    internal async Task<LyricsResult> LookupAsync(LyricsQuery query, string? localLyricsFolder, bool rematch,
        CancellationToken cancellationToken)
    {
        if (!query.IsValid) return LyricsResult.Missing;
        string cacheKey = LyricsCacheStore.VersionKey(query);
        int userOffsetMs = await _cacheStore.TrackOffsetAsync(query, cacheKey, cancellationToken).ConfigureAwait(false);
        string path = _cacheStore.OverridePath(cacheKey);
        if (rematch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_localCacheGate)
            {
                if (_lastLocalCacheKey == cacheKey) _lastLocalDocument = null;
            }
            LyricsCacheFileOps.RemoveSelection(path);
        }
        else if (new FileInfo(path) is { Exists: true, Length: > 0 and < 32768 })
        {
            try
            {
                string selected = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                var doc = await LocalFileLyricsProvider.ReadSelectedFileAsync(selected, query, userOffsetMs, cancellationToken)
                    .ConfigureAwait(false);
                if (doc is not null) return new(doc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        string normalizedFolder = localLyricsFolder?.Trim() ?? string.Empty;
        if (!rematch && normalizedFolder.Length > 0)
        {
            lock (_localCacheGate)
            {
                if (_lastLocalDocument is not null && _lastLocalOffsetMs == userOffsetMs &&
                    _lastLocalCacheKey == cacheKey &&
                    string.Equals(_lastLocalFolder, normalizedFolder, StringComparison.OrdinalIgnoreCase))
                    return new(_lastLocalDocument);
            }
        }

        var localDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(query, normalizedFolder,
            userOffsetMs, cancellationToken).ConfigureAwait(false);
        if (localDoc is not null && (localDoc.HasSyncedLines || localDoc.IsInstrumental))
        {
            lock (_localCacheGate)
            {
                _lastLocalCacheKey = cacheKey;
                _lastLocalFolder = normalizedFolder;
                _lastLocalOffsetMs = userOffsetMs;
                _lastLocalDocument = localDoc;
            }
            return new(localDoc);
        }

        if (!rematch)
        {
            CachedLyricsEntry? cached = await _cacheStore.TryGetValidAsync(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cached is not null && !MusicTrackMetadata.ConflictingDurations(query.Duration, cached.DurationSeconds))
            {
                TimeSpan duration = cached.DurationSeconds > 0 ? TimeSpan.FromSeconds(cached.DurationSeconds) : query.Duration;
                return cached.Status switch
                {
                    CachedLyricsStatus.Synced when !string.IsNullOrWhiteSpace(cached.SyncedLyrics) =>
                        new LyricsResult(LrcParser.Parse(cached.SyncedLyrics, duration, userOffsetMs)),
                    CachedLyricsStatus.Instrumental => new LyricsResult(new LrcDocument([], true, duration, 0, userOffsetMs)),
                    _ => LyricsResult.Missing
                };
            }
        }
        (LrclibTrackDto? match, bool fetchSucceeded) = await _lrclibProvider
            .SearchBestMatchAsync(query, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (!fetchSucceeded) return new(LrcDocument.Empty, NetworkError: true);

        if (match is null)
        {
            var notFoundEntry = new CachedLyricsEntry
            {
                CacheKey = cacheKey,
                Status = CachedLyricsStatus.NotFound,
                DurationSeconds = query.Duration.TotalSeconds > 0 ? query.Duration.TotalSeconds : 0,
                UserOffsetMs = userOffsetMs
            };

            if (query.Duration <= TimeSpan.Zero)
            {
                _cacheStore.PutMemoryOnly(notFoundEntry);
            }
            else
            {
                await _cacheStore.PutAsync(notFoundEntry, cancellationToken).ConfigureAwait(false);
            }

            return LyricsResult.Missing;
        }

        TimeSpan? resolvedDuration = match.Duration > 0
            ? TimeSpan.FromSeconds(match.Duration)
            : (query.Duration.TotalSeconds > 0 ? query.Duration : null);

        if (!string.IsNullOrWhiteSpace(match.SyncedLyrics))
        {
            LrcDocument parsed = LrcParser.Parse(match.SyncedLyrics, resolvedDuration, userOffsetMs);
            if (parsed.HasSyncedLines || parsed.IsInstrumental)
            {
                await _cacheStore.PutAsync(
                    new CachedLyricsEntry
                    {
                        CacheKey = cacheKey,
                        Status = parsed.IsInstrumental ? CachedLyricsStatus.Instrumental : CachedLyricsStatus.Synced,
                        SyncedLyrics = parsed.IsInstrumental ? null : match.SyncedLyrics,
                        DurationSeconds = resolvedDuration?.TotalSeconds ?? 0,
                        UserOffsetMs = userOffsetMs
                    },
                    cancellationToken).ConfigureAwait(false);
                return new(parsed);
            }
        }

        if (match.Instrumental)
        {
            await _cacheStore.PutAsync(
                new CachedLyricsEntry
                {
                    CacheKey = cacheKey,
                    Status = CachedLyricsStatus.Instrumental,
                    DurationSeconds = resolvedDuration?.TotalSeconds ?? 0,
                    UserOffsetMs = userOffsetMs
                },
                cancellationToken).ConfigureAwait(false);
            return new(new LrcDocument([], true, resolvedDuration, 0, userOffsetMs));
        }

        await _cacheStore.PutAsync(
            new CachedLyricsEntry
            {
                CacheKey = cacheKey,
                Status = CachedLyricsStatus.NotFound,
                DurationSeconds = resolvedDuration?.TotalSeconds ?? 0,
                UserOffsetMs = userOffsetMs
            },
            cancellationToken).ConfigureAwait(false);
        return LyricsResult.Missing;
    }

    internal async Task<LrcDocument?> SelectFileAsync(LyricsQuery query, string path, CancellationToken token)
    {
        string key = LyricsCacheStore.VersionKey(query);
        int offset = await _cacheStore.TrackOffsetAsync(query, key, token).ConfigureAwait(false);
        var doc = await LocalFileLyricsProvider.ReadSelectedFileAsync(path, query, offset, token).ConfigureAwait(false);
        if (doc is null) return null;
        await LyricsCacheFileOps.SaveSelectionAsync(_cacheStore.OverridePath(key), path, token).ConfigureAwait(false);
        return doc;
    }

    internal async Task<LrcDocument?> RetryLocalAsync(LyricsQuery query, string local, CancellationToken token)
    {
        int offset = await _cacheStore.GetSavedUserOffsetMsAsync(LyricsCacheStore.VersionKey(query), token)
            .ConfigureAwait(false);
        return await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(query, local, offset, token).ConfigureAwait(false);
    }

    public void InvalidateNegativeCache(string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        string cacheKey = LyricsCacheStore.ComputeCacheKey(title, artist);
        lock (_localCacheGate)
        {
            if (string.Equals(_lastLocalCacheKey, cacheKey, StringComparison.Ordinal))
            {
                _lastLocalCacheKey = null;
                _lastLocalDocument = null;
            }
        }

        _cacheStore.RemoveNegativeEntryFromMemory(cacheKey);
    }

    public Task<int> AdjustUserOffsetAsync(
        LyricsQuery query,
        int deltaMs,
        bool reset = false,
        CancellationToken cancellationToken = default)
    {
        if (!query.IsValid)
        {
            return Task.FromResult(0);
        }

        string cacheKey = LyricsCacheStore.VersionKey(query);
        lock (_localCacheGate)
        {
            if (string.Equals(_lastLocalCacheKey, cacheKey, StringComparison.Ordinal))
            {
                _lastLocalCacheKey = null;
                _lastLocalDocument = null;
            }
        }

        return _cacheStore.UpdateUserOffsetAsync(cacheKey, deltaMs, reset, cancellationToken);
    }
}
