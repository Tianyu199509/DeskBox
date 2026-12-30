namespace DeskBox.Platform;

/// <summary>Metadata-only identity for locally cached artwork and shortcut targets.</summary>
internal readonly record struct FileArtworkVersion(
    long Length, long WriteTicks, long CreationTicks, long ChangeTime, ulong Volume, Guid FileId)
{
    internal bool IsCloudUnhydrated { get; init; }

    internal static FileArtworkVersion? TryRead(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? Read(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException) { return null; }
    }

    public static unsafe FileArtworkVersion Read(FileInfo file)
    {
        var fallback = new FileArtworkVersion(file.Length, file.LastWriteTimeUtc.Ticks,
            file.CreationTimeUtc.Ticks, 0, 0, default);
        // Keep network and cloud placeholders on the stat-only path. Never
        // follow a reparse point or request file contents to identify an icon.
        if (DriveMediaInterop.HasUnhydratedCloudFileAttributes((uint)file.Attributes))
            return fallback with { IsCloudUnhydrated = true };
        if (file.FullName.StartsWith(@"\\", StringComparison.Ordinal) ||
            (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            return fallback;

        const uint readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, noRecall = 0x00100000;
        using var handle = FileTransferNativeMethods.CreateFileW(
            StorageMigrationNativeMethods.Extended(file.FullName), readAttributes,
            (uint)(FileShare.ReadWrite | FileShare.Delete), 0, openExisting, openReparsePoint | noRecall, 0);
        if (handle.IsInvalid) return fallback;
        if (FileTransferNativeMethods.GetHistoryBasicInfo(handle, 0, out var basic,
                sizeof(FileTransferNativeMethods.FileBasicInfo)))
            fallback = fallback with { ChangeTime = basic.ChangeTime };
        if (!FileTransferNativeMethods.GetFileInformationByHandleEx(handle, 18, out var identity,
                sizeof(FileTransferNativeMethods.FileIdInfo))) return fallback;

        return fallback with
        {
            Volume = identity.VolumeSerialNumber,
            FileId = new Guid(new ReadOnlySpan<byte>(identity.FileId, 16))
        };
    }

    // Before '#' is the cheap directory enumeration stamp used for warm previews.
    public string CacheKey => $"{Length:x}:{WriteTicks:x}#{CreationTicks:x}:{ChangeTime:x}:{Volume:x}:{FileId:N}";
}
