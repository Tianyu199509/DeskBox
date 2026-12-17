using DeskBox.Platform;
using DeskBox.Services.DragDrop;

namespace DeskBox.Services;

public sealed partial class FileService
{
    // Keep the change stamp separate from transfer identity. A Shell rename or
    // recycle legitimately changes it; undo must use the stamp of the new object.
    internal readonly record struct HistoryStamp(
        FileTransferSourceIdentity Identity, long ChangeTime, long Usn, string? ContentDigest);

    internal static unsafe HistoryStamp? ReadHistoryStamp(string path, bool useChangeJournal = true)
    {
        try
        {
            using var handle = FileTransferNativeMethods.CreateFileW(
                StorageMigrationNativeMethods.Extended(Path.GetFullPath(path)),
                0x80 /* FILE_READ_ATTRIBUTES */, ShareRead | ShareWrite | ShareDelete,
                IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid ||
                !FileTransferNativeMethods.GetHistoryBasicInfo(handle, 0, out var basic,
                    sizeof(FileTransferNativeMethods.FileBasicInfo)) || basic.ChangeTime <= 0 ||
                (basic.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                IdentityFromHandle(handle) is not { FileId: not null, VolumeSerialNumber: not 0 } identity)
                return null;
            // Length, write time and ChangeTime can all collide inside one clock tick.
            // Read the change sequence on the same object as the identity, not by path.
            if (useChangeJournal &&
                StorageMigrationNativeMethods.TryReadFileUsn(handle.DangerousGetHandle(), out long usn) && usn > 0)
                return new HistoryStamp(identity, basic.ChangeTime, usn, null);

            if ((basic.FileAttributes & (uint)FileAttributes.Directory) != 0)
                return new HistoryStamp(identity, basic.ChangeTime, 0, null);

            // On a volume without USNs, only trust a readable, stable file. Do not
            // follow a reparse point, recall cloud placeholders or race a writer.
            if ((basic.FileAttributes & (uint)FileAttributes.Offline) != 0) return null;
            using var reader = FileTransferNativeMethods.CreateFileW(
                StorageMigrationNativeMethods.Extended(Path.GetFullPath(path)),
                GenericReadAccess, ShareRead, IntPtr.Zero, OpenExisting,
                FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
            if (reader.IsInvalid || IdentityFromHandle(reader) != identity) return null;
            using var stream = new FileStream(reader, FileAccess.Read);
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            if (!FileTransferNativeMethods.GetHistoryBasicInfo(reader, 0, out var after,
                    sizeof(FileTransferNativeMethods.FileBasicInfo)) || after.ChangeTime != basic.ChangeTime)
                return null;
            return new HistoryStamp(identity, basic.ChangeTime, 0, digest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    internal static bool MatchesRestoredEntry(FileTransferSourceIdentity expected,
        FolderCopyReceipt? tree, HistoryStamp restored, FolderCopyReceipt? restoredTree)
    {
        // Shell may reset attributes on every descendant. Only while crossing
        // that boundary, compare IDs, paths, lengths and last-write times.
        return SourceIdentityMatches(restored.Identity, expected) &&
            (tree is null ? restoredTree is null :
                restoredTree is not null && tree.MatchesSnapshot(restoredTree, acrossShellRestore: true));
    }

    internal static bool DestinationIsVacant(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return false;
    }

    // Undoing a copy and redoing a recycle must never degrade to a permanent
    // delete. Use the non-interactive sink which vetoes Shell fallback.
    internal static Task<ShellDeleteOutcome?> RecycleUnchangedAsync(
        IReadOnlyList<(string Path, FileTransferSourceIdentity Identity)> entries,
        Func<string, bool>? verify = null) =>
        Task.Run(() =>
        {
            if (entries.Count == 0) return null;
            foreach (var (path, identity) in entries)
            {
                StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(path);
                if (IsNetworkVolumePath(path) || !FileOperationNativeMethods.CanHeadlessRecyclePath(path) ||
                    !SourceFileMatchesIdentity(path, identity) || verify?.Invoke(path) == false)
                    return null;
            }

            ShellDeleteOutcome? outcome = null;
            DeleteEntriesWithShell(entries.Select(item => item.Path).ToArray(), IntPtr.Zero,
                allowUndo: true, onOutcome: result => outcome = result, requireAllSources: true,
                verifyBeforeRecycle: verify);
            return outcome;
        });
}
