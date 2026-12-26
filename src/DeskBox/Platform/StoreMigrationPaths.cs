using System.Security.Principal;

namespace DeskBox.Platform;

// Preserve logical paths in journals and documents. The source used for I/O
// may be on a different local volume owned by this user and package.
internal static class StoreMigrationPaths
{
    internal static string ResolveCacheLocal(string cacheLocal, string? packageFamily)
    {
        string logical = ManagedPath.Local(cacheLocal);
        string root = Path.GetDirectoryName(logical) ?? throw Redirect();
        if (!Path.GetFileName(logical).Equals("Local", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).Equals("LocalCache", StringComparison.OrdinalIgnoreCase)) throw Redirect();
        try
        {
            // Unpackaged regression fixtures can represent a genuinely absent cache.
            // An existing link that cannot be opened is never treated as absent.
            if (ManagedPath.Attributes(root) == null)
            {
                ManagedPath.CheckTree(root);
                if (packageFamily != null) throw Redirect();
                return logical;
            }
            string actual = ManagedPath.ResolveDirectory(root);
            if (packageFamily != null)
            {
                string local = ManagedPath.ResolveDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                using var user = WindowsIdentity.GetCurrent();
                if (user.User == null || !IsPackageLocation(actual, local, packageFamily, user.User.Value)) throw Redirect();
            }
            else if (!ManagedPath.Same(root, actual))
            {
                // For an injected cache root, still require the package-specific suffix.
                string family = Path.GetFileName(Path.GetDirectoryName(root)!)!;
                if (!actual.EndsWith(Path.Combine(@"\Packages", family, "LocalCache"), StringComparison.OrdinalIgnoreCase))
                    throw Redirect();
            }
            string physical = Path.Combine(actual, "Local");
            ManagedPath.RejectLink(physical);
            return physical;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ex.Data["StoreEntry"] = "LocalCache";
            if (ex is ManagedPathException) ex.Data["StoreRedirect"] = true;
            throw;
        }
    }

    internal static bool IsPackageLocation(string path, string localAppData, string family, string sid)
    {
        string suffix = Path.Combine("Packages", family, "LocalCache");
        return ManagedPath.Same(path, Path.Combine(localAppData, suffix)) ||
            ManagedPath.Same(path, Path.Combine(Path.GetPathRoot(path)!, "WpSystem", sid, "AppData", "Local", suffix));
    }

    private static IOException Redirect() => new("Unrecognized package cache location.")
        { Data = { ["StoreRedirect"] = true, ["StoreEntry"] = "LocalCache" } };

    // Resolve only Windows-provided roots. A custom profile or an app-owned
    // subdirectory is never promoted to an anchor by its name or contents.
    internal static string Physical(string path)
    {
        string full = Path.GetFullPath(path);
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile })
        {
            string known = Environment.GetFolderPath(folder);
            if (known.Length == 0 || !full.StartsWith(known + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            return Path.Combine(ManagedPath.ResolveDirectory(known), full[(known.Length + 1)..]);
        }
        return full;
    }
}
