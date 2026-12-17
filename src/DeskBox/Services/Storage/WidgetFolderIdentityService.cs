using System.Globalization;
using System.Runtime.InteropServices;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Services.Storage;

internal readonly record struct WidgetFolderObjectIdentity(
    ulong VolumeSerialNumber,
    ulong FileIdHigh,
    ulong FileIdLow)
{
    public bool IsValid =>
        VolumeSerialNumber != 0 &&
        (FileIdHigh != 0 || FileIdLow != 0);
}

internal enum LogicalDirectoryEntryState
{
    Present,
    Missing,
    AccessDenied,
    VolumeUnavailable
}

internal enum FolderIdentityResolutionKind
{
    NotFound,
    Found,
    MovedToRecycleBin,
    VolumeUnavailable
}

internal readonly record struct FolderIdentityResolution(
    FolderIdentityResolutionKind Kind,
    string? Path = null);

/// <summary>
/// Tracks stable filesystem object identities (<c>VolumeSerialNumber + FILE_ID_128</c>)
/// for file-widget root directories so external Explorer/CLI/offline renames can
/// rebind accurately without confusing unplugged drives, junctions, or recycled folders.
/// </summary>
internal static class WidgetFolderIdentityService
{
    internal const string MetadataKey = "mappedFolderIdentity";
    private const string VersionPrefix = "v1:";

