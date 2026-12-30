namespace DeskBox.Services;

/// <summary>
/// Identifies the top-level entries that an import actually read. A filtered
/// sub-batch can reuse this evidence, but must never rebind an old path to a
/// new object while waiting for navigation, a conflict dialog or the Shell.
/// </summary>
public sealed class FileTransferSources
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private DragDrop.DragDirectoryLease? _destination;
    private FileTransferSources() { }

    internal sealed class ChangedException : IOException
    {
        internal ChangedException() : base("A selected source changed or could not be verified.") { }
    }

    internal readonly record struct Entry(string Path, FileService.FileTransferSourceIdentity Identity, bool IsDirectory)
    {
        internal DragDrop.DragDirectoryLease? Destination { get; init; }

        internal static Entry Read(string path)
        {
            string full = Normalize(path);
            // Read type and identity from the very same object. A second
            // pathname lookup can race a replacement and adds I/O per item.
            if (FileService.TryCaptureSourceInfo(full, out var attributes) is { } identity)
                return new Entry(full, identity, (attributes & FileAttributes.Directory) != 0);

            // A provider without file IDs can still supply a copy. Retain
            // metadata for change detection, never as permission to move.
            bool directory = (File.GetAttributes(full) & FileAttributes.Directory) != 0;
            FileSystemInfo info = directory ? new DirectoryInfo(full) : new FileInfo(full);
            info.Refresh();
            if (!info.Exists) throw new ChangedException();
            return new Entry(full, new FileService.FileTransferSourceIdentity(
                info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc, 0, null, info.CreationTimeUtc), directory);
        }

        internal void Verify(string path, bool move)
        {
            if (move && (Identity.VolumeSerialNumber == 0 ||
                Identity.FileId is not { } id || id == default))
                throw new ChangedException();
            Entry current;
            try
            {
                current = Read(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                NotSupportedException or ArgumentException or System.Security.SecurityException)
            {
                throw new ChangedException();
            }
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path, current.Path) ||
                IsDirectory != current.IsDirectory || Identity != current.Identity)
                throw new ChangedException();
        }
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static FileTransferSources Capture(IEnumerable<string> paths, CancellationToken token = default)
    {
        var result = new FileTransferSources();
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            var entry = Entry.Read(path);
            result._entries.TryAdd(entry.Path, entry);
        }
        return result;
    }

    // Called only on the file-reading worker, before handing paths to the UI.
    internal static bool TryBind(List<DroppedFilePath> files)
    {
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (file.OriginalSource is null)
                    files[i] = file with { OriginalSource = Entry.Read(file.Path) };
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // No filesystem calls on the UI thread. A path-only caller has no earlier
    // evidence and will capture on the planning worker. A partially stripped
    // selection, however, cannot acquire fresh identities for just some items.
    internal static FileTransferSources? FromDrop(IReadOnlyList<DroppedFilePath> files)
    {
        if (!files.Any(f => f.OriginalSource.HasValue)) return null;
        var result = new FileTransferSources { _destination = files[0].OriginalSource?.Destination };
        foreach (var file in files)
        {
            if (file.OriginalSource is not { } original ||
                !ReferenceEquals(original.Destination, result._destination) ||
                !StringComparer.OrdinalIgnoreCase.Equals(original.Path, Normalize(file.Path)))
                throw new ChangedException();
            if (!result._entries.TryAdd(original.Path, original) && result._entries[original.Path] != original)
                throw new ChangedException();
        }
        return result;
    }

    internal void ValidateDestination(string folder) => _destination?.Verify(folder);

    internal Entry Get(string path) =>
        _entries.TryGetValue(Normalize(path), out Entry entry) ? entry : throw new ChangedException();

    internal static Task<FileTransferSources> ForImportAsync(
        IReadOnlyList<DroppedFilePath> files, CancellationToken token = default) =>
        Task.Run(() =>
        {
            var originals = FromDrop(files);
            var paths = files.Select(static file => file.Path);
            if (originals is null) return Capture(paths, token);
            // Validate the entire selection before partitioning regular files
            // and provider-owned copies into separate transfer plans.
            originals.Verify(paths, move: false, token);
            return originals;
        }, token);

    internal void Verify(IEnumerable<string> paths, bool move, CancellationToken token = default)
    {
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            Get(path).Verify(path, move);
        }
    }
}
