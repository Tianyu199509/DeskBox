using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

// Only the startup checkpoint uses these primitives. The caller owns the
// profile lease, pins the data and backup roots and never trusts a ZIP path.
internal static partial class UpgradeCheckpointFileOps
{
    internal static FileStream OpenSource(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return OpenOnce(path); }
            catch (IOException ex) when (attempt < 2 && (ex.HResult & 0xffff) is 32 or 33)
            {
                // Brief sharing violations from indexers must not block an
                // upgrade indefinitely. Persistent locks still fail closed.
                Thread.Sleep(60 << attempt);
            }
        }
    }

    private static FileStream OpenOnce(string path)
    {
        const uint genericRead = 0x80000000, openExisting = 3, openLink = 0x00200000, sequential = 0x08000000;
        var handle = FileTransferNativeMethods.CreateFileW(StorageMigrationNativeMethods.Extended(path),
            genericRead, (uint)FileShare.Read, IntPtr.Zero, openExisting, openLink | sequential, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int code = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("Cannot open an upgrade checkpoint input.", unchecked((int)0x80070000) | code);
        }
        try
        {
            // OPEN_REPARSE_POINT prevents a leaf swap from following a link.
            // Check the resolved path as well, in case a parent was changed.
            EnsureRegularFile(handle);
            RequirePath(handle, path);
            return new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static SafeFileHandle PinDirectory(string path)
    {
        ManagedPath.CheckTree(path);
        return PinChild(path);
    }

    // Walk has already checked the entry while its parent was pinned.
    // Open the directory itself without following a link, then check the
    // resolved physical path to catch replacement anywhere in the chain.
    internal static SafeFileHandle PinChild(string path)
    {
        var handle = ManagedPath.OpenDirectory(path, follow: false);
        try
        {
            ManagedPath.RejectLink(path);
            RequirePath(handle, path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static string PreserveRaw(string data, string recovery, CancellationToken cancellation)
    {
        string root = StoreMigrationPaths.Physical(recovery);
        string id = Guid.NewGuid().ToString("N");
        string pending = Path.Combine(root, ".upgrade-pending-" + id);
        string final = Path.Combine(root, "before-repair-" + id);
        // CopyTree verifies every copy, including the sidecars and unrecognized
        // files. A partial tree is never advertised as a completed recovery.
        StoreProfileUpgrade.CopyTree(data, pending, keepBoth: false, onEntry: () =>
        {
            cancellation.ThrowIfCancellationRequested();
            App.MarkStartupProgress();
        });
        cancellation.ThrowIfCancellationRequested();
        using var lease = PinDirectory(root);
        ManagedPath.RejectLink(pending);
        Directory.Move(pending, final);
        return final;
    }

    private static void EnsureRegularFile(SafeFileHandle handle)
    {
        if (!FileTransferNativeMethods.GetFileInformationByHandle(handle, out var info))
            throw new IOException("Cannot inspect a checkpoint input.", new Win32Exception(Marshal.GetLastPInvokeError()));
        if (((FileAttributes)info.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new ManagedPathException("A checkpoint input was redirected.");
    }

    internal static unsafe void RequirePath(SafeFileHandle handle, string path)
    {
        string extended = StorageMigrationNativeMethods.Extended(path);
        Span<char> name = extended.Length < 512 ? stackalloc char[512] : new char[extended.Length + 1];
        fixed (char* buffer = name)
        {
            uint count = FileTransferNativeMethods.GetFinalPathNameByHandle(handle, buffer, (uint)name.Length, 0);
            if (count == 0 || count >= name.Length ||
                !name[..(int)count].Equals(extended.AsSpan(), StringComparison.OrdinalIgnoreCase))
                throw new ManagedPathException("The checkpoint path changed while being opened.");
        }
    }

    // Mark the new, exclusively held file for removal immediately. A process
    // exit during compression or readback then leaves no multi-GB partial ZIP.
    // FILE_FLAG_DELETE_ON_CLOSE cannot be cancelled, so use the disposition
    // information class and clear it only for the final handle-bound rename.
    internal static FileStream CreatePending(string path, int bufferSize, bool writeThrough)
    {
        const uint access = 0x80000000 | 0x40000000 | 0x10000; // read, write, DELETE
        const uint writeThroughFlag = 0x80000000; // FILE_FLAG_WRITE_THROUGH
        var handle = FileTransferNativeMethods.CreateFileW(StorageMigrationNativeMethods.Extended(path),
            access, 0, IntPtr.Zero, 1 /* CREATE_NEW */, writeThrough ? writeThroughFlag : 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("Cannot create the upgrade checkpoint.", unchecked((int)0x80070000) | error);
        }
        try
        {
            SetDisposition(handle, remove: true);
            RequirePath(handle, path);
            return new FileStream(handle, FileAccess.ReadWrite, bufferSize, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    private static unsafe void SetDisposition(SafeFileHandle file, bool remove)
    {
        var info = new FileTransferNativeMethods.FileDispositionInfo { Delete = remove };
        if (!FileTransferNativeMethods.SetFileInformationByHandle(file, 4 /* FileDispositionInfo */,
                ref info, sizeof(FileTransferNativeMethods.FileDispositionInfo)))
            throw new IOException("Cannot change checkpoint disposition.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Rename(SafeFileHandle file, int kind, byte* info, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfo
    {
        internal uint Replace;
        internal IntPtr RootDirectory;
        internal int NameBytes;
        internal ushort FirstCharacter;
    }

    internal static unsafe void Publish(SafeFileHandle file, string destination)
    {
        string name = StorageMigrationNativeMethods.Extended(destination);
        int bytes = checked(name.Length * sizeof(char));
        // Zero initialization keeps ReplaceIfExists false and RootDirectory
        // null on both supported architectures. Length excludes the final NUL.
        var storage = new byte[checked(sizeof(RenameInfo) + bytes)];
        fixed (byte* data = storage)
        {
            var info = (RenameInfo*)data;
            info->NameBytes = bytes;
            name.AsSpan().CopyTo(new Span<char>(&info->FirstCharacter, name.Length));
            SetDisposition(file, remove: false);
            if (!Rename(file, 3 /* FileRenameInfo */, data, storage.Length))
            {
                int error = Marshal.GetLastPInvokeError();
                SetDisposition(file, remove: true);
                throw new IOException("Cannot commit the upgrade checkpoint.", unchecked((int)0x80070000) | error);
            }
        }
        RequirePath(file, destination);
    }
}
