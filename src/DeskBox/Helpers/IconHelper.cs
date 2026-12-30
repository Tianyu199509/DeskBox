using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Helpers;

/// <summary>
/// Extracts native Windows file and folder icons using the Win32 Shell API.
/// </summary>
public static partial class IconHelper
{
    private const int BaseMaxIconCacheEntries = 128;
    private const long BaseMaxIconCacheBytes = 4L * 1024 * 1024;
    private const int BaseMaxDecodedBitmapCacheEntries = 160;
    private const long BaseMaxDecodedBitmapCacheBytes = 48L * 1024 * 1024;
    private const int BaseMaxThumbnailCacheEntries = 128;
    private const long BaseMaxThumbnailCacheBytes = 32L * 1024 * 1024;
    private const int SmallCacheBudgetPercent = 50;
    private const int BalancedCacheBudgetPercent = 100;
    private const int LargeCacheBudgetPercent = 150;
    private static int s_cacheBudgetPercent = BalancedCacheBudgetPercent;
    private static string s_cacheBudget =
        PerformanceSettingsPolicy.CacheBudgetBalanced;

    private static int MaxIconCacheEntries =>
        ScaleCacheEntryLimit(BaseMaxIconCacheEntries);
    private static long MaxIconCacheBytes =>
        ScaleCacheByteLimit(BaseMaxIconCacheBytes);
    private static int MaxDecodedBitmapCacheEntries =>
        ScaleCacheEntryLimit(BaseMaxDecodedBitmapCacheEntries);
    private static long MaxDecodedBitmapCacheBytes =>
        ScaleCacheByteLimit(BaseMaxDecodedBitmapCacheBytes);
    private static int MaxThumbnailCacheEntries =>
        ScaleCacheEntryLimit(BaseMaxThumbnailCacheEntries);
    private static long MaxThumbnailCacheBytes =>
        ScaleCacheByteLimit(BaseMaxThumbnailCacheBytes);
    private const string SharedCacheScope = "shared";
    internal const int MaxNonSharedIconBytePayloadLength = 85_000;
    private const int MaxIconSourceTimeoutEntries = 256;
    private const long IconSourceTimeoutRetryMs = 30_000;
    private static readonly TimeSpan IconSourceResolutionTimeout =
        TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan IconBytesLoadTimeout =
        TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan IdleCacheMinimumAge =
        TimeSpan.FromMinutes(5);
    private const int PreferredShellItemIconSize = 256;
    // Frame sizes of the legacy Shell icons served for file types whose own icon
    // resource is gone. Requesting one of these returns a canvas the artwork
    // actually fills, unlike a Jumbo request that pads it.
    private const string InternetShortcutIconStrategyVersion = "url-shell-v3";

    // Icon bytes cache: path → PNG bytes (for shell icons, not image thumbnails)
    private static readonly ConcurrentDictionary<string, byte[]?> s_iconBytesCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, long> s_iconBytesLastAccess = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_iconBytesMutationLock = new();
    private static long s_totalIconCacheBytes;

    // Bitmap cache for shell icons (not image thumbnails)
    private static readonly ConcurrentDictionary<string, Task<ResolvedWidgetIconResult>> s_bitmapImageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_bitmapCacheLock = new();
    private static readonly LinkedList<string> s_bitmapLru = new();
    private static readonly Dictionary<string, LinkedListNode<string>> s_bitmapLruNodes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> s_bitmapEstimatedBytes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> s_bitmapLastAccess = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> s_bitmapKeysByScope = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> s_iconByteKeysByScope = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> s_scopesByIconByteKey = new(StringComparer.OrdinalIgnoreCase);
    private static long s_totalBitmapEstimatedBytes;

    // ── Media thumbnail LRU cache (separate from icon cache) ──────
    // Uses a linked list + dictionary for O(1) LRU eviction.
    private static readonly object s_thumbLock = new();
    private static readonly LinkedList<string> s_thumbLru = new();
    private static readonly Dictionary<string, LinkedListNode<string>> s_thumbLruNodes = new(StringComparer.OrdinalIgnoreCase);
    // Each waiter must see the same retry decision, even when the fallback
    // type bitmap is already warm. Null = final, zero = ordinary short retry.
    private readonly record struct ThumbnailResult(BitmapImage? Image, long? RetryAt = null,
        bool ConfirmedNoThumbnail = false, bool OnlineOnly = false);
    private readonly record struct ThumbnailEntry(string Version, Task<ThumbnailResult> Task);
    private static readonly Dictionary<string, ThumbnailEntry> s_thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> s_thumbEstimatedBytes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> s_thumbLastAccess = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> s_thumbKeysByScope = new(StringComparer.OrdinalIgnoreCase);
    private static long s_totalThumbnailEstimatedBytes;

    internal readonly record struct IdleIconCacheReleaseResult(
        int ReleasedThumbnails,
        int ReleasedDecodedBitmaps,
        int ReleasedIconByteEntries,
        long ReleasedEstimatedBytes)
    {
        public bool ReleasedAnything =>
            ReleasedThumbnails > 0 ||
            ReleasedDecodedBitmaps > 0 ||
            ReleasedIconByteEntries > 0;
    }

    private static readonly SemaphoreSlim s_thumbLoadSemaphore = new(2, 2);
    private static readonly BoundedBackgroundWorkScheduler s_iconSourceScheduler =
        BoundedBackgroundWorkScheduler.SharedShell;
    private static readonly ConcurrentDictionary<string, long> s_iconSourceTimeouts =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, long> s_iconBytesTimeouts =
        new(StringComparer.OrdinalIgnoreCase);

    internal sealed record IconSource(
        string Path,
        int IconIndex = 0,
        bool UsesExplicitIconIndex = false,
        bool UsesShellItemIcon = false)
    {
        // Overlay extraction uses the link itself but still depends on its
        // external IconFile or target. Never hand a known placeholder to it.
        internal string? ResourcePath { get; init; }
        internal bool OnlineOnly { get; init; }
    }
    internal sealed record ResolvedIconSource(
        IconSource Source, string CacheKey, bool Retryable = false,
        InternetShortcutLoadDecision? InternetShortcut = null);

