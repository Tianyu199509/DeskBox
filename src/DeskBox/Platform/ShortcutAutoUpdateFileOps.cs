namespace DeskBox.Platform;

/// <summary>
/// Confined filesystem operations for automatic desktop shortcut replacement
/// and reversible backup/restore. Keeps raw destructive file mutations inside
/// <c>DeskBox.Platform</c> per <c>ModuleBoundaryContractTests</c>.
/// </summary>
internal static class ShortcutAutoUpdateFileOps
{
    public static IReadOnlyList<string> EnumerateWidgetShortcutFiles(
        string rootDirectory,
        int maxDepth,
        IReadOnlySet<string>? excludedDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) ||
            maxDepth < 0 ||
            !Directory.Exists(rootDirectory))
        {
            return [];
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(rootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return [];
        }

        if (!StorageMigrationNativeMethods.IsSafeTraversablePath(normalizedRoot) ||
            (excludedDirectories is not null && excludedDirectories.Contains(normalizedRoot)))
        {
            return [];
        }

        var shortcuts = new List<string>();
        var queue = new Queue<(string DirectoryPath, int Depth)>();
        queue.Enqueue((normalizedRoot, 0));

        while (queue.Count > 0)
        {
            (string currentDir, int depth) = queue.Dequeue();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (string file in files)
            {
                string extension = Path.GetExtension(file);
                if (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    const uint UnhydratedAttributeMask = 0x00001000u | 0x00040000u | 0x00400000u;
                    FileAttributes attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.Directory) != 0 ||
                        ((uint)attributes & UnhydratedAttributeMask) != 0)
                    {
                        continue;
                    }

                    if ((attributes & FileAttributes.ReparsePoint) != 0 &&
                        !StorageMigrationNativeMethods.IsHydratedCloudReparsePoint(file, out _))
                    {
                        continue;
                    }

                    shortcuts.Add(Path.GetFullPath(file));
                }
                catch
                {
                    // Skip unreadable entries.
                }
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            IEnumerable<string> subdirectories;
            try
            {
                subdirectories = Directory.EnumerateDirectories(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (string subDir in subdirectories)
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(subDir);
                    if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    string normalizedSubDir = Path.GetFullPath(subDir)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!StorageMigrationNativeMethods.IsSafeTraversablePath(normalizedSubDir) ||
                        (excludedDirectories is not null && excludedDirectories.Contains(normalizedSubDir)))
                    {
                        continue;
                    }

                    queue.Enqueue((normalizedSubDir, depth + 1));
                }
                catch
                {
                    // Skip inaccessible subdirectories.
                }
            }
        }

        return shortcuts;
    }

    public static void StageBackupFile(string sourceFilePath, string backupFilePath)
    {
        string? parentDir = Path.GetDirectoryName(backupFilePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        ClearReadOnlyIfPresent(backupFilePath);
        File.Copy(sourceFilePath, backupFilePath, overwrite: true);
        ClearReadOnlyIfPresent(backupFilePath);
    }

    public static void ReplaceShortcutAtomically(
        string sourceShortcutPath,
        string targetShortcutPath)
    {
        string fullTarget = Path.GetFullPath(targetShortcutPath);
        string parentDir = Path.GetDirectoryName(fullTarget)
            ?? throw new IOException($"Invalid shortcut destination path: '{targetShortcutPath}'.");
        Directory.CreateDirectory(parentDir);

        string tempSibling = Path.Combine(
            parentDir,
            $".deskbox-shortcut-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(sourceShortcutPath, tempSibling, overwrite: true);
            // Public Desktop MSI shortcuts frequently carry FileAttributes.ReadOnly;
            // strip it on the staged copy so widget shortcuts stay user-mutable and undoable.
            ClearReadOnlyIfPresent(tempSibling);
            ClearReadOnlyIfPresent(fullTarget);
            File.Move(tempSibling, fullTarget, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempSibling))
            {
                try
                {
                    ClearReadOnlyIfPresent(tempSibling);
                    File.Delete(tempSibling);
                }
                catch
                {
                }
            }
        }
    }

    private static void ClearReadOnlyIfPresent(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // If ACLs forbid changing attributes, let the subsequent mutation surface it.
        }
    }

    public static bool TryRestoreShortcutToPath(
        string backupFilePath,
        string destinationShortcutPath,
        out bool accessDenied)
    {
        accessDenied = false;
        try
        {
            ReplaceShortcutAtomically(backupFilePath, destinationShortcutPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            return false;
        }
    }

    public static bool TryDeleteDesktopShortcutSilent(
        string desktopShortcutPath,
        out bool accessDenied)
    {
        accessDenied = false;
        if (string.IsNullOrWhiteSpace(desktopShortcutPath) ||
            !File.Exists(desktopShortcutPath))
        {
            return true;
        }

        try
        {
            File.Delete(desktopShortcutPath);
            return !File.Exists(desktopShortcutPath);
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            return false;
        }
    }

    public static void TryDeleteBackupDirectory(string backupDirectoryPath, string expectedBackupRoot)
    {
        if (string.IsNullOrWhiteSpace(backupDirectoryPath) ||
            string.IsNullOrWhiteSpace(expectedBackupRoot) ||
            !Directory.Exists(backupDirectoryPath))
        {
            return;
        }

        try
        {
            string fullDir = Path.GetFullPath(backupDirectoryPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullRoot = Path.GetFullPath(expectedBackupRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!fullDir.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.Delete(fullDir, recursive: true);
        }
        catch
        {
            // Best-effort staging cleanup.
        }
    }
}
