using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskBox.Contracts;

namespace DeskBox.Services.Lyrics;

/// <summary>
/// Resolves user-supplied local lyric files (<c>.qrc</c>, <c>.yrc</c>, <c>.krc</c>, <c>.lrcx</c>, <c>.lrc</c>,
/// <c>.ttml</c>, <c>.srt</c>, <c>.vtt</c>, NetEase <c>.json</c> / <c>Temp</c> / <c>webdata</c>, <c>.txt</c>)
/// across one or more semicolon-separated folders with UTF-8/GB18030 detection, player cache matching,
/// and automatic companion translation merging.
/// </summary>
public static class LocalFileLyricsProvider
{
    private const long MaxLyricFileBytes = 2 * 1024 * 1024;
    private const long MaxNetEaseQueueFileBytes = 16 * 1024 * 1024;
    private const int MaxScannedFilesPerSearch = 10_000;
    private const double MinimumLocalAcceptScore = 0.74;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static int s_codePagesRegistered;

    private static readonly string[] SupportedExtensions =
    [
        ".qrc",
        ".yrc",
        ".krc",
        ".lrcx",
        ".lrc",
        ".ttml",
        ".srt",
        ".vtt",
        ".json",
        ".txt"
    ];

    private static readonly string[] KnownCacheSubfolders =
    [
        "QQMusicLyricNew",
        "QQMusicLyric",
        "Lyric",
        "Lyrics",
        @"Cache\Lyric",
        @"Download\Lyric"
    ];

    private static readonly string[] AudioDoubleExtensions =
    [
        ".flac",
        ".mp3",
        ".m4a",
        ".wav",
        ".ogg",
        ".opus",
        ".ape",
        ".aac",
        ".wma",
        ".alac",
        ".dsf"
    ];

    private static readonly string[] IgnoredSidecarSuffixes =
    [
        "_qmroma",
        "_romaji",
        ".romaji",
        "_roma",
        ".roma",
        "_qmts",
        "_trans",
        ".trans",
        "_ts",
        ".ts",
        "_tr",
        ".tr",
        "_chs",
        ".chs",
        "_cht",
        ".cht",
        "_zh",
        ".zh"
    ];

    private readonly record struct ParsedLocalStem(
        string RawStem,
        string CleanStem,
        string? Artist,
        string? Title,
        int? DurationSeconds);

    private readonly record struct ScoredLocalFile(
        string FilePath,
        double Score,
        int ExtensionPriority,
        int? DurationSeconds,
        int FolderOrder = 0);

    private readonly record struct IndexedNetEaseTrack(
        string SongId,
        string SongIdMd5Hex,
        string Title,
        string? AliasOrTransTitle,
        string Artist,
        int? DurationSeconds);

    private readonly record struct IndexedLocalLyricFile(
        string FilePath,
        int ExtensionPriority,
        ParsedLocalStem ParsedStem);

    private readonly record struct PreparedLyricsQuery(
        LyricsQuery Query,
        string CleanTitle,
        string CleanArtist,
        string PrimaryArtist,
        string NormArtist,
        string NormPrimaryArtist)
    {
        public string Version { get; } = MusicTrackMetadata.Version(Query.Title);

        public static PreparedLyricsQuery Create(LyricsQuery query)
        {
            string cleanTitle = LyricTrackMatcher.CleanTitle(query.Title);
            string cleanArtist = string.IsNullOrWhiteSpace(query.Artist)
                ? string.Empty
                : LyricTrackMatcher.CleanArtist(query.Artist);
            string primaryArtist = string.IsNullOrWhiteSpace(query.Artist)
                ? string.Empty
                : StripTrailingParentheticalAlias(LyricTrackMatcher.ExtractPrimaryArtist(query.Artist));
            string normArtist = string.IsNullOrWhiteSpace(query.Artist)
                ? string.Empty
                : LyricTrackMatcher.NormalizeForComparison(query.Artist);
            string normPrimary = string.IsNullOrWhiteSpace(primaryArtist)
                ? string.Empty
                : LyricTrackMatcher.NormalizeForComparison(primaryArtist);
            return new PreparedLyricsQuery(
                query,
                cleanTitle,
                cleanArtist,
                primaryArtist,
                normArtist,
                normPrimary);
        }
    }

    private sealed class CachedDirectoryIndex
    {
        public required string DirectoryPath { get; init; }
        public required DateTime DirectoryLastWriteUtc { get; init; }
        public required IndexedLocalLyricFile[] Entries { get; init; }
        public DateTimeOffset LastAccessedUtc { get; set; }
    }

    private sealed class CachedNetEaseQueueIndex
    {
        public required string NetEaseRoot { get; init; }
        public required DateTime PlayingListLastWriteUtc { get; init; }
        public required long PlayingListLength { get; init; }
        public required DateTime FmPlayLastWriteUtc { get; init; }
        public required long FmPlayLength { get; init; }
        public required IndexedNetEaseTrack[] Tracks { get; init; }
        public DateTimeOffset LastAccessedUtc { get; set; }
    }

    private const int MaxCachedDirectories = 6;
    private const int MaxCachedNetEaseRoots = 2;
    private static readonly TimeSpan DefaultDirectoryIndexIdleTtl = TimeSpan.FromMinutes(10);
    private static readonly object s_directoryIndexGate = new();
    private static readonly Dictionary<string, CachedDirectoryIndex> s_directoryIndexCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CachedNetEaseQueueIndex> s_netEaseQueueCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static int CachedDirectoryIndexCount
    {
        get
        {
            lock (s_directoryIndexGate)
            {
                return s_directoryIndexCache.Count;
            }
        }
    }

    public static void ClearDirectoryIndexCache()
    {
        lock (s_directoryIndexGate)
        {
            s_directoryIndexCache.Clear();
            s_netEaseQueueCache.Clear();
        }
    }

