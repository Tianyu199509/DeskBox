using DeskBox.Platform;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Services.Distribution;

// An in-process hint for the single activation that created a checkpoint.
// A timestamp, size or path is never sufficient to reuse a digest. If the
// filesystem cannot supply a change sequence we must read the contents.
internal readonly record struct UpgradeFileVersion(
    FileService.FileTransferSourceIdentity Identity, long ChangeTime, long Usn)
{
    internal bool CanReuse => Identity.FileId is { } id && id != default &&
        Identity.VolumeSerialNumber != 0 && Identity.CreationTimeUtc != null && ChangeTime > 0 && Usn > 0;

    internal static unsafe UpgradeFileVersion? TryRead(SafeFileHandle handle)
    {
        if (FileService.IdentityFromHandle(handle) is not { } id) return null;
        long changed = 0, sequence = 0;
        if (FileTransferNativeMethods.GetHistoryBasicInfo(handle, 0, out var info,
                sizeof(FileTransferNativeMethods.FileBasicInfo)))
        {
            if (((FileAttributes)info.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new ManagedPathException("Unexpected checkpoint input.");
            changed = info.ChangeTime;
            if (changed > 0)
            {
                try
                {
                    if (!StorageMigrationNativeMethods.TryReadFileUsn(handle.DangerousGetHandle(), out sequence))
                        sequence = 0;
                }
                finally { GC.KeepAlive(handle); }
            }
        }
        return new UpgradeFileVersion(id, changed, sequence);
    }
}

internal sealed class UpgradeFileDigests
{
    private readonly Dictionary<string, (UpgradeFileVersion Version, byte[] Digest)> _entries =
        new(StringComparer.Ordinal);

    internal int Count => _entries.Count;
    internal int Reused { get; private set; }

    internal void Remember(string relativePath, UpgradeFileVersion version, byte[] digest)
    {
        if (version.CanReuse && digest.Length == System.Security.Cryptography.SHA256.HashSizeInBytes)
            _entries.Add(relativePath, (version, digest));
    }

    internal byte[]? Find(string relativePath, SafeFileHandle handle)
    {
        if (!_entries.TryGetValue(relativePath, out var entry) ||
            UpgradeFileVersion.TryRead(handle) != entry.Version) return null;
        Reused++;
        return entry.Digest;
    }
}
