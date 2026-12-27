using System.IO.Enumeration;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class FileService
{
    internal async Task<FolderEnumerationResult> EnumerateDirectoryForRefreshAsync(
        string directoryPath,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool showFileExtensions = false,
        bool hideShortcutExtensionWhenShowingFileExtensions = true,
        bool loadIcons = false,
        bool loadFolderItemCounts = false,
        CancellationToken cancellationToken = default)
    {
        var result = await Task.Run(() => ReadDirectory(directoryPath, showFileExtensions,
            hideShortcutExtensionWhenShowingFileExtensions, loadFolderItemCounts, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (loadIcons)
        {
            foreach (var item in result.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await LoadSnapshotIconAsync(item, hideShortcutArrowOverlay, showImageFilesAsIcons);
            }
        }
        return result;
    }

    // Keep the original stream order until membership has been checked. In the
    // common case the second pass compares spans against the paths we already own.
    private static FolderEnumerationResult ReadDirectory(
        string directory, bool extensions, bool hideLinkExtension, bool counts, CancellationToken token)
    {
        if (!TryResolveExistingPathForTraversal(directory, out string root))
            return new(FolderSnapshotStatus.Unavailable, []);

        var items = new List<WidgetItem>();
        List<string>? allPaths = null;
        bool sorted = true;
        try
        {
            WidgetItem? ReadEntry(ref FileSystemEntry entry)
            {
                token.ThrowIfCancellationRequested();
                string path = entry.ToFullPath();
                if (!IsVisibleEntry(entry.FileName, entry.Attributes))
                {
                    // Hidden entries and desktop.ini still participate in the stability check.
                    allPaths ??= items.ConvertAll(static item => item.Path);
                    allPaths.Add(path);
                    return null;
                }
                allPaths?.Add(path);

                bool folder = entry.IsDirectory;
                bool shortcut = ShortcutHelper.IsShortcutPath(path);
                var modified = entry.LastWriteTimeUtc;
                var item = new WidgetItem
                {
                    Path = path,
                    Name = (folder ? entry.FileName : Path.GetFileNameWithoutExtension(entry.FileName)).ToString(),
                    IsFolder = folder,
                    IsShortcut = shortcut,
                    TargetPath = shortcut ? string.Empty : path,
                    FileSize = folder ? 0 : entry.Length,
                    CreatedAt = entry.CreationTimeUtc.LocalDateTime,
                    LastModified = modified.LocalDateTime,
                    LastWriteTimeUtcTicks = folder ? 0 : modified.UtcTicks,
                    IsCloudUnhydrated = !folder &&
                        DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)entry.Attributes),
                    IsFolderItemCountLoaded = !folder,
                    SortOrder = items.Count
                };
                if (folder && (counts || (entry.Attributes & FileAttributes.ReparsePoint) != 0))
                    ReadFolderDetails(item, counts, token);
                return item;
            }

            var entries = new FileSystemEnumerable<WidgetItem?>(root, ReadEntry, new EnumerationOptions
            {
                IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false
            });
            foreach (var item in entries)
            {
                if (item is null) continue;
                if (sorted && items.Count > 0 && CompareStreamOrder(items[^1], item) > 0)
                    sorted = false;
                items.Add(item);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(FolderSnapshotStatus.AccessDenied, []);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return new(FolderSnapshotStatus.Unavailable, []);
        }

        bool stable = HasSameChildren(directory, root, items, allPaths, token);
        token.ThrowIfCancellationRequested();
        if (!sorted) items.Sort(CompareStreamOrder);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            item.SortOrder = i;
            if (!item.IsFolder && (string.IsNullOrWhiteSpace(item.Name) ||
                (extensions && !(item.IsShortcut && hideLinkExtension))))
                item.Name = Path.GetFileName(item.Path);
        }
        return new(!stable ? FolderSnapshotStatus.Partial :
            items.Count == 0 ? FolderSnapshotStatus.SuccessEmpty : FolderSnapshotStatus.SuccessWithItems, items);
    }

    private static int CompareStreamOrder(WidgetItem left, WidgetItem right)
    {
        if (left.IsFolder != right.IsFolder) return left.IsFolder ? -1 : 1;
        int byName = NaturalStringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
        return byName != 0 ? byName : left.SortOrder.CompareTo(right.SortOrder);
    }

    private static void ReadFolderDetails(WidgetItem item, bool counts, CancellationToken token)
    {
        _ = TryResolveExistingPathForTraversal(item.Path, out string target);
        try
        {
            if (counts) item.FolderItemCount = CountVisibleChildren(target, token);
            item.CreatedAt = Directory.GetCreationTime(target);
            item.LastModified = Directory.GetLastWriteTime(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            // A broken junction remains visible with its directory-stream metadata.
        }
        item.IsFolderItemCountLoaded = counts;
    }

    private static bool HasSameChildren(string directory, string root, List<WidgetItem> items,
        List<string>? allPaths, CancellationToken token)
    {
        try
        {
            if (!TryResolveExistingPathForTraversal(directory, out string current) ||
                !StringComparer.OrdinalIgnoreCase.Equals(root, current)) return false;
            int count = allPaths?.Count ?? items.Count;
            string At(int index) => allPaths is null ? items[index].Path : allPaths[index];
            int seen = 0;
            HashSet<string>? second = null;
            string? UnmatchedPath(ref FileSystemEntry entry)
            {
                token.ThrowIfCancellationRequested();
                if (second is null && seen < count &&
                    entry.FileName.Equals(Path.GetFileName(At(seen).AsSpan()), StringComparison.OrdinalIgnoreCase))
                {
                    seen++;
                    return null;
                }
                return entry.ToFullPath();
            }

            // Network and virtual providers need not repeat their enumeration order.
            foreach (string? path in new FileSystemEnumerable<string?>(current, UnmatchedPath,
                new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }))
            {
                if (path is null) continue;
                if (second is null)
                {
                    second = new(count, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < seen; i++) second.Add(At(i));
                }
                second.Add(path);
            }
            if (second is null) return seen == count;
            return second.SetEquals(allPaths ?? items.Select(static item => item.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
