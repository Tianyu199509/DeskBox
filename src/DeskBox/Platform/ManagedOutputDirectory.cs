using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

// Configured output paths can change after settings validation. Walk from
// the volume down before creating anything. For a write, keep the directory
// names stable through the final operation, including asynchronous work.
internal sealed class ManagedOutputDirectory : IDisposable
{
    internal static IReadOnlyList<Environment.SpecialFolder> SystemAnchors { get; } =
        [Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments,
         Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData];

    private readonly List<SafeFileHandle> _pins = [];

    internal static ManagedOutputDirectory Pin(string directory, bool create)
    {
        var lease = new ManagedOutputDirectory();
        try
        {
            Walk(directory, lease, create, requireDirectory: true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static ManagedOutputDirectory? TryPin(string directory, bool create)
    {
        try { return Pin(directory, create); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    internal static void Check(string path) => Walk(path, null, create: false, requireDirectory: false);
    internal static void CheckDirectory(string path) => Walk(path, null, create: false, requireDirectory: true);

    private static void Walk(string path, ManagedOutputDirectory? lease, bool create, bool requireDirectory)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Expected an absolute output path.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parts = new Stack<string>();
        for (string? part = full; part is not null && Path.GetDirectoryName(part) is not null;
             part = Path.GetDirectoryName(part))
            parts.Push(part);
        if (parts.Count == 0) throw new IOException("The output location cannot be a volume root.");

        foreach (string part in parts)
        {
            if (ManagedPath.Attributes(part) is null)
            {
                if (lease is null) return; // The remaining suffix does not exist.
                if (!create) throw new DirectoryNotFoundException();
                Directory.CreateDirectory(part);
            }
            if (lease is not null)
                lease._pins.Add(ManagedPath.OpenDirectory(
                    StorageMigrationNativeMethods.Extended(part), follow: false, pinName: true));
            var attr = ManagedPath.Attributes(part) ?? throw new IOException("Output location changed.");
            if ((requireDirectory || part != full) && (attr & FileAttributes.Directory) == 0)
                throw new IOException("An output directory has been replaced.");
            if ((attr & FileAttributes.ReparsePoint) == 0) continue;
            uint? tag = ManagedPath.ReadReparseTag(StorageMigrationNativeMethods.Extended(part));
            if (!IsSafeCloudEntry(attr, tag) &&
                (tag is not (0xA0000003u or 0xA000000Cu) || !IsSystemRedirect(part, full)))
                throw new IOException("The output path contains a redirected item.");
        }
    }

    // Query the tag via an attributes-only handle. A placeholder's contents
    // are not needed to check its name, and an unknown tag is never trusted.
    internal static bool IsSafeCloudEntry(FileAttributes attributes, uint? tag)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0 || tag is not { } value) return false;
        if (StorageMigrationNativeMethods.IsAllowedStorageReparseAttributes(
                (uint)attributes, value, out bool onlineOnly)) return true;
        // Do not open online-only files. Traversing a cloud directory does
        // not require reading its files, including old OneDrive directories.
        return (attributes & FileAttributes.Directory) != 0 && (value == 0x80000021u || onlineOnly);
    }

    // Windows may relocate a user's profile or Documents. Only links at or
    // above such an OS-provided anchor qualify, never an arbitrary subfolder
    // of a configured export or storage root. Cloud placeholder tags without
    // name redirection are not links.
    private static bool IsSystemRedirect(string part, string path)
    {
        foreach (var folder in SystemAnchors)
        {
            string known = Environment.GetFolderPath(folder);
            if (known.Length != 0 &&
                (ManagedPath.Same(part, known) || known.StartsWith(part + '\\', StringComparison.OrdinalIgnoreCase)) &&
                path.StartsWith(Path.TrimEndingDirectorySeparator(known) + '\\', StringComparison.OrdinalIgnoreCase) &&
                Win32Helper.TryGetFinalPath(known, out string physical) && !physical.StartsWith(@"\\", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        for (int i = _pins.Count - 1; i >= 0; i--) _pins[i].Dispose();
        _pins.Clear();
    }
}
