using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class FileService
{
    private const uint OfflineAttribute = 0x00001000;
    private const uint RecallOnOpenAttribute = 0x00040000;
    private const uint RecallOnDataAccessAttribute = 0x00400000;
    private const uint FileAddFileAccess = 0x00000002;
    private const uint FileAddSubdirectoryAccess = 0x00000004;
    private const uint FileAttributesDirectoryMask = 0x00000010;

    internal static bool CanBypassShellForInteractiveTransfer(
        IReadOnlyList<FileTransferPlan> plans,
        bool move,
        CancellationToken cancellationToken = default)
    {
        if (plans is null || plans.Count == 0)
        {
            return false;
        }

        var operations = new List<TransferOperation>(plans.Count);
        foreach (FileTransferPlan plan in plans)
        {
            if (string.IsNullOrWhiteSpace(plan.SourcePath) ||
                string.IsNullOrWhiteSpace(plan.DestinationPath))
            {
                return false;
            }

            string sourcePath = Path.GetFullPath(plan.SourcePath);
            string destinationPath = Path.GetFullPath(plan.DestinationPath);
            operations.Add(new TransferOperation(
                sourcePath,
                destinationPath,
                Directory.Exists(sourcePath)));
        }

        return CanBypassShellForInteractiveTransfer(operations, move, cancellationToken);
    }

    private static bool CanBypassShellForInteractiveTransfer(
        IReadOnlyList<TransferOperation> operations,
        bool move,
        CancellationToken cancellationToken)
    {
        if (operations.Count == 0)
        {
            return false;
        }

#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
        if (AotShellMoveFixture.TryGetOwnedDesktopPath(out _))
        {
            return false;
        }
#endif

        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verifiedDestinationDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (TransferOperation operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Directories, UNC shares, and colliding destinations stay on
            // IFileOperation so nested locks/ACLs, network progress, and
            // Replace/Skip/Compare conflict dialogs keep Explorer UX.
            if (operation.SourceIsDirectory ||
                ShortcutTargetProbe.IsUncPath(operation.SourcePath) ||
                ShortcutTargetProbe.IsUncPath(operation.DestinationPath) ||
                !seenDestinations.Add(operation.DestinationPath) ||
                File.Exists(operation.DestinationPath) ||
                Directory.Exists(operation.DestinationPath))
            {
                return false;
            }

            string? destinationDirectory = Path.GetDirectoryName(operation.DestinationPath);
            if (string.IsNullOrWhiteSpace(destinationDirectory) ||
                DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(destinationDirectory) ||
                (move && DragDrop.StoreVirtualizedPathPolicy.IsCopyOnlyVirtualizedSource([operation.SourcePath])))
            {
                return false;
            }

            if (!verifiedDestinationDirectories.Contains(destinationDirectory))
            {
                if (!CanWriteToDestinationDirectory(destinationDirectory))
                {
                    return false;
                }

                verifiedDestinationDirectories.Add(destinationDirectory);
            }

            if (!CanDirectTransferSourceFile(operation.SourcePath, move))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanWriteToDestinationDirectory(string destinationDirectory)
    {
        try
        {
            string? probeDirectory = Path.GetFullPath(destinationDirectory);
            while (!string.IsNullOrWhiteSpace(probeDirectory) && !Directory.Exists(probeDirectory))
            {
                probeDirectory = Path.GetDirectoryName(probeDirectory);
            }

            if (string.IsNullOrWhiteSpace(probeDirectory))
            {
                return false;
            }

            string extendedDir = StorageMigrationNativeMethods.Extended(probeDirectory);
            using Microsoft.Win32.SafeHandles.SafeFileHandle dirHandle =
                FileTransferNativeMethods.CreateFileW(
                    extendedDir,
                    FileAddFileAccess | FileAddSubdirectoryAccess,
                    ShareRead | ShareWrite | ShareDelete,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics,
                    IntPtr.Zero);
            return !dirHandle.IsInvalid;
        }
        catch
        {
            return false;
        }
    }

    internal static bool NeedsPublicShortcutApproval(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) return true;
        using var handle = FileTransferNativeMethods.CreateFileW(
            StorageMigrationNativeMethods.Extended(path), DeleteAccess,
            ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
            FileFlagOpenReparsePoint, IntPtr.Zero);
        return handle.IsInvalid && Marshal.GetLastWin32Error() == 5;
    }

    private static bool CanDirectTransferSourceFile(string sourcePath, bool move)
    {
        try
        {
            string extendedPath = StorageMigrationNativeMethods.Extended(Path.GetFullPath(sourcePath));
            using (Microsoft.Win32.SafeHandles.SafeFileHandle metadataHandle =
                   FileTransferNativeMethods.CreateFileW(
                       extendedPath,
                       0,
                       ShareRead | ShareWrite | ShareDelete,
                       IntPtr.Zero,
                       OpenExisting,
                       FileFlagOpenReparsePoint | FileFlagBackupSemantics,
                       IntPtr.Zero))
            {
                if (metadataHandle.IsInvalid ||
                    !FileTransferNativeMethods.GetFileInformationByHandle(
                        metadataHandle,
                        out FileTransferNativeMethods.ByHandleFileInformation info))
                {
                    return false;
                }

                const uint ShellDelegatedAttributes =
                    FileAttributesDirectoryMask |
                    ReadOnlyAttribute |
                    OfflineAttribute |
                    RecallOnOpenAttribute |
                    RecallOnDataAccessAttribute;
                if ((info.FileAttributes & ShellDelegatedAttributes) != 0)
                {
                    return false;
                }

                if ((info.FileAttributes & ReparsePointAttribute) != 0)
                {
                    int tagSize = Marshal.SizeOf<FileTransferNativeMethods.FileAttributeTagInfo>();
                    if (!FileTransferNativeMethods.GetFileAttributeTagByHandle(
                            metadataHandle,
                            FileAttributeTagInfoClass,
                            out FileTransferNativeMethods.FileAttributeTagInfo tagInfo,
                            tagSize) ||
                        StorageMigrationNativeMethods.IsDisallowedLinkReparseTag(
                            tagInfo.FileAttributes,
                            tagInfo.ReparseTag))
                    {
                        return false;
                    }
                }
            }

            uint requiredAccess = move
                ? GenericReadAccess | DeleteAccess
                : GenericReadAccess;
            uint shareMode = move
                ? ShareRead
                : ShareRead | ShareWrite | ShareDelete;
            using Microsoft.Win32.SafeHandles.SafeFileHandle accessHandle =
                OpenSourceHandleRejectingLinks(
                    sourcePath,
                    requiredAccess,
                    shareMode,
                    0,
                    out bool rejectedAsLink,
                    out _);
            if (accessHandle.IsInvalid || rejectedAsLink)
            {
                return false;
            }

            return !move || IdentityFromHandle(accessHandle) is not null;
        }
        catch
        {
            return false;
        }
    }
}
