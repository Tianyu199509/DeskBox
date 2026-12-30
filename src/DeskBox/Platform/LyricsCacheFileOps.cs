namespace DeskBox.Platform;

/// <summary>
/// App-data file primitives for bounded lyrics cache files under
/// <c>%LOCALAPPDATA%\DeskBox\cache\lyrics\</c>.
/// </summary>
internal static class LyricsCacheFileOps
{
    // Only the app-owned .path selection is replaced or removed. The
    // user-selected lyrics file is a string payload, never a deletion target.
    private static void CheckSelectionPath(string path)
    {
        if (!path.EndsWith(".path", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "music-lyrics-files", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid lyrics selection path.");
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(path));
    }

    internal static void RemoveSelection(string path)
    {
        CheckSelectionPath(path);
        if (File.Exists(path)) File.Delete(path);
    }

    internal static async Task SaveSelectionAsync(string destination, string selected, CancellationToken cancellationToken)
    {
        CheckSelectionPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, selected, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static void ReplaceCacheFileAtomically(string tempFilePath, string destinationFilePath)
    {
        if (!destinationFilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to replace a non-JSON lyrics cache path.");
        }

        File.Move(tempFilePath, destinationFilePath, overwrite: true);
    }

    internal static void DeleteCacheFile(string cacheFilePath)
    {
        if (!cacheFilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to delete a non-JSON lyrics cache path.");
        }

        File.Delete(cacheFilePath);
    }
}