    private const uint ShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeSystem = 0x00000004;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    private static readonly HashSet<string> RecycleBinSegmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "RECYCLER"
    };

    private static readonly HashSet<string> ExcludedAncestorSegmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System Volume Information",
        "$WinREAgent",
        "Config.Msi",
        "Recovery",
        "PerfLogs",
        "MSOCache",
        "Documents and Settings",
        ".Trash",
        ".Trashes"
    };

    public static bool TryGetPersistedIdentity(
        WidgetConfig config,
        out WidgetFolderObjectIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(config);
        identity = default;
        if (config.Metadata is null ||
            !config.Metadata.TryGetValue(MetadataKey, out string? raw) ||
            string.IsNullOrWhiteSpace(raw) ||
            !raw.StartsWith(VersionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> payload = raw.AsSpan(VersionPrefix.Length);
        int firstColon = payload.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> rest = payload[(firstColon + 1)..];
        int secondColon = rest.IndexOf(':');
        if (secondColon <= 0)
        {
            return false;
        }

        if (!ulong.TryParse(payload[..firstColon], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong volume) ||
            !ulong.TryParse(rest[..secondColon], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong high) ||
            !ulong.TryParse(rest[(secondColon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong low))
        {
            return false;
        }

        var parsed = new WidgetFolderObjectIdentity(volume, high, low);
        if (!parsed.IsValid)
        {
            return false;
        }

        identity = parsed;
        return true;
    }

    public static bool SetPersistedIdentity(
        WidgetConfig config,
        WidgetFolderObjectIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!identity.IsValid)
        {
            return false;
        }

        string formatted = string.Create(
            CultureInfo.InvariantCulture,
            $"{VersionPrefix}{identity.VolumeSerialNumber:X16}:{identity.FileIdHigh:X16}:{identity.FileIdLow:X16}");
        config.Metadata ??= [];
        if (config.Metadata.TryGetValue(MetadataKey, out string? existing) &&
            string.Equals(existing, formatted, StringComparison.Ordinal))
        {
            return false;
        }

        config.Metadata[MetadataKey] = formatted;
        return true;
    }

    public static bool ClearPersistedIdentity(WidgetConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Metadata?.Remove(MetadataKey) == true;
    }

    /// <summary>
    /// Path-first rule: whenever the configured logical folder currently exists,
    /// refresh its stored object identity to match the live directory on disk.
    /// </summary>
    public static bool RefreshPersistedIdentityIfPresent(WidgetConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.MappedFolderPath))
        {
            return false;
        }

        return TryCaptureDirectoryIdentity(config.MappedFolderPath, out WidgetFolderObjectIdentity current) &&
               SetPersistedIdentity(config, current);
    }

    /// <summary>
    /// Probes the logical path itself (without traversing junctions/symlinks) using
    /// <c>dwDesiredAccess: 0</c> so cloud placeholders are never hydrated and dynamic
    /// junctions (e.g. Scoop's <c>current</c>) report <see cref="LogicalDirectoryEntryState.Present"/>
    /// even while their target is being swapped.
    /// </summary>
    public static LogicalDirectoryEntryState ProbeLogicalDirectoryEntry(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return LogicalDirectoryEntryState.Missing;
        }

        try
        {
            string fullPath = Path.GetFullPath(directoryPath);
            using SafeFileHandle handle = FileTransferNativeMethods.CreateFileW(
                StorageMigrationNativeMethods.Extended(fullPath),
                dwDesiredAccess: 0,
                ShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                if (FileTransferNativeMethods.GetFileInformationByHandle(
                        handle,
                        out FileTransferNativeMethods.ByHandleFileInformation info) &&
                    (info.FileAttributes & FileAttributeDirectory) == 0)
                {
                    // A plain file now occupies the path where a directory used to be.
                    return LogicalDirectoryEntryState.Missing;
                }

                return LogicalDirectoryEntryState.Present;
            }

            int err = Marshal.GetLastWin32Error();
            if (err == ErrorAccessDenied)
            {
                return LogicalDirectoryEntryState.AccessDenied;
            }

            if (err is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                return LogicalDirectoryEntryState.VolumeUnavailable;
            }

            // Distinguish "missing folder on an online drive" from "entire drive/UNC root offline".
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root) || !IsDirectoryHandleReachable(root))
            {
                return LogicalDirectoryEntryState.VolumeUnavailable;
            }

            return LogicalDirectoryEntryState.Missing;
        }
        catch (UnauthorizedAccessException)
        {
            return LogicalDirectoryEntryState.AccessDenied;
        }
        catch
        {
            return LogicalDirectoryEntryState.VolumeUnavailable;
        }
    }

    public static bool TryCaptureDirectoryIdentity(
        string? directoryPath,
        out WidgetFolderObjectIdentity identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            string extendedPath = StorageMigrationNativeMethods.Extended(Path.GetFullPath(directoryPath));
            using SafeFileHandle handle = FileTransferNativeMethods.CreateFileW(
                extendedPath,
                dwDesiredAccess: 0,
                ShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return false;
            }

            return TryCaptureDirectoryIdentityFromHandle(handle, out identity);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryCaptureDirectoryIdentityFromHandle(
        SafeFileHandle handle,
        out WidgetFolderObjectIdentity identity)
    {
        identity = default;
        if (handle.IsInvalid ||
            !FileTransferNativeMethods.GetFileInformationByHandle(
                handle,
                out FileTransferNativeMethods.ByHandleFileInformation info) ||
            (info.FileAttributes & FileAttributeDirectory) == 0)
        {
            return false;
        }

        if (FileService.IdentityFromHandle(handle) is not { FileId: { } fileId } raw ||
            raw.VolumeSerialNumber == 0 ||
            (fileId.High == 0 && fileId.Low == 0))
        {
            return false;
        }

        identity = new WidgetFolderObjectIdentity(raw.VolumeSerialNumber, fileId.High, fileId.Low);
        return true;
    }

    /// <summary>
    /// Validates whether a candidate folder path is a legitimate user directory
    /// rather than <c>$RECYCLE.BIN</c>, a system metadata tree, or a DeskBox
    /// internal staging/temporary folder.
    /// </summary>
    public static bool IsAcceptableRenameTargetPath(
        string? candidatePath,
        bool enforceManagedStorageRules,
        out bool isRecycleBin)
    {
        isRecycleBin = false;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return false;
        }

        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        string trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        if (string.Equals(trimmed, trimmedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> relative = trimmed.AsSpan(trimmedRoot.Length).TrimStart(['\\', '/']);
        while (!relative.IsEmpty)
        {
            int sep = relative.IndexOfAny('\\', '/');
            ReadOnlySpan<char> segment = sep >= 0 ? relative[..sep] : relative;
            relative = sep >= 0 ? relative[(sep + 1)..] : ReadOnlySpan<char>.Empty;
            if (segment.IsEmpty)
            {
                continue;
            }

            string segStr = segment.ToString();
            if (RecycleBinSegmentNames.Contains(segStr))
            {
                isRecycleBin = true;
                return false;
            }

            if (ExcludedAncestorSegmentNames.Contains(segStr) ||
                segStr.StartsWith(".deskbox-", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segStr, ManagedStorageMigrationService.TemporaryFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (enforceManagedStorageRules &&
            ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                trimmed,
                ManagedStorageMigrationService.TemporaryFolderName))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(trimmed))
            {
                return false;
            }

            FileAttributes attributes = File.GetAttributes(trimmed);
            if ((attributes & FileAttributeDirectoryTag()) == 0 ||
                ((FileAttributes)attributes & FileAttributes.System) != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;

        static FileAttributes FileAttributeDirectoryTag() => FileAttributes.Directory;
    }

    public static FolderIdentityResolution ResolveMissingFolderByIdentity(
        string missingPath,
        WidgetFolderObjectIdentity expectedIdentity,
        IReadOnlySet<string>? claimedPaths = null,
        bool allowVolumeWideLookup = true)
    {
        if (string.IsNullOrWhiteSpace(missingPath) || !expectedIdentity.IsValid)
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        string fullMissing;
        try
        {
            fullMissing = Path.TrimEndingDirectorySeparator(Path.GetFullPath(missingPath));
        }
        catch
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        string? root = Path.GetPathRoot(fullMissing);
        if (string.IsNullOrWhiteSpace(root) || !IsDirectoryHandleReachable(root))
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.VolumeUnavailable);
        }

        // Pass 1: Check direct siblings in the immediate parent directory first.
        // This preserves user-visible SUBST / mount-point / UNC prefixes and works
        // even on filesystems that only expose 64-bit file indices without OpenFileById.
        string? parentDir = Path.GetDirectoryName(fullMissing);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            try
            {
                foreach (string sibling in Directory.EnumerateDirectories(parentDir))
                {
                    string normalizedSibling = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sibling));
                    if (claimedPaths?.Contains(normalizedSibling) == true)
                    {
                        continue;
                    }

                    if (!IsAcceptableRenameTargetPath(normalizedSibling, enforceManagedStorageRules: false, out _))
                    {
                        continue;
                    }

                    if (TryCaptureDirectoryIdentity(normalizedSibling, out WidgetFolderObjectIdentity siblingId) &&
                        siblingId == expectedIdentity)
                    {
                        return new FolderIdentityResolution(FolderIdentityResolutionKind.Found, normalizedSibling);
                    }
                }
            }
            catch
            {
                // Fall through to volume-level lookup when parent enumeration fails.
            }
        }

        if (!allowVolumeWideLookup)
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        // Pass 2: O(1) NTFS/ReFS volume-level lookup via OpenFileById + GetFinalPathNameByHandleW.
        string hintDir = !string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir)
            ? parentDir
            : root;
        if (!TryResolveDirectoryPathByObjectId(hintDir, expectedIdentity, out string resolvedPath))
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        string normalizedResolved = Path.TrimEndingDirectorySeparator(resolvedPath);
        if (!IsAcceptableRenameTargetPath(normalizedResolved, enforceManagedStorageRules: false, out bool isRecycleBin))
        {
            return isRecycleBin
                ? new FolderIdentityResolution(FolderIdentityResolutionKind.MovedToRecycleBin, normalizedResolved)
                : new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        if (claimedPaths?.Contains(normalizedResolved) == true)
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        // Re-verify identity at the resolved path to close any concurrent rename race.
        if (!TryCaptureDirectoryIdentity(normalizedResolved, out WidgetFolderObjectIdentity verified) ||
            verified != expectedIdentity)
        {
            return new FolderIdentityResolution(FolderIdentityResolutionKind.NotFound);
        }

        return new FolderIdentityResolution(FolderIdentityResolutionKind.Found, normalizedResolved);
    }

    private static bool IsDirectoryHandleReachable(string directoryPath)
    {
        try
        {
            using SafeFileHandle handle = FileTransferNativeMethods.CreateFileW(
                StorageMigrationNativeMethods.Extended(Path.GetFullPath(directoryPath)),
                dwDesiredAccess: 0,
                ShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            return !handle.IsInvalid;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool TryResolveDirectoryPathByObjectId(
        string volumeHintDirectory,
        WidgetFolderObjectIdentity expectedIdentity,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        try
        {
            using SafeFileHandle volumeHint = FileTransferNativeMethods.CreateFileW(
                StorageMigrationNativeMethods.Extended(Path.GetFullPath(volumeHintDirectory)),
                dwDesiredAccess: 0,
                ShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            if (volumeHint.IsInvalid)
            {
                return false;
            }

            var descriptor = new FileTransferNativeMethods.FileIdDescriptor
            {
                Size = (uint)sizeof(FileTransferNativeMethods.FileIdDescriptor),
                Type = FileTransferNativeMethods.ExtendedFileIdType,
                FileIdLow = expectedIdentity.FileIdLow,
                FileIdHigh = expectedIdentity.FileIdHigh
            };

            SafeFileHandle targetHandle = FileTransferNativeMethods.OpenFileById(
                volumeHint,
                ref descriptor,
                dwDesiredAccess: 0,
                ShareReadWriteDelete,
                IntPtr.Zero,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint);
            if (targetHandle.IsInvalid && expectedIdentity.FileIdHigh == 0)
            {
                targetHandle.Dispose();
                descriptor.Type = FileTransferNativeMethods.FileIdType;
                targetHandle = FileTransferNativeMethods.OpenFileById(
                    volumeHint,
                    ref descriptor,
                    dwDesiredAccess: 0,
                    ShareReadWriteDelete,
                    IntPtr.Zero,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint);
            }

            using (targetHandle)
            {
                if (targetHandle.IsInvalid ||
                    !TryCaptureDirectoryIdentityFromHandle(targetHandle, out WidgetFolderObjectIdentity handleIdentity) ||
                    handleIdentity != expectedIdentity)
                {
                    return false;
                }

                return TryGetNormalizedFinalPathByHandle(targetHandle, out resolvedPath);
            }
        }
        catch
        {
            return false;
        }
    }

    internal static unsafe bool TryGetNormalizedFinalPathByHandle(
        SafeFileHandle handle,
        out string finalPath)
    {
        finalPath = string.Empty;
        char[] buffer = new char[512];
        uint length;
        fixed (char* ptr = buffer)
        {
            length = FileTransferNativeMethods.GetFinalPathNameByHandle(handle, ptr, (uint)buffer.Length, 0);
        }

        if (length == 0)
        {
            return false;
        }

        if (length >= buffer.Length)
        {
            buffer = new char[(int)length + 1];
            fixed (char* ptr = buffer)
            {
                length = FileTransferNativeMethods.GetFinalPathNameByHandle(handle, ptr, (uint)buffer.Length, 0);
            }
        }

        if (length == 0 || length >= buffer.Length)
        {
            return false;
        }

        string raw = new(buffer, 0, (int)length);
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            finalPath = @"\\" + raw[8..];
        }
        else if (raw.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            finalPath = raw[4..];
        }
        else
        {
            finalPath = raw;
        }

        return !string.IsNullOrWhiteSpace(finalPath);
    }
}
