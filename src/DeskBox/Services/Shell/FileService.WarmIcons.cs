using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Services;

public sealed partial class FileService
{
    public async Task<BitmapImage?> GetIconAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        int decodePixelWidth = 0)
    {
        IconHelper.ResolvedWidgetIconResult resolved = await GetIconDetailedAsync(
            path,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            decodePixelWidth).ConfigureAwait(false);
        return resolved.Icon;
    }

    internal async Task<IconHelper.ResolvedWidgetIconResult> GetIconDetailedAsync(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        int decodePixelWidth = 0)
    {
        // Traversal resolution touches the disk once per path segment
        // (junction/reparse correctness for mapped folders). Hydration
        // batches call this synchronously up to the first await, so the
        // resolution used to run on the UI thread — a network round trip
        // per segment on UNC volumes. Keep it on the thread pool.
        string iconPath = await Task.Run(() =>
        {
            if (!ShortcutHelper.IsShortcutPath(path) &&
                TryResolveExistingPathForTraversal(path, out string resolvedPath))
            {
                return resolvedPath;
            }

            return path;
        }).ConfigureAwait(false);

        IconHelper.ResolvedWidgetIconResult resolved = await IconHelper.GetIconDetailedAsync(
            iconPath,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            decodePixelWidth).ConfigureAwait(false);
        return resolved with { ResolvedPath = iconPath };
    }

    internal bool TryGetWarmIcon(
        WidgetItem item,
        bool hideShortcutArrowOverlay,
        bool showImageFilesAsIcons,
        int decodePixelWidth,
        out BitmapImage? icon,
        out bool isFinal,
        out bool isSharedTypeIcon)
    {
        string lookupPath = !string.IsNullOrWhiteSpace(item.ResolvedIconPath)
            ? item.ResolvedIconPath
            : item.Path;
        return IconHelper.TryGetWarmIcon(
            lookupPath,
            item.IsFolder,
            item.CaptureThumbnailStamp(),
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            decodePixelWidth,
            out icon,
            out isFinal,
            out isSharedTypeIcon);
    }

    public void ClearIconCache(
        string path,
        bool hideShortcutArrowOverlay = false,
        bool showImageFilesAsIcons = false,
        bool resetTransientFailures = true)
    {
        IconHelper.ClearIconCache(
            path,
            hideShortcutArrowOverlay,
            showImageFilesAsIcons,
            resetTransientFailures);
        if (!ShortcutHelper.IsShortcutPath(path) &&
            TryResolveExistingPathForTraversal(path, out string resolvedPath) &&
            !string.Equals(path, resolvedPath, StringComparison.OrdinalIgnoreCase))
        {
            IconHelper.ClearIconCache(
                resolvedPath,
                hideShortcutArrowOverlay,
                showImageFilesAsIcons,
                resetTransientFailures);
        }
    }
}
