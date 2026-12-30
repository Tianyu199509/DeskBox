using DeskBox.Platform;

namespace DeskBox.Services;

// A restored .bak can be older than the files on disk. On the next launch
// it looks like an ordinary primary, even if it never listed those files.
// Retain the same evidence as a quarantined list before restoring or
// initializing a missing primary. Never store paths or user data here.
internal static class AttachmentRecoveryGuard
{
    private const string MissingList = ".attachments-unverified";

    internal static void BeforeMissingList(string primary, string attachments, string? originals = null)
    {
        if (!HasData(attachments) && (originals is null || !HasData(originals))) return;
        string marker = primary + MissingList;
        if (File.Exists(marker)) return;
        using var lease = ManagedOutputDirectory.Pin(Path.GetDirectoryName(Path.GetFullPath(primary))!, create: false);
        FileStream created;
        try
        {
            created = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException) when (File.Exists(marker)) { return; }
        using (created)
        {
            created.WriteByte(1);
            created.Flush(flushToDisk: true);
        }
    }

    private static bool HasData(string directory)
    {
        var attributes = ManagedPath.Attributes(directory);
        return attributes is { } flags && ((flags & FileAttributes.ReparsePoint) != 0 ||
            Directory.EnumerateFileSystemEntries(directory).Any());
    }

    internal static bool RequiresExplicitRelease(string primary)
    {
        try
        {
            string directory = Path.GetDirectoryName(primary)!;
            string leaf = Path.GetFileName(primary);
            return Directory.EnumerateFiles(directory, leaf + ".*").Any(path =>
                path.Equals(primary + MissingList, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(primary + ".corrupt-", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(primary + ".bak.corrupt-", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(primary + ".future-v", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
