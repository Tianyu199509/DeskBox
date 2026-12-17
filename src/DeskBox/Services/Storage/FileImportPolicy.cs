using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>Capture before the picker or clipboard read, not after source I/O.</summary>
internal readonly record struct FileImportTarget(string WidgetId, string? Folder, string? Mapping)
{
    internal bool Matches(string widgetId, string? folder, string? mapping) =>
        this == new FileImportTarget(widgetId, folder, mapping);
}

internal static class FileImportPolicy
{
    internal static bool AllMoved(IReadOnlyList<string> sources, IReadOnlyList<string> moved)
    {
        if (moved.Count == 0 || moved.Count != sources.Count) return false;
        var remaining = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);
        foreach (string path in moved)
            if (!remaining.Remove(path)) return false;
        return remaining.Count == 0;
    }

    internal static (DroppedFilePath[] Aliases, DroppedFilePath[] Regular) SplitAliases(
        DroppedFilePath[] files, CancellationToken token)
    {
        List<DroppedFilePath>? aliases = null;
        List<DroppedFilePath>? regular = null;
        for (int i = 0; i < files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (StorageMigrationNativeMethods.IsAppExecutionAliasReparsePoint(files[i].Path))
            {
                (aliases ??= []).Add(files[i]);
                regular ??= [.. files.Take(i)];
            }
            else regular?.Add(files[i]);
        }

        return (aliases?.ToArray() ?? [], regular?.ToArray() ?? files);
    }

    internal static bool ShouldMoveManagedItems(
        string action, string[] sourcePaths, string destinationFolderPath)
    {
        if (PathOriginClassifier.ClassifySources(sourcePaths).IsProtectedCopyByDefault)
        {
            return false;
        }

        if (string.Equals(
                action,
                SettingsService.ManagedDropActionMove,
                StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.Equals(
                action,
                SettingsService.ManagedDropActionFollowWindows,
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(destinationFolderPath))
        {
            return false;
        }

        // Explorer moves within one volume and copies across volumes. If a
        // provider exposes an unknown root, AreAllOnSameVolume deliberately
        // returns false so the safer copy path is selected.
        return PathOriginClassifier.AreAllOnSameVolume(
            sourcePaths,
            destinationFolderPath);
    }

    internal static (List<string> DisplayablePaths, int SkippedUndisplayableCount)
        PartitionDisplayableImportPaths(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var displayablePaths = new List<string>(paths.Count);
        int skippedCount = 0;
        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FileService.IsFilteredFromWidgetDisplay(path))
            {
                skippedCount++;
            }
            else
            {
                displayablePaths.Add(path);
            }
        }

        return (displayablePaths, skippedCount);
    }
}
