using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public static class AttachmentStorageService
{
    internal static void NormalizeAttachments(List<TodoAttachment> attachments, string? currentDataDirectory)
    {
        foreach (TodoAttachment attachment in attachments.Where(attachment => attachment is not null))
        {
            attachment.Id = string.IsNullOrWhiteSpace(attachment.Id)
                ? Guid.NewGuid().ToString("N")
                : attachment.Id.Trim();
            attachment.FilePath = attachment.FilePath?.Trim() ?? string.Empty;
            attachment.DisplayName = string.IsNullOrWhiteSpace(attachment.DisplayName)
                ? Path.GetFileName(attachment.FilePath)
                : attachment.DisplayName.Trim();
            attachment.Type = string.IsNullOrWhiteSpace(attachment.Type) ? "file" : attachment.Type.Trim();
            attachment.StorageMode = TodoAttachment.NormalizeStorageMode(attachment.StorageMode);
            attachment.AddedAt = attachment.AddedAt == default ? DateTimeOffset.UtcNow : attachment.AddedAt;
            AttachmentStorageService.HealManagedAttachment(attachment, currentDataDirectory);
        }

        attachments.RemoveAll(attachment => attachment is null || string.IsNullOrWhiteSpace(attachment.FilePath));
    }

    internal static async Task<TodoAttachment?> RecoverMissingPathAsync(
        TodoAttachment original, string source, string managedRoot)
    {
        if (File.Exists(original.FilePath) || Directory.Exists(original.FilePath)) return null;
        var file = await ImportPathAsync(source, Path.Combine(managedRoot, Guid.NewGuid().ToString("N")),
            copyToManagedStorage: original.IsManagedCopy);
        if (file is null || file.IsManagedCopy != original.IsManagedCopy) return null;
        // Keep references such as attachment://<id> and the original chronology.
        file.Id = original.Id;
        file.AddedAt = original.AddedAt;
        return file;
    }

    public static async Task<TodoAttachment?> ImportPathAsync(
        string sourcePath,
        string managedDirectory,
        bool copyToManagedStorage)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return null;
        }

        string normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!copyToManagedStorage ||
            StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(normalizedSourcePath) ||
            StorageMigrationNativeMethods.IsAppExecutionAliasReparsePoint(normalizedSourcePath) ||
            DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(normalizedSourcePath))
        {
            return CreateAttachment(normalizedSourcePath, TodoAttachment.LinkedStorageMode);
        }

        Directory.CreateDirectory(managedDirectory);
        string destinationPath = FileService.GetAvailablePath(
            Path.Combine(managedDirectory, Path.GetFileName(normalizedSourcePath)));
        try
        {
            await Task.Run(() => ClipboardStorageFileOps.CopyFileOverwrite(normalizedSourcePath, destinationPath));
        }
        catch
        {
            return null;
        }

        return CreateAttachment(destinationPath, TodoAttachment.ManagedStorageMode);
    }

    public static async Task<TodoAttachment?> SaveStreamAsync(
        Stream source,
        string? fileName,
        string managedDirectory,
        CancellationToken cancellationToken = default)
    {
        if (source is null || !source.CanRead)
        {
            return null;
        }

        Directory.CreateDirectory(managedDirectory);
        string normalizedName = FileService.SanitizeFileSystemName(Path.GetFileName(fileName));
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            normalizedName = FormattableString.Invariant($"Attachment-{DateTime.Now:yyyyMMdd-HHmmss}");
        }

        string destinationPath = FileService.GetAvailablePath(Path.Combine(managedDirectory, normalizedName));
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);
        await source.CopyToAsync(destination, cancellationToken);
        return CreateAttachment(destinationPath, TodoAttachment.ManagedStorageMode);
    }

    public static string GetAttachmentType(string? path)
    {
        string extension = string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.GetExtension(path);
        return extension.ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tiff" or ".tif" or ".heic" or ".heif" => "image",
            ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" => "video",
            ".pdf" => "pdf",
            _ => "file"
        };
    }

    /// <summary>
    /// Deletes a managed attachment copy when — and only when — the path is
    /// provably inside the managed attachment tree. The persisted
    /// IsManagedCopy flag alone is not proof of ownership: a stale or
    /// hand-edited store could point that flag at a user's original file, so
    /// anything outside the managed root is always kept. Deletion delegates
    /// to the caller's recycle kernel (the file-safety service recycling the
    /// file); without a kernel the copy is kept — fail-safe.
    /// </summary>
    public static async Task<bool> TryDeleteManagedCopyAsync(
        string filePath,
        string managedRootDirectory,
        Func<string, Task<bool>>? recycleFileAsync)
    {
        try
        {
            string fullRoot = Path.GetFullPath(managedRootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(filePath);
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
            {
                App.Log(
                    $"[AttachmentStorage] Kept attachment file outside the managed tree: '{filePath}'");
                return false;
            }

            if (recycleFileAsync is null)
            {
                App.Log(
                    $"[AttachmentStorage] No recycle kernel available; kept managed attachment copy: '{filePath}'");
                return false;
            }

            return await recycleFileAsync(fullPath);
        }
        catch (Exception ex)
        {
            App.Log($"[AttachmentStorage] Failed to delete managed attachment '{filePath}': {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Recycles unreferenced managed attachment copies under
    /// <paramref name="managedRootDirectory"/> via <paramref name="recycleFileAsync"/>
    /// and prunes any emptied <c>&lt;itemId&gt;</c> bucket directories.
    /// </summary>
    public static async Task<int> RecycleUnreferencedManagedCopiesAsync(
        string managedRootDirectory,
        IReadOnlySet<string> referencedPaths,
        Func<string, Task<bool>>? recycleFileAsync,
        IReadOnlySet<string>? knownTombstoneItemIds = null,
        TimeSpan? unknownDirectoryGracePeriod = null)
    {
        if (recycleFileAsync is null || string.IsNullOrWhiteSpace(managedRootDirectory))
        {
            return 0;
        }

        IReadOnlyList<string> candidates = AttachmentCleanupFileOps.FindUnreferencedManagedFiles(
            managedRootDirectory,
            referencedPaths,
            knownTombstoneItemIds,
            unknownDirectoryGracePeriod);
        int recycledCount = 0;
        foreach (string candidate in candidates)
        {
            if (await TryDeleteManagedCopyAsync(candidate, managedRootDirectory, recycleFileAsync))
            {
                recycledCount++;
            }
        }

        AttachmentCleanupFileOps.RemoveEmptyManagedSubdirectories(managedRootDirectory);
        return recycledCount;
    }

    private static TodoAttachment CreateAttachment(string path, string storageMode)
    {
        string? managedRel = string.Equals(storageMode, TodoAttachment.ManagedStorageMode, StringComparison.Ordinal)
            ? TryComputeDataRelativePath(path)
            : null;
        return new TodoAttachment
        {
            FilePath = path,
            ManagedRelativePath = managedRel,
            DisplayName = Path.GetFileName(path),
            Type = GetAttachmentType(path),
            StorageMode = storageMode,
            AddedAt = DateTimeOffset.UtcNow
        };
    }

    internal static string? TryComputeDataRelativePath(string? fullPath, string? dataDirectoryOverride = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        try
        {
            string dataDir = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(dataDirectoryOverride ?? DeskBoxDataPathService.Current.DataDirectory));
            string normalizedFile = Path.GetFullPath(fullPath);
            string prefix = dataDir + Path.DirectorySeparatorChar;
            if (normalizedFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string rel = normalizedFile[prefix.Length..].Replace('\\', '/');
                return IsSafeRelativeDataPath(rel) ? rel : null;
            }

            if (dataDirectoryOverride is null)
            {
                string slashFile = normalizedFile.Replace('\\', '/');
                foreach (string marker in new[] { "/data/widgets/", "/data/quick-capture/" })
                {
                    int idx = slashFile.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string tail = slashFile[(idx + "/data/".Length)..];
                        if (IsSafeRelativeDataPath(tail))
                        {
                            return tail;
                        }
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? TryHealManagedDataPath(
        string? storedPath,
        string? managedRelativePath,
        string? currentDataDirectory,
        out string? resolvedRelativePath)
    {
        resolvedRelativePath = NormalizeRelativeDataPath(managedRelativePath);
        if (string.IsNullOrWhiteSpace(currentDataDirectory))
        {
            return storedPath;
        }

        string normalizedDataDir;
        try
        {
            normalizedDataDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDataDirectory));
        }
        catch
        {
            return storedPath;
        }

        // 1. Heal from explicit ManagedRelativePath when present.
        if (resolvedRelativePath is not null)
        {
            string candidate = Path.GetFullPath(
                Path.Combine(normalizedDataDir, resolvedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (candidate.StartsWith(normalizedDataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(storedPath))
        {
            return storedPath;
        }

        // 2. Backfill ManagedRelativePath when storedPath already sits under currentDataDirectory.
        if (TryComputeDataRelativePath(storedPath, normalizedDataDir) is { } currentRel)
        {
            resolvedRelativePath = currentRel;
            return Path.GetFullPath(storedPath);
        }

        // 3. Legacy fallback: if storedPath does not exist at its old location, probe known data-relative tails.
        if (!File.Exists(storedPath))
        {
            string slashPath = storedPath.Replace('\\', '/');
            ReadOnlySpan<string> markers = ["/data/widgets/", "/data/quick-capture/", "/widgets/", "/quick-capture/"];
            foreach (string marker in markers)
            {
                int idx = slashPath.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    continue;
                }

                string tail = marker.StartsWith("/data/", StringComparison.OrdinalIgnoreCase)
                    ? slashPath[(idx + "/data/".Length)..]
                    : slashPath[(idx + 1)..];
                if (!IsSafeRelativeDataPath(tail))
                {
                    continue;
                }

                string candidate = Path.GetFullPath(
                    Path.Combine(normalizedDataDir, tail.Replace('/', Path.DirectorySeparatorChar)));
                if (candidate.StartsWith(normalizedDataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(candidate))
                {
                    resolvedRelativePath = tail;
                    return candidate;
                }
            }
        }

        return storedPath;
    }

    internal static void HealManagedAttachment(TodoAttachment attachment, string? currentDataDirectory)
    {
        if (!attachment.IsManagedCopy)
        {
            attachment.ManagedRelativePath = null;
            return;
        }

        string? healed = TryHealManagedDataPath(
            attachment.FilePath,
            attachment.ManagedRelativePath,
            currentDataDirectory,
            out string? rel);
        if (!string.IsNullOrWhiteSpace(healed))
        {
            attachment.FilePath = healed;
        }

        attachment.ManagedRelativePath = rel;
    }

    private static string? NormalizeRelativeDataPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        string normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        return IsSafeRelativeDataPath(normalized) ? normalized : null;
    }

    private static bool IsSafeRelativeDataPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Contains(':', StringComparison.Ordinal) ||
            relativePath.StartsWith('/'))
        {
            return false;
        }

        foreach (string seg in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is "." or "..")
            {
                return false;
            }
        }

        return true;
    }
}
