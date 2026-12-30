using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;
using IconResult = DeskBox.Helpers.IconHelper.ResolvedWidgetIconResult;

namespace DeskBox.Services;

/// <summary>
/// Lazily enriches search results with icons and file statistics independently.
/// Ordinary file types share an extension icon without per-file disk access;
/// shortcuts, executables and image previews use the individual file instead.
/// </summary>
public sealed class FileMetaService : IDisposable
{
    private const int MaxIconCacheEntries = 64;
    private const string SearchIconCacheScope = "search";
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    private const string FolderCacheKey = "<folder>";
    private const string NoExtensionCacheKey = "<noext>";

    // Extension → icon task. A single icon instance is shared by every result with
    // the same extension, so a list of 200 .pdf files costs exactly one extraction.
    private readonly ConcurrentDictionary<string, Task<BitmapImage?>> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _iconCacheLock = new();
    private readonly LinkedList<string> _iconCacheLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _iconCacheLruNodes =
        new(StringComparer.OrdinalIgnoreCase);
    private const int IconRetryDelayMs = 1_000;
    private readonly Func<string, bool, bool, Task<IconResult>> _loadInstanceIcon;
    private readonly Func<string, string?, Task<BitmapImage?>> _loadSharedIcon;
    private readonly Func<int> _readArtworkRevision;
    private volatile bool _isDisposed;

    public FileMetaService() : this(static (path, hideArrow, asIcon) =>
        IconHelper.GetIconDetailedAsync(path, hideArrow, showImageFilesAsIcons: asIcon,
            decodePixelWidth: 48, cacheScope: SearchIconCacheScope))
    {
    }

    internal FileMetaService(Func<string, bool, bool, Task<IconResult>> loadInstanceIcon,
        Func<string, string?, Task<BitmapImage?>>? loadSharedIcon = null, Func<int>? readArtworkRevision = null)
    {
        _loadInstanceIcon = loadInstanceIcon;
        _loadSharedIcon = loadSharedIcon ?? LoadIconAsync;
        _readArtworkRevision = readArtworkRevision ?? (() => IconHelper.ShellArtworkRevision);
    }

    public int CachedIconCount => _iconCache.Count;
    internal int ArtworkRevision => _readArtworkRevision();

    internal static bool CanEnrich(SearchResultItem item) =>
        item.Kind == SearchResultKind.PackagedApp
            ? !string.IsNullOrWhiteSpace(item.AppUserModelId)
            : item.Kind is SearchResultKind.File or SearchResultKind.Folder &&
              !string.IsNullOrWhiteSpace(item.DetailPath);

    public async Task EnrichAsync(
        IReadOnlyList<SearchResultItem> items,
        CancellationToken token = default,
        bool hideShortcutArrowOverlay = false)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (token.IsCancellationRequested) return;

        var targets = items.Where(CanEnrich).Distinct().ToList();
        if (targets.Count == 0) return;

        // One disk reader per batch; a slow stat must not hold up any icons.
        async Task ReadStatsAsync()
        {
            foreach (var item in targets)
            {
                if (token.IsCancellationRequested || _isDisposed) break;
                await EnrichStatsAsync(item, token).ConfigureAwait(false);
            }
        }