    internal static TimeSpan? TrimIdleDirectoryIndex(TimeSpan? maxIdle = null)
    {
        TimeSpan ttl = maxIdle ?? DefaultDirectoryIndexIdleTtl;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan? earliestRemaining = null;
        lock (s_directoryIndexGate)
        {
            if (s_directoryIndexCache.Count > 0)
            {
                List<string>? expiredKeys = null;
                foreach (KeyValuePair<string, CachedDirectoryIndex> pair in s_directoryIndexCache)
                {
                    TimeSpan elapsed = now - pair.Value.LastAccessedUtc;
                    if (elapsed >= ttl)
                    {
                        expiredKeys ??= new List<string>(s_directoryIndexCache.Count);
                        expiredKeys.Add(pair.Key);
                    }
                    else
                    {
                        TimeSpan remaining = ttl - elapsed;
                        if (earliestRemaining is null || remaining < earliestRemaining.Value)
                        {
                            earliestRemaining = remaining;
                        }
                    }
                }

                if (expiredKeys is not null)
                {
                    for (int i = 0; i < expiredKeys.Count; i++)
                    {
                        s_directoryIndexCache.Remove(expiredKeys[i]);
                    }
                }
            }

            if (s_netEaseQueueCache.Count > 0)
            {
                List<string>? expiredNeKeys = null;
                foreach (KeyValuePair<string, CachedNetEaseQueueIndex> pair in s_netEaseQueueCache)
                {
                    TimeSpan elapsed = now - pair.Value.LastAccessedUtc;
                    if (elapsed >= ttl)
                    {
                        expiredNeKeys ??= new List<string>(s_netEaseQueueCache.Count);
                        expiredNeKeys.Add(pair.Key);
                    }
                    else
                    {
                        TimeSpan remaining = ttl - elapsed;
                        if (earliestRemaining is null || remaining < earliestRemaining.Value)
                        {
                            earliestRemaining = remaining;
                        }
                    }
                }

                if (expiredNeKeys is not null)
                {
                    for (int i = 0; i < expiredNeKeys.Count; i++)
                    {
                        s_netEaseQueueCache.Remove(expiredNeKeys[i]);
                    }
                }
            }
        }

        return earliestRemaining;
    }

    /// <summary>
    /// Splits a single or semicolon-delimited (<c>;</c> or <c>；</c>) local lyrics folder setting into
    /// trimmed, deduplicated directory paths in user-configured priority order.
    /// </summary>
    public static IReadOnlyList<string> SplitConfiguredFolders(string? configuredFolders) =>
        LocalLyricsFolderList.Split(configuredFolders);

    /// <summary>
    /// Appends <paramref name="newFolder"/> to an existing semicolon-delimited folder string without duplicating entries.
    /// </summary>
    public static string AppendConfiguredFolder(string? existingFolders, string? newFolder) =>
        LocalLyricsFolderList.Append(existingFolders, newFolder);

    private static IndexedLocalLyricFile[] GetOrBuildDirectoryIndex(
        string dir,
        ref int scannedFiles,
        CancellationToken cancellationToken)
    {
        DateTime lastWriteUtc;
        try
        {
            lastWriteUtc = Directory.GetLastWriteTimeUtc(dir);
        }
        catch
        {
            return [];
        }

        lock (s_directoryIndexGate)
        {
            if (s_directoryIndexCache.TryGetValue(dir, out CachedDirectoryIndex? cached) &&
                cached.DirectoryLastWriteUtc == lastWriteUtc)
            {
                cached.LastAccessedUtc = DateTimeOffset.UtcNow;
                scannedFiles += cached.Entries.Length;
                return cached.Entries;
            }
        }

        IEnumerable<string> rawPaths;
        try
        {
            rawPaths = Directory.EnumerateFiles(dir);
        }
        catch
        {
            return [];
        }

        var indexed = new List<IndexedLocalLyricFile>(256);
        foreach (string filePath in rawPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++scannedFiles > MaxScannedFilesPerSearch)
            {
                break;
            }

            string ext = Path.GetExtension(filePath);
            int extPriority = GetExtensionPriority(ext);
            if (extPriority <= 0)
            {
                continue;
            }

            string rawStem = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrWhiteSpace(rawStem) || IsSidecarTranslationOrRomajiStem(rawStem))
            {
                continue;
            }

