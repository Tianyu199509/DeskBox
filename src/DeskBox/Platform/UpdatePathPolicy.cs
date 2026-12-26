#if DESKBOX_UPDATER
namespace DeskBox.UpdaterPlatform;
#else
namespace DeskBox.Platform;
#endif

internal static class UpdatePathPolicy
{
    internal static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox", "updates");

    // Only LocalAppData and its ancestors may be redirected. An injected
    // update directory never grants an exception to its own parent chain.
    internal static string ResolveRoot(string configuredRoot)
    {
        string root = ManagedPath.Local(configuredRoot);
        if (ManagedPath.Same(root, DefaultRoot))
            root = FromLocalAppData(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        ManagedPath.CheckTree(root);
        return root;
    }

    internal static string FromLocalAppData(string localAppData)
    {
        string path = Path.Combine(ManagedPath.ResolveDirectory(localAppData), "DeskBox", "updates");
        ManagedPath.CheckTree(path);
        return path;
    }

    internal static string Child(string parent, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.EndsWith('.') ||
            name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ManagedPathException("Invalid update path segment.");
        string path = Path.Combine(parent, name);
        ManagedPath.RejectLink(path);
        return path;
    }

    internal static string Installer(string configuredRoot, string installerPath)
    {
        string root = ResolveRoot(configuredRoot);
        string file = ManagedPath.Local(installerPath);
        string? directory = Path.GetDirectoryName(file);
        string? candidateRoot = directory == null ? null : Path.GetDirectoryName(directory);
        if (directory == null || candidateRoot == null ||
            (!ManagedPath.Same(root, candidateRoot) && !ManagedPath.Same(configuredRoot, candidateRoot)) ||
            !string.Equals(Path.GetExtension(file), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ManagedPathException("Installer is outside the managed update directory.");
        return Child(Child(root, Path.GetFileName(directory)), Path.GetFileName(file));
    }

    // Pin the directory chain so path-based ShellExecute cannot be redirected
    // between the last identity check and process creation.
    internal sealed class DirectoryLease : IDisposable
    {
        private readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> _handles = [];

        internal DirectoryLease(string directory)
        {
            try
            {
                ManagedPath.CheckTree(directory);
                var parts = new Stack<string>();
                for (string? part = directory; part != null && Path.GetDirectoryName(part) != null; part = Path.GetDirectoryName(part))
                    parts.Push(part);
                foreach (string part in parts)
                {
                    var handle = ManagedPath.OpenDirectory(part, follow: false);
                    _handles.Add(handle);
                    ManagedPath.RejectLink(part);
                    if (!ManagedPath.Same(ManagedPath.Final(handle), part))
                        throw new ManagedPathException("Update directory identity changed.");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (var handle in _handles) handle.Dispose();
            _handles.Clear();
        }
    }

    internal static void ConfirmFile(string path, FileStream locked)
    {
        ManagedPath.CheckTree(path);
        using var reopened = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!ManagedPath.Same(ManagedPath.Final(locked.SafeFileHandle), path) ||
            !ManagedPath.Same(ManagedPath.Final(reopened), path) ||
            ManagedPath.Identity(locked.SafeFileHandle) != ManagedPath.Identity(reopened))
            throw new ManagedPathException("Update file changed after verification.");
    }
}