        await Task.WhenAll(targets.Select(item => EnrichIconAsync(item, token, hideShortcutArrowOverlay))
            .Prepend(ReadStatsAsync())).ConfigureAwait(false);
    }

    public async Task EnrichStatsAsync(SearchResultItem item, CancellationToken token)
    {
        if (token.IsCancellationRequested || _isDisposed || item.StatsResolved || !CanEnrich(item)) return;

        if (item.Kind != SearchResultKind.PackagedApp)
        {
            if (item.ModifiedAt.HasValue && (item.Kind == SearchResultKind.Folder || item.FileSize.HasValue))
            {
                // Formatting indexed values requires no disk access.
                FillStats(item);
            }
            else
            {
                await Task.Run(() => FillStatsCore(item, token)).ConfigureAwait(false);
            }
        }

        if (!token.IsCancellationRequested && !_isDisposed) item.StatsResolved = true;
    }

    public Task EnrichIconAsync(
        SearchResultItem item, CancellationToken token, bool hideShortcutArrowOverlay = false) =>
        ResolveIconAsync(item, token, hideShortcutArrowOverlay, recommendation: false, onProgress: null);

    private bool NeedsIcon(SearchResultItem item) => item.NeedsIconFor(_readArtworkRevision()) && CanEnrich(item);

    /// <summary>
    /// The caller orders visible tiles first. Each worker takes the next item as
    /// soon as its previous icon finishes; progress can arrive on any thread.
    /// </summary>
    public async Task EnrichRecommendationIconsAsync(
        IReadOnlyList<SearchResultItem> items,
        Action<SearchResultItem>? onProgress,
        CancellationToken token = default,
        bool hideShortcutArrowOverlay = true)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (token.IsCancellationRequested) return;

        const int ViewportSize = 12;
        var targets = items.Where(NeedsIcon).Distinct().ToList();
        int next = -1;
        async Task WorkerAsync()
        {
            while (!token.IsCancellationRequested && !_isDisposed)
            {
                int index = Interlocked.Increment(ref next);
                if (index >= targets.Count) return;

                Task Resolve() => ResolveIconAsync(targets[index], token, hideShortcutArrowOverlay,
                    recommendation: true, onProgress);
                await (index < ViewportSize ? Resolve() : ShellThumbnailProxy.StartPrefetch(Resolve))
                    .ConfigureAwait(false);
            }
        }

        var workers = new Task[Math.Min(ViewportSize, targets.Count)];
        for (int i = 0; i < workers.Length; i++) workers[i] = WorkerAsync();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task ResolveIconAsync(
        SearchResultItem item,
        CancellationToken token,
        bool hideShortcutArrowOverlay,
        bool recommendation,
        Action<SearchResultItem>? onProgress)
    {
        int revision = _readArtworkRevision();
        if (token.IsCancellationRequested || _isDisposed || !item.NeedsIconFor(revision) || !CanEnrich(item)) return;

        IconResult result;
        try
        {
            // Cancel only this waiter, never an extraction shared with other rows.
            result = await TryGetIconAsync(item, hideShortcutArrowOverlay, revision).WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        // A default result (e.g. no UI dispatcher) is not an explicit NoImage.
        bool provisional = result.Retryable ||
            (result.Icon is null && result.Status != IconHelper.IconLoadStatus.NoImage);
        bool photo = result is { IsSharedTypeIcon: false, Icon: not null, Retryable: false } &&
            item.Kind == SearchResultKind.File && item.DetailPath is { } path && IconHelper.IsImageFile(path);
        lock (_iconCacheLock)
        {
            if (token.IsCancellationRequested || _isDisposed || (!photo && revision != _readArtworkRevision()) ||
                (item.IconResolved && !item.NeedsIconFor(revision))) return;

            // Keep an existing fallback if another attempt produced no image.
            if (result.Icon is not null) item.Icon = result.Icon;
            item.IconArtworkRevision = photo ? null : revision;
            item.IconRetryAt = provisional
                ? Math.Max(result.RetryAt, Environment.TickCount64 + IconRetryDelayMs)
                : 0;
            item.IconResolved = !provisional;
        }

        IconDeliveryDiagnostics.RecordSearch(recommendation, result.Icon is not null, provisional);
        if (result.Icon is not null && onProgress is not null && !token.IsCancellationRequested && !_isDisposed)
        {
            try { onProgress(item); }
            catch (Exception ex) { App.Log($"[FileMeta] Icon progress callback failed: {ex.Message}"); }
        }
    }

    private async Task<IconResult> TryGetIconAsync(SearchResultItem item, bool hideShortcutArrowOverlay, int revision)
    {
        // Observe the extraction even if the requesting row stops waiting.
        try
        {
            if (item.Kind == SearchResultKind.File && item.DetailPath is { } path)
            {
                if (ShortcutHelper.IsShortcutPath(item.DetailPath) || IconHelper.RequiresInstanceIcon(path))
                {
                    return await _loadInstanceIcon(path, hideShortcutArrowOverlay, true).ConfigureAwait(false);
                }

                if (IconHelper.IsImageFile(path))
                {
                    // The thumbnail cache probes the file version synchronously.
                    return await Task.Run(() => _loadInstanceIcon(path, hideShortcutArrowOverlay, false))
                        .ConfigureAwait(false);
                }
            }

            return await GetCachedIconAsync(item, revision).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.Log($"[FileMeta] Icon load failed: {ex.Message}");
            return default;
        }
    }

    private async Task<IconResult> GetCachedIconAsync(SearchResultItem item, int revision)
    {
        string key;
        if (item.Kind == SearchResultKind.PackagedApp)
        {
            key = SearchResultRanker.GetIdentityKey(item);
        }
        else if (item.Kind == SearchResultKind.Folder)
        {
            key = FolderCacheKey;
        }
        else
        {
            string? extension = Path.GetExtension(item.DetailPath);
            key = string.IsNullOrEmpty(extension) ? NoExtensionCacheKey : extension;
        }

        // Keep the revision out of the actual extension passed to SHGetFileInfo.
        // A late producer can only populate its own bounded LRU entry.
        string cacheKey = IconHelper.ShellCacheKey(key, revision);
        Task<BitmapImage?> iconTask = _iconCache.GetOrAdd(cacheKey, _ => _loadSharedIcon(key, item.AppUserModelId));
        TouchIconCacheEntry(cacheKey);
        try
        {
            BitmapImage? resolved = await iconTask.ConfigureAwait(false);
            if (resolved is null)
            {
                EvictIconCacheEntryIfMatch(cacheKey, iconTask);
            }

            return new IconResult(resolved, IsSharedTypeIcon: item.Kind != SearchResultKind.PackagedApp);
        }
        catch
        {
            EvictIconCacheEntryIfMatch(cacheKey, iconTask);
            throw;
        }
        finally
        {
            TrimIconCacheIfNeeded();
        }
    }

    internal void InvalidatePackageLogos()
    {
        // App IDs survive Store upgrades. Only a catalog refresh (not every
        // popup open) should re-read these logos. Keep shared type icons.
        foreach (var pair in _iconCache)
        {
            if (pair.Key.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
                EvictIconCacheEntryIfMatch(pair.Key, pair.Value);
        }
    }

    private void EvictIconCacheEntryIfMatch(string cacheKey, Task<BitmapImage?> expectedTask)
    {
        lock (_iconCacheLock)
        {
            if (_iconCache.TryGetValue(cacheKey, out Task<BitmapImage?>? current) &&
                ReferenceEquals(current, expectedTask))
            {
                _iconCache.TryRemove(cacheKey, out _);
                if (_iconCacheLruNodes.Remove(cacheKey, out LinkedListNode<string>? node))
                {
                    _iconCacheLru.Remove(node);
                }
            }
        }
    }

    private void TouchIconCacheEntry(string cacheKey)
    {
        lock (_iconCacheLock)
        {
            if (!_iconCache.ContainsKey(cacheKey))
            {
                return;
            }

            if (_iconCacheLruNodes.TryGetValue(
                    cacheKey,
                    out LinkedListNode<string>? existing))
            {
                _iconCacheLru.Remove(existing);
                _iconCacheLru.AddFirst(existing);
            }
            else
            {
                _iconCacheLruNodes[cacheKey] =
                    _iconCacheLru.AddFirst(cacheKey);
            }

            TrimIconCacheIfNeededUnderLock();
        }
    }

    private void TrimIconCacheIfNeeded()
    {
        lock (_iconCacheLock)
        {
            TrimIconCacheIfNeededUnderLock();
        }
    }

    private void TrimIconCacheIfNeededUnderLock()
    {
        while (_iconCache.Count > MaxIconCacheEntries)
        {
            LinkedListNode<string>? oldestCompleted = null;
            for (LinkedListNode<string>? node = _iconCacheLru.Last;
                 node is not null;
                 node = node.Previous)
            {
                if (!_iconCache.TryGetValue(
                        node.Value,
                        out Task<BitmapImage?>? task) ||
                    task.IsCompleted)
                {
                    oldestCompleted = node;
                    break;
                }
            }

            if (oldestCompleted is null)
            {
                break;
            }

            string oldestKey = oldestCompleted.Value;
            _iconCacheLru.Remove(oldestCompleted);
            _iconCacheLruNodes.Remove(oldestKey);
            _iconCache.TryRemove(oldestKey, out _);
        }
    }

    private async Task<BitmapImage?> LoadIconAsync(string cacheKey, string? appUserModelId)
    {
        byte[]? bytes = !string.IsNullOrWhiteSpace(appUserModelId)
            ? await Task.Run(() => IconHelper.LoadPackagedAppLogoAsync(appUserModelId, fitSearchIcon: true)).ConfigureAwait(false)
            : await Task.Run(() => LoadIconBytes(cacheKey)).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        int decodeWidth = string.IsNullOrWhiteSpace(appUserModelId) ? 32 : 48;
        var dispatcher = App.UiDispatcherQueue;
        if (dispatcher is null)
        {
            return null;
        }

        if (dispatcher.HasThreadAccess)
        {
            return await CreateBitmapImageAsync(bytes, decodeWidth).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                tcs.SetResult(await CreateBitmapImageAsync(bytes, decodeWidth));
            }
            catch (Exception ex)
            {
                App.Log($"[FileMeta] UI thread icon decode failed: {ex.Message}");
                tcs.SetResult(null);
            }
        }))
        {
            tcs.SetResult(null);
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private static async Task<BitmapImage?> CreateBitmapImageAsync(byte[] bytes, int decodeWidth)
    {
        var bmp = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = decodeWidth
        };
        using var winrtStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using var writer = new Windows.Storage.Streams.DataWriter(winrtStream);
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
        await writer.FlushAsync();
        winrtStream.Seek(0);
        await bmp.SetSourceAsync(winrtStream);
        return bmp;
    }

    /// <summary>
    /// Extracts the shell icon for a cache key without touching the disk:
    /// "*.ext" probes resolve the icon registered for the extension, and the
    /// folder key probes the directory icon via the directory attribute.
    /// </summary>
    private static byte[]? LoadIconBytes(string cacheKey)
    {
        bool isFolder = cacheKey == FolderCacheKey;
        string probe = isFolder ? "folder" : cacheKey == NoExtensionCacheKey ? "*" : $"*{cacheKey}";
        uint attributes = isFolder ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

        var shinfo = new ShellIconNativeMethods.SHFILEINFO();
        IntPtr result = ShellIconNativeMethods.SHGetFileInfo(
            probe,
            attributes,
            ref shinfo,
            ShellIconNativeMethods.ShFileInfoSize,
            ShellIconNativeMethods.SHGFI_ICON | ShellIconNativeMethods.SHGFI_LARGEICON | ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES);

        if (result == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return IconPngEncoder.EncodeHIconAsPng(shinfo.hIcon);




        }
        catch (Exception ex)
        {
            App.Log($"[FileMeta] Icon conversion failed for '{cacheKey}': {ex.Message}");
            return null;
        }
        finally
        {
            ShellIconNativeMethods.DestroyIcon(shinfo.hIcon);
        }
    }

    internal static void FillStats(SearchResultItem item) => FillStatsCore(item, default);

    private static void FillStatsCore(SearchResultItem item, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        try
        {
            bool folder = item.Kind == SearchResultKind.Folder;
            if (item.ModifiedAt is { } existingModified && (folder || item.FileSize.HasValue))
            {
                if (!folder && item.FileSize is { } existingSize) item.SizeDisplay ??= FormatSize(existingSize);
                item.DateDisplay ??= FormatDate(existingModified.LocalDateTime);
                return;
            }

            FileSystemInfo info = folder ? new DirectoryInfo(item.DetailPath!) : new FileInfo(item.DetailPath!);
            if (!info.Exists) return;

            long? size = (info as FileInfo)?.Length;
            DateTime modified = info.LastWriteTime;
            DateTime created = info.CreationTime;
            if (token.IsCancellationRequested) return;

            if (size is { } bytes)
            {
                item.FileSize = bytes;
                item.SizeDisplay = FormatSize(bytes);
            }
            item.ModifiedAt = modified;
            item.CreatedAt = created;
            item.DateDisplay = FormatDate(modified);
        }
        catch (Exception ex)
        {
            App.Log($"[FileMeta] Failed to read stats for '{item.DetailPath}': {ex.Message}");
        }
    }

    public void Clear()
    {
        lock (_iconCacheLock)
        {
            _iconCache.Clear();
            _iconCacheLru.Clear();
            _iconCacheLruNodes.Clear();
        }

        IconHelper.ClearCacheScope(SearchIconCacheScope);
    }

    /// <summary>
    /// Drops search-only icon material after the search surface is hidden. The
    /// search results themselves remain intact, so reopening the popup does not
    /// require rebuilding its data model.
    /// </summary>
    internal int ReleaseHiddenCaches()
    {
        int released;
        lock (_iconCacheLock)
        {
            released = _iconCache.Count;
            _iconCache.Clear();
            _iconCacheLru.Clear();
            _iconCacheLruNodes.Clear();
        }

        IconHelper.ClearCacheScope(SearchIconCacheScope);
        return released;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Clear();
    }

    /// <summary>Formats a byte count as a compact, culture-aware size string.</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} {units[0]}"
            : $"{size:0.##} {units[unit]}";
    }

    /// <summary>Formats a date as short date; older years stay visible for sorting context.</summary>
    public static string FormatDate(DateTime date)
    {
        try
        {
            return date.Year == DateTime.Now.Year
                ? date.ToString("M")
                : date.ToString("d");
        }
        catch (ArgumentOutOfRangeException)
        {
            CultureInfo gregorian = LocalizationService.EnsureGregorianCalendar(CultureInfo.CurrentCulture);
            return date.Year == DateTime.Now.Year
                ? date.ToString("M", gregorian)
                : date.ToString("d", gregorian);
        }
    }
}
