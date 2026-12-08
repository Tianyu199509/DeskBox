using System.Diagnostics;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Helpers;

public static partial class IconHelper
{
    internal enum IconLoadStatus { Ready, NoImage, RetryLater, ProxyUnavailable }

    internal readonly record struct ResolvedWidgetIconResult(
        BitmapImage? Icon,
        bool IsSharedTypeIcon,
        string ResolvedPath = "",
        IconLoadStatus Status = IconLoadStatus.Ready)
    {
        internal bool Retryable => Status is IconLoadStatus.RetryLater or IconLoadStatus.ProxyUnavailable;
    }

    internal static bool IsSharedExtensionIconCandidate(
        string? path,
        bool isFolder,
        bool showImageFilesAsIcons)
    {
        if (isFolder || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string extension = Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
            ShortcutHelper.IsShortcutPath(path) ||
            ShortcutHelper.IsInternetShortcutPath(path))
        {
            return false;
        }

        if (!showImageFilesAsIcons && IsMediaFile(path))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Non-blocking, pure in-memory lookup for warm thumbnails and shared
    /// file-type icons. Never performs disk I/O, registry queries, or COM work,
    /// making it safe to run synchronously on the UI thread prior to first frame.
    /// </summary>
    internal static bool TryGetWarmIcon(
        string? path,
        bool isFolder,
        FileThumbnailStamp? knownStamp,
        bool hideShortcutArrowOverlay,
        bool showImageFilesAsIcons,
        int decodePixelWidth,
        out BitmapImage? icon,
        out bool isFinal,
        out bool isSharedTypeIcon,
        string cacheScope = SharedCacheScope)
    {
        _ = hideShortcutArrowOverlay;
        icon = null;
        isFinal = false;
        isSharedTypeIcon = false;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalizedCacheScope = string.IsNullOrWhiteSpace(cacheScope)
            ? SharedCacheScope
            : cacheScope.Trim();

        if (!isFolder && !showImageFilesAsIcons)
        {
            bool isMedia = IsMediaFile(path);
            if (knownStamp is { IsValid: true } stamp)
            {
                int thumbDecodeWidth = decodePixelWidth <= 0
                    ? 96
                    : Math.Clamp(decodePixelWidth, 24, 256);
                string prefix = isMedia ? "thumb" : "shell-thumb";
                string thumbKey =
                    $"{prefix}:{normalizedCacheScope}|{path}:{stamp.FileSize:x}:{stamp.LastWriteTimeUtcTicks:x}:decode={thumbDecodeWidth}";
                lock (s_thumbLock)
                {
                    if (s_thumbCache.TryGetValue(thumbKey, out Task<BitmapImage?>? thumbTask) &&
                        thumbTask.IsCompletedSuccessfully &&
                        thumbTask.Result is { } cachedThumb)
                    {
                        TouchThumbnailLruLocked(thumbKey);
                        s_thumbLastAccess[thumbKey] = Stopwatch.GetTimestamp();
                        icon = cachedThumb;
                        isFinal = true;
                        isSharedTypeIcon = false;
                        return true;
                    }
                }
            }

            if (isMedia)
            {
                return false;
            }
        }

        if (!IsSharedExtensionIconCandidate(path, isFolder, showImageFilesAsIcons))
        {
            return false;
        }

        int normalizedDecodePixelWidth = Math.Clamp(decodePixelWidth, 0, 256);
        string extension = Path.GetExtension(path);
        string bitmapCacheKey =
            $"{normalizedCacheScope}|ext:{extension}:decode={normalizedDecodePixelWidth}";
        if (!s_bitmapImageCache.TryGetValue(bitmapCacheKey, out var bitmapTask) ||
            !bitmapTask.IsCompletedSuccessfully ||
            bitmapTask.Result is not { Retryable: false, Icon: { } sharedBitmap })
        {
            return false;
        }

        TrackDecodedBitmap(
            bitmapCacheKey,
            EstimateDecodedBitmapBytes(normalizedDecodePixelWidth));

        icon = sharedBitmap;
        isSharedTypeIcon = true;
        isFinal = IsSharedExtensionWarmIconFinal(
            path,
            knownStamp,
            showImageFilesAsIcons);
        return true;
    }

    internal static bool IsSharedExtensionWarmIconFinal(
        string path,
        FileThumbnailStamp? knownStamp,
        bool showImageFilesAsIcons,
        ShellNoThumbnailLedger? ledgerOverride = null,
        bool? registeredThumbnailProviderOverride = null)
    {
        if (showImageFilesAsIcons)
        {
            return true;
        }

        ShellNoThumbnailLedger ledger = ledgerOverride ?? ShellNoThumbnailLedger.Current;
        if (registeredThumbnailProviderOverride is bool overrideHasProvider)
        {
            return !overrideHasProvider ||
                   ledger.HasKnownNoThumbnail(path, knownStamp, allowDiskProbe: false);
        }

        if (ShellThumbnailProxy.TryGetCachedRegisteredThumbnailProvider(
                path,
                out bool hasRegisteredProvider))
        {
            return !hasRegisteredProvider ||
                   ledger.HasKnownNoThumbnail(path, knownStamp, allowDiskProbe: false);
        }

        return ledger.HasKnownNoThumbnail(path, knownStamp, allowDiskProbe: false);
    }

    public static bool IsImageFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tiff" or ".tif" or ".heic" or ".heif";
    }

