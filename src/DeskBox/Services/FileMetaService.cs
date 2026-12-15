using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Services;

/// <summary>
/// Lazily enriches file/folder search results with shell metadata:
/// the real system icon (cached per extension — no per-file disk access),
/// file size, and creation time.
///
/// Icons use ShellIconNativeMethods.SHGetFileInfo with ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES, which resolves the icon
/// purely from the file name/attributes, so stale index entries (deleted files)
/// still render a correct icon without touching the disk.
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
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _iconCacheLock = new();
    private readonly LinkedList<string> _iconCacheLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _iconCacheLruNodes =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _isDisposed;

    public int CachedIconCount => _iconCache.Count;

    internal static bool CanEnrich(SearchResultItem item) =>
        item.Kind == SearchResultKind.PackagedApp
            ? !string.IsNullOrWhiteSpace(item.AppUserModelId)
            : item.Kind is SearchResultKind.File or SearchResultKind.Folder &&
              !string.IsNullOrWhiteSpace(item.DetailPath);


    /// <summary>
    /// Enriches file/folder results with icon, size, and creation time.
    /// Non-file items and entries without a path are skipped. Safe to call from any
    /// thread; the BitmapImage creation is marshaled to the UI thread internally.
    /// </summary>
    public async Task EnrichAsync(
        IReadOnlyList<SearchResultItem> items,
        CancellationToken token = default,
        bool hideShortcutArrowOverlay = false)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        var targets = items
            .Where(CanEnrich)
            .ToList();

        if (targets.Count == 0)
        {
            return;
        }

        // File stats involve disk I/O — keep them off the UI thread.
        try
        {
            await Task.Run(() =>
            {
                foreach (var item in targets)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (item.Kind != SearchResultKind.PackagedApp)
                    {
                        FillStats(item);
                    }
                }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Icons: one cached extraction per extension/folder, shared across rows.
        var iconTasks = new List<Task>(targets.Count);
        foreach (var item in targets)
        {
            iconTasks.Add(ResolveIconAsync(item, token, hideShortcutArrowOverlay));
        }

        try
        {
            await Task.WhenAll(iconTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Partial enrichment is fine; rows keep their glyph fallback.
        }
    }

    /// <summary>
    /// Enriches application recommendation icons progressively in viewport-first waves
    /// without performing synchronous file-size/timestamp disk stats, invoking
    /// <paramref name="onProgress"/> as icons become ready so fast/cached icons paint
    /// immediately instead of blocking behind slow shortcuts.
    /// </summary>
    public async Task EnrichRecommendationIconsAsync(
        IReadOnlyList<SearchResultItem> items,
        Action? onProgress,
        CancellationToken token = default,
        bool hideShortcutArrowOverlay = true)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        var targets = new List<SearchResultItem>(items.Count);
        var seen = new HashSet<SearchResultItem>(ReferenceEqualityComparer.Instance);
        foreach (SearchResultItem item in items)
        {
            if (CanEnrich(item) &&
                !item.IconResolved &&
                seen.Add(item))
            {
                targets.Add(item);
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        const int FirstWaveSize = 12;
        const int SubsequentWaveSize = 16;
        const long CoalesceIntervalMs = 24;
        long lastProgressTickMs = 0;
        int dirtyIconCount = 0;

        void FlushProgress(bool force)
        {
            if (onProgress is null || Volatile.Read(ref dirtyIconCount) == 0)
            {
                return;
            }

            long nowMs = Environment.TickCount64;
            long prevMs = Interlocked.Read(ref lastProgressTickMs);
            if (!force && nowMs - prevMs < CoalesceIntervalMs)
            {
                return;
            }

            if (!force && Interlocked.CompareExchange(ref lastProgressTickMs, nowMs, prevMs) != prevMs)
            {
                return;
            }

            if (force)
            {
                Interlocked.Exchange(ref lastProgressTickMs, nowMs);
            }

            if (Interlocked.Exchange(ref dirtyIconCount, 0) > 0)
            {
                onProgress();
            }
        }

        int offset = 0;
        int waveIndex = 0;
        while (offset < targets.Count && !token.IsCancellationRequested)
        {
            int batchSize = Math.Min(
                waveIndex == 0 ? FirstWaveSize : SubsequentWaveSize,
                targets.Count - offset);
            var waveTasks = new List<Task>(batchSize);
            for (int i = 0; i < batchSize; i++)
            {
                SearchResultItem target = targets[offset + i];
                Task Resolve() => ResolveRecommendationIconAsync(
                    target,
                    token,
                    hideShortcutArrowOverlay,
                    () =>
                    {
                        Interlocked.Increment(ref dirtyIconCount);
                        FlushProgress(force: false);
                    });
                waveTasks.Add(waveIndex == 0 ? Resolve() : ShellThumbnailProxy.StartPrefetch(Resolve));
            }

            try
            {
                await Task.WhenAll(waveTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                FlushProgress(force: true);
                return;
            }

            FlushProgress(force: true);
            offset += batchSize;
            waveIndex++;
        }
    }

    private async Task ResolveRecommendationIconAsync(
        SearchResultItem item,
        CancellationToken token,
        bool hideShortcutArrowOverlay,
        Action onIconAssigned)
    {
        if (token.IsCancellationRequested || _isDisposed)
        {
            return;
        }

        try
        {
            if (item.DetailPath is { } path && (ShortcutHelper.IsShortcutPath(path) ||
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            {
                item.Icon = await IconHelper.GetIconAsync(
                    path,
                    hideShortcutArrowOverlay,
                    showImageFilesAsIcons: true,
                    decodePixelWidth: 48,
                    cacheScope: SearchIconCacheScope).ConfigureAwait(false);
            }
            else
            {
                item.Icon = await GetIconAsync(item, hideShortcutArrowOverlay).ConfigureAwait(false);
            }
        }
        finally
        {
            item.IconResolved = true;
            if (item.Icon is not null && !token.IsCancellationRequested)
            {
                onIconAssigned();
            }
        }
    }

    private async Task ResolveIconAsync(
        SearchResultItem item,
        CancellationToken token,
        bool hideShortcutArrowOverlay)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            item.Icon = await GetIconAsync(item, hideShortcutArrowOverlay).ConfigureAwait(false);
        }
        finally
        {
            item.IconResolved = true;
        }
    }

    private async Task<ImageSource?> GetIconAsync(
        SearchResultItem item,
        bool hideShortcutArrowOverlay)
    {
        // Shortcuts keep their resolved shell icon. Image files request a thumbnail
        // instead of the icon of the user's default image viewer.
        string extension = Path.GetExtension(
            item.DetailPath ?? item.Title ?? string.Empty).ToLowerInvariant();
        if (ShortcutHelper.IsShortcutPath(item.DetailPath))
        {
            return await IconHelper.GetIconAsync(
                item.DetailPath!,
                hideShortcutArrowOverlay,
                showImageFilesAsIcons: true,
                decodePixelWidth: 48,
                cacheScope: SearchIconCacheScope);
        }

        if (item.DetailPath is not null && IconHelper.IsImageFile(item.DetailPath))
        {
            return await IconHelper.GetIconAsync(
                item.DetailPath!,
                hideShortcutArrowOverlay,
                showImageFilesAsIcons: false,
                decodePixelWidth: 48,
                cacheScope: SearchIconCacheScope);
        }

        // Fallback: use extension-cached ShellIconNativeMethods.SHGetFileInfo path.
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
            key = string.IsNullOrEmpty(extension) ? NoExtensionCacheKey : extension;
        }

        Task<ImageSource?> iconTask =
            _iconCache.GetOrAdd(key, k => LoadIconAsync(k, item.AppUserModelId));
        TouchIconCacheEntry(key);
        try
        {
            ImageSource? resolved = await iconTask;
            if (resolved is null)
            {
                EvictIconCacheEntryIfMatch(key, iconTask);
            }

            return resolved;
        }
        catch
        {
            EvictIconCacheEntryIfMatch(key, iconTask);
            throw;
        }
        finally
        {
            TrimIconCacheIfNeeded();
        }
    }

    private void EvictIconCacheEntryIfMatch(string cacheKey, Task<ImageSource?> expectedTask)
    {
        lock (_iconCacheLock)
        {
            if (_iconCache.TryGetValue(cacheKey, out Task<ImageSource?>? current) &&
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
                        out Task<ImageSource?>? task) ||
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

    private async Task<ImageSource?> LoadIconAsync(string cacheKey, string? appUserModelId)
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

        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private static async Task<ImageSource?> CreateBitmapImageAsync(byte[] bytes, int decodeWidth)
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

    private static void FillStats(SearchResultItem item)
    {
        try
        {
            if (item.Kind == SearchResultKind.Folder)
            {
                if (item.ModifiedAt is { } existingFolderModified)
                {
                    item.DateDisplay ??= FormatDate(existingFolderModified.LocalDateTime);
                    return;
                }

                var dirInfo = new DirectoryInfo(item.DetailPath!);
                if (!dirInfo.Exists)
                {
                    return;
                }

                item.ModifiedAt = dirInfo.LastWriteTime;
                item.CreatedAt = dirInfo.CreationTime;
                item.DateDisplay = FormatDate(dirInfo.LastWriteTime);
                return;
            }

            if (item.FileSize is { } existingSize && item.ModifiedAt is { } existingFileModified)
            {
                item.SizeDisplay ??= FormatSize(existingSize);
                item.DateDisplay ??= FormatDate(existingFileModified.LocalDateTime);
                return;
            }

            var fileInfo = new FileInfo(item.DetailPath!);
            if (!fileInfo.Exists)
            {
                return;
            }

            item.FileSize = fileInfo.Length;
            item.SizeDisplay = FormatSize(fileInfo.Length);
            item.ModifiedAt = fileInfo.LastWriteTime;
            item.CreatedAt = fileInfo.CreationTime;
            item.DateDisplay = FormatDate(fileInfo.LastWriteTime);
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
