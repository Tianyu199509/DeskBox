namespace DeskBox.Services;

/// <summary>Session-only proof of the contents of a newly copied folder.
/// Reparse points, unreadable branches and over-budget trees fail closed.</summary>
internal sealed class FolderCopyReceipt
{
    private const int EntryLimit = 4096;
    private readonly Dictionary<string, FileService.HistoryStamp> _entries =
        new(StringComparer.Ordinal);

    internal static bool DestinationAbsent(FileService.FileTransferPlan plan) =>
        FileService.DestinationIsVacant(plan.DestinationPath);

    internal static FolderCopyReceipt? Capture(string root)
    {
        try
        {
            if (!Directory.Exists(root) || FileService.IsFileSystemLink(root)) return null;
            var receipt = new FolderCopyReceipt();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out string? folder))
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                {
                    var flags = File.GetAttributes(path);
                    if ((flags & FileAttributes.ReparsePoint) != 0 || receipt._entries.Count >= EntryLimit ||
                        FileService.ReadHistoryStamp(path) is not { } identity) return null;
                    receipt._entries.Add(Path.GetRelativePath(root, path), identity);
                    if ((flags & FileAttributes.Directory) != 0) pending.Push(path);
                }
            }
            return receipt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal bool Matches(string path) =>
        Capture(path) is { } other && MatchesSnapshot(other);

    internal bool MatchesSnapshot(FolderCopyReceipt other, bool acrossShellRestore = false) =>
        _entries.Count == other._entries.Count &&
        _entries.All(pair => other._entries.TryGetValue(pair.Key, out var current) &&
            (acrossShellRestore
                ? FileService.SourceIdentityMatches(current.Identity, pair.Value.Identity) &&
                  (pair.Value.ContentDigest is null || current.ContentDigest == pair.Value.ContentDigest)
                : current == pair.Value));

    // Version 2 includes the change sequence or a content fingerprint. Verify
    // old move receipts with their original wire format. Sibling files may
    // change: only the parent's identity is part of the receipt.
    internal static string? MoveProof(string destination, string source, bool? includeParent = null, bool legacy = false)
    {
        if (FileService.ReadHistoryStamp(destination) is not { } root) return null;
        string? parent = Path.GetDirectoryName(source);
        bool parentRequired = includeParent ?? Directory.Exists(parent);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        if (parentRequired)
        {
            if (parent is null || !FileService.TryResolveExistingPathForTraversal(parent, out string resolved) ||
                FileService.TryCaptureSourceIdentity(resolved) is not { FileId: { } fileId } parentIdentity)
                return null;
            writer.Write(parentIdentity.VolumeSerialNumber);
            writer.Write(fileId.High);
            writer.Write(fileId.Low);
        }
        WriteStamp(root);
        if (Directory.Exists(destination))
        {
            if (Capture(destination) is not { } tree) return null;
            foreach (var pair in tree._entries.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                writer.Write(pair.Key);
                WriteStamp(pair.Value);
            }
        }
        writer.Flush();
        return (parentRequired ? "p" : "m") + (legacy ? "1:" : "2:") +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));

        void WriteStamp(FileService.HistoryStamp stamp)
        {
            writer.Write(stamp.Identity.VolumeSerialNumber);
            writer.Write(stamp.Identity.FileId!.Value.High);
            writer.Write(stamp.Identity.FileId.Value.Low);
            writer.Write(stamp.Identity.Length);
            writer.Write(stamp.Identity.LastWriteTimeUtc.Ticks);
            writer.Write(stamp.ChangeTime);
            if (!legacy)
            {
                writer.Write(stamp.Usn);
                writer.Write(stamp.ContentDigest ?? string.Empty);
            }
        }
    }
}
