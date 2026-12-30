using DeskBox.Platform;

namespace DeskBox.Services;

// A Windows-provided profile or Documents path may name the same location
// as an existing storage slot on another drive. Keep the user's spelling for
// persistence. Compare both spellings without following a user-supplied link
// or opening the contents of any cloud placeholder.
internal sealed class StorageOutputAliases(IReadOnlyList<(string Logical, string Physical)> roots)
{
    internal static StorageOutputAliases? Capture()
    {
        List<(string, string)>? redirected = null;
        foreach (var folder in ManagedOutputDirectory.SystemAnchors)
        {
            string root = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (root.Length == 0 || root.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            for (string? part = root; part is not null; part = Path.GetDirectoryName(part))
            {
                if (ManagedPath.Attributes(part) is not { } attributes ||
                    (attributes & FileAttributes.ReparsePoint) == 0 ||
                    !StorageMigrationNativeMethods.IsFileSystemLinkOrMountPoint(part)) continue;
                if (Win32Helper.TryGetFinalPath(root, out string physical) && !ManagedPath.Same(root, physical))
                    (redirected ??= []).Add((Path.TrimEndingDirectorySeparator(root), physical));
                break;
            }
        }
        return redirected is null ? null : new(redirected);
    }

    internal bool Overlap(string a, string b) =>
        StoragePathMutualExclusionValidator.PathsOverlap(Resolve(a), Resolve(b));

    internal string Resolve(string path)
    {
        string result = path;
        int longest = 0;
        foreach (var (logical, physical) in roots)
        {
            if (logical.Length <= longest || !path.StartsWith(logical, StringComparison.OrdinalIgnoreCase) ||
                (path.Length != logical.Length && path[logical.Length] != Path.DirectorySeparatorChar)) continue;
            longest = logical.Length;
            result = path.Length == longest ? physical : Path.Combine(physical, path[(longest + 1)..]);
        }
        return result;
    }
}