            ParsedLocalStem parsedStem = ParseFilenameStem(rawStem);
            indexed.Add(new IndexedLocalLyricFile(filePath, extPriority, parsedStem));
        }

        IndexedLocalLyricFile[] entries = indexed.ToArray();
        lock (s_directoryIndexGate)
        {
            if (!s_directoryIndexCache.ContainsKey(dir) &&
                s_directoryIndexCache.Count >= MaxCachedDirectories)
            {
                string? oldestKey = null;
                DateTimeOffset oldestAccess = DateTimeOffset.MaxValue;
                foreach (KeyValuePair<string, CachedDirectoryIndex> pair in s_directoryIndexCache)
                {
                    if (pair.Value.LastAccessedUtc < oldestAccess)
                    {
                        oldestAccess = pair.Value.LastAccessedUtc;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey is not null)
                {
                    s_directoryIndexCache.Remove(oldestKey);
                }
            }

            s_directoryIndexCache[dir] = new CachedDirectoryIndex
            {
                DirectoryPath = dir,
                DirectoryLastWriteUtc = lastWriteUtc,
                Entries = entries,
                LastAccessedUtc = DateTimeOffset.UtcNow
            };
        }

        return entries;
    }

    public static async Task<LrcDocument?> TryResolveLocalLyricsAsync(
        LyricsQuery query,
        string? localFolder,
        int userOffsetMs = 0,
        CancellationToken cancellationToken = default)
    {
        if (!query.IsValid || string.IsNullOrWhiteSpace(localFolder))
        {
            return null;
        }

        IReadOnlyList<string> configuredFolders = SplitConfiguredFolders(localFolder);
        if (configuredFolders.Count == 0)
        {
            return null;
        }

        var searchDirs = new List<(string Dir, int FolderOrder)>(configuredFolders.Count * 3);
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var netEaseRoots = new List<(string NetEaseRoot, int FolderOrder)>(2);
        var seenNetEaseRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int folderIdx = 0; folderIdx < configuredFolders.Count; folderIdx++)
        {
            string rawFolder = configuredFolders[folderIdx];
            List<string>? dirsForRoot = ResolveCandidateDirectories(rawFolder, query, out string? fullRoot);
            if (dirsForRoot is not null)
            {
                for (int d = 0; d < dirsForRoot.Count; d++)
                {
                    if (seenDirs.Add(dirsForRoot[d]))
                    {
                        searchDirs.Add((dirsForRoot[d], folderIdx));
                    }
                }
            }

            if (fullRoot is not null &&
                TryResolveNetEaseDataRoot(fullRoot) is { } neRoot &&
                seenNetEaseRoots.Add(neRoot))
            {
                netEaseRoots.Add((neRoot, folderIdx));
            }
        }

        if (searchDirs.Count == 0 && netEaseRoots.Count == 0)
        {
            return null;
        }

        // 1. Fast O(1) exact path probes before enumerating any directory entries.
        List<string> exactBaseNames = BuildExactCandidateBaseNames(query);
        foreach ((string dir, _) in searchDirs)
        {
            foreach (string baseName in exactBaseNames)
            {
                foreach (string ext in SupportedExtensions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string candidatePath = Path.Combine(dir, baseName + ext);
                    if (!File.Exists(candidatePath))
                    {
                        continue;
                    }

                    LrcDocument? resolved = await TryDecodeDocumentWithCompanionAsync(
                            candidatePath,
                            query.Duration,
                            filenameDurationSeconds: null,
                            userOffsetMs,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (resolved is not null && (resolved.HasSyncedLines || resolved.IsInstrumental))
                    {
                        return resolved;
                    }
                }
            }
        }

        // 2. Bounded smart filename scan (QQMusic *_qm.qrc, Kugou -{md5}.krc, etc.) + NetEase CloudMusic Temp/webdata lookup.
        var matches = new List<ScoredLocalFile>(8);
        int scannedFiles = 0;
        PreparedLyricsQuery preparedQuery = PreparedLyricsQuery.Create(query);

        foreach ((string neRoot, int folderOrder) in netEaseRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CollectNetEaseMatches(neRoot, folderOrder, in preparedQuery, matches, cancellationToken);
        }

        foreach ((string dir, int folderOrder) in searchDirs)
        {
            if (scannedFiles >= MaxScannedFilesPerSearch)
            {
                break;
            }

            IndexedLocalLyricFile[] entries = GetOrBuildDirectoryIndex(
                dir,
                ref scannedFiles,
                cancellationToken);
            for (int i = 0; i < entries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IndexedLocalLyricFile entry = entries[i];
                double score = ScoreParsedStem(entry.ParsedStem, in preparedQuery);
                if (score >= MinimumLocalAcceptScore)
                {
                    matches.Add(new ScoredLocalFile(
                        entry.FilePath,
                        score,
                        entry.ExtensionPriority,
                        entry.ParsedStem.DurationSeconds,
                        folderOrder));
                }
            }
        }

        if (matches.Count == 0)
        {
            return null;
        }

        matches.Sort(static (a, b) =>
        {
            int scoreCmp = b.Score.CompareTo(a.Score);
            if (Math.Abs(a.Score - b.Score) > 0.005 && scoreCmp != 0)
            {
                return scoreCmp;
            }

            int folderCmp = a.FolderOrder.CompareTo(b.FolderOrder);
            if (folderCmp != 0)
            {
                return folderCmp;
            }

            int prioCmp = b.ExtensionPriority.CompareTo(a.ExtensionPriority);
            return prioCmp != 0 ? prioCmp : scoreCmp;
        });

        int maxAttempts = Math.Min(matches.Count, 4);
        for (int i = 0; i < maxAttempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScoredLocalFile candidate = matches[i];
            LrcDocument? resolved = await TryDecodeDocumentWithCompanionAsync(
                    candidate.FilePath,
                    query.Duration,
                    candidate.DurationSeconds,
                    userOffsetMs,
                    cancellationToken)
                .ConfigureAwait(false);
            if (resolved is not null && (resolved.HasSyncedLines || resolved.IsInstrumental))
            {
                return resolved;
            }
        }

        return null;
    }

    internal static string DecodeLrcBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            EnsureCodePagesRegistered();
            try
            {
                return Encoding.GetEncoding(54936).GetString(bytes); // GB18030 (superset of GBK/GB2312)
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    internal static Task<LrcDocument?> ReadSelectedFileAsync(string path, LyricsQuery query,
        int offset, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(path) || !SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return Task.FromResult<LrcDocument?>(null);
        return TryDecodeDocumentWithCompanionAsync(path, query.Duration, null, offset, cancellationToken);
    }

    private static async Task<LrcDocument?> TryDecodeDocumentWithCompanionAsync(
        string primaryPath,
        TimeSpan queryDuration,
        int? filenameDurationSeconds,
        int userOffsetMs,
        CancellationToken cancellationToken)
    {
        byte[]? rawBytes = await ReadBoundedBytesAsync(primaryPath, cancellationToken).ConfigureAwait(false);
        if (rawBytes is null || rawBytes.Length == 0)
        {
            return null;
        }

        string ext = Path.GetExtension(primaryPath);
        DecodedLocalLyricsPayload payload = LocalLyricsFormatDecoder.DecodeBytes(rawBytes, ext);
        if (!payload.HasContent)
        {
            return null;
        }

        TimeSpan? knownDuration = queryDuration.TotalSeconds > 0
            ? queryDuration
            : (filenameDurationSeconds is > 0 ? TimeSpan.FromSeconds(filenameDurationSeconds.Value) : null);

        if (payload.IsInstrumental && string.IsNullOrWhiteSpace(payload.PrimaryText))
        {
            return new LrcDocument([], isInstrumental: true, knownDuration, embeddedOffsetMs: 0, userOffsetMs);
        }

        LrcDocument doc = LrcParser.Parse(payload.PrimaryText, knownDuration, userOffsetMs);
        if (!doc.HasSyncedLines && !doc.IsInstrumental)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(payload.TranslationText))
        {
            doc = LrcParser.MergeTranslation(doc, payload.TranslationText);
        }
        else if (doc.HasSyncedLines)
        {
            string? companionTranslation = await TryReadCompanionTranslationTextAsync(primaryPath, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(companionTranslation))
            {
                doc = LrcParser.MergeTranslation(doc, companionTranslation);
            }
        }

        if (filenameDurationSeconds is > 0)
        {
            doc = doc.WithTrackDurationIfMissing(TimeSpan.FromSeconds(filenameDurationSeconds.Value));
        }

        return doc;
    }

    private static async Task<string?> TryReadCompanionTranslationTextAsync(
        string primaryPath,
        CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(primaryPath);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        string stem = Path.GetFileNameWithoutExtension(primaryPath);
        string ext = Path.GetExtension(primaryPath);
        var companionPaths = new List<string>(10);

        if (stem.EndsWith("_qm", StringComparison.OrdinalIgnoreCase))
        {
            string qmPrefix = stem[..^3];
            AddUniquePath(companionPaths, Path.Combine(dir, qmPrefix + "_qmts.qrc"));
            AddUniquePath(companionPaths, Path.Combine(dir, qmPrefix + "_qmts.lrc"));
        }

        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_qmts.qrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_ts" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_ts.lrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".trans" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".trans.lrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_trans" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_trans.lrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".zh" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".zh.lrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".chs" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + ".chs.lrc"));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_tr" + ext));
        AddUniquePath(companionPaths, Path.Combine(dir, stem + "_tr.lrc"));

        foreach (string companionPath in companionPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(companionPath))
            {
                continue;
            }

            byte[]? bytes = await ReadBoundedBytesAsync(companionPath, cancellationToken).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
            {
                continue;
            }

            DecodedLocalLyricsPayload decoded = LocalLyricsFormatDecoder.DecodeBytes(bytes, Path.GetExtension(companionPath));
            if (!string.IsNullOrWhiteSpace(decoded.PrimaryText))
            {
                return decoded.PrimaryText;
            }
        }

        return null;
    }

    private static List<string>? ResolveCandidateDirectories(
        string localFolder,
        LyricsQuery query,
        out string? resolvedFullRoot)
    {
        resolvedFullRoot = null;
        string root;
        try
        {
            root = Path.GetFullPath(localFolder.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(root))
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        resolvedFullRoot = root;
        var dirs = new List<string>(8) { root };

        foreach (string sub in KnownCacheSubfolders)
        {
            TryAddExistingDirectory(dirs, Path.Combine(root, sub));
        }

        string primaryArtist = SanitizeFileNameSegment(LyricTrackMatcher.ExtractPrimaryArtist(query.Artist));
        if (!string.IsNullOrWhiteSpace(primaryArtist))
        {
            string artistDir = Path.Combine(root, primaryArtist);
            TryAddExistingDirectory(dirs, artistDir);

            string cleanAlbum = SanitizeFileNameSegment(query.Album);
            if (!string.IsNullOrWhiteSpace(cleanAlbum))
            {
                TryAddExistingDirectory(dirs, Path.Combine(artistDir, cleanAlbum));
            }
        }

        return dirs;
    }

    private static string? TryResolveNetEaseDataRoot(string configuredFullRoot)
    {
        if (HasNetEaseLayout(configuredFullRoot))
        {
            return configuredFullRoot;
        }

        string leaf = Path.GetFileName(configuredFullRoot);
        if (!IsNetEaseInternalSubfolderName(leaf))
        {
            return null;
        }

        string? parent = Path.GetDirectoryName(configuredFullRoot);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return null;
        }

        if (HasNetEaseLayout(parent))
        {
            return parent;
        }

        string parentLeaf = Path.GetFileName(parent);
        if (IsNetEaseInternalSubfolderName(parentLeaf))
        {
            string? grandParent = Path.GetDirectoryName(parent);
            if (!string.IsNullOrWhiteSpace(grandParent) && HasNetEaseLayout(grandParent))
            {
                return grandParent;
            }
        }

        return null;
    }

    private static bool IsNetEaseInternalSubfolderName(string folderName) =>
        folderName.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("webdata", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("lyric", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("file", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Library", StringComparison.OrdinalIgnoreCase);

    internal static bool HasNetEaseLayout(string candidateRoot)
    {
        try
        {
            string webdataDir = Path.Combine(candidateRoot, "webdata");
            if (!Directory.Exists(webdataDir))
            {
                return false;
            }

            return File.Exists(Path.Combine(webdataDir, "file", "playingList")) ||
                   File.Exists(Path.Combine(webdataDir, "file", "fmPlay")) ||
                   Directory.Exists(Path.Combine(webdataDir, "lyric"));
        }
        catch
        {
            return false;
        }
    }

    private static void CollectNetEaseMatches(
        string neRoot,
        int folderOrder,
        in PreparedLyricsQuery prepared,
        List<ScoredLocalFile> matches,
        CancellationToken cancellationToken)
    {
        string tempDir = Path.Combine(neRoot, "Temp");
        string legacyLyricDir = Path.Combine(neRoot, "webdata", "lyric");
        string cacheLyricDir = Path.Combine(neRoot, "Cache", "Lyric");

        bool hasTemp = Directory.Exists(tempDir);
        bool hasLegacy = Directory.Exists(legacyLyricDir);
        bool hasCacheLyric = Directory.Exists(cacheLyricDir);
        if (!hasTemp && !hasLegacy && !hasCacheLyric)
        {
            return;
        }

        IndexedNetEaseTrack[] tracks = GetOrBuildNetEaseQueueIndex(neRoot, cancellationToken);
        if (tracks.Length == 0)
        {
            return;
        }

        for (int i = 0; i < tracks.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IndexedNetEaseTrack track = tracks[i];
            double score = ScoreArtistTitlePair(track.Artist, track.Title, track.DurationSeconds, in prepared);
            if (!string.IsNullOrWhiteSpace(track.AliasOrTransTitle))
            {
                string combinedTitle = $"{track.Title} ({track.AliasOrTransTitle})";
                score = Math.Max(score, ScoreArtistTitlePair(track.Artist, combinedTitle, track.DurationSeconds, in prepared));
            }

            if (score < MinimumLocalAcceptScore)
            {
                continue;
            }

            string? existingLyricPath = null;
            if (hasTemp)
            {
                string tempCandidate = Path.Combine(tempDir, track.SongIdMd5Hex);
                if (File.Exists(tempCandidate))
                {
                    existingLyricPath = tempCandidate;
                }
            }

            if (existingLyricPath is null && hasLegacy)
            {
                string legacyCandidate = Path.Combine(legacyLyricDir, track.SongId);
                if (File.Exists(legacyCandidate))
                {
                    existingLyricPath = legacyCandidate;
                }
            }

            if (existingLyricPath is null && hasCacheLyric)
            {
                string cacheCandidate = Path.Combine(cacheLyricDir, track.SongId);
                if (File.Exists(cacheCandidate))
                {
                    existingLyricPath = cacheCandidate;
                }
            }

            if (existingLyricPath is not null)
            {
                matches.Add(new ScoredLocalFile(
                    existingLyricPath,
                    score,
                    ExtensionPriority: 3,
                    track.DurationSeconds,
                    folderOrder));
            }
        }
    }

    private static IndexedNetEaseTrack[] GetOrBuildNetEaseQueueIndex(
        string neRoot,
        CancellationToken cancellationToken)
    {
        string playingListPath = Path.Combine(neRoot, "webdata", "file", "playingList");
        string fmPlayPath = Path.Combine(neRoot, "webdata", "file", "fmPlay");

        GetFileStamp(playingListPath, out DateTime plWriteUtc, out long plLength);
        GetFileStamp(fmPlayPath, out DateTime fmWriteUtc, out long fmLength);

        if (plLength <= 0 && fmLength <= 0)
        {
            return [];
        }

        lock (s_directoryIndexGate)
        {
            if (s_netEaseQueueCache.TryGetValue(neRoot, out CachedNetEaseQueueIndex? cached) &&
                cached.PlayingListLastWriteUtc == plWriteUtc &&
                cached.PlayingListLength == plLength &&
                cached.FmPlayLastWriteUtc == fmWriteUtc &&
                cached.FmPlayLength == fmLength)
            {
                cached.LastAccessedUtc = DateTimeOffset.UtcNow;
                return cached.Tracks;
            }
        }

        var list = new List<IndexedNetEaseTrack>(128);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        if (plLength > 0 && plLength <= MaxNetEaseQueueFileBytes)
        {
            ParseNetEaseQueueFile(playingListPath, "list", list, seenIds, cancellationToken);
        }

        if (fmLength > 0 && fmLength <= MaxNetEaseQueueFileBytes)
        {
            ParseNetEaseQueueFile(fmPlayPath, "queue", list, seenIds, cancellationToken);
        }

        IndexedNetEaseTrack[] tracks = list.ToArray();
        lock (s_directoryIndexGate)
        {
            if (!s_netEaseQueueCache.ContainsKey(neRoot) &&
                s_netEaseQueueCache.Count >= MaxCachedNetEaseRoots)
            {
                string? oldestKey = null;
                DateTimeOffset oldestAccess = DateTimeOffset.MaxValue;
                foreach (KeyValuePair<string, CachedNetEaseQueueIndex> pair in s_netEaseQueueCache)
                {
                    if (pair.Value.LastAccessedUtc < oldestAccess)
                    {
                        oldestAccess = pair.Value.LastAccessedUtc;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey is not null)
                {
                    s_netEaseQueueCache.Remove(oldestKey);
                }
            }

            s_netEaseQueueCache[neRoot] = new CachedNetEaseQueueIndex
            {
                NetEaseRoot = neRoot,
                PlayingListLastWriteUtc = plWriteUtc,
                PlayingListLength = plLength,
                FmPlayLastWriteUtc = fmWriteUtc,
                FmPlayLength = fmLength,
                Tracks = tracks,
                LastAccessedUtc = DateTimeOffset.UtcNow
            };
        }

        return tracks;
    }

    private static void GetFileStamp(string path, out DateTime lastWriteUtc, out long length)
    {
        lastWriteUtc = default;
        length = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0)
            {
                lastWriteUtc = info.LastWriteTimeUtc;
                length = info.Length;
            }
        }
        catch
        {
        }
    }

    private static void ParseNetEaseQueueFile(
        string jsonPath,
        string arrayPropertyName,
        List<IndexedNetEaseTrack> output,
        HashSet<string> seenIds,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = ReadBoundedBytesSyncShared(jsonPath, MaxNetEaseQueueFileBytes);
        if (bytes is null || bytes.Length == 0)
        {
            return;
        }

        try
        {
            ReadOnlyMemory<byte> jsonBytes =
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                    ? bytes.AsMemory(3)
                    : bytes;
            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            JsonElement root = doc.RootElement;
            JsonElement arrayEl;
            if (root.ValueKind == JsonValueKind.Array)
            {
                arrayEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty(arrayPropertyName, out JsonElement propEl) &&
                     propEl.ValueKind == JsonValueKind.Array)
            {
                arrayEl = propEl;
            }
            else
            {
                return;
            }

            foreach (JsonElement item in arrayEl.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                JsonElement trackEl = item.TryGetProperty("track", out JsonElement nested) &&
                                      nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : item;

                string? songId = TryReadJsonId(trackEl, "id") ?? TryReadJsonId(item, "id");
                if (string.IsNullOrWhiteSpace(songId) || !seenIds.Add(songId))
                {
                    continue;
                }

                string? title = TryReadJsonString(trackEl, "name");
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                string? aliasOrTrans =
                    TryReadFirstArrayString(trackEl, "transNames") ??
                    TryReadFirstArrayString(trackEl, "tns") ??
                    TryReadFirstArrayString(trackEl, "alias") ??
                    TryReadFirstArrayString(trackEl, "alia");

                string artist = ReadNetEaseArtists(trackEl);
                int? durationSeconds = ReadNetEaseDurationSeconds(trackEl);
                string md5Hex = ComputeAsciiMd5HexLower(songId);

                output.Add(new IndexedNetEaseTrack(
                    songId,
                    md5Hex,
                    title,
                    aliasOrTrans,
                    artist,
                    durationSeconds));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
    }

    internal static string ComputeAsciiMd5HexLower(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        Span<byte> utf8 = byteCount <= 128 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(value, utf8);
        Span<byte> hash = stackalloc byte[16];
        MD5.HashData(utf8, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static string? TryReadJsonId(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim(),
            JsonValueKind.Number when prop.TryGetInt64(out long num) => num.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
    }

    private static string? TryReadJsonString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;
    }

    private static string? TryReadFirstArrayString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
        }

        return null;
    }

    private static string ReadNetEaseArtists(JsonElement trackEl)
    {
        JsonElement arr;
        if (!(trackEl.TryGetProperty("artists", out arr) && arr.ValueKind == JsonValueKind.Array) &&
            !(trackEl.TryGetProperty("ar", out arr) && arr.ValueKind == JsonValueKind.Array))
        {
            return string.Empty;
        }

        StringBuilder? sb = null;
        string? firstArtist = null;

        foreach (JsonElement artistEl in arr.EnumerateArray())
        {
            if (artistEl.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? name = TryReadJsonString(artistEl, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (firstArtist is null)
            {
                firstArtist = name;
            }
            else
            {
                sb ??= new StringBuilder(firstArtist.Length + name.Length + 8).Append(firstArtist);
                sb.Append(" / ").Append(name);
            }
        }

        return sb?.ToString() ?? firstArtist ?? string.Empty;
    }

    private static int? ReadNetEaseDurationSeconds(JsonElement trackEl)
    {
        long ms = 0;
        if (trackEl.TryGetProperty("duration", out JsonElement durEl) && durEl.ValueKind == JsonValueKind.Number)
        {
            _ = durEl.TryGetInt64(out ms);
        }
        else if (trackEl.TryGetProperty("dt", out JsonElement dtEl) && dtEl.ValueKind == JsonValueKind.Number)
        {
            _ = dtEl.TryGetInt64(out ms);
        }

        if (ms < 5_000 || ms > 36_000_000)
        {
            return null;
        }

        return (int)Math.Round(ms / 1000.0);
    }

    private static void TryAddExistingDirectory(List<string> dirs, string candidate)
    {
        try
        {
            if (Directory.Exists(candidate))
            {
                AddUniquePath(dirs, candidate);
            }
        }
        catch
        {
        }
    }

    private static List<string> BuildExactCandidateBaseNames(LyricsQuery query)
    {
        string rawTitle = SanitizeFileNameSegment(query.Title);
        string cleanTitle = SanitizeFileNameSegment(LyricTrackMatcher.CleanTitle(query.Title));
        string rawArtist = SanitizeFileNameSegment(query.Artist);
        string primaryArtist = SanitizeFileNameSegment(LyricTrackMatcher.ExtractPrimaryArtist(query.Artist));
        string rawAlbum = SanitizeFileNameSegment(query.Album);

        var candidates = new List<string>(10);

        if (query.Duration.TotalSeconds >= 5.0 && !string.IsNullOrWhiteSpace(rawArtist) && !string.IsNullOrWhiteSpace(rawTitle))
        {
            int roundedSeconds = (int)Math.Round(query.Duration.TotalSeconds);
            if (!string.IsNullOrWhiteSpace(rawAlbum))
            {
                AddUnique(candidates, $"{rawArtist} - {rawTitle} - {roundedSeconds.ToString(CultureInfo.InvariantCulture)} - {rawAlbum}_qm");
                if (roundedSeconds > 5)
                {
                    AddUnique(candidates, $"{rawArtist} - {rawTitle} - {(roundedSeconds - 1).ToString(CultureInfo.InvariantCulture)} - {rawAlbum}_qm");
                }

                AddUnique(candidates, $"{rawArtist} - {rawTitle} - {(roundedSeconds + 1).ToString(CultureInfo.InvariantCulture)} - {rawAlbum}_qm");
            }
        }

        AddCandidateNames(candidates, rawArtist, rawTitle);
        AddCandidateNames(candidates, primaryArtist, rawTitle);
        AddSingleName(candidates, rawTitle);
        if (MusicTrackMetadata.Version(query.Title).Length == 0 || query.Duration <= TimeSpan.Zero)
        {
            AddCandidateNames(candidates, primaryArtist, cleanTitle);
            AddSingleName(candidates, cleanTitle);
        }
        return candidates;
    }

    private static ParsedLocalStem ParseFilenameStem(string rawStem)
    {
        string working = StripTrailingAudioExtension(rawStem.Trim());
        bool hadQmSuffix = false;

        if (working.EndsWith("_qm", StringComparison.OrdinalIgnoreCase) && working.Length > 3)
        {
            hadQmSuffix = true;
            working = working[..^3].TrimEnd();
        }

        working = TryStripKugouHashSuffix(working);

        // Check QQMusic "{Artist} - {Title} - {DurationSeconds} - {Album}" naming convention.
        if (working.Contains(" - ", StringComparison.Ordinal))
        {
            string[] parts = working.Split(" - ", StringSplitOptions.None);
            if (parts.Length >= 4 || (hadQmSuffix && parts.Length == 3))
            {
                int maxDurationIdx = parts.Length >= 4 ? parts.Length - 2 : 2;
                for (int k = 2; k <= maxDurationIdx; k++)
                {
                    if (int.TryParse(parts[k].AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int durSec) &&
                        durSec is >= 5 and <= 36_000)
                    {
                        string qmArtist = parts[0].Trim();
                        string qmTitle = string.Join(" - ", parts[1..k]).Trim();
                        if (!string.IsNullOrWhiteSpace(qmTitle))
                        {
                            return new ParsedLocalStem(rawStem, working, qmArtist, qmTitle, durSec);
                        }
                    }
                }
            }
        }

        string cleanStem = StripLeadingTrackNumber(working);
        return new ParsedLocalStem(rawStem, cleanStem, null, null, null);
    }

    private static double ScoreParsedStem(ParsedLocalStem stem, in PreparedLyricsQuery prepared)
    {
        if (stem.DurationSeconds is int duration && MusicTrackMetadata.ConflictingDurations(prepared.Query.Duration, duration))
            return 0;
        if (MusicTrackMetadata.Version(stem.Title ?? stem.RawStem) != prepared.Version) return 0;
        if (!string.IsNullOrWhiteSpace(stem.Title))
        {
            return ScoreArtistTitlePair(stem.Artist, stem.Title, stem.DurationSeconds, in prepared);
        }

        double best = ScoreTitleOnlyStem(stem.RawStem, in prepared);
        if (!string.Equals(stem.CleanStem, stem.RawStem, StringComparison.Ordinal))
        {
            best = Math.Max(best, ScoreTitleOnlyStem(stem.CleanStem, in prepared));
        }

        string target = stem.CleanStem;
        int firstSep = target.IndexOf(" - ", StringComparison.Ordinal);
        if (firstSep > 0 && firstSep < target.Length - 3)
        {
            // Interpretation A: "{Artist} - {Title}"
            string artistA = target[..firstSep].Trim();
            string titleA = target[(firstSep + 3)..].Trim();
            best = Math.Max(best, ScoreArtistTitlePair(artistA, titleA, null, in prepared));

            // Interpretation B: "{Title} - {Artist}"
            int lastSep = target.LastIndexOf(" - ", StringComparison.Ordinal);
            string titleB = target[..lastSep].Trim();
            string artistB = target[(lastSep + 3)..].Trim();
            best = Math.Max(best, ScoreArtistTitlePair(artistB, titleB, null, in prepared));
        }

        return best;
    }

    private static double ScoreTitleOnlyStem(string candidateTitle, in PreparedLyricsQuery prepared)
    {
        double rawSim = LyricTrackMatcher.ComputeTextSimilarity(prepared.Query.Title, candidateTitle);
        double cleanSim = LyricTrackMatcher.ComputeTextSimilarity(
            prepared.CleanTitle,
            LyricTrackMatcher.CleanTitle(candidateTitle));
        double titleScore = Math.Max(rawSim, cleanSim * 0.98);
        if (titleScore < 0.92)
        {
            return 0.0;
        }

        return (0.65 * titleScore) + (0.35 * 0.72);
    }

    private static double ScoreArtistTitlePair(
        string? candidateArtist,
        string candidateTitle,
        int? candidateDurationSec,
        in PreparedLyricsQuery prepared)
    {
        LyricsQuery query = prepared.Query;
        double rawTitleSim = LyricTrackMatcher.ComputeTextSimilarity(query.Title, candidateTitle);
        double cleanTitleSim = LyricTrackMatcher.ComputeTextSimilarity(
            prepared.CleanTitle,
            LyricTrackMatcher.CleanTitle(candidateTitle));
        double titleScore = Math.Max(rawTitleSim, cleanTitleSim * 0.98);
        if (titleScore < 0.72)
        {
            return 0.0;
        }

        double artistScore;
        if (string.IsNullOrWhiteSpace(candidateArtist))
        {
            if (titleScore < 0.92)
            {
                return 0.0;
            }

            artistScore = 0.72;
        }
        else if (string.IsNullOrWhiteSpace(query.Artist))
        {
            artistScore = 0.75;
        }
        else
        {
            string candCleanArtist = LyricTrackMatcher.CleanArtist(candidateArtist);
            string candPrimary = StripTrailingParentheticalAlias(LyricTrackMatcher.ExtractPrimaryArtist(candidateArtist));

            double fullSim = LyricTrackMatcher.ComputeTextSimilarity(prepared.CleanArtist, candCleanArtist);
            double primarySim = LyricTrackMatcher.ComputeTextSimilarity(prepared.PrimaryArtist, candPrimary);

            string normCand = LyricTrackMatcher.NormalizeForComparison(candidateArtist);
            string normCandPrimary = LyricTrackMatcher.NormalizeForComparison(candPrimary);

            bool containsPrimary =
                (prepared.NormPrimaryArtist.Length >= 2 && normCand.Contains(prepared.NormPrimaryArtist, StringComparison.Ordinal)) ||
                (normCandPrimary.Length >= 2 && prepared.NormArtist.Contains(normCandPrimary, StringComparison.Ordinal));

            artistScore = Math.Max(fullSim, Math.Max(primarySim * 0.97, containsPrimary ? 0.88 : 0.0));
            if (artistScore < 0.45)
            {
                return 0.0;
            }
        }

        double durationAdjustment = 0.0;
        if (candidateDurationSec is > 5 && query.Duration.TotalSeconds > 5.0)
        {
            double delta = Math.Abs(query.Duration.TotalSeconds - candidateDurationSec.Value);
            if (delta <= 3.0)
            {
                durationAdjustment = 0.06;
            }
            else if (delta <= 8.0)
            {
                durationAdjustment = 0.03;
            }
            else if (delta > 25.0)
            {
                durationAdjustment = -0.15;
            }
        }

        return Math.Clamp((0.65 * titleScore) + (0.35 * artistScore) + durationAdjustment, 0.0, 1.0);
    }

    private static string StripTrailingParentheticalAlias(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = artist.AsSpan().Trim();
        int openParen = span.IndexOfAny('(', '（');
        if (openParen > 0)
        {
            ReadOnlySpan<char> prefix = span[..openParen].Trim();
            if (!prefix.IsEmpty)
            {
                return prefix.ToString();
            }
        }

        return span.ToString();
    }

    private static string StripTrailingAudioExtension(string stem)
    {
        for (int i = 0; i < AudioDoubleExtensions.Length; i++)
        {
            string audioExt = AudioDoubleExtensions[i];
            if (stem.Length > audioExt.Length &&
                stem.EndsWith(audioExt, StringComparison.OrdinalIgnoreCase))
            {
                return stem[..^audioExt.Length].TrimEnd();
            }
        }

        return stem;
    }

    private static string TryStripKugouHashSuffix(string stem)
    {
        // Kugou naming pattern: "{Artist} - {Title}-{32hexHash}-{id}-{ver}" or "{Artist} - {Title}-{32hexHash}"
        for (int i = stem.Length - 33; i >= 1; i--)
        {
            if (stem[i] != '-')
            {
                continue;
            }

            ReadOnlySpan<char> maybeHash = stem.AsSpan(i + 1, 32);
            if (!IsAllAsciiHex(maybeHash))
            {
                continue;
            }

            ReadOnlySpan<char> tail = stem.AsSpan(i + 33);
            if (tail.IsEmpty || (tail[0] == '-' && IsKugouNumericTail(tail[1..])))
            {
                string prefix = stem[..i].TrimEnd();
                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    return prefix;
                }
            }
        }

        return stem;
    }

    private static bool IsAllAsciiHex(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiHexDigit(span[i]))
            {
                return false;
            }
        }

        return span.Length > 0;
    }

    private static bool IsKugouNumericTail(ReadOnlySpan<char> tail)
    {
        if (tail.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < tail.Length; i++)
        {
            char c = tail[i];
            if (!char.IsAsciiHexDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static string StripLeadingTrackNumber(string stem)
    {
        ReadOnlySpan<char> span = stem.AsSpan().TrimStart();
        int idx = 0;

        // Optional disc prefix "1-" before 1-3 track digits
        if (span.Length >= 5 && char.IsAsciiDigit(span[0]) && span[1] == '-' && char.IsAsciiDigit(span[2]))
        {
            idx = 2;
        }

        int digits = 0;
        while (idx < span.Length && char.IsAsciiDigit(span[idx]) && digits < 3)
        {
            idx++;
            digits++;
        }

        if (digits == 0 || idx >= span.Length)
        {
            return stem;
        }

        ReadOnlySpan<char> afterDigits = span[idx..];
        if (afterDigits.StartsWith(". ", StringComparison.Ordinal))
        {
            afterDigits = afterDigits[2..];
        }
        else if (afterDigits.StartsWith(" - ", StringComparison.Ordinal))
        {
            afterDigits = afterDigits[3..];
        }
        else if (afterDigits.StartsWith(".", StringComparison.Ordinal) || afterDigits.StartsWith("-", StringComparison.Ordinal))
        {
            afterDigits = afterDigits[1..].TrimStart();
        }
        else
        {
            return stem;
        }

        afterDigits = afterDigits.TrimStart();
        return afterDigits.IsEmpty ? stem : afterDigits.ToString();
    }

    private static bool IsSidecarTranslationOrRomajiStem(string stem)
    {
        for (int i = 0; i < IgnoredSidecarSuffixes.Length; i++)
        {
            string suffix = IgnoredSidecarSuffixes[i];
            if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetExtensionPriority(string? ext)
    {
        if (string.IsNullOrEmpty(ext))
        {
            return 0;
        }

        if (ext.Equals(".qrc", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".yrc", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".krc", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lrcx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lrc", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ttml", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxLyricFileBytes)
            {
                return null;
            }

            await using var stream = new FileStream(
                filePath,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });

            long len = stream.Length;
            if (len <= 0 || len > MaxLyricFileBytes)
            {
                return null;
            }

            byte[] buffer = new byte[(int)len];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                offset += read;
            }

            return offset == buffer.Length ? buffer : buffer[..offset];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadBoundedBytesSyncShared(string filePath, long maxBytes)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            long len = stream.Length;
            if (len <= 0 || len > maxBytes)
            {
                return null;
            }

            byte[] buffer = new byte[(int)len];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                {
                    break;
                }

                offset += read;
            }

            return offset == buffer.Length ? buffer : buffer[..offset];
        }
        catch
        {
            return null;
        }
    }

    private static void EnsureCodePagesRegistered()
    {
        if (Interlocked.Exchange(ref s_codePagesRegistered, 1) == 0)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }

    private static void AddCandidateNames(List<string> list, string artist, string title)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        AddUnique(list, $"{artist} - {title}");
        AddUnique(list, $"{title} - {artist}");
    }

    private static void AddSingleName(List<string> list, string title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            AddUnique(list, title);
        }
    }

    private static void AddUnique(List<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        list.Add(value);
    }

    private static void AddUniquePath(List<string> list, string path)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        list.Add(path);
    }

    private static string SanitizeFileNameSegment(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (char c in input.Trim())
        {
            if (Array.IndexOf(invalid, c) < 0)
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }
}
