using DeskBox.Platform;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

internal sealed record DesktopFolderSnapshot(IReadOnlyList<WidgetItem> Items, string[] ConfirmedRoots)
{
    // A file copied during the two directory passes can make the very first
    // snapshot partial. There may be no further watcher event after startup.
    internal static async Task<FolderEnumerationResult> ReadStableAsync(
        Func<Task<FolderEnumerationResult>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await read().ConfigureAwait(false);
        if (result.Status != FolderSnapshotStatus.Partial) return result;
        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        return await read().ConfigureAwait(false);
    }

    internal static DesktopFolderSnapshot Combine(
        string userPath, FolderEnumerationResult user,
        string publicPath, FolderEnumerationResult shared,
        IReadOnlyList<WidgetItem> previous)
    {
        var confirmed = new List<string>(2);
        IEnumerable<WidgetItem> ItemsFor(string root, FolderEnumerationResult result)
        {
            if (FolderSnapshotStatusPolicy.IsSuccessful(result.Status))
            {
                confirmed.Add(root);
                return result.Items;
            }
            // Never borrow items from another folder during navigation.
            return previous.Where(item => !string.IsNullOrWhiteSpace(item.Path) &&
                string.Equals(Path.GetDirectoryName(item.Path), Path.TrimEndingDirectorySeparator(root),
                    StringComparison.OrdinalIgnoreCase));
        }

        // Hidden extensions affect the label, not the file's identity.
        var items = ItemsFor(userPath, user).Concat(ItemsFor(publicPath, shared))
            .DistinctBy(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => !item.IsFolder)
            .ThenBy(item => item.Name, NaturalStringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new(items, [.. confirmed]);
    }
}
