namespace DeskBox.Platform;

/// <summary>
/// Prunes stale diagnostic crash/hang dumps older than the retention window so
/// legacy multi-hundred-megabyte minidumps do not accumulate permanently on disk.
/// </summary>
internal static class StaleCrashDumpCleaner
{
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(14);
    private static int s_ranThisSession;

    internal static (int DeletedFiles, long ReclaimedBytes) TryPruneExpiredCrashDumpsOnce(
        string? dataDirectory,
        TimeSpan? retention = null) =>
        TryPruneExpiredCrashDumpsOnce(rootDirectory: null, dataDirectory, retention);

    internal static (int DeletedFiles, long ReclaimedBytes) TryPruneExpiredCrashDumpsOnce(
        string? rootDirectory,
        string? dataDirectory,
        TimeSpan? retention = null)
    {
        if (Interlocked.Exchange(ref s_ranThisSession, 1) != 0)
        {
            return (0, 0);
        }

        TimeSpan effectiveRetention = retention ?? DefaultRetention;
        int totalDeleted = 0;
        long totalBytes = 0;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void PruneCandidateRoot(string? baseDir)
        {
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                return;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(baseDir);
            }
            catch
            {
                return;
            }

            if (!visited.Add(normalized))
            {
                return;
            }

            (int deleted, long bytes) = PruneExpiredCrashDumps(normalized, effectiveRetention);
            totalDeleted += deleted;
            totalBytes += bytes;
        }

        PruneCandidateRoot(rootDirectory);
        PruneCandidateRoot(dataDirectory);
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            try
            {
                string trimmed = dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(Path.GetFileName(trimmed), "data", StringComparison.OrdinalIgnoreCase))
                {
                    PruneCandidateRoot(Path.GetDirectoryName(trimmed));
                }
            }
            catch
            {
            }
        }

        return (totalDeleted, totalBytes);
    }

    internal static (int DeletedFiles, long ReclaimedBytes) PruneExpiredCrashDumps(
        string? dataDirectory,
        TimeSpan retention)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return (0, 0);
        }

        string dumpsDir = Path.Combine(dataDirectory, "dumps");
        if (!Directory.Exists(dumpsDir))
        {
            return (0, 0);
        }

        int deletedCount = 0;
        long reclaimedBytes = 0;
        DateTime cutoffUtc = DateTime.UtcNow - (retention <= TimeSpan.Zero ? DefaultRetention : retention);

        try
        {
            foreach (string dumpPath in Directory.EnumerateFiles(dumpsDir, "*.dmp", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(dumpPath))
                    {
                        continue;
                    }

                    var info = new FileInfo(dumpPath);
                    if (!info.Exists || info.LastWriteTimeUtc > cutoffUtc)
                    {
                        continue;
                    }

                    long length = info.Length;
                    CustomWidgetStorageFileOps.DeleteFileIfExists(dumpPath);
                    deletedCount++;
                    reclaimedBytes += length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return (deletedCount, reclaimedBytes);
    }
}
