using System.ComponentModel;
using System.Runtime.InteropServices;
using DeskBox.Platform;
using DeskBox.Services.Storage;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Services;

public sealed partial class FileService
{
    internal static bool TryRemoveEmptyManagedFolder(ManagedFolderCloseTarget target)
    {
        // FILE_DISPOSITION_INFO on the validated directory is non-recursive.
        // ERROR_DIR_NOT_EMPTY covers a writer racing even the last enumeration.
        using var handle = OpenManagedFolder(target, forEmptyRemoval: true);
        if (Directory.EnumerateFileSystemEntries(target.FolderPath).Any() ||
            StorageMigrationNativeMethods.ReadStreams(target.FolderPath).Any(stream =>
                !string.Equals(stream.Name, "::$DATA", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var disposition = new FileTransferNativeMethods.FileDispositionInfo { Delete = true };
        if (FileTransferNativeMethods.SetFileInformationByHandle(
                handle, FileDispositionInfoClass, ref disposition,
                Marshal.SizeOf<FileTransferNativeMethods.FileDispositionInfo>()))
        {
            return true;
        }

        int error = Marshal.GetLastPInvokeError();
        const int errorDirectoryNotEmpty = 145;
        if (error == errorDirectoryNotEmpty)
        {
            return false;
        }

        throw new IOException(new Win32Exception(error).Message, HResultFromWin32Error(error));
    }

    // The caller has already checked the volume on a worker. Keep Shell's
    // recycle flags, progress sink, cancellation and headless no-nuke policy.
    internal static bool RecycleVerifiedManagedFolder(ManagedFolderCloseTarget target, IntPtr owner)
    {
        return DeleteEntriesWithShell([target.FolderPath], owner, allowUndo: true,
            requireAllSources: true, managedFolder: target).Contains(target.FolderPath);
    }

    internal static void ValidateManagedFolder(ManagedFolderCloseTarget target)
    {
        using var handle = OpenManagedFolder(target, forEmptyRemoval: false);
    }

    private static SafeFileHandle OpenManagedFolder(ManagedFolderCloseTarget target, bool forEmptyRemoval)
    {
        string path = target.FolderPath;
        DragDrop.StoreVirtualizedPathPolicy.ThrowIfWriteBlockedDestination(path);
        if (!ManagedStoragePathService.IsDirectChildOfRoot(path, target.RootPath) ||
            StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(target.RootPath) ||
            ManagedStorageOwnershipFileOps.IsExcludedOrSystemDirectory(
                path, ManagedStorageMigrationService.TemporaryFolderName) ||
            !Win32Helper.TryGetFinalPath(target.RootPath, out string physicalRoot))
        {
            throw new IOException("Cannot verify the managed storage root or directory.");
        }

        const uint readAttributes = 0x80;
        SafeFileHandle handle = FileTransferNativeMethods.CreateFileW(
            StorageMigrationNativeMethods.Extended(path),
            forEmptyRemoval ? DeleteAccess | readAttributes : readAttributes,
            forEmptyRemoval ? ShareRead | ShareWrite : ShareRead | ShareWrite | ShareDelete,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(new Win32Exception(error).Message, HResultFromWin32Error(error));
        }

        try
        {
            if (!FileTransferNativeMethods.GetFileInformationByHandle(handle, out var info) ||
                (info.FileAttributes & ReparsePointAttribute) != 0 ||
                !WidgetFolderIdentityService.TryCaptureDirectoryIdentityFromHandle(handle, out var current) ||
                current != target.Identity ||
                !WidgetFolderIdentityService.TryGetNormalizedFinalPathByHandle(handle, out var physicalPath) ||
                !ManagedStoragePathService.IsDirectChildOfRoot(physicalPath, physicalRoot))
            {
                throw new IOException("The managed folder changed or is no longer a direct child of its storage root.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