    internal static bool IsSolutionFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string extension = Path.GetExtension(path);
        return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsVideoFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".mp4" or ".m4v" or ".mov" or ".avi" or ".mkv" or ".wmv" or ".webm"
            or ".mpeg" or ".mpg" or ".mpe" or ".3gp" or ".3g2" or ".mts" or ".m2ts"
            or ".ts" or ".vob" or ".flv" or ".ogv";
    }

    public static bool IsMediaFile(string path)
    {
        return IsImageFile(path) || IsVideoFile(path);
    }

    internal static byte[]? GetCachedIconBytesForTest(string cacheKey) =>
        s_iconBytesCache.TryGetValue(cacheKey, out byte[]? bytes) ? bytes : null;

    internal static bool HasCachedIconBytesForTest(string cacheKey) =>
        s_iconBytesCache.ContainsKey(cacheKey);

    internal static void RemoveCachedIconBytesForTest(string cacheKey) =>
        RemoveCachedIconBytes(cacheKey, out _);

    private const long WarmBudgetSignalMinIntervalMs = 5_000;
    private static long s_lastWarmBudgetSignalTick64;

    internal static event Action? WarmBudgetExceeded;

    internal static void NotifyWarmBudgetExceededIfNeeded()
    {
        bool aboveWarmTarget =
            s_thumbCache.Count > Math.Max(1, MaxThumbnailCacheEntries / 2) ||
            Volatile.Read(ref s_totalThumbnailEstimatedBytes) > Math.Max(1, MaxThumbnailCacheBytes / 2) ||
            s_bitmapImageCache.Count > Math.Max(1, MaxDecodedBitmapCacheEntries / 2) ||
            Volatile.Read(ref s_totalBitmapEstimatedBytes) > Math.Max(1, MaxDecodedBitmapCacheBytes / 2) ||
            s_iconBytesCache.Count > Math.Max(1, MaxIconCacheEntries / 2) ||
            Volatile.Read(ref s_totalIconCacheBytes) > Math.Max(1, MaxIconCacheBytes / 2);
        if (!aboveWarmTarget || WarmBudgetExceeded is not { } handlers)
        {
            return;
        }

        long now = Environment.TickCount64;
        long previous = Volatile.Read(ref s_lastWarmBudgetSignalTick64);
        if (previous > 0 && now - previous < WarmBudgetSignalMinIntervalMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref s_lastWarmBudgetSignalTick64, now, previous) != previous)
        {
            return;
        }

        try
        {
            handlers();
        }
        catch
        {
        }
    }

    /// <summary>
    /// Returns the shortest remaining delay until warm or in-flight entries holding
    /// any icon/thumbnail cache above its half-capacity target become eligible for
    /// cold eviction, or <c>null</c> when all caches are already within warm targets.
    /// </summary>
    internal static TimeSpan? GetPendingWarmExcessDelay(TimeSpan minimumAge)
    {
        minimumAge = minimumAge <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : minimumAge;
        long nowTimestamp = Stopwatch.GetTimestamp();
        TimeSpan? shortest = null;

        void Consider(TimeSpan candidate)
        {
            TimeSpan clamped = candidate < TimeSpan.FromSeconds(5)
                ? TimeSpan.FromSeconds(5)
                : candidate > minimumAge
                    ? minimumAge
                    : candidate;
            if (shortest is null || clamped < shortest.Value)
            {
                shortest = clamped;
            }
        }

        lock (s_thumbLock)
        {
            if (s_thumbCache.Count > Math.Max(1, MaxThumbnailCacheEntries / 2) ||
                s_totalThumbnailEstimatedBytes > Math.Max(1, MaxThumbnailCacheBytes / 2))
            {
                bool inspected = false;
                for (LinkedListNode<string>? node = s_thumbLru.Last; node is not null; node = node.Previous)
                {
                    if (!s_thumbCache.TryGetValue(node.Value, out Task<BitmapImage?>? task))
                    {
                        continue;
                    }

                    inspected = true;
                    if (!task.IsCompleted)
                    {
                        Consider(TimeSpan.FromSeconds(15));
                    }
                    else if (s_thumbLastAccess.TryGetValue(node.Value, out long lastTs))
                    {
                        TimeSpan age = Stopwatch.GetElapsedTime(lastTs, nowTimestamp);
                        if (age < minimumAge)
                        {
                            Consider(minimumAge - age + TimeSpan.FromSeconds(1));
                        }
                    }

                    break;
                }

                if (!inspected)
                {
                    Consider(minimumAge);
                }
            }
        }

        lock (s_bitmapCacheLock)
        {
            if (s_bitmapImageCache.Count > Math.Max(1, MaxDecodedBitmapCacheEntries / 2) ||
                s_totalBitmapEstimatedBytes > Math.Max(1, MaxDecodedBitmapCacheBytes / 2))
            {
                bool inspected = false;
                for (LinkedListNode<string>? node = s_bitmapLru.Last; node is not null; node = node.Previous)
                {
                    if (!s_bitmapImageCache.TryGetValue(node.Value, out var task))
                    {
                        continue;
                    }

                    inspected = true;
                    if (!task.IsCompleted)
                    {
                        Consider(TimeSpan.FromSeconds(15));
                    }
                    else if (s_bitmapLastAccess.TryGetValue(node.Value, out long lastTs))
                    {
                        TimeSpan age = Stopwatch.GetElapsedTime(lastTs, nowTimestamp);
                        if (age < minimumAge)
                        {
                            Consider(minimumAge - age + TimeSpan.FromSeconds(1));
                        }
                    }

                    break;
                }

                if (!inspected)
                {
                    Consider(minimumAge);
                }
            }
        }

        if (s_iconBytesCache.Count > Math.Max(1, MaxIconCacheEntries / 2) ||
            GetIconByteCacheSize() > Math.Max(1, MaxIconCacheBytes / 2))
        {
            long oldestTs = long.MaxValue;
            foreach (KeyValuePair<string, long> pair in s_iconBytesLastAccess)
            {
                if (pair.Value < oldestTs)
                {
                    oldestTs = pair.Value;
                }
            }

            if (oldestTs != long.MaxValue)
            {
                TimeSpan age = Stopwatch.GetElapsedTime(oldestTs, nowTimestamp);
                if (age < minimumAge)
                {
                    Consider(minimumAge - age + TimeSpan.FromSeconds(1));
                }
            }
        }

        return shortest;
    }
}
