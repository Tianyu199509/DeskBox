using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#if DESKBOX_UPDATER
namespace DeskBox.UpdaterPlatform;
#else
namespace DeskBox.Platform;
#endif

// Linked into both executables. Only the caller knows which Windows folder is
// allowed to move. Never resolve an arbitrary descendant and then trust it.
internal sealed class ManagedPathException(string reason, Exception? inner = null) : IOException(reason, inner);

internal static partial class ManagedPath
{
    internal static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            StringComparison.OrdinalIgnoreCase);

    internal static string Local(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (!Path.IsPathFullyQualified(path) ||
            path.Length < 3 || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new ManagedPathException("Expected a local DOS path.");
        path = Path.GetFullPath(path);
        if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new ManagedPathException("The storage volume is not a local fixed drive.");
        return Path.TrimEndingDirectorySeparator(path);
    }

    // Keep the Win32 error for diagnostics. A dangling junction is never an empty directory.
    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static string DescribeRedirect(string directory)
    {
        try
        {
            if (Attributes(directory) is not { } attributes || (attributes & FileAttributes.ReparsePoint) == 0)
                return "none";
            return ReadReparseTag(directory) is { } tag ? $"0x{tag:X8}" : "unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unavailable"; }
    }

    internal static uint? ReadReparseTag(string path)
    {
        using var link = OpenDirectory(path, follow: false);
        return GetAttributeTag(link, 9, out var info, 8) &&
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ? info.Tag : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AttributeTag(uint Attributes, uint Tag);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetAttributeTag(SafeFileHandle handle, int type, out AttributeTag tag, uint size);

    internal static void RejectLink(string path)
    {
        if (Attributes(path) is { } attr && (attr & FileAttributes.ReparsePoint) != 0)
            throw new ManagedPathException("Redirected entry in a managed directory.");
    }

    internal static void CheckTree(string path)
    {
        var ancestors = new Stack<string>();
        for (string? part = path; part != null; part = Path.GetDirectoryName(part)) ancestors.Push(part);
        foreach (string part in ancestors) RejectLink(part);
    }

    internal static string ResolveDirectory(string knownFolder)
    {
        string path = Local(knownFolder);
        using var handle = OpenDirectory(path, follow: true);
        string physical = Final(handle);
        CheckTree(physical);
        using var check = OpenDirectory(physical, follow: false);
        if (Identity(handle) != Identity(check))
            throw new ManagedPathException("Directory changed while resolving storage.");
        return physical;
    }

    internal static SafeFileHandle OpenDirectory(string path, bool follow, bool pinName = false)
    {
        // An attributes-only open is exempt from Windows sharing checks.
        // FILE_TRAVERSE participates in them without requiring directory listing.
        uint access = pinName ? 0x80u | 0x20u : 0x80u;
        var handle = CreateFileW(path, access, follow ? 7u : 3u, 0, 3,
            0x02000000u | (follow ? 0u : 0x00200000u), 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new ManagedPathException($"Storage directory unavailable (Win32 {error}).", new Win32Exception(error));
    }

    internal static unsafe string Final(SafeFileHandle handle)
    {
        int capacity = 512;
        while (capacity <= 32768)
        {
            char[] buffer = new char[capacity];
            fixed (char* ptr = buffer)
            {
                uint count = GetFinalPathNameByHandleW(handle, ptr, (uint)capacity, 0);
                if (count == 0) throw new ManagedPathException("Cannot resolve storage path.", new Win32Exception(Marshal.GetLastPInvokeError()));
                if (count < capacity) return Local(new string(ptr, 0, (int)count));
                capacity = checked((int)count + 1);
            }
        }
        throw new PathTooLongException();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    internal static FileIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out var id, 24) || (id.Low == 0 && id.High == 0))
            throw new ManagedPathException("Cannot verify storage identity.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return id;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, uint length, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out FileIdentity id, uint size);
}
