using DeskBox.Models;

namespace DeskBox.Services.DragDrop;

/// <summary>
/// Pure selection and key-resolution rules shared by native OLE and XAML
/// stack-drop commit paths so overwritten same-name files still join the
/// target stack and auto-to-manual stack key promotions stay synchronized.
/// </summary>
internal static class StackDropCommitHelper
{
    internal static WidgetItem[] SelectImportedItemsForStack(
        IEnumerable<WidgetItem> currentItems,
        IEnumerable<string>? importedDestinationPaths)
    {
        // A watcher may report unrelated new items during the import. Only
        // completed destinations belong to this gesture, including overwrites.
        if (importedDestinationPaths is null) return [];
        var destinationSet = importedDestinationPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (destinationSet.Count == 0) return [];

        var selected = new List<WidgetItem>();
        foreach (WidgetItem item in currentItems)
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            string normalized = NormalizePath(item.Path);
            if (destinationSet.Remove(normalized))
            {
                selected.Add(item);
            }
        }

        return selected.ToArray();
    }

    internal static string ResolveEffectiveStackKey(
        string requestedStackKey,
        string? lastResolvedStackKey) =>
        string.IsNullOrWhiteSpace(lastResolvedStackKey)
            ? requestedStackKey
            : lastResolvedStackKey;

    private static string NormalizePath(string path)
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
}