    /// <summary>
    /// Asynchronously retrieve the native Windows shell icon for the given path.
    /// For image and video files, returns a thumbnail preview instead of the generic icon.
    /// </summary>
    public static async Task<BitmapImage?> GetIconAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        int decodePixelWidth = 0,
        string cacheScope = SharedCacheScope)
    {
        ResolvedWidgetIconResult resolved = await GetIconDetailedAsync(
            path,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            decodePixelWidth,
            cacheScope);
        return resolved.Icon;
    }

    internal static async Task<ResolvedWidgetIconResult> GetIconDetailedAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        int decodePixelWidth = 0,
        string cacheScope = SharedCacheScope)
    {
        using var perfScope = PerformanceLogger.Measure("IconHelper.GetIcon", $"path={path}");
        var dispatcher = App.UiDispatcherQueue;
        if (dispatcher == null || string.IsNullOrWhiteSpace(path))
        {
            return default;
        }

        string normalizedCacheScope = string.IsNullOrWhiteSpace(cacheScope)
            ? SharedCacheScope
            : cacheScope.Trim();

        int artworkRevision = ShellArtworkRevision;
        IconLoadStatus? thumbnailFallbackStatus = null;
        long retryAt = 0;
        if (!showImageFilesAsIcons && IsMediaFile(path))
        {
            var thumbnail = await LoadMediaThumbnailAsync(
                dispatcher,
                path,
                decodePixelWidth,
                normalizedCacheScope);
            if (thumbnail.OnlineOnly) return await OnlineOnlyTypeAsync(path);
            if (thumbnail.Image is { } image)
                return new ResolvedWidgetIconResult(image, IsSharedTypeIcon: false, path);
            if (thumbnail.RetryAt is long deadline)
            {
                thumbnailFallbackStatus = IconLoadStatus.RetryLater;
                retryAt = deadline;
            }
        }

        if (!showImageFilesAsIcons &&
            !IsMediaFile(path) &&
            await ShellThumbnailProxy.HasRegisteredThumbnailProviderAsync(path))
        {
            var thumbnail = await LoadShellThumbnailAsync(
                dispatcher,
                path,
                decodePixelWidth,
                normalizedCacheScope,
                artworkRevision);
            if (thumbnail.OnlineOnly) return await OnlineOnlyTypeAsync(path);
            if (thumbnail.Image is { } image)
            {
                return new ResolvedWidgetIconResult(image, IsSharedTypeIcon: false, path);
            }
            if (ShellThumbnailProxy.InstalledProxy.Unavailable)
                thumbnailFallbackStatus = IconLoadStatus.ProxyUnavailable;
            else if (!thumbnail.ConfirmedNoThumbnail)
            {
                thumbnailFallbackStatus = IconLoadStatus.RetryLater;
                retryAt = ShellThumbnailProxy.ThumbnailRetryAt(path, ThumbnailWidth(decodePixelWidth));
            }
        }

        ResolvedIconSource resolvedIconSource =
            await ResolveIconSourceWithCacheKeyAsync(
                path,
                hideShortcutArrowOverlay);
        IconSource iconSource = resolvedIconSource.Source;
        string? resourcePath = iconSource.ResourcePath ?? (ShortcutHelper.IsShortcutPath(path) &&
            !string.Equals(path, iconSource.Path, StringComparison.OrdinalIgnoreCase) ? iconSource.Path : null);
        if (iconSource.OnlineOnly) return await OnlineOnlyTypeAsync(path, resourcePath);
        if (string.IsNullOrWhiteSpace(iconSource.Path))
        {
            return new ResolvedWidgetIconResult(null, IsSharedTypeIcon: false, path,
                thumbnailFallbackStatus ?? IconLoadStatus.NoImage, retryAt);
        }

        string cacheKey = resolvedIconSource.CacheKey;
        bool isSharedExtensionKey = cacheKey.StartsWith(
            "ext:",
            StringComparison.OrdinalIgnoreCase);
        int normalizedDecodePixelWidth = Math.Clamp(decodePixelWidth, 0, 256);
        int requestedIconSize = QuantizeShellIconRequestSize(normalizedDecodePixelWidth);
        string resourceKey = $"{cacheKey}:size={requestedIconSize}";
        string iconBytesCacheKey = ShellCacheKey(resourceKey, artworkRevision);
        TouchCachedIconBytes(iconBytesCacheKey);
        if (s_iconBytesCache.ContainsKey(iconBytesCacheKey))
        {
            IndexIconBytesScopeKey(normalizedCacheScope, iconBytesCacheKey);
        }
        string bitmapCacheKey = ShellCacheKey($"{normalizedCacheScope}|{cacheKey}:decode={normalizedDecodePixelWidth}", artworkRevision);
        Task<ResolvedWidgetIconResult> bitmapTask;
        // ConcurrentDictionary.GetOrAdd can run an async factory twice.
        // Publish a promise before starting any native work. Even a search
        // and a widget racing on different threads now share one decode.
        TaskCompletionSource<ResolvedWidgetIconResult>? owner = null;
        lock (s_bitmapCacheLock)
        {
            if (!s_bitmapImageCache.TryGetValue(bitmapCacheKey, out bitmapTask!))
            {
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                bitmapTask = owner.Task;
                s_bitmapImageCache[bitmapCacheKey] = bitmapTask;
            }
        }
        PerformanceLogger.RecordDecodedBitmapCacheLookup(hit: owner is null);
        TrackDecodedBitmap(
            bitmapCacheKey,
            EstimateDecodedBitmapBytes(normalizedDecodePixelWidth));
        if (owner is not null)
        {
            try
            {
                var loader = new DisplayIconLoader(NormalizeSourcePath(path), iconSource,
                    hideShortcutArrowOverlay, normalizedDecodePixelWidth, iconBytesCacheKey)
                {
                    InternetShortcut = resolvedIconSource.InternetShortcut,
                    DiskResourceKey = resourceKey,
                    ArtworkRevision = artworkRevision
                };
                owner.SetResult(await loader.LoadBitmapImageWithDiagnosticsAsync(dispatcher, bitmapCacheKey));
            }
            catch (Exception ex)
            {
                lock (s_bitmapCacheLock)
                {
                    if (s_bitmapImageCache.TryGetValue(bitmapCacheKey, out var current) &&
                        ReferenceEquals(current, bitmapTask)) RemoveDecodedBitmapCore(bitmapCacheKey);
                }
                owner.SetException(ex);
            }
        }
        var resolved = await bitmapTask;
        if (resolved.Icon is null || resolved.Retryable)
        {
            lock (s_bitmapCacheLock)
            {
                if (s_bitmapImageCache.TryGetValue(bitmapCacheKey, out var current) && ReferenceEquals(current, bitmapTask))
                    RemoveDecodedBitmapCore(bitmapCacheKey);
            }
        }
        if (s_iconBytesCache.ContainsKey(iconBytesCacheKey))
        {
            IndexIconBytesScopeKey(normalizedCacheScope, iconBytesCacheKey);
        }

        if (resolved.Status == IconLoadStatus.OnlineOnly) return await OnlineOnlyTypeAsync(path, resourcePath);
        return resolved with
        {
            IsSharedTypeIcon = resolved.Icon is not null && isSharedExtensionKey,
            ResolvedPath = path,
            ResourcePath = resourcePath,
            RetryAt = Math.Max(retryAt, resolved.RetryAt),
            Status = thumbnailFallbackStatus ?? (resolvedIconSource.Retryable && !resolved.Retryable
                ? IconLoadStatus.RetryLater : resolved.Status)
        };
    }

    // ── Media thumbnail loading with LRU cache ───────────────────

    private static int ThumbnailWidth(int width) => width <= 0 ? 96 : Math.Clamp(width, 24, 256);

    private static async Task<ThumbnailResult> LoadMediaThumbnailAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        string path,
        int decodePixelWidth,
        string cacheScope)
    {
        int width = ThumbnailWidth(decodePixelWidth);
        var source = await ReadThumbnailVersionAsync(dispatcher, path);
        if (source is { IsCloudUnhydrated: true }) return new(null, OnlineOnly: true);
        return await LoadCachedThumbnailAsync(
            ThumbnailPathPrefix(cacheScope, path, true, 0), source?.CacheKey ?? "missing", width,
            () => Task.Run(() => CreateMediaThumbnailAsync(dispatcher, path, width)));
    }

    private static async Task<ThumbnailResult> LoadShellThumbnailAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        string path,
        int decodePixelWidth,
        string cacheScope,
        int artworkRevision)
    {
        int normalizedDecodePixelWidth = ThumbnailWidth(decodePixelWidth);
        var version = await ReadThumbnailVersionAsync(dispatcher, path).ConfigureAwait(false);
        if (artworkRevision != ShellArtworkRevision || version is not { } source) return default;
        if (source.IsCloudUnhydrated) return new(null, OnlineOnly: true);
        return await LoadCachedThumbnailAsync(
            ThumbnailPathPrefix(cacheScope, path, false, artworkRevision),
            source.CacheKey,
            normalizedDecodePixelWidth,
            // Keep ledger and proxy I/O outside the cache lock and dispatcher.
            () => Task.Run(() => CreateShellThumbnailAsync(dispatcher, path, normalizedDecodePixelWidth, source)));
    }

    private static async Task<ThumbnailResult> LoadCachedThumbnailAsync(
        string pathPrefix,
        string version,
        int decodePixelWidth,
        Func<Task<ThumbnailResult>> createThumbnail)
    {
        int separator = version.IndexOf('#');
        string stamp = separator < 0 ? version : version[..separator];
        string versionPrefix = $"{pathPrefix}{stamp}:";
        string cacheKey = $"{versionPrefix}decode={decodePixelWidth}";
        Task<ThumbnailResult>? cachedTask = null;
        lock (s_thumbLock)
        {
            // Update diagnostics
            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;

            if (s_thumbCache.TryGetValue(cacheKey, out var cached) && cached.Version == version)
            {
                // Move to front of LRU
                TouchThumbnailLruLocked(cacheKey);
                s_thumbLastAccess[cacheKey] = Stopwatch.GetTimestamp();
                cachedTask = cached.Task;
            }
        }

        if (cachedTask is not null)
        {
            PerformanceLogger.RecordThumbnailCacheLookup(hit: true);
            return await cachedTask;
        }

        // Remove stale entry for the same path but different version
        RemoveStaleThumbnailEntries(pathPrefix, versionPrefix);

        Task<ThumbnailResult> task;
        bool createdTask = false;
        lock (s_thumbLock)
        {
            if (!s_thumbCache.TryGetValue(cacheKey, out var current) || current.Version != version)
            {
                // Same cheap stamp, different file ID or change time.
                if (current.Task is not null) RemoveThumbnailCacheEntry(cacheKey);
                task = CreateThumbnailWithDiagnosticsAsync(createThumbnail);
                s_thumbCache[cacheKey] = new(version, task);
                IndexThumbnailScopeKey(cacheKey);
                createdTask = true;
                long estimatedBytes = EstimateDecodedBitmapBytes(decodePixelWidth);
                s_thumbEstimatedBytes[cacheKey] = estimatedBytes;
                s_totalThumbnailEstimatedBytes += estimatedBytes;
                TouchThumbnailLruLocked(cacheKey);
                s_thumbLastAccess[cacheKey] = Stopwatch.GetTimestamp();
                EvictThumbnailCacheIfNeeded();
            }
            else
            {
                task = current.Task;
                TouchThumbnailLruLocked(cacheKey);
                s_thumbLastAccess[cacheKey] = Stopwatch.GetTimestamp();
            }

            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
        }

        PerformanceLogger.RecordThumbnailCacheLookup(hit: !createdTask);

        try
        {
            return await task;
        }
        finally
        {
            if (!task.IsCompletedSuccessfully || task.Result.Image is null)
                RemoveThumbnailTaskIfCurrent(cacheKey, task);
        }
    }

    /// <summary>
    /// Removes old cache entries for the same file path but different
    /// modification-time version, preventing stale thumbnails from
    /// accumulating when files are edited.
    /// </summary>
    internal static void RemoveStaleThumbnailEntries(string pathPrefix, string versionPrefix)
    {
        lock (s_thumbLock)
        {
            if (s_thumbCache.Count == 0)
            {
                return;
            }

            var staleKeys = new List<string>();
            foreach (var key in s_thumbCache.Keys)
            {
                if (key.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith(versionPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    staleKeys.Add(key);
                }
            }

            foreach (var staleKey in staleKeys)
            {
                RemoveThumbnailCacheEntry(staleKey);
            }
        }
    }

    /// <summary>
    /// Evicts oldest thumbnail cache entries when the cache exceeds the
    /// maximum size.  Must be called under s_thumbLock.
    /// </summary>
    private static void EvictThumbnailCacheIfNeeded()
    {
        while ((s_thumbCache.Count > MaxThumbnailCacheEntries ||
                s_totalThumbnailEstimatedBytes > MaxThumbnailCacheBytes) &&
               s_thumbLru.Count > 0)
        {
            LinkedListNode<string>? oldest =
                FindOldestEvictableThumbnailNode(coldOnly: false, nowTimestamp: 0);
            if (oldest is null)
            {
                break;
            }

            RemoveThumbnailCacheEntry(oldest.Value);
        }

        PerformanceLogger.ThumbnailEstimatedBytes = Math.Max(0, s_totalThumbnailEstimatedBytes);
        NotifyWarmBudgetExceededIfNeeded();
    }

    internal static long? MediaRetryAt(bool nativeTransient, WicBuiltInThumbnailDecoder.DecodeResult decoded) =>
        decoded.Status switch
        {
            WicBuiltInThumbnailDecoder.DecodeStatus.Transient => decoded.RetryAt,
            WicBuiltInThumbnailDecoder.DecodeStatus.Unsupported when nativeTransient => 0,
            _ => null
        };

    private static async Task<ThumbnailResult> CreateMediaThumbnailAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        string path,
        int decodePixelWidth)
    {
        await s_thumbLoadSemaphore.WaitAsync();
        try
        {
            // Never ask a provider to hydrate an offline file for a preview.
            var file = new FileInfo(path);
            if (!file.Exists) return new(null, 0);
            if (DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)file.Attributes))
                return new(null, OnlineOnly: true);

            bool isVideo = IsVideoFile(path);
            bool webp = WebpThumbnailDecoder.IsWebp(path);
            Task<ThumbnailResult> GetNativeAsync() => TryLoadNativeThumbnailAsync(
                dispatcher, path, decodePixelWidth, isVideo
                    ? Windows.Storage.FileProperties.ThumbnailMode.VideosView
                    : Windows.Storage.FileProperties.ThumbnailMode.PicturesView);
            var native = webp
                ? await WebpThumbnailDecoder.TryNativeAsync(GetNativeAsync)
                : await GetNativeAsync();
            if (native.Image is not null || native.OnlineOnly) return native;

            if (isVideo) return new(null, native.RetryAt);
            var decoded = webp
                ? await WebpThumbnailDecoder.DecodeAsync(path, decodePixelWidth)
                : await WicBuiltInThumbnailDecoder.DecodeAsync(path, decodePixelWidth);
            if (decoded.Bytes is { Length: > 0 } bytes)
            {
                var image = await CreateBitmapImageAsync(dispatcher, bytes, decodePixelWidth);
                return new(image, image is null ? 0 : null);
            }

            // The bundled WebP reader knows whether the file is incomplete,
            // invalid or outside its limits. An earlier Shell error cannot override it.
            return new(null, MediaRetryAt(!webp && native.RetryAt.HasValue, decoded));
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[IconHelper] Media thumbnail failed: {ex.GetType().Name} (0x{ex.HResult:X8})");
            return new(null, 0);
        }
        finally
        {
            s_thumbLoadSemaphore.Release();
        }
    }

    private static async Task<ThumbnailResult> CreateShellThumbnailAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        string path,
        int decodePixelWidth,
        FileArtworkVersion source)
    {
        try
        {
            var extraction = await ShellThumbnailProxy.LoadThumbnailForDisplayAsync(path, decodePixelWidth, source);
            if (extraction.Restricted) return new(null, OnlineOnly: true);
            if (extraction.Deferred) return default;
            byte[]? bytes = extraction.Bytes;

            if (bytes is not { Length: > 0 } &&
                WicBuiltInThumbnailDecoder.TryGetBuiltInDecoderId(path, out _))
            {
                // The proxy failed, or the path sits in its 30 s failure
                // blacklist (feedback 226/452/495: the proxy process could
                // die with CRT runtime error R6016 after sleep/resume).
                // Containers a built-in WIC decoder can read are still
                // decodable in-process; the decoder is pinned by GUID so no
                // third-party codec loads into DeskBox.
                await s_thumbLoadSemaphore.WaitAsync();
                try
                {
                    bytes = (await WicBuiltInThumbnailDecoder.DecodeAsync(path, decodePixelWidth)).Bytes;
                }
                finally
                {
                    s_thumbLoadSemaphore.Release();
                }
            }

            return bytes is { Length: > 0 }
                ? new(await CreateBitmapImageAsync(dispatcher, bytes, decodePixelWidth))
                : new(null, ConfirmedNoThumbnail: extraction.ConfirmedNoThumbnail);
        }
        catch (Exception ex)
        {
            App.Log($"[IconHelper] Failed to load isolated Shell thumbnail error=0x{ex.HResult:X8}");
            return default;
        }
    }

    private static void RemoveThumbnailTaskIfCurrent(string cacheKey, Task<ThumbnailResult> task)
    {
        lock (s_thumbLock)
        {
            if (s_thumbCache.TryGetValue(cacheKey, out var current) && ReferenceEquals(current.Task, task))
            {
                RemoveThumbnailCacheEntry(cacheKey);
                PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
            }
        }
    }

    private static void RemoveThumbnailCacheEntry(string cacheKey)
    {
        s_thumbCache.Remove(cacheKey);
        UnindexThumbnailScopeKey(cacheKey);
        RemoveThumbnailLruKey(cacheKey);
        s_thumbLastAccess.Remove(cacheKey);
        if (s_thumbEstimatedBytes.Remove(cacheKey, out long estimatedBytes))
        {
            s_totalThumbnailEstimatedBytes -= estimatedBytes;
        }

        PerformanceLogger.ThumbnailEstimatedBytes = Math.Max(0, s_totalThumbnailEstimatedBytes);
        NotifyWarmBudgetExceededIfNeeded();
    }

    private static void TouchThumbnailLruLocked(string cacheKey)
    {
        if (s_thumbLruNodes.TryGetValue(cacheKey, out LinkedListNode<string>? existingNode))
        {
            s_thumbLru.Remove(existingNode);
            s_thumbLru.AddFirst(existingNode);
        }
        else
        {
            s_thumbLruNodes[cacheKey] = s_thumbLru.AddFirst(cacheKey);
        }
    }

    private static void RemoveThumbnailLruKey(string cacheKey)
    {
        if (s_thumbLruNodes.Remove(cacheKey, out LinkedListNode<string>? node))
        {
            s_thumbLru.Remove(node);
        }
    }

    internal static bool IsNativeThumbnailImage(Windows.Storage.FileProperties.ThumbnailType type) =>
        type == Windows.Storage.FileProperties.ThumbnailType.Image;

    private static async Task<ThumbnailResult> TryLoadNativeThumbnailAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        string path,
        int decodePixelWidth,
        Windows.Storage.FileProperties.ThumbnailMode thumbnailMode)
    {
        try
        {
            string dataRoot = Services.DeskBoxDataPathService.Current.RootPath;
            if (!string.IsNullOrWhiteSpace(dataRoot))
            {
                string dataRootPrefix = dataRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullCandidate = Path.GetFullPath(path);
                if ((Services.AppDistributionService.Current.IsPackaged ||
                     Services.AppDistributionService.Current.IsMicrosoftStore) &&
                    fullCandidate.StartsWith(dataRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // RuntimeBroker rejects StorageFile on hidden .appdata (0x8007016C).
                    return default;
                }

                string clipboardPrefix = Path.Combine(Services.DeskBoxDataPathService.Current.DataDirectory, "clipboard")
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullCandidate.StartsWith(clipboardPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // Avoid populating Windows Explorer's persistent thumbcache with clipboard screenshots.
                    return default;
                }
            }

            string resolvedPath = Platform.Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
            if (!string.Equals(resolvedPath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(resolvedPath))
            {
                if (DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)File.GetAttributes(resolvedPath)))
                    return new(null, OnlineOnly: true);
                path = resolvedPath;
            }
            var storageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await storageFile.GetThumbnailAsync(
                thumbnailMode,
                (uint)decodePixelWidth,
                Windows.Storage.FileProperties.ThumbnailOptions.UseCurrentScale);

            if (thumbnail is null || thumbnail.Size == 0) return default;

            // A nonempty stream may contain only the associated application's icon.
            bool isImage = IsNativeThumbnailImage(thumbnail.Type);
            IconDeliveryDiagnostics.RecordNative(isImage);
            if (!isImage) return default;

            if (dispatcher.HasThreadAccess)
            {
                return new(await CreateBitmapFromStreamOnUiThread(thumbnail, decodePixelWidth));
            }

            var tcs = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    tcs.SetResult(await CreateBitmapFromStreamOnUiThread(thumbnail, decodePixelWidth));
                }
                catch (Exception ex)
                {
                    App.Log($"[IconHelper] Native thumbnail UI thread decode failed: {ex.Message}");
                    tcs.SetResult(null);
                }
            }))
            {
                tcs.SetResult(null);
            }

            var image = await tcs.Task;
            return image is null ? new(null, RetryAt: 0) : new(image);
        }
        catch (NotSupportedException)
        {
            return default;
        }
        catch
        {
            // A failed request is different from a successful icon-only response.
            return new(null, RetryAt: 0);
        }
    }

    private static async Task<BitmapImage?> CreateBitmapFromStreamOnUiThread(
        Windows.Storage.Streams.IRandomAccessStream stream,
        int decodePixelWidth)
    {
        var bmp = new BitmapImage();
        if (decodePixelWidth > 0)
        {
            bmp.DecodePixelType = DecodePixelType.Physical;
            bmp.DecodePixelWidth = decodePixelWidth;
        }

        await bmp.SetSourceAsync(stream);
        return bmp;
    }

    public static void ClearIconCache(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool resetTransientFailures = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        WidgetIconService.Shared.Invalidate(path);
        // Remove both media and isolated Shell thumbnail entries for this path.
        string pathMarker = $"|{path}:";
        lock (s_thumbLock)
        {
            var keysToRemove = s_thumbCache.Keys
                .Where(key => key.Contains(
                    pathMarker,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var key in keysToRemove)
            {
                RemoveThumbnailCacheEntry(key);
            }
            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
        }
        ShellNoThumbnailLedger.Current.Invalidate(path);
        if (resetTransientFailures)
        {
            ShellThumbnailProxy.Invalidate(path);
            WicBuiltInThumbnailDecoder.Invalidate(path);
        }

        if (IsMediaFile(path))
        {
            if (!showImageFilesAsIcons)
            {
                return;
            }
        }

        // Never resolve a shortcut or probe its target while invalidating from
        // the UI thread. Every icon key carries its original source path, so all
        // resolved variants can be removed without filesystem or Shell calls.
        if (resetTransientFailures &&
            ShortcutHelper.IsShortcutPath(path))
        {
            // A shortcut can be replaced in-place while retaining the same
            // path. Drop the stored metadata snapshot so the next icon load
            // cannot keep using the old target/icon location.
            ShortcutHelper.InvalidateStoredMetadataCache(path);
        }

        string normalizedSourcePath = NormalizeSourcePath(path);
        string sourceCachePrefix = BuildSourceCachePrefix(normalizedSourcePath);
        string bitmapCacheMarker = $"|{sourceCachePrefix}";
        foreach (string bitmapKey in s_bitmapImageCache.Keys.Where(
                     key => key.Contains(bitmapCacheMarker, StringComparison.OrdinalIgnoreCase)))
        {
            RemoveDecodedBitmap(bitmapKey);
        }

        foreach (string cacheKey in s_iconBytesCache.Keys.Where(
                     key => key.StartsWith(sourceCachePrefix, StringComparison.OrdinalIgnoreCase)))
        {
            RemoveCachedIconBytes(cacheKey, out _);
        }

        if (resetTransientFailures)
        {
            foreach (string timeoutKey in s_iconBytesTimeouts.Keys.Where(
                         key => key.StartsWith(sourceCachePrefix, StringComparison.OrdinalIgnoreCase)))
            {
                s_iconBytesTimeouts.TryRemove(timeoutKey, out _);
            }

            s_iconSourceTimeouts.TryRemove(normalizedSourcePath, out _);
            s_iconSourceTimeouts.TryRemove(
                BuildInternetShortcutFallbackTimeoutKey(normalizedSourcePath),
                out _);
        }
        PerformanceLogger.IconCacheCount = s_iconBytesCache.Count;

    }

    /// <summary>
    /// Clears all cached thumbnails.  Called when a widget is reset or
    /// all widgets are cleared.
    /// </summary>
    public static void ClearAllThumbnailCaches()
    {
        lock (s_thumbLock)
        {
            s_thumbCache.Clear();
            s_thumbKeysByScope.Clear();
            s_thumbLru.Clear();
            s_thumbLruNodes.Clear();
            s_thumbEstimatedBytes.Clear();
            s_thumbLastAccess.Clear();
            s_totalThumbnailEstimatedBytes = 0;
            PerformanceLogger.ThumbnailCacheCount = 0;
            PerformanceLogger.ThumbnailEstimatedBytes = 0;
        }

        WidgetIconService.Shared.Trim();
        s_genericShellIcons.Clear();
        ShellThumbnailProxy.ClearTransientFailures();
        ShellNoThumbnailLedger.Current.Clear();
        WicBuiltInThumbnailDecoder.ClearTransientFailures();
    }

    /// <summary>
    /// Clears only the retry-state markers (timeout blacklists), keeping
    /// every decoded entry. Recovery refreshes call this so previously
    /// timed-out sources get a fresh attempt without the visual cost of the
    /// blanket icon clear the freshness ledger retired.
    /// </summary>
    internal static void ResetTransientFailures()
    {
        s_iconSourceTimeouts.Clear();
        s_iconBytesTimeouts.Clear();
        ShellThumbnailProxy.ClearTransientFailures();
        WicBuiltInThumbnailDecoder.ClearTransientFailures();
    }

    /// <summary>
    /// Trims only completed, cold recreatable image entries beyond a half-sized
    /// warm LRU. Recently used and in-flight entries stay cached so showing a
    /// widget again does not turn into a burst of disk, Shell, and decode work.
    /// </summary>
    internal static IdleIconCacheReleaseResult ReleaseIdleCaches() =>
        ReleaseIdleCaches(IdleCacheMinimumAge);

    /// <summary>
    /// Trims completed cold entries to the warm half-capacity targets. The
    /// caller supplies the idle age so the setting that arms maintenance is
    /// also the age used to decide whether an entry is cold.
    /// </summary>
    internal static IdleIconCacheReleaseResult ReleaseIdleCaches(
        TimeSpan minimumAge)
    {
        minimumAge = minimumAge < TimeSpan.Zero
            ? TimeSpan.Zero
            : minimumAge;
        long nowTimestamp = Stopwatch.GetTimestamp();
        int thumbnailCountBefore;
        int thumbnailCountAfter;
        long thumbnailBytesBefore;
        long thumbnailBytesAfter;
        lock (s_thumbLock)
        {
            thumbnailCountBefore = s_thumbCache.Count;
            thumbnailBytesBefore = s_totalThumbnailEstimatedBytes;
            int targetCount = Math.Max(1, MaxThumbnailCacheEntries / 2);
            long targetBytes = Math.Max(1, MaxThumbnailCacheBytes / 2);
            while (s_thumbCache.Count > targetCount ||
                   s_totalThumbnailEstimatedBytes > targetBytes)
            {
                LinkedListNode<string>? oldest =
                    FindOldestEvictableThumbnailNode(
                        coldOnly: true,
                        nowTimestamp: nowTimestamp,
                        minimumAge: minimumAge);
                if (oldest is null)
                {
                    break;
                }

                RemoveThumbnailCacheEntry(oldest.Value);
            }

            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
            PerformanceLogger.ThumbnailEstimatedBytes =
                Math.Max(0, s_totalThumbnailEstimatedBytes);
            thumbnailCountAfter = s_thumbCache.Count;
            thumbnailBytesAfter = s_totalThumbnailEstimatedBytes;
        }

        int bitmapCountBefore;
        int bitmapCountAfter;
        long bitmapBytesBefore;
        long bitmapBytesAfter;
        lock (s_bitmapCacheLock)
        {
            bitmapCountBefore = s_bitmapImageCache.Count;
            bitmapBytesBefore = s_totalBitmapEstimatedBytes;
            int targetCount = Math.Max(1, MaxDecodedBitmapCacheEntries / 2);
            long targetBytes = Math.Max(1, MaxDecodedBitmapCacheBytes / 2);
            while (s_bitmapImageCache.Count > targetCount ||
                   s_totalBitmapEstimatedBytes > targetBytes)
            {
                LinkedListNode<string>? oldest =
                    FindOldestEvictableDecodedBitmapNode(
                        coldOnly: true,
                        nowTimestamp: nowTimestamp,
                        minimumAge: minimumAge);
                if (oldest is null)
                {
                    break;
                }

                RemoveDecodedBitmap(oldest.Value);
            }

            bitmapCountAfter = s_bitmapImageCache.Count;
            bitmapBytesAfter = s_totalBitmapEstimatedBytes;
        }

        int iconByteEntriesBefore = s_iconBytesCache.Count;
        long iconBytesBefore = GetIconByteCacheSize();
        TrimIconByteCacheTo(
            Math.Max(1, MaxIconCacheEntries / 2),
            Math.Max(1, MaxIconCacheBytes / 2),
            coldOnly: true,
            nowTimestamp: nowTimestamp,
            minimumAge: minimumAge);
        long iconBytesAfter = GetIconByteCacheSize();

        return new IdleIconCacheReleaseResult(
            Math.Max(0, thumbnailCountBefore - thumbnailCountAfter),
            Math.Max(0, bitmapCountBefore - bitmapCountAfter),
            Math.Max(0, iconByteEntriesBefore - s_iconBytesCache.Count),
            Math.Max(0, thumbnailBytesBefore - thumbnailBytesAfter) +
                Math.Max(0, bitmapBytesBefore - bitmapBytesAfter) +
                Math.Max(0, iconBytesBefore - iconBytesAfter));
    }

    /// <summary>
    /// Releases every completed entry from the recreatable image caches after all
    /// widgets are hidden. In-flight loads are retained so a late completion
    /// cannot invalidate work that is still producing an image. The live XAML
    /// widget trees are owned elsewhere and are intentionally not touched here.
    /// </summary>
    internal static IdleIconCacheReleaseResult ReleaseHiddenCaches()
    {
        ShellThumbnailProxy.ReleaseIdleWorkers();
        WidgetIconService.Shared.Trim();
        int thumbnailCountBefore;
        int thumbnailCountAfter;
        long thumbnailBytesBefore;
        long thumbnailBytesAfter;
        lock (s_thumbLock)
        {
            thumbnailCountBefore = s_thumbCache.Count;
            thumbnailBytesBefore = s_totalThumbnailEstimatedBytes;
            string[] completedKeys = s_thumbCache
                .Where(entry => entry.Value.Task.IsCompleted)
                .Select(entry => entry.Key)
                .ToArray();
            foreach (string key in completedKeys)
            {
                RemoveThumbnailCacheEntry(key);
            }

            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
            PerformanceLogger.ThumbnailEstimatedBytes =
                Math.Max(0, s_totalThumbnailEstimatedBytes);
            thumbnailCountAfter = s_thumbCache.Count;
            thumbnailBytesAfter = s_totalThumbnailEstimatedBytes;
        }

        int bitmapCountBefore;
        int bitmapCountAfter;
        long bitmapBytesBefore;
        long bitmapBytesAfter;
        lock (s_bitmapCacheLock)
        {
            bitmapCountBefore = s_bitmapImageCache.Count;
            bitmapBytesBefore = s_totalBitmapEstimatedBytes;
            string[] completedKeys = s_bitmapImageCache
                .Where(entry => entry.Value.IsCompleted)
                .Select(entry => entry.Key)
                .ToArray();
            foreach (string key in completedKeys)
            {
                RemoveDecodedBitmap(key);
            }

            UpdateDecodedBitmapDiagnostics();
            bitmapCountAfter = s_bitmapImageCache.Count;
            bitmapBytesAfter = s_totalBitmapEstimatedBytes;
        }

        int iconByteEntriesBefore = s_iconBytesCache.Count;
        long iconBytesBefore = GetIconByteCacheSize();
        TrimIconByteCacheTo(
            Math.Max(1, MaxIconCacheEntries / 2),
            Math.Max(1, MaxIconCacheBytes / 2));
        long iconBytesAfter = GetIconByteCacheSize();

        // Timeout/failure markers are cheap but should not survive a full hidden
        // cleanup, otherwise the next visible session inherits stale retry state.
        s_iconSourceTimeouts.Clear();
        s_iconBytesTimeouts.Clear();
        ShellThumbnailProxy.ClearTransientFailures();
        WicBuiltInThumbnailDecoder.ClearTransientFailures();

        return new IdleIconCacheReleaseResult(
            Math.Max(0, thumbnailCountBefore - thumbnailCountAfter),
            Math.Max(0, bitmapCountBefore - bitmapCountAfter),
            Math.Max(0, iconByteEntriesBefore - s_iconBytesCache.Count),
            Math.Max(0, thumbnailBytesBefore - thumbnailBytesAfter) +
                Math.Max(0, bitmapBytesBefore - bitmapBytesAfter) +
                Math.Max(0, iconBytesBefore - iconBytesAfter));
    }

    internal static string CurrentPerformanceCacheBudget =>
        Volatile.Read(ref s_cacheBudget);

    internal static void ConfigurePerformanceCacheBudget(string? cacheBudget)
    {
        string normalized =
            PerformanceSettingsPolicy.NormalizeCacheBudget(cacheBudget);
        int budgetPercent = normalized switch
        {
            PerformanceSettingsPolicy.CacheBudgetSmall =>
                SmallCacheBudgetPercent,
            PerformanceSettingsPolicy.CacheBudgetLarge =>
                LargeCacheBudgetPercent,
            _ => BalancedCacheBudgetPercent
        };

        Volatile.Write(ref s_cacheBudget, normalized);
        Volatile.Write(ref s_cacheBudgetPercent, budgetPercent);

        lock (s_thumbLock)
        {
            EvictThumbnailCacheIfNeeded();
            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
        }

        lock (s_bitmapCacheLock)
        {
            while (s_bitmapImageCache.Count > MaxDecodedBitmapCacheEntries ||
                   s_totalBitmapEstimatedBytes > MaxDecodedBitmapCacheBytes)
            {
                LinkedListNode<string>? oldest =
                    FindOldestEvictableDecodedBitmapNode(
                        coldOnly: false,
                        nowTimestamp: 0);
                if (oldest is null)
                {
                    break;
                }

                RemoveDecodedBitmap(oldest.Value);
            }
        }

        EvictIconCachesIfNeeded();
    }

    /// <summary>
    /// Clears decoded icons and thumbnails owned by a transient caller while
    /// preserving the shared file-widget cache.
    /// </summary>
    public static void ClearCacheScope(string cacheScope)
    {
        if (string.IsNullOrWhiteSpace(cacheScope))
        {
            return;
        }

        string normalizedScope = cacheScope.Trim();
        List<string>? exclusiveIconByteKeys = null;
        lock (s_bitmapCacheLock)
        {
            if (s_bitmapKeysByScope.TryGetValue(normalizedScope, out HashSet<string>? bitmapKeys) &&
                bitmapKeys.Count > 0)
            {
                foreach (string key in bitmapKeys.ToArray())
                {
                    RemoveDecodedBitmapCore(key);
                }

                UpdateDecodedBitmapDiagnostics();
            }

            if (s_iconByteKeysByScope.Remove(normalizedScope, out HashSet<string>? iconByteKeys))
            {
                bool allowEvictByteEntries = !string.Equals(
                    normalizedScope,
                    SharedCacheScope,
                    StringComparison.OrdinalIgnoreCase);
                foreach (string iconByteKey in iconByteKeys)
                {
                    if (!s_scopesByIconByteKey.TryGetValue(iconByteKey, out HashSet<string>? scopes))
                    {
                        continue;
                    }

                    scopes.Remove(normalizedScope);
                    if (scopes.Count == 0)
                    {
                        s_scopesByIconByteKey.Remove(iconByteKey);
                        if (allowEvictByteEntries &&
                            !iconByteKey.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
                        {
                            (exclusiveIconByteKeys ??= []).Add(iconByteKey);
                        }
                    }
                }
            }
        }

        if (exclusiveIconByteKeys is not null)
        {
            foreach (string iconByteKey in exclusiveIconByteKeys)
            {
                RemoveCachedIconBytes(iconByteKey, out _);
            }

            PerformanceLogger.IconCacheCount = s_iconBytesCache.Count;
        }

        lock (s_thumbLock)
        {
            if (s_thumbKeysByScope.TryGetValue(normalizedScope, out HashSet<string>? thumbKeys) &&
                thumbKeys.Count > 0)
            {
                foreach (string key in thumbKeys.ToArray())
                {
                    RemoveThumbnailCacheEntry(key);
                }
            }

            PerformanceLogger.ThumbnailCacheCount = s_thumbCache.Count;
        }
    }

    internal static int QuantizeShellIconRequestSize(int decodePixelWidth)
    {
        if (decodePixelWidth <= 0)
        {
            return PreferredShellItemIconSize;
        }

        if (decodePixelWidth <= 48)
        {
            return 48;
        }

        if (decodePixelWidth <= 96)
        {
            return 96;
        }

        return PreferredShellItemIconSize;
    }

    private static async Task<bool> CanRecoverExecutableShortcutAsync(string link, string target)
    {
        // Do not turn a successful Shell response into an extra read across
        // a network share or recall a cloud placeholder. Classify mapped
        // drives off the UI thread, only after a confirmed generic frame.
        if (ShortcutTargetProbe.IsUncPath(target) || ShortcutTargetProbe.IsUncPath(link)) return false;
        var local = await s_iconSourceScheduler.RunAsync(() =>
            ShortcutTargetProbe.Classify(target) == ShortcutTargetKind.LocalFileSystem &&
            ShortcutTargetProbe.Classify(link) == ShortcutTargetKind.LocalFileSystem &&
            !DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(target) &&
            !DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(link), IconSourceResolutionTimeout)
            .ConfigureAwait(false);
        return local is { Status: BoundedBackgroundWorkStatus.Completed, Value: true };
    }

    // One load owns the transient Shell state. The upstream bitmap cache
    // coalesces concurrent callers before this object is constructed.
    internal sealed class DisplayIconLoader(
        string originalSourcePath,
        IconSource iconSource,
        bool hideShortcutArrowOverlay,
        int decodePixelWidth,
        string iconBytesCacheKey)
    {
        private readonly int _requestedSize = QuantizeShellIconRequestSize(decodePixelWidth);
        private readonly bool _isShortcut = ShortcutHelper.IsShortcutPath(originalSourcePath);
        private readonly bool _checkExecutable = hideShortcutArrowOverlay &&
            ShortcutHelper.IsShellLinkPath(originalSourcePath) &&
            iconSource.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        private IconLoadStatus _status = IconLoadStatus.Ready;
        private bool _rejectedDocument;
        private bool _shortcutProxyAttempted;
        private long _retryAt;
        private string? _pendingDiskKey;

        internal InternetShortcutLoadDecision? InternetShortcut { get; init; }
        internal string? DiskResourceKey { get; init; }
        internal int ArtworkRevision { get; init; }
        internal Func<string, int, bool, Task<ShellThumbnailProxy.ExtractionResult>> ReadShellIcon { get; init; } =
            static (path, size, overlays) => ShellThumbnailProxy.TryLoadIconAsync(path, size, overlays);
        internal Func<int, Task<byte[]?>> ReadGenericIcon { get; init; } = GetGenericShellIconAsync;

        internal async Task<(byte[]? Bytes, IconLoadStatus Status, long RetryAt)> ReadAsync(bool shared)
        {
            if (iconSource.OnlineOnly) return (null, IconLoadStatus.OnlineOnly, 0);
            byte[]? bytes = await ReadCacheAsync(shared);
            if (bytes is not null) return (bytes, IconLoadStatus.Ready, 0);

            var (source, initial) = await ResolveInternetShortcutAsync();
            if (_status == IconLoadStatus.OnlineOnly || source.OnlineOnly)
                return (null, IconLoadStatus.OnlineOnly, 0);
            bytes = await ReadPreferredIconAsync(source, initial);
            if (_status == IconLoadStatus.OnlineOnly) return (null, _status, 0);
            if (bytes is not { Length: > 0 })
            {
                bytes = await ReadResourceAsync(source);
                bytes = await ReadFallbacksAsync(source, bytes);
                if (_status == IconLoadStatus.OnlineOnly) return (null, _status, 0);
            }

            // Validate PIDL/AppUserModelID results before any success cache.
            if (hideShortcutArrowOverlay && source.UsesShellItemIcon &&
                !source.UsesExplicitIconIndex && ShortcutHelper.IsShellLinkPath(originalSourcePath) &&
                string.Equals(source.Path, originalSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                (bytes, _status) = await RecoverPackagedShortcutIconAsync(
                    originalSourcePath, _requestedSize, bytes, _status);
            }

            return CompleteRead(bytes, _status);
        }

        private async ValueTask<byte[]?> ReadCacheAsync(bool shared)
        {
            if (TryGetCachedIconBytes(iconBytesCacheKey, out var bytes)) return bytes;
            if (!shared || !IconArtworkStore.Eligible(originalSourcePath, iconSource.Path, iconBytesCacheKey))
                return null;

            // Older entries may contain a compressed generic page, which
            // can no longer be compared against the raw Shell reference.
            string key = $"{DiskResourceKey ?? iconBytesCacheKey}:overlay={!hideShortcutArrowOverlay}";
            if (_checkExecutable) key += ":exe-link-v3";
            // Refresh after an association change must bypass old compressed
            // frames too. Never write process-local revision IDs to disk.
            if (ArtworkRevision == 0)
                bytes = await Task.Run(() => IconArtworkStore.Current.Value.Read(key)).ConfigureAwait(false);
            if (bytes is null) _pendingDiskKey = key;
            else CacheBytes(bytes);
            return bytes;
        }

        private async ValueTask<byte[]?> LoadShellIconAsync(string path, bool includeOverlays = false)
        {
            if (_status == IconLoadStatus.OnlineOnly) return null;
            var result = await ReadShellIcon(path, _requestedSize, includeOverlays);
            if (result.Restricted)
            {
                _status = IconLoadStatus.OnlineOnly;
                return null;
            }
            if (result.Transient)
                _status = ShellThumbnailProxy.InstalledProxy.Unavailable
                    ? IconLoadStatus.ProxyUnavailable : IconLoadStatus.RetryLater;

            if (!_checkExecutable || result.Bytes is not { Length: > 0 } frame)
                return result.Bytes;

            return await ValidateExecutableFrameAsync(frame).ConfigureAwait(false);
        }

        // A successful Shell call can still return the generic document for
        // both the EXE and its link. Only discard an exact same-size match.
        // Direct resource bytes never pass through this comparison.
        private async ValueTask<byte[]?> ValidateExecutableFrameAsync(byte[] frame)
        {
            int size = GenericShellIconMatcher.ReferenceSize(frame, _requestedSize);
            var reference = await ReadGenericIcon(size).ConfigureAwait(false);
            var kind = GenericShellIconMatcher.Compare(frame, reference, packaged: false);
            if (kind == GenericShellIconMatcher.FrameKind.Unverified)
            {
                if (_status == IconLoadStatus.Ready) _status = IconLoadStatus.RetryLater;
                return frame;
            }
            if (kind != GenericShellIconMatcher.FrameKind.Generic) return frame;
            if (!_rejectedDocument &&
                !await CanRecoverExecutableShortcutAsync(originalSourcePath, iconSource.Path).ConfigureAwait(false))
            {
                if (_status == IconLoadStatus.Ready) _status = IconLoadStatus.RetryLater;
                _retryAt = Environment.TickCount64 + IconSourceTimeoutRetryMs;
                return frame;
            }
            _rejectedDocument = true;
            return null;
        }

        private async ValueTask<(IconSource Source, byte[]? Bytes)> ResolveInternetShortcutAsync()
        {
            if (InternetShortcut is not { } decision) return (iconSource, null);
            if (!decision.UseShellProxyFirst) return (decision.FallbackSource ?? iconSource, null);

            // Preserve .url favicons, custom protocols and overlays.
            _shortcutProxyAttempted = true;
            var bytes = await LoadShellIconAsync(originalSourcePath, includeOverlays: !hideShortcutArrowOverlay);
            if (_status == IconLoadStatus.OnlineOnly) return (iconSource, null);
            if (bytes is { Length: > 0 })
            {
                App.LogVerbose($"[IconHelper] Loaded Internet shortcut icon through Shell proxy path={originalSourcePath} overlays={!hideShortcutArrowOverlay}");
                return (iconSource, bytes);
            }
            var fallback = decision.FallbackSource ?? await ResolveInternetShortcutFallbackSourceAsync(originalSourcePath);
            return (fallback ?? iconSource, null);
        }

        private async ValueTask<byte[]?> ReadPreferredIconAsync(IconSource loadIconSource, byte[]? bytes)
        {
            // The Shell item API ignores a shortcut author's explicit frame index.
            if (bytes is not { Length: > 0 } &&
                !ShortcutHelper.IsShortcutPath(loadIconSource.Path) &&
                !loadIconSource.UsesExplicitIconIndex)
            {
                bytes = await ReadTargetAsync(loadIconSource.Path);
            }
            else if (bytes is not { Length: > 0 } && _isShortcut && !hideShortcutArrowOverlay &&
                     ShortcutHelper.IsShortcutPath(loadIconSource.Path) && !_shortcutProxyAttempted)
            {
                bytes = await LoadShellIconAsync(originalSourcePath, includeOverlays: true);
                if (bytes is { Length: > 0 })
                    App.LogVerbose($"[IconHelper] Loaded high-resolution overlay icon path={originalSourcePath}");
            }

            // Visual Studio uses a file association handler. The original
            // shortcut can have a better icon than the .sln/.slnx target.
            if (_isShortcut && hideShortcutArrowOverlay &&
                !ShortcutHelper.IsShortcutPath(loadIconSource.Path) && IsSolutionFilePath(loadIconSource.Path))
            {
                _shortcutProxyAttempted = true;
                var solutionIcon = await LoadShellIconAsync(originalSourcePath);
                if (solutionIcon is { Length: > 0 })
                {
                    App.LogVerbose($"[IconHelper] Loaded solution shortcut icon through Shell proxy path={originalSourcePath}");
                    return solutionIcon;
                }
            }

            if (bytes is not { Length: > 0 } && loadIconSource.UsesShellItemIcon && !_shortcutProxyAttempted)
            {
                _shortcutProxyAttempted = true;
                return await LoadShellIconAsync(loadIconSource.Path);
            }
            return bytes;
        }

        private async ValueTask<byte[]?> ReadTargetAsync(string path)
        {
            // Only shortcut artwork is a direct image. Ordinary media here
            // needs the file type icon and goes to the resource path.
            byte[]? bytes;
            if (IsShortcutArtwork(originalSourcePath, path))
            {
                var image = await BoundedBackgroundWorkScheduler.SharedShell.RunAsync(
                    () => TryReadDirectImageIconBytes(path), IconBytesLoadTimeout);
                if (image.Value.Restricted) _status = IconLoadStatus.OnlineOnly;
                bytes = image.Status == BoundedBackgroundWorkStatus.Completed ? image.Value.Bytes : null;
            }
            else if (_isShortcut || !IsMediaFile(path))
            {
                bytes = await LoadShellIconAsync(path);
            }
            else return null;

            if (bytes is { Length: > 0 })
                App.LogVerbose($"[IconHelper] Loaded high-resolution Shell item icon path={path}");
            return bytes;
        }

        private async ValueTask<byte[]?> ReadResourceAsync(IconSource source)
        {
            if (IsRecentTimeout(s_iconBytesTimeouts, iconBytesCacheKey)) return null;
            bool rejectPadding = _isShortcut && (source.UsesShellItemIcon || ShortcutHelper.IsShortcutPath(source.Path));
            var result = await BoundedBackgroundWorkScheduler.SharedShell.RunAsync(
                () => TryGetCachedIconBytes(iconBytesCacheKey, out byte[]? cachedBytes)
                    ? cachedBytes
                    : LoadIconBytes(source, rejectPadding, allowGenericPerInstanceFallback: false, requestedSize: _requestedSize),
                IconBytesLoadTimeout);

            switch (result.Status)
            {
                case BoundedBackgroundWorkStatus.Completed:
                    s_iconBytesTimeouts.TryRemove(iconBytesCacheKey, out _);
                    return result.Value;
                case BoundedBackgroundWorkStatus.ExecutionTimedOut:
                    _status = IconLoadStatus.RetryLater;
                    RecordTimeout(s_iconBytesTimeouts, iconBytesCacheKey);
                    App.Log($"[IconHelper] Icon byte load timed out timeoutMs={IconBytesLoadTimeout.TotalMilliseconds:0} path={source.Path}");
                    break;
                case BoundedBackgroundWorkStatus.QueueTimedOut:
                    _status = IconLoadStatus.RetryLater;
                    App.LogVerbose($"[IconHelper] Icon byte load queue timed out timeoutMs={IconBytesLoadTimeout.TotalMilliseconds:0} path={source.Path}");
                    break;
                case BoundedBackgroundWorkStatus.Faulted:
                    App.Log($"[IconHelper] Icon byte load failed path={source.Path}: {result.Exception?.Message}");
                    break;
            }
            return null;
        }

        private async ValueTask<byte[]?> ReadFallbacksAsync(IconSource loadIconSource, byte[]? bytes)
        {
            if (bytes is not { Length: > 0 } &&
                loadIconSource.UsesExplicitIconIndex)
            {
                // A packed or stripped resource can still have a default frame.
                bytes = await LoadShellIconAsync(loadIconSource.Path);
                if (bytes is { Length: > 0 })
                    App.LogVerbose($"[IconHelper] Recovered explicit index icon through Shell item path={loadIconSource.Path}");
                else if (_rejectedDocument && loadIconSource.IconIndex != 0)
                {
                    // The requested index was missing and the Shell returned
                    // its generic document for a verified local EXE. The link
                    // can be pointing at a resource removed during an update.
                    bytes = await ReadResourceAsync(loadIconSource with { IconIndex = 0 });
                }
            }

            if (bytes is not { Length: > 0 } && _isShortcut && hideShortcutArrowOverlay &&
                !ShortcutHelper.IsShortcutPath(loadIconSource.Path) && !_shortcutProxyAttempted)
            {
                bytes = await LoadShellIconAsync(originalSourcePath);
                if (bytes is { Length: > 0 })
                    App.LogVerbose($"[IconHelper] Recovered shortcut icon through Shell proxy path={originalSourcePath}");
            }
            if (bytes is not { Length: > 0 } && _status == IconLoadStatus.ProxyUnavailable &&
                ShortcutHelper.IsShellLinkPath(originalSourcePath))
            {
                // Keep the target's icon visible until the proxy can supply the overlay.
                var fallback = await BoundedBackgroundWorkScheduler.SharedShell.RunAsync(() =>
                {
                    var target = ResolveIconSource(originalSourcePath, hideShortcutArrowOverlay: true);
                    if (ShortcutHelper.IsShortcutPath(target.Path)) return null;
                    return LoadIconBytes(target, false, allowGenericPerInstanceFallback: false, requestedSize: _requestedSize);
                }, IconBytesLoadTimeout);
                bytes = fallback.Value;
            }
            return bytes;
        }

        private (byte[]? Bytes, IconLoadStatus Status, long RetryAt) CompleteRead(byte[]? bytes, IconLoadStatus status)
        {
            if (_rejectedDocument && bytes is not { Length: > 0 } && status == IconLoadStatus.Ready)
                status = IconLoadStatus.RetryLater;

            if (status == IconLoadStatus.Ready && bytes is { Length: > 0 })
            {
                bytes = CompressBmpPayloadToPngIfPossible(bytes);
                CacheBytes(bytes);
            }
            return (bytes, status, _retryAt);
        }

        private void CacheBytes(byte[] bytes)
        {
            StoreCachedIconBytes(iconBytesCacheKey, bytes);
            EvictIconCachesIfNeeded();
        }

        internal async Task<ResolvedWidgetIconResult> LoadBitmapImageWithDiagnosticsAsync(
            Microsoft.UI.Dispatching.DispatcherQueue dispatcher, string bitmapCacheKey)
        {
            bool collectDiagnostics = PerformanceLogger.IsEnabled;
            long started = collectDiagnostics ? Stopwatch.GetTimestamp() : 0;
            bool succeeded = false;
            try
            {
                var result = await LoadBitmapImageAsync(dispatcher, bitmapCacheKey);
                succeeded = result.Icon is not null;
                return result;
            }
            finally
            {
                if (collectDiagnostics)
                    PerformanceLogger.RecordDecodedBitmapCacheLoad(Stopwatch.GetElapsedTime(started), succeeded);
            }
        }

        private async Task<ResolvedWidgetIconResult> LoadBitmapImageAsync(
            Microsoft.UI.Dispatching.DispatcherQueue dispatcher, string bitmapCacheKey)
        {
            var (bytes, status, retryAt) = await ReadAsync(
                bitmapCacheKey.StartsWith(SharedCacheScope + "|", StringComparison.Ordinal));
            if (bytes is { Length: > 0 })
            {
                bytes = CompressBmpPayloadToPngIfPossible(bytes);
                UpdateDecodedBitmapEstimatedBytes(bitmapCacheKey, decodePixelWidth, bytes.Length);
            }

            var image = await CreateBitmapImageAsync(dispatcher, bytes, decodePixelWidth);
            if (image is not null && bytes is not null && _pendingDiskKey is not null &&
                status == IconLoadStatus.Ready && ArtworkRevision == ShellArtworkRevision)
                IconArtworkStore.Current.Value.QueueWrite(_pendingDiskKey, bytes);
            if (image is null)
            {
                if (status == IconLoadStatus.Ready) status = IconLoadStatus.NoImage;
                RemoveCachedIconBytes(iconBytesCacheKey, out _);
            }
            return new(image, false, Status: status, RetryAt: retryAt);
        }
    }

    internal static bool IsShortcutArtwork(string original, string resource) =>
        ShortcutHelper.IsShortcutPath(original) && IsImageFile(resource);

    internal static ShellThumbnailProxy.ExtractionResult TryReadDirectImageIconBytes(string imagePath)
    {
        const int MaxDirectImageIconBytes = 512 * 1024;
        try
        {
            var info = new FileInfo(imagePath);
            if (!info.Exists) return default;
            if (DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)info.Attributes))
                return ShellThumbnailProxy.ExtractionResult.OnlineOnly;
            if (info.Length is <= 0 or > MaxDirectImageIconBytes) return default;
            return new(File.ReadAllBytes(imagePath));
        }
        catch
        {
            return default;
        }
    }

    private static LinkedListNode<string>? FindOldestEvictableThumbnailNode(
        bool coldOnly,
        long nowTimestamp,
        TimeSpan? minimumAge = null)
    {
        for (LinkedListNode<string>? node = s_thumbLru.Last;
             node is not null;
             node = node.Previous)
        {
            if (!s_thumbCache.TryGetValue(node.Value, out var entry))
            {
                return node;
            }

            if (!entry.Task.IsCompleted)
            {
                continue;
            }

            if (coldOnly &&
                (!s_thumbLastAccess.TryGetValue(node.Value, out long lastAccess) ||
                 !IsCacheEntryCold(lastAccess, nowTimestamp, minimumAge)))
            {
                continue;
            }

            return node;
        }

        return null;
    }

    private static async Task<ThumbnailResult> CreateThumbnailWithDiagnosticsAsync(
        Func<Task<ThumbnailResult>> createThumbnail)
    {
        bool collectDiagnostics = PerformanceLogger.IsEnabled;
        long started = collectDiagnostics ? Stopwatch.GetTimestamp() : 0;
        bool succeeded = false;
        try
        {
            var result = await createThumbnail();
            succeeded = result.Image is not null;
            return result;
        }
        finally
        {
            if (collectDiagnostics)
            {
                PerformanceLogger.RecordThumbnailCacheLoad(
                    Stopwatch.GetElapsedTime(started),
                    succeeded);
            }
        }
    }

    private static byte[]? LoadIconBytes(
        IconSource iconSource,
        bool rejectPaddedShortcutIcon = false) =>
        LoadIconBytes(
            iconSource,
            rejectPaddedShortcutIcon,
            allowGenericPerInstanceFallback: true);

    private static byte[]? LoadIconBytes(
        IconSource iconSource,
        bool rejectPaddedShortcutIcon,
        bool allowGenericPerInstanceFallback) =>
        LoadIconBytes(iconSource, rejectPaddedShortcutIcon, allowGenericPerInstanceFallback, PreferredShellItemIconSize);

    private static byte[]? LoadIconBytes(
        IconSource iconSource, bool rejectPaddedShortcutIcon, bool allowGenericPerInstanceFallback, int requestedSize)
    {
        using var perfScope = PerformanceLogger.Measure("IconHelper.LoadIconBytes", $"path={iconSource.Path}");
        try
        {
            if (iconSource.UsesExplicitIconIndex)
            {
                var indexedBytes = LoadIndexedIconBytes(
                    iconSource,
                    rejectPaddedShortcutIcon, requestedSize);
                if (indexedBytes is not null)
                {
                    return indexedBytes;
                }

                if (!allowGenericPerInstanceFallback)
                {
                    return null;
                }
            }

            // Shell's Jumbo image list can contain a 32/48 px icon that has already
            // been enlarged to 256 px. Explorer can still render the same executable
            // crisply because it extracts the best resource frame directly. Do that
            // first for executable/icon-backed items (including resolved shortcuts),
            // then retain the image-list path as a compatibility fallback.
            string extension = Path.GetExtension(iconSource.Path);
            if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".scr", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                int resourceIndex = iconSource.UsesExplicitIconIndex
                    ? iconSource.IconIndex
                    : 0;
                byte[]? executableBytes = LoadIndexedIconBytes(
                    iconSource with { IconIndex = resourceIndex },
                    rejectPaddedShortcutIcon, requestedSize);
                if (executableBytes is not null)
                {
                    return executableBytes;
                }
            }

            bool isExistingDirectory = Directory.Exists(iconSource.Path);
            if (!allowGenericPerInstanceFallback &&
                RequiresPerInstanceShellIcon(
                    iconSource,
                    extension,
                    isExistingDirectory))
            {
                // Never fall back to SHGFI_USEFILEATTRIBUTES for per-instance
                // Shell items (.lnk, .url, 0-byte AppExecutionAlias .exe,
                // PIDL targets, or desktop.ini folders): Windows returns the
                // generic blank white-sheet icon (imageres.dll,-2), which would
                // poison the icon cache and stamp the freshness ledger.
                return null;
            }

            // Get the system icon index, then extract the highest-resolution
            // version available via ShellIconNativeMethods.SHGetImageList (Jumbo 256 → ExtraLarge 48 → Large 32).
            // Deep review R18 (E-1): the index probe used the real path, which
            // binds a PIDL and can invoke a third-party IconHandler in this
            // process (the exact code class the menu/thumbnail proxies exist
            // to keep out). USEFILEATTRIBUTES resolves the index from the
            // registry association alone — no file access, no handler — and
            // the image-list leg below only reads the shared system list.
            // Cost: extensions whose icon is ONLY produced dynamically by a
            // handler show the generic per-type icon in the proxy-fallback
            // window (the same degradation the pinned WIC decoder accepted).
            var shinfo = new ShellIconNativeMethods.SHFILEINFO();
            const uint fileAttributeDirectory = 0x10;
            const uint fileAttributeNormal = 0x80;
            uint fileAttributes = isExistingDirectory
                ? fileAttributeDirectory
                : fileAttributeNormal;
            IntPtr hImg = ShellIconNativeMethods.SHGetFileInfo(
                iconSource.Path,
                fileAttributes,
                ref shinfo,
                ShellIconNativeMethods.ShFileInfoSize,
                ShellIconNativeMethods.SHGFI_SYSICONINDEX |
                ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES);

            if (hImg == IntPtr.Zero)
            {
                // Fallback: registry-only direct large icon (same
                // USEFILEATTRIBUTES stance as the index probe).
                return isExistingDirectory
                    ? LoadIconBytesFromShGetFileInfo(
                        iconSource.Path,
                        rejectPaddedShortcutIcon,
                        isExistingDirectory: true)
                    : GetFileTypeIconPngBytes(iconSource.Path);
            }

            int iconIndex = shinfo.iIcon;

            // Try Jumbo (256×256) first — gives crisp icons on high-DPI displays.
            byte[]? bytes = TryGetIconFromImageList(
                ShellIconNativeMethods.SHIL_JUMBO,
                iconIndex,
                rejectPaddedShortcutIcon);
            if (bytes is not null)
            {
                return bytes;
            }

            // Fall back to Extra Large (48×48).
            bytes = TryGetIconFromImageList(
                ShellIconNativeMethods.SHIL_EXTRALARGE,
                iconIndex,
                rejectPaddedShortcutIcon);
            if (bytes is not null)
            {
                return bytes;
            }

            // Final fallback: Large (32×32) via ShellIconNativeMethods.SHGetFileInfo.
            return LoadIconBytesFromShGetFileInfo(
                iconSource.Path,
                rejectPaddedShortcutIcon,
                isExistingDirectory);
        }
        catch (Exception ex)
        {
            App.Log($"[IconHelper] Failed to load icon for {iconSource.Path}: {ex.Message}");
            return null;
        }
    }

    private static bool RequiresPerInstanceShellIcon(
        IconSource iconSource,
        string extension,
        bool isExistingDirectory)
    {
        if (iconSource.UsesShellItemIcon ||
            ShortcutHelper.IsShortcutPath(iconSource.Path))
        {
            return true;
        }

        if (isExistingDirectory)
        {
            try
            {
                return File.Exists(Path.Combine(iconSource.Path, "desktop.ini"));
            }
            catch
            {
                return false;
            }
        }

        return IsPerFileIconExtension(extension);
    }

    // File-only classification: callers filter folders without a filesystem probe.
    internal static bool RequiresInstanceIcon(string path) =>
        IsPerFileIconExtension(Path.GetExtension(path)) || ShortcutHelper.IsShortcutPath(path);

    private static bool IsPerFileIconExtension(string extension) =>
        extension.ToLowerInvariant() is ".exe" or ".ico" or ".scr" or ".appref-ms" or ".msc" or ".cpl";

    private static byte[]? TryGetIconFromImageList(
        int imageListFlags,
        int iconIndex,
        bool rejectPaddedShortcutIcon = false)
    {
        IntPtr imageListPtr = IntPtr.Zero;
        IntPtr iconHandle = IntPtr.Zero;

        try
        {
            Guid iid = ShellIconNativeMethods.IImageListIid;
            int hr = ShellIconNativeMethods.SHGetImageList(imageListFlags, ref iid, ref imageListPtr);
            if (hr != 0 || imageListPtr == IntPtr.Zero)
            {
                return null;
            }

            int result = ShellIconNativeMethods.ImageListGetIcon(
                imageListPtr,
                iconIndex,
                ShellIconNativeMethods.ILD_TRANSPARENT,
                ref iconHandle);
            if (result != 0 || iconHandle == IntPtr.Zero)
            {
                return null;
            }

            return EncodeIconHandleAsPng(iconHandle, rejectPaddedShortcutIcon);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (iconHandle != IntPtr.Zero)
            {
                ShellIconNativeMethods.DestroyIcon(iconHandle);
            }

            if (imageListPtr != IntPtr.Zero)
            {
                Marshal.Release(imageListPtr);
            }
        }
    }

    internal static byte[]? GetStockIconPngBytes(uint id, int pixelSize) =>
        ShellIconNativeMethods.StockIconLocation(id) is { } location
            ? GetIndexedIconPngBytes(location.Module, location.Index, pixelSize)
            : null;

    internal static async Task<BitmapImage?> CreateTypePreviewAsync(string key)
    {
        try
        {
            // Only stock IDs and synthetic filenames are used here. Never open
            // the real item or invoke its icon handler to draw a placeholder.
            byte[]? bytes = key switch
            {
                WidgetIconService.DocumentKey => GetStockIconPngBytes(0, 64), // SIID_DOCNOASSOC
                WidgetIconService.ApplicationKey => GetStockIconPngBytes(2, 64), // SIID_APPLICATION
                WidgetIconService.FolderKey => GetStockIconPngBytes(3, 64), // SIID_FOLDER
                _ => LoadIconBytesFromShGetFileInfo("item" + key)
            };
            // Keep the original size of the shell image (32 for associations,
            // up to 64 for stock icons). Do not upscale the cached bitmap.
            return await CreateBitmapImageAsync(App.UiDispatcherQueue, bytes);
        }
        catch (Exception) { return null; }
    }

    private static byte[]? LoadIconBytesFromShGetFileInfo(
        string path,
        bool rejectPaddedShortcutIcon = false,
        bool isExistingDirectory = false)
    {
        // Deep review R18 (E-1): registry-only — the real-path form of this
        // query could invoke a third-party IconHandler in-process. See the
        // SYSICONINDEX probe above for the degradation trade-off.
        const uint fileAttributeDirectory = 0x10;
        const uint fileAttributeNormal = 0x80;
        var shinfo = new ShellIconNativeMethods.SHFILEINFO();
        IntPtr hImg = ShellIconNativeMethods.SHGetFileInfo(
            path,
            isExistingDirectory ? fileAttributeDirectory : fileAttributeNormal,
            ref shinfo,
            ShellIconNativeMethods.ShFileInfoSize,
            ShellIconNativeMethods.SHGFI_ICON |
            ShellIconNativeMethods.SHGFI_LARGEICON |
            ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES);

        if (hImg == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return EncodeIconHandleAsPng(shinfo.hIcon, rejectPaddedShortcutIcon: false);
        }
        finally
        {
            ShellIconNativeMethods.DestroyIcon(shinfo.hIcon);
        }
    }

    /// <summary>
    /// PNG bytes for a file TYPE's icon, resolved from the extension
    /// association alone — the file does not have to exist. Used by the
    /// New submenu, whose entries have no backing file yet.
    /// </summary>
    internal static byte[]? GetFileTypeIconPngBytes(
        string fileNameWithExtension)
    {
        const uint fileAttributeNormal = 0x80;
        var shinfo = new ShellIconNativeMethods.SHFILEINFO();
        IntPtr hImg = ShellIconNativeMethods.SHGetFileInfo(
            fileNameWithExtension,
            fileAttributeNormal,
            ref shinfo,
            ShellIconNativeMethods.ShFileInfoSize,
            ShellIconNativeMethods.SHGFI_ICON |
            ShellIconNativeMethods.SHGFI_LARGEICON |
            ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES);

        if (hImg == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return EncodeIconHandleAsPng(shinfo.hIcon, rejectPaddedShortcutIcon: false);
        }
        finally
        {
            ShellIconNativeMethods.DestroyIcon(shinfo.hIcon);
        }
    }

    private static byte[]? LoadIndexedIconBytes(
        IconSource iconSource,
        bool rejectPaddedShortcutIcon = false, int requestedSize = PreferredShellItemIconSize)
    {
        if (DeskBox.Platform.DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(iconSource.Path))
        {
            return null;
        }

        // Try ShellIconNativeMethods.SHDefExtractIcon first — it can extract 256×256 icons from exe/dll/ico resources.
        byte[]? hiResBytes = TryExtractHighResIndexedIcon(
            iconSource.Path,
            iconSource.IconIndex,
            requestedSize);
        if (hiResBytes is not null)
        {
            return hiResBytes;
        }

        if (requestedSize != 48)
        {
            hiResBytes = TryExtractHighResIndexedIcon(iconSource.Path, iconSource.IconIndex, 48);
            if (hiResBytes is not null) return hiResBytes;
        }

        // Final fallback: ShellIconNativeMethods.ExtractIconEx (32×32 large / 16×16 small)
        Span<IntPtr> largeIcons = stackalloc IntPtr[1];
        Span<IntPtr> smallIcons = stackalloc IntPtr[1];
        try
        {
            uint count = ShellIconNativeMethods.ExtractIconEx(
                iconSource.Path,
                iconSource.IconIndex,
                largeIcons,
                smallIcons,
                1);

            IntPtr iconHandle = largeIcons[0] != IntPtr.Zero
                ? largeIcons[0]
                : smallIcons[0];

            if (count == 0 || iconHandle == IntPtr.Zero)
            {
                return null;
            }

            return EncodeIconHandleAsPng(iconHandle, rejectPaddedShortcutIcon);
        }
        finally
        {
            if (largeIcons[0] != IntPtr.Zero)
            {
                ShellIconNativeMethods.DestroyIcon(largeIcons[0]);
            }

            if (smallIcons[0] != IntPtr.Zero && smallIcons[0] != largeIcons[0])
            {
                ShellIconNativeMethods.DestroyIcon(smallIcons[0]);
            }
        }
    }

    private static byte[]? TryExtractHighResIndexedIcon(
        string filePath, int iconIndex, int size)
    {
        if (!TryReadIndexedBitmap(filePath, iconIndex, size, out var original)) return null;
        using (original)
        {
            if (!IconPngEncoder.TryGetVisibleBounds(original, out int x, out int y, out int w, out int h))
                return null;
            if (IconBitmapQuality.IsLikelyPadded(original.Width, original.Height, w, h))
            {
                foreach (int frameSize in IconBitmapQuality.NativeFrameSizes)
                {
                    if (frameSize >= size || !TryReadIndexedBitmap(filePath, iconIndex, frameSize, out var frame)) continue;
                    using (frame)
                    {
                        if (frame.Width >= original.Width || frame.Height >= original.Height ||
                            !IconPngEncoder.TryGetVisibleBounds(frame, out _, out _, out int fw, out int fh) ||
                            !IconBitmapQuality.HasStableArtwork(w, h, fw, fh)) continue;
                        return IconBitmapQuality.HasExcessMargins(frame.Width, frame.Height, fw, fh)
                            ? IconPngEncoder.EncodeRegionAsPng(original, x, y, w, h)
                            : EncodeVisibleBitmapAsPng(frame);
                    }
                }
            }
            return EncodeVisibleBitmapAsPng(original);
        }
    }

    private static unsafe bool TryReadIndexedBitmap(
        string filePath, int iconIndex, int size, out IconPngEncoder.IconPixelBuffer bitmap)
    {
        bitmap = default;
        IntPtr icon = IntPtr.Zero;
        try
        {
            return ShellIconNativeMethods.SHDefExtractIcon(filePath, iconIndex, 0, out icon, null, (ushort)size) == 0 &&
                IconPngEncoder.TryExtractIconBitmap(icon, out bitmap);
        }
        finally
        {
            if (icon != IntPtr.Zero) ShellIconNativeMethods.DestroyIcon(icon);
        }
    }

    /// <summary>
    /// Menu-sized indexed icon as PNG bytes, extracted in-process
    /// (SHDefExtractIcon); safe to call from background threads. Used for
    /// Open With app entries, where the extraction starts when the menu is
    /// built so the icons are ready by the time the submenu opens on hover.
    /// </summary>
    internal static byte[]? GetIndexedIconPngBytes(
        string filePath,
        int iconIndex,
        int size) => TryExtractHighResIndexedIcon(filePath, iconIndex, size);

    // GetShellItemIconPngBytes removed (deep review R18, E-1 audit): zero
    // callers in src+tests — and its PIDL path was the one remaining form
    // that could bind third-party icon handlers in-process.
    internal static Task<BitmapImage?> CreateBitmapImageAsync(
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        byte[]? bytes,
        int decodePixelWidth = 0)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return Task.FromResult<BitmapImage?>(null);
        }

        // Transcode uncompressed 32bpp BMP/BMPv5 payloads to compact PNG off the
        // UI thread before handing the stream to WinUI: CBitmapImage copies and
        // retains the encoded source stream alongside the decoded surface.
        bytes = CompressBmpPayloadToPngIfPossible(bytes);

        if (dispatcher.HasThreadAccess)
        {
            return CreateBitmapImageOnUiThreadAsync(bytes, decodePixelWidth);
        }

        var tcs = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                tcs.SetResult(await CreateBitmapImageOnUiThreadAsync(bytes, decodePixelWidth));
            }
            catch (Exception ex)
            {
                App.Log($"[IconHelper] UI thread set source failed: {ex.Message}");
                tcs.SetResult(null);
            }
        }))
        {
            tcs.SetResult(null);
        }

        return tcs.Task;
    }

    private static async Task<BitmapImage?> CreateBitmapImageOnUiThreadAsync(byte[] bytes, int decodePixelWidth = 0)
    {
        var bmp = new BitmapImage();
        if (decodePixelWidth > 0)
        {
            bmp.DecodePixelType = DecodePixelType.Physical;
            bmp.DecodePixelWidth = decodePixelWidth;
        }

        using var winrtStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using var writer = new Windows.Storage.Streams.DataWriter(winrtStream);
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
        await writer.FlushAsync();
        winrtStream.Seek(0);
        await bmp.SetSourceAsync(winrtStream);
        return bmp;
    }

    internal static async Task<ResolvedIconSource> ResolveIconSourceWithCacheKeyAsync(
        string path,
        bool hideShortcutArrowOverlay)
    {
        string normalizedSourcePath = NormalizeSourcePath(path);
        bool isUrl = ShortcutHelper.IsInternetShortcutPath(normalizedSourcePath);
        ResolvedIconSource Fallback() => isUrl
            ? CreateInternetShortcutIconSource(normalizedSourcePath, hideShortcutArrowOverlay,
                "unknown", new(true, null), retryable: true)
            : CreateFallbackIconSource(normalizedSourcePath);

        if (IsRecentTimeout(s_iconSourceTimeouts, normalizedSourcePath))
        {
            return Fallback();
        }

        s_iconSourceTimeouts.TryRemove(normalizedSourcePath, out _);
        BoundedBackgroundWorkResult<ResolvedIconSource> result =
            await s_iconSourceScheduler.RunAsync(
                () =>
                {
                    if (isUrl)
                    {
                        var decision = EvaluateInternetShortcutLoadDecision(normalizedSourcePath, hideShortcutArrowOverlay);
                        return CreateInternetShortcutIconSource(normalizedSourcePath, hideShortcutArrowOverlay,
                            GetFileIconVersion(normalizedSourcePath), decision);
                    }

                    IconSource source = ResolveIconSource(normalizedSourcePath, hideShortcutArrowOverlay);
                    if (source.OnlineOnly || IsOnlineOnlyFile(source.ResourcePath ?? source.Path))
                        return new ResolvedIconSource(source with { OnlineOnly = true }, string.Empty);
                    return new ResolvedIconSource(
                        source,
                        BuildCacheKey(normalizedSourcePath, source));
                },
                IconSourceResolutionTimeout);

        if (result.Status == BoundedBackgroundWorkStatus.Completed &&
            result.Value is not null)
        {
            s_iconSourceTimeouts.TryRemove(normalizedSourcePath, out _);
            return result.Value;
        }

        if (result.Status == BoundedBackgroundWorkStatus.ExecutionTimedOut)
        {
            RecordTimeout(s_iconSourceTimeouts, normalizedSourcePath);
            App.Log(
                $"[IconHelper] Icon source resolution timed out " +
                $"timeoutMs={IconSourceResolutionTimeout.TotalMilliseconds:0} " +
                $"path={normalizedSourcePath}");
        }
        else if (result.Status == BoundedBackgroundWorkStatus.QueueTimedOut)
        {
            App.LogVerbose(
                $"[IconHelper] Icon source resolution queue timed out " +
                $"timeoutMs={IconSourceResolutionTimeout.TotalMilliseconds:0} " +
                $"path={normalizedSourcePath}");
        }
        else if (result.Exception is not null)
        {
            App.Log(
                $"[IconHelper] Icon source resolution failed " +
                $"path={normalizedSourcePath}: {result.Exception.Message}");
        }

        return Fallback();
    }

    private static ResolvedIconSource CreateInternetShortcutIconSource(
        string normalizedSourcePath, bool hideShortcutArrowOverlay,
        string sourceVersion, InternetShortcutLoadDecision decision, bool retryable = false)
    {
        // Resolve once on the bounded worker. The key and the eventual
        // extraction must refer to the same IconFile, index and version.
        var link = new IconSource(normalizedSourcePath, UsesShellItemIcon: true)
            { ResourcePath = decision.FallbackSource?.Path };
        if (decision.OnlineOnly || (link.ResourcePath is { } path && IsOnlineOnlyFile(path)))
            return new(link with { OnlineOnly = true }, string.Empty);
        string resource = decision.FallbackSource is { } source
            ? $"{source.Path}:{source.IconIndex}:{source.UsesExplicitIconIndex}:{GetFileIconVersion(source.Path)}"
            : "shell";
        string key = $"{BuildSourceCachePrefix(normalizedSourcePath)}{InternetShortcutIconStrategyVersion}:" +
            $"overlay={(hideShortcutArrowOverlay ? "hidden" : "shown")}:{sourceVersion}:{decision.UseShellProxyFirst}:{resource}";
        return new(link, key, retryable, decision);
    }

    internal readonly record struct InternetShortcutLoadDecision(
        bool UseShellProxyFirst,
        IconSource? FallbackSource,
        bool OnlineOnly = false);

    private static InternetShortcutLoadDecision EvaluateInternetShortcutLoadDecision(
        string normalizedSourcePath,
        bool hideShortcutArrowOverlay)
    {
        ShortcutInfo? shortcut = ShortcutHelper.ReadStoredMetadataForPreview(normalizedSourcePath, out bool onlineOnly);
        if (onlineOnly) return new(false, null, OnlineOnly: true);
        if (shortcut is null)
        {
            return new InternetShortcutLoadDecision(UseShellProxyFirst: true, FallbackSource: null);
        }

        var (iconFilePath, iconFileIndex) = SplitIconLocation(shortcut.IconLocation);
        string? iconLocation = NormalizeIconLocation(iconFilePath);
        int resolvedIconIndex = iconFileIndex ?? shortcut.IconIndex;
        if (!string.IsNullOrWhiteSpace(iconLocation) &&
            TryResolveRelativeIconLocation(normalizedSourcePath, iconLocation, out string relativeIcon))
        {
            iconLocation = relativeIcon;
        }

        bool hasDeclaredIconLocation = !string.IsNullOrWhiteSpace(iconLocation);
        bool declaredIconExists = hasDeclaredIconLocation && File.Exists(iconLocation);
        if (declaredIconExists)
        {
            IconSource directSource = new(
                iconLocation!,
                resolvedIconIndex,
                UsesExplicitIconIndex: true);

            // When shortcut arrows are hidden, extracting directly from the
            // verified .ico/.exe/.dll avoids spawning ThumbnailProxy, eliminates
            // url.dll batch contention, and avoids Shell item canvas padding on
            // 32/48 px Steam game icons inside a 96/256 px canvas. Also skip the
            // url.dll shell proxy for non-ASCII IconFile paths (FB#1347).
            return new InternetShortcutLoadDecision(
                UseShellProxyFirst: !hideShortcutArrowOverlay && !ContainsNonAscii(iconLocation!),
                FallbackSource: directSource);
        }

        bool isSteamShortcut = !string.IsNullOrWhiteSpace(shortcut.TargetPath) &&
            shortcut.TargetPath.StartsWith("steam://", StringComparison.OrdinalIgnoreCase);

        // Whenever a .url declares an IconFile that no longer exists on disk, or
        // is a steam:// game shortcut without an IconFile, Windows url.dll returns
        // S_OK with the generic url.dll,5 blue globe bitmap — poisoning the cache.
        // Resolve the real game/custom icon source before falling back to Shell.
        if (hasDeclaredIconLocation || isSteamShortcut)
        {
            IconSource resolved = ResolveIconSource(
                normalizedSourcePath,
                hideShortcutArrowOverlay: true);
            if (!ShortcutHelper.IsShortcutPath(resolved.Path))
            {
                return new InternetShortcutLoadDecision(
                    UseShellProxyFirst: false,
                    FallbackSource: resolved);
            }
        }

        return new InternetShortcutLoadDecision(UseShellProxyFirst: true, FallbackSource: null);
    }

    private static async Task<IconSource?>
        ResolveInternetShortcutFallbackSourceAsync(
            string normalizedSourcePath)
    {
        string timeoutKey = BuildInternetShortcutFallbackTimeoutKey(
            normalizedSourcePath);
        if (IsRecentTimeout(s_iconSourceTimeouts, timeoutKey))
        {
            return null;
        }

        s_iconSourceTimeouts.TryRemove(timeoutKey, out _);
        BoundedBackgroundWorkResult<IconSource> result =
            await s_iconSourceScheduler.RunAsync(
                () => ResolveIconSource(
                    normalizedSourcePath,
                    hideShortcutArrowOverlay: true),
                IconSourceResolutionTimeout);

        if (result.Status == BoundedBackgroundWorkStatus.Completed &&
            result.Value is not null)
        {
            s_iconSourceTimeouts.TryRemove(timeoutKey, out _);
            return result.Value;
        }

        if (result.Status == BoundedBackgroundWorkStatus.ExecutionTimedOut)
        {
            RecordTimeout(s_iconSourceTimeouts, timeoutKey);
            App.Log(
                $"[IconHelper] Internet shortcut fallback resolution timed out " +
                $"timeoutMs={IconSourceResolutionTimeout.TotalMilliseconds:0} " +
                $"path={normalizedSourcePath}");
        }
        else if (result.Status == BoundedBackgroundWorkStatus.QueueTimedOut)
        {
            App.LogVerbose(
                $"[IconHelper] Internet shortcut fallback queue timed out " +
                $"timeoutMs={IconSourceResolutionTimeout.TotalMilliseconds:0} " +
                $"path={normalizedSourcePath}");
        }
        else if (result.Exception is not null)
        {
            App.Log(
                $"[IconHelper] Internet shortcut fallback resolution failed " +
                $"path={normalizedSourcePath}: {result.Exception.Message}");
        }

        return null;
    }

    private static string BuildInternetShortcutFallbackTimeoutKey(
        string normalizedSourcePath) =>
        $"url-fallback:{normalizedSourcePath}";

    private static bool IsRecentTimeout(
        ConcurrentDictionary<string, long> timeouts,
        string key)
    {
        if (!timeouts.TryGetValue(key, out long lastTimeout))
        {
            return false;
        }

        if (Environment.TickCount64 - lastTimeout < IconSourceTimeoutRetryMs)
        {
            return true;
        }

        timeouts.TryRemove(key, out _);
        return false;
    }

    private static void RecordTimeout(
        ConcurrentDictionary<string, long> timeouts,
        string key)
    {
        if (timeouts.Count >= MaxIconSourceTimeoutEntries &&
            !timeouts.ContainsKey(key))
        {
            timeouts.Clear();
        }

        timeouts[key] = Environment.TickCount64;
    }

    private static ResolvedIconSource CreateFallbackIconSource(
        string normalizedSourcePath) =>
        new(
            new IconSource(
                normalizedSourcePath,
                UsesShellItemIcon: ShortcutHelper.IsShortcutPath(normalizedSourcePath)),
            $"{BuildSourceCachePrefix(normalizedSourcePath)}fallback:" +
            (ShortcutHelper.IsShortcutPath(normalizedSourcePath)
                ? "shell-item"
                : "direct"), Retryable: true);

    private static string NormalizeSourcePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static byte[]? EncodeIconHandleAsPng(
        IntPtr iconHandle,
        bool rejectPaddedShortcutIcon)
    {
        if (!IconPngEncoder.TryExtractIconBitmap(
                iconHandle,
                out IconPngEncoder.IconPixelBuffer bitmap))
        {
            return null;
        }

        using (bitmap)
        {
            return EncodeIconBitmapAsPng(bitmap, rejectPaddedShortcutIcon);
        }
    }

    private static byte[]? EncodeVisibleBitmapAsPng(IconPngEncoder.IconPixelBuffer bitmap)
    {
        if (!IconPngEncoder.HasVisiblePixels(bitmap))
        {
            return null;
        }

        return IconPngEncoder.EncodeRegionAsPng(
            bitmap,
            0,
            0,
            bitmap.Width,
            bitmap.Height);
    }

    private static byte[]? EncodeVisibleBitmapAsPng(
        IconPngEncoder.IconPixelBuffer bitmap,
        bool rejectPaddedShortcutIcon)
    {
        if (!IconPngEncoder.TryGetVisibleBounds(
                bitmap,
                out int minX,
                out int minY,
                out int visibleWidth,
                out int visibleHeight))
        {
            return null;
        }

        if (rejectPaddedShortcutIcon &&
            IconBitmapQuality.IsLikelyPadded(
                bitmap.Width,
                bitmap.Height,
                visibleWidth,
                visibleHeight))
        {
            return IconPngEncoder.EncodeRegionAsPng(
                bitmap,
                minX,
                minY,
                visibleWidth,
                visibleHeight);
        }

        return EncodeVisibleBitmapAsPng(bitmap);
    }

    private static byte[]? EncodeIconBitmapAsPng(
        IconPngEncoder.IconPixelBuffer bitmap,
        bool rejectPaddedShortcutIcon)
    {
        return rejectPaddedShortcutIcon
            ? EncodeVisibleBitmapAsPng(bitmap, rejectPaddedShortcutIcon: true)
            : EncodeVisibleBitmapAsPng(bitmap);
    }

    private static IconSource ResolveIconSource(string path, bool hideShortcutArrowOverlay)
    {
        if (!ShortcutHelper.IsShortcutPath(path))
        {
            return new IconSource(path);
        }

        var shortcut = ShortcutHelper.ReadStoredMetadataForPreview(path, out bool onlineOnly);
        if (onlineOnly) return new IconSource(path) { OnlineOnly = true };

        if (shortcut is null)
        {
            if (!hideShortcutArrowOverlay) return new IconSource(path);
            return new IconSource(path, UsesShellItemIcon: true);
        }

        // Parse icon location — may contain a comma-separated index (e.g. "steam.exe,0")
        var (iconFilePath, iconFileIndex) = SplitIconLocation(shortcut.IconLocation);
        string? iconLocation = NormalizeIconLocation(iconFilePath);
        int resolvedIconIndex = iconFileIndex ?? shortcut.IconIndex;

        if (!string.IsNullOrWhiteSpace(iconLocation) &&
            TryResolveRelativeIconLocation(
                path,
                iconLocation,
                out string resolvedRelativeIconLocation))
        {
            iconLocation = resolvedRelativeIconLocation;
        }

        if (!hideShortcutArrowOverlay)
        {
            string resource = !string.IsNullOrWhiteSpace(iconLocation) && Path.IsPathFullyQualified(iconLocation)
                ? iconLocation : shortcut.TargetPath;
            return new IconSource(path)
            {
                ResourcePath = ShortcutTargetProbe.Classify(resource) == ShortcutTargetKind.LocalFileSystem
                    ? resource : null
            };
        }

        if (!string.IsNullOrWhiteSpace(iconLocation) && File.Exists(iconLocation))
        {
            return new IconSource(iconLocation, resolvedIconIndex, UsesExplicitIconIndex: true);
        }

        // For Steam .url shortcuts whose literal IconFile is missing or stale,
        // resolve the actual game's .ico, installed executable, or librarycache
        // square artwork before falling back to generic steam.exe.
        if (!string.IsNullOrWhiteSpace(shortcut.TargetPath) &&
            shortcut.TargetPath.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))
        {
            SteamResolvedIcon? steamIcon = SteamShortcutIconResolver.TryResolve(
                shortcut.TargetPath,
                iconLocation);
            if (steamIcon is { Path.Length: > 0 })
            {
                return new IconSource(
                    steamIcon.Value.Path,
                    steamIcon.Value.IconIndex,
                    UsesExplicitIconIndex: steamIcon.Value.UsesExplicitIconIndex);
            }

            string? steamExe = TryFindSteamExecutable();
            if (steamExe is not null && File.Exists(steamExe))
            {
                return new IconSource(steamExe, 0, UsesExplicitIconIndex: true);
            }
        }

        // If the icon location references an .exe/.dll/.ico that doesn't exist,
        // but we have the original iconLocation string, try finding the file
        // by searching common locations (e.g., strip path and search PATH).
        if (!string.IsNullOrWhiteSpace(iconLocation))
        {
            string? foundPath = TryFindExecutableInPath(iconLocation);
            if (foundPath is not null)
            {
                return new IconSource(foundPath, resolvedIconIndex, UsesExplicitIconIndex: true);
            }
        }

        if (!string.IsNullOrWhiteSpace(shortcut.TargetPath) &&
            (File.Exists(shortcut.TargetPath) || Directory.Exists(shortcut.TargetPath)))
        {
            return new IconSource(shortcut.TargetPath);
        }

        if (ShortcutHelper.IsShellLinkPath(path) &&
            ShellLinkVtableInterop.TryReadExpandedShortcutPaths(
                path,
                out string? expandedIconLocation,
                out int expandedIconIndex,
                out string? longTargetPath))
        {
            if (!string.IsNullOrWhiteSpace(expandedIconLocation))
            {
                var (expandedIconFile, inlineIndex) = SplitIconLocation(expandedIconLocation);
                string? normalizedExpandedIcon = NormalizeIconLocation(expandedIconFile);
                int effectiveIconIndex = inlineIndex ?? expandedIconIndex;
                if (!string.IsNullOrWhiteSpace(normalizedExpandedIcon) &&
                    TryResolveRelativeIconLocation(
                        path,
                        normalizedExpandedIcon,
                        out string resolvedExpandedRelative))
                {
                    normalizedExpandedIcon = resolvedExpandedRelative;
                }

                if (!string.IsNullOrWhiteSpace(normalizedExpandedIcon) &&
                    File.Exists(normalizedExpandedIcon))
                {
                    return new IconSource(
                        normalizedExpandedIcon,
                        effectiveIconIndex,
                        UsesExplicitIconIndex: true);
                }
            }

            if (!string.IsNullOrWhiteSpace(longTargetPath) &&
                (File.Exists(longTargetPath) || Directory.Exists(longTargetPath)))
            {
                return new IconSource(longTargetPath);
            }
        }

        return new IconSource(path, UsesShellItemIcon: true);
    }

    internal static bool TryResolveRelativeIconLocation(
        string shortcutPath,
        string iconLocation,
        out string resolvedIconLocation)
    {
        resolvedIconLocation = string.Empty;
        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            string.IsNullOrWhiteSpace(iconLocation) ||
            Path.IsPathRooted(iconLocation) ||
            iconLocation.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string? shortcutDirectory = Path.GetDirectoryName(shortcutPath);
            if (string.IsNullOrWhiteSpace(shortcutDirectory))
            {
                return false;
            }

            string candidate = Path.GetFullPath(
                Path.Combine(shortcutDirectory, iconLocation));
            if (!File.Exists(candidate))
            {
                return false;
            }

            resolvedIconLocation = candidate;
            return true;
        }
        catch (Exception ex) when (
            ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Splits an icon location string into (path, index).
    /// Handles formats like "C:\\path\\to\\file.exe,0" or "file.exe,-5".
    /// </summary>
    internal static (string Path, int? Index) SplitIconLocation(
        string? iconLocation)
    {
        if (string.IsNullOrWhiteSpace(iconLocation))
        {
            return (string.Empty, null);
        }

        string trimmed = iconLocation.Trim();
        int lastComma = trimmed.LastIndexOf(',');
        if (lastComma <= 0 || lastComma == trimmed.Length - 1)
        {
            return (trimmed.Trim('"'), null);
        }

        string indexPart = trimmed[(lastComma + 1)..].Trim();
        if (int.TryParse(indexPart, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int index))
        {
            return (trimmed[..lastComma].Trim().Trim('"'), index);
        }

        return (trimmed.Trim('"'), null);
    }

    private static string? TryFindSteamExecutable()
    {
        try
        {
            // Check HKCU\Software\Valve\Steam\SteamPath
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string steamPath)
            {
                string exePath = Path.Combine(steamPath, "steam.exe");
                if (File.Exists(exePath))
                {
                    return exePath;
                }
            }

            // Check HKLM\SOFTWARE\WOW6432Node\Valve\Steam\InstallPath
            using var key2 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (key2?.GetValue("InstallPath") is string installPath)
            {
                string exePath = Path.Combine(installPath, "steam.exe");
                if (File.Exists(exePath))
                {
                    return exePath;
                }
            }
        }
        catch
        {
            // Ignore registry access errors
        }

        // Try common install locations
        string[] commonPaths =
        {
            @"C:\Program Files (x86)\Steam\steam.exe",
            @"C:\Program Files\Steam\steam.exe",
        };

        foreach (string p in commonPaths)
        {
            if (File.Exists(p))
            {
                return p;
            }
        }

        return null;
    }

    private static string? TryFindExecutableInPath(string filePath)
    {
        try
        {
            // If the path is just a filename (no directory), search system PATH
            if (!Path.IsPathRooted(filePath) && filePath.IndexOf(Path.DirectorySeparatorChar) < 0)
            {
                string? fullPath = FindInPath(filePath);
                if (fullPath is not null)
                {
                    return fullPath;
                }
            }

            // Try common Program Files locations
            string fileName = Path.GetFileName(filePath);
            string[] searchDirs =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            };

            foreach (string dir in searchDirs)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // Ignore errors
        }

        return null;
    }

    private static string? FindInPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore invalid path entries
            }
        }

        return null;
    }

    private static string? NormalizeIconLocation(string? iconLocation)
    {
        if (string.IsNullOrWhiteSpace(iconLocation))
        {
            return null;
        }

        // Strip any trailing comma-separated icon index (e.g. "steam.exe,0" → "steam.exe")
        string trimmed = iconLocation.Trim().Trim('"');
        int lastComma = trimmed.LastIndexOf(',');
        if (lastComma > 0 && lastComma < trimmed.Length - 1)
        {
            string afterComma = trimmed[(lastComma + 1)..];
            if (int.TryParse(afterComma, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                trimmed = trimmed[..lastComma];
            }
        }

        string expanded = Environment.ExpandEnvironmentVariables(trimmed);
        if (string.IsNullOrWhiteSpace(expanded))
        {
            return null;
        }

        return !expanded.Contains("://", StringComparison.Ordinal)
            ? expanded.Replace('/', '\\')
            : expanded;
    }

    private static string BuildCacheKey(string sourcePath, IconSource iconSource)
    {
        string sourceCachePrefix = BuildSourceCachePrefix(sourcePath);
        string resolvedPath = iconSource.Path;
        if (Directory.Exists(resolvedPath))
        {
            return $"{sourceCachePrefix}dir:{resolvedPath}:{GetDirectoryIconVersion(resolvedPath)}";
        }

        string extension = Path.GetExtension(resolvedPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            return $"{sourceCachePrefix}path:{resolvedPath}";
        }

        if (IsPerFileIconExtension(extension) || ShortcutHelper.IsShortcutPath(sourcePath))
        {
            string targetVersion = GetFileIconVersion(resolvedPath);
            string sourceVersion = !ShortcutHelper.IsShortcutPath(sourcePath)
                ? "source"
                : string.Equals(sourcePath, resolvedPath, StringComparison.OrdinalIgnoreCase)
                    ? targetVersion : GetFileIconVersion(sourcePath);
            if (iconSource.ResourcePath is { } artwork)
                sourceVersion += $":overlay-resource={artwork}:{GetFileIconVersion(artwork)}";
            return $"{sourceCachePrefix}path:{resolvedPath}:{iconSource.IconIndex}:{iconSource.UsesExplicitIconIndex}:{iconSource.UsesShellItemIcon}:{targetVersion}:{sourceVersion}";
        }

        // Warm lookup uses the same per-file exclusion list.
        return $"ext:{extension}";
    }

    private static string BuildSourceCachePrefix(string normalizedSourcePath) =>
        $"source:{normalizedSourcePath}|";

    private static string GetDirectoryIconVersion(string directoryPath)
    {
        try
        {
            string desktopIniPath = Path.Combine(directoryPath, "desktop.ini");
            long directoryTicks = Directory.GetLastWriteTimeUtc(directoryPath).Ticks;
            long desktopIniTicks = File.Exists(desktopIniPath)
                ? File.GetLastWriteTimeUtc(desktopIniPath).Ticks
                : 0;
            return $"{directoryTicks:x}:{desktopIniTicks:x}";
        }
        catch
        {
            return "unknown";
        }
    }

    internal static string GetFileIconVersion(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return "missing";
            }

            return FileArtworkVersion.Read(new FileInfo(filePath)).CacheKey;
        }
        catch
        {
            return "unknown";
        }
    }

    internal static long EstimateDecodedBitmapBytes(
        int decodePixelWidth,
        int encodedPayloadBytes = 0)
    {
        int width = decodePixelWidth <= 0 ? 256 : decodePixelWidth;
        long decodedSurfaceBytes = (long)width * width * 4;
        long retainedEncodedBytes = encodedPayloadBytes > 0
            ? encodedPayloadBytes
            : Math.Max(4096L, decodedSurfaceBytes / 8);
        return decodedSurfaceBytes + retainedEncodedBytes;
    }

    private static void UpdateDecodedBitmapEstimatedBytes(
        string cacheKey,
        int decodePixelWidth,
        int encodedPayloadBytes)
    {
        long updatedEstimate = EstimateDecodedBitmapBytes(
            decodePixelWidth,
            encodedPayloadBytes);
        lock (s_bitmapCacheLock)
        {
            if (!s_bitmapImageCache.ContainsKey(cacheKey) ||
                !s_bitmapEstimatedBytes.TryGetValue(cacheKey, out long previousEstimate))
            {
                return;
            }

            s_bitmapEstimatedBytes[cacheKey] = updatedEstimate;
            s_totalBitmapEstimatedBytes += updatedEstimate - previousEstimate;
            UpdateDecodedBitmapDiagnostics();
        }
    }

    internal static void IndexIconBytesScopeKey(
        string cacheScope,
        string iconBytesCacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheScope) ||
            string.IsNullOrWhiteSpace(iconBytesCacheKey))
        {
            return;
        }

        string normalizedScope = cacheScope.Trim();
        lock (s_bitmapCacheLock)
        {
            if (!s_iconByteKeysByScope.TryGetValue(normalizedScope, out HashSet<string>? keys))
            {
                keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                s_iconByteKeysByScope[normalizedScope] = keys;
            }

            keys.Add(iconBytesCacheKey);

            if (!s_scopesByIconByteKey.TryGetValue(iconBytesCacheKey, out HashSet<string>? scopes))
            {
                scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                s_scopesByIconByteKey[iconBytesCacheKey] = scopes;
            }

            scopes.Add(normalizedScope);
        }
    }

    private static void UnindexIconByteKeyAllScopes(string iconBytesCacheKey)
    {
        lock (s_bitmapCacheLock)
        {
            if (!s_scopesByIconByteKey.Remove(iconBytesCacheKey, out HashSet<string>? scopes))
            {
                return;
            }

            foreach (string scope in scopes)
            {
                if (s_iconByteKeysByScope.TryGetValue(scope, out HashSet<string>? keys))
                {
                    keys.Remove(iconBytesCacheKey);
                    if (keys.Count == 0)
                    {
                        s_iconByteKeysByScope.Remove(scope);
                    }
                }
            }
        }
    }

    private static void TrackDecodedBitmap(string cacheKey, long estimatedBytes)
    {
        lock (s_bitmapCacheLock)
        {
            if (!s_bitmapImageCache.ContainsKey(cacheKey))
            {
                return;
            }

            s_bitmapLastAccess[cacheKey] = Stopwatch.GetTimestamp();
            if (s_bitmapLruNodes.TryGetValue(cacheKey, out var existingNode))
            {
                s_bitmapLru.Remove(existingNode);
                s_bitmapLru.AddFirst(existingNode);
            }
            else
            {
                var node = s_bitmapLru.AddFirst(cacheKey);
                s_bitmapLruNodes[cacheKey] = node;
                IndexBitmapScopeKey(cacheKey);
                s_bitmapEstimatedBytes[cacheKey] = estimatedBytes;
                s_totalBitmapEstimatedBytes += estimatedBytes;
            }

            while (s_bitmapImageCache.Count > MaxDecodedBitmapCacheEntries ||
                   s_totalBitmapEstimatedBytes > MaxDecodedBitmapCacheBytes)
            {
                LinkedListNode<string>? oldestNode =
                    FindOldestEvictableDecodedBitmapNode(
                        coldOnly: false,
                        nowTimestamp: 0);
                if (oldestNode is null)
                {
                    break;
                }

                RemoveDecodedBitmapCore(oldestNode.Value);
            }

            UpdateDecodedBitmapDiagnostics();
        }
    }

    private static void RemoveDecodedBitmap(string cacheKey)
    {
        lock (s_bitmapCacheLock)
        {
            RemoveDecodedBitmapCore(cacheKey);
            UpdateDecodedBitmapDiagnostics();
        }
    }

    private static void RemoveDecodedBitmapCore(string cacheKey)
    {
        s_bitmapImageCache.TryRemove(cacheKey, out _);
        UnindexBitmapScopeKey(cacheKey);
        if (s_bitmapLruNodes.Remove(cacheKey, out var node))
        {
            s_bitmapLru.Remove(node);
        }

        s_bitmapLastAccess.Remove(cacheKey);
        if (s_bitmapEstimatedBytes.Remove(cacheKey, out long removedBytes))
        {
            s_totalBitmapEstimatedBytes -= removedBytes;
        }
    }

    private static void IndexBitmapScopeKey(string cacheKey)
    {
        if (!TryExtractBitmapScope(cacheKey, out string scope))
        {
            return;
        }

        if (!s_bitmapKeysByScope.TryGetValue(scope, out HashSet<string>? keys))
        {
            keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            s_bitmapKeysByScope[scope] = keys;
        }

        keys.Add(cacheKey);
    }

    private static void UnindexBitmapScopeKey(string cacheKey)
    {
        if (!TryExtractBitmapScope(cacheKey, out string scope) ||
            !s_bitmapKeysByScope.TryGetValue(scope, out HashSet<string>? keys))
        {
            return;
        }

        keys.Remove(cacheKey);
        if (keys.Count == 0)
        {
            s_bitmapKeysByScope.Remove(scope);
        }
    }

    private static bool TryExtractBitmapScope(string cacheKey, out string scope)
    {
        int pipeIndex = cacheKey.IndexOf('|');
        if (pipeIndex > 0)
        {
            scope = cacheKey[..pipeIndex];
            return true;
        }

        scope = string.Empty;
        return false;
    }

    private static void IndexThumbnailScopeKey(string cacheKey)
    {
        if (!TryExtractThumbnailScope(cacheKey, out string scope))
        {
            return;
        }

        if (!s_thumbKeysByScope.TryGetValue(scope, out HashSet<string>? keys))
        {
            keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            s_thumbKeysByScope[scope] = keys;
        }

        keys.Add(cacheKey);
    }

    private static void UnindexThumbnailScopeKey(string cacheKey)
    {
        if (!TryExtractThumbnailScope(cacheKey, out string scope) ||
            !s_thumbKeysByScope.TryGetValue(scope, out HashSet<string>? keys))
        {
            return;
        }

        keys.Remove(cacheKey);
        if (keys.Count == 0)
        {
            s_thumbKeysByScope.Remove(scope);
        }
    }

    private static bool TryExtractThumbnailScope(string cacheKey, out string scope)
    {
        int prefixLength = 0;
        if (cacheKey.StartsWith("thumb:", StringComparison.OrdinalIgnoreCase))
        {
            prefixLength = 6;
        }
        else if (cacheKey.StartsWith("shell-thumb:", StringComparison.OrdinalIgnoreCase))
        {
            prefixLength = 12;
        }

        if (prefixLength > 0)
        {
            int pipeIndex = cacheKey.IndexOf('|', prefixLength);
            if (pipeIndex > prefixLength)
            {
                scope = cacheKey[prefixLength..pipeIndex];
                return true;
            }
        }

        scope = string.Empty;
        return false;
    }

    internal static void IndexThumbnailTaskForTest(
        string cacheKey,
        Task<BitmapImage?> task,
        long estimatedBytes = 1024)
    {
        static async Task<ThumbnailResult> WrapAsync(Task<BitmapImage?> image) => new(await image);
        lock (s_thumbLock)
        {
            RemoveThumbnailCacheEntry(cacheKey);
            s_thumbCache[cacheKey] = new(string.Empty, WrapAsync(task));
            IndexThumbnailScopeKey(cacheKey);
            s_thumbEstimatedBytes[cacheKey] = estimatedBytes;
            s_totalThumbnailEstimatedBytes += estimatedBytes;
            TouchThumbnailLruLocked(cacheKey);
            s_thumbLastAccess[cacheKey] = Stopwatch.GetTimestamp();
        }
    }

    internal static bool HasThumbnailCacheEntryForTest(string cacheKey)
    {
        lock (s_thumbLock)
        {
            return s_thumbCache.ContainsKey(cacheKey);
        }
    }

    private static void UpdateDecodedBitmapDiagnostics()
    {
        PerformanceLogger.DecodedBitmapCacheCount = s_bitmapImageCache.Count;
        PerformanceLogger.DecodedBitmapEstimatedBytes = Math.Max(0, s_totalBitmapEstimatedBytes);
        NotifyWarmBudgetExceededIfNeeded();
    }

    private static LinkedListNode<string>? FindOldestEvictableDecodedBitmapNode(
        bool coldOnly,
        long nowTimestamp,
        TimeSpan? minimumAge = null)
    {
        for (LinkedListNode<string>? node = s_bitmapLru.Last;
             node is not null;
             node = node.Previous)
        {
            if (!s_bitmapImageCache.TryGetValue(
                    node.Value,
                    out var task))
            {
                return node;
            }

            if (!task.IsCompleted)
            {
                continue;
            }

            if (coldOnly &&
                (!s_bitmapLastAccess.TryGetValue(node.Value, out long lastAccess) ||
                 !IsCacheEntryCold(lastAccess, nowTimestamp, minimumAge)))
            {
                continue;
            }

            return node;
        }

        return null;
    }

    private static void EvictIconCachesIfNeeded()
    {
        long cachedBytes = GetIconByteCacheSize();
        if (s_iconBytesCache.Count > MaxIconCacheEntries ||
            cachedBytes > MaxIconCacheBytes)
        {
            TrimIconByteCacheTo(
                Math.Max(1, MaxIconCacheEntries / 2),
                Math.Max(1, MaxIconCacheBytes / 2));
        }

        PerformanceLogger.IconCacheCount = s_iconBytesCache.Count;
        NotifyWarmBudgetExceededIfNeeded();
    }

    private static void TrimIconByteCacheTo(
        int targetCount,
        long targetBytes,
        bool coldOnly = false,
        long nowTimestamp = 0,
        TimeSpan? minimumAge = null)
    {
        if (!coldOnly && targetCount <= 0 && targetBytes <= 0)
        {
            lock (s_iconBytesMutationLock)
            {
                s_iconBytesCache.Clear();
                s_totalIconCacheBytes = 0;
            }

            s_iconBytesLastAccess.Clear();
            lock (s_bitmapCacheLock)
            {
                s_iconByteKeysByScope.Clear();
                s_scopesByIconByteKey.Clear();
            }

            PerformanceLogger.IconCacheCount = 0;
            return;
        }

        long cachedBytes = GetIconByteCacheSize();
        var candidates = s_iconBytesCache
            .Select(entry => (
                Key: entry.Key,
                Bytes: entry.Value,
                LastAccess: s_iconBytesLastAccess.TryGetValue(
                    entry.Key,
                    out long lastAccess)
                        ? lastAccess
                        : 0))
            .OrderBy(entry => entry.LastAccess)
            .ToList();
        foreach (var candidate in candidates)
        {
            if (s_iconBytesCache.Count <= targetCount &&
                cachedBytes <= targetBytes)
            {
                break;
            }

            if (coldOnly &&
                (candidate.LastAccess == 0 ||
                 !IsCacheEntryCold(candidate.LastAccess, nowTimestamp, minimumAge)))
            {
                continue;
            }

            if (RemoveCachedIconBytes(candidate.Key, out byte[]? removedBytes))
            {
                cachedBytes -= removedBytes?.LongLength ?? 0;
            }
        }

        PerformanceLogger.IconCacheCount = s_iconBytesCache.Count;
    }

    private static long GetIconByteCacheSize() =>
        Math.Max(0, Volatile.Read(ref s_totalIconCacheBytes));

    private static bool TryGetCachedIconBytes(
        string cacheKey,
        out byte[]? bytes)
    {
        if (!s_iconBytesCache.TryGetValue(cacheKey, out bytes))
        {
            return false;
        }

        s_iconBytesLastAccess[cacheKey] = Stopwatch.GetTimestamp();
        return true;
    }

    private static void TouchCachedIconBytes(string cacheKey)
    {
        if (s_iconBytesCache.ContainsKey(cacheKey))
        {
            s_iconBytesLastAccess[cacheKey] = Stopwatch.GetTimestamp();
        }
    }

    internal static void StoreCachedIconBytes(string cacheKey, byte[] bytes)
    {
        bytes = CompressBmpPayloadToPngIfPossible(bytes);

        // If a non-BMP or uncompressible payload still reaches the Large Object
        // Heap (>= 85,000 bytes), skip pinning per-path LOH byte arrays in
        // s_iconBytesCache while keeping compact shared "ext:" icons.
        if (bytes.Length >= MaxNonSharedIconBytePayloadLength &&
            !cacheKey.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
        {
            UnindexIconByteKeyAllScopes(cacheKey);
            return;
        }

        lock (s_iconBytesMutationLock)
        {
            long prevLen = s_iconBytesCache.TryGetValue(cacheKey, out byte[]? existing)
                ? (existing?.LongLength ?? 0)
                : 0;
            s_iconBytesCache[cacheKey] = bytes;
            s_totalIconCacheBytes += bytes.LongLength - prevLen;
        }

        s_iconBytesLastAccess[cacheKey] = Stopwatch.GetTimestamp();
    }

    private static bool RemoveCachedIconBytes(
        string cacheKey,
        out byte[]? bytes)
    {
        bool removed;
        lock (s_iconBytesMutationLock)
        {
            removed = s_iconBytesCache.TryRemove(cacheKey, out bytes);
            if (removed)
            {
                s_totalIconCacheBytes -= bytes?.LongLength ?? 0;
            }
        }

        s_iconBytesLastAccess.TryRemove(cacheKey, out _);
        UnindexIconByteKeyAllScopes(cacheKey);
        return removed;
    }

    private static bool IsCacheEntryCold(
        long lastAccessTimestamp,
        long nowTimestamp,
        TimeSpan? minimumAge = null)
    {
        return lastAccessTimestamp > 0 &&
               nowTimestamp >= lastAccessTimestamp &&
               Stopwatch.GetElapsedTime(lastAccessTimestamp, nowTimestamp) >=
                   (minimumAge ?? IdleCacheMinimumAge);
    }

    private static int ScaleCacheEntryLimit(int baseline)
    {
        int percent = Volatile.Read(ref s_cacheBudgetPercent);
        return Math.Max(1, baseline * percent / BalancedCacheBudgetPercent);
    }

    private static long ScaleCacheByteLimit(long baseline)
    {
        int percent = Volatile.Read(ref s_cacheBudgetPercent);
        return Math.Max(1, baseline * percent / BalancedCacheBudgetPercent);
    }
}
