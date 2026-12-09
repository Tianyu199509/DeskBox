using System.Runtime.InteropServices;
using DeskBox.Helpers;

namespace DeskBox.Platform;

internal static partial class ShellNoThumbnailLedgerStorageInterop
{
    private const int GetFileExInfoStandard = 0;
    private const uint FileAttributeDirectory = 0x00000010u;
    private const long MaxValidFileTime = 2_650_467_743_999_999_999L;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileAttributesExW(
        string lpFileName,
        int fInfoLevelId,
        out Win32FileAttributeData lpFileInformation);

    internal static bool TryCaptureFileStampOnDisk(string normalizedPath, out FileThumbnailStamp stamp)
    {
        stamp = default;
        if (string.IsNullOrWhiteSpace(normalizedPath) ||
            normalizedPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        string extendedPath = StorageMigrationNativeMethods.Extended(normalizedPath);
        if (!GetFileAttributesExW(
                extendedPath,
                GetFileExInfoStandard,
                out Win32FileAttributeData data))
        {
            return false;
        }

        if ((data.FileAttributes & FileAttributeDirectory) != 0)
        {
            return false;
        }

        long fileSize = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        long fileTime = ((long)data.LastWriteTimeHigh << 32) | data.LastWriteTimeLow;
        if (fileSize < 0 || fileTime <= 0 || fileTime > MaxValidFileTime)
        {
            return false;
        }

        long utcTicks = DateTime.FromFileTimeUtc(fileTime).Ticks;
        bool isCloudUnhydrated = DriveMediaInterop.HasUnhydratedCloudFileAttributes(
            data.FileAttributes);
        stamp = new FileThumbnailStamp(fileSize, utcTicks, isCloudUnhydrated);
        return stamp.IsValid;
    }

    internal static void CommitBinaryFileAtomically(string physicalTarget, byte[] serializedSnapshot)
    {
        string? directory = Path.GetDirectoryName(physicalTarget);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{physicalTarget}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.SequentialScan))
            {
                stream.Write(serializedSnapshot);
                stream.Flush();
            }

            File.Move(tempPath, physicalTarget, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }
}
