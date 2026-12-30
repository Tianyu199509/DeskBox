using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

// An unfinished note must survive disposal of the clipboard/drop batch.
// Ownership is tied to a newly created file, never inferred from a name,
// ForceManagedCopy, or a path under TEMP.
internal sealed class QuickCapturePasteFile
{
    internal static string DirectoryPath => Path.Combine(Path.GetTempPath(), "DeskBox", "QuickCapturePaste");
    private readonly ManagedPath.FileIdentity _identity;
    private readonly string _physicalPath;
    internal string FilePath { get; }

    private QuickCapturePasteFile(string path, SafeFileHandle handle)
    {
        FilePath = path;
        _identity = ManagedPath.Identity(handle);
        _physicalPath = ManagedPath.Final(handle);
    }

    internal static QuickCapturePasteFile Create(string name, Stream contents)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid clipboard attachment name.");

        string parent = Path.GetDirectoryName(DirectoryPath)!;
        Directory.CreateDirectory(parent);
        using var parentPin = ManagedPath.OpenDirectory(parent, follow: false, pinName: true);
        ManagedPath.RejectLink(parent);
        Directory.CreateDirectory(DirectoryPath);
        using var pin = ManagedPath.OpenDirectory(DirectoryPath, follow: false, pinName: true);
        ManagedPath.RejectLink(DirectoryPath);
        string folder = ManagedPath.Final(pin);
        string path = Path.Combine(DirectoryPath, name);
        FileStream output;
        try { output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(path))
        {
            path = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + Path.GetExtension(name));
            output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        QuickCapturePasteFile? created = null;
        try
        {
            using (output)
            {
                created = new QuickCapturePasteFile(path, output.SafeFileHandle);
                if (!ManagedPath.Same(Path.GetDirectoryName(created._physicalPath)!, folder))
                    throw new IOException("Clipboard staging directory changed.");
                contents.CopyTo(output);
            }
            return created;
        }
        catch
        {
            created?.TryDelete();
            throw;
        }
    }

    // Hold a read lease across the asynchronous import so replacement
    // between validation and reopening by the managed copier is denied.
    internal SafeFileHandle Pin(string path) => OpenVerified(path, delete: false);

    private SafeFileHandle OpenVerified(string path, bool delete)
    {
        if (!ManagedPath.Same(path, FilePath)) throw new IOException("Clipboard attachment moved.");
        ManagedPath.RejectLink(Path.GetDirectoryName(DirectoryPath)!);
        ManagedPath.RejectLink(DirectoryPath);
        const uint openReparsePoint = 0x00200000, noRecall = 0x00100000;
        var handle = FileTransferNativeMethods.CreateFileW(StorageMigrationNativeMethods.Extended(path),
            delete ? 0x10080u : 0x80000000u, (uint)FileShare.Read, 0, 3, openReparsePoint | noRecall, 0);
        try
        {
            if (handle.IsInvalid || ManagedPath.Identity(handle) != _identity ||
                !ManagedPath.Same(ManagedPath.Final(handle), _physicalPath) ||
                !FileTransferNativeMethods.GetFileInformationByHandle(handle, out var info) ||
                (info.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Clipboard attachment changed.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal unsafe void TryDelete()
    {
        try
        {
            using var handle = OpenVerified(FilePath, delete: true);
            var disposition = new FileTransferNativeMethods.FileDispositionInfo { Delete = true };
            _ = FileTransferNativeMethods.SetFileInformationByHandle(handle, 4, ref disposition, sizeof(FileTransferNativeMethods.FileDispositionInfo));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException) { }
    }
}
