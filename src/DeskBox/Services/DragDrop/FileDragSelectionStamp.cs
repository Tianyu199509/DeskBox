using DeskBox.Helpers;
using static DeskBox.Services.FileTransferSources;

namespace DeskBox.Services.DragDrop;

// Only stable local objects can enter the Win10 OLE path. Carry the original
// entries all the way to the transfer plan instead of re-binding their names.
internal sealed class FileDragSelectionStamp
{
    private readonly Entry[] _entries;
    private FileDragSelectionStamp(Entry[] entries) => _entries = entries;

    internal static Entry? ReadLocal(string path)
    {
        if (FileService.TryCaptureSourceInfo(path, out var attributes) is not { } identity ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
            identity.VolumeSerialNumber == 0 || identity.FileId is not { } id || id == default)
            return null;
        return new Entry(path, identity, attributes.HasFlag(FileAttributes.Directory));
    }

    internal static FileDragSelectionStamp? Capture(IReadOnlyList<string> paths,
        Func<int, Entry?>? fromCache = null)
    {
        if (paths.Count is < 1 or > Win10FileDragPolicy.SelectionLimit) return null;
        var entries = new Entry[paths.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                if (!Win10FileDragPolicy.LocalForm(path) || !seen.Add(path) ||
                    (fromCache == null ? ReadLocal(path) : fromCache(i)) is not { } entry ||
                    entry.Path != path || entry.Identity.VolumeSerialNumber == 0 ||
                    entry.Identity.FileId is not { } id || id == default) return null;
                entries[i] = entry;
            }
            return new(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or System.Security.SecurityException) { return null; }
    }

    internal static bool IsSame(IReadOnlyList<string> paths, FileDragSelectionStamp? stamp)
    {
        if (stamp == null || paths.Count != stamp._entries.Length) return false;
        try
        {
            for (int i = 0; i < paths.Count; i++)
                if (paths[i] != stamp._entries[i].Path || ReadLocal(paths[i]) != stamp._entries[i]) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or System.Security.SecurityException) { return false; }
    }

    internal static bool IsUnchangedLocalBatch(IReadOnlyList<string> paths, FileDragSelectionStamp? stamp)
    {
        if (stamp == null || paths.Count == 0) return false;
        // A gesture has exactly one source directory. Check its ancestors
        // once, then read each leaf's identity and link flags in one open.
        var parent = Path.GetDirectoryName(stamp._entries[0].Path);
        try
        {
            return parent != null && Win10FileDragPolicy.SameFolder(parent, paths) &&
                DesktopOutboundDropCoordinator.IsConfirmedLocalSource(parent) && IsSame(paths, stamp);
        }
        catch (Exception) { return false; }
    }

    internal DroppedFileBatch Borrow(DragDirectoryLease? destination = null) =>
        new(_entries.Select(entry => new DroppedFilePath(entry.Path, Path.GetFileName(entry.Path), false)
        {
            OriginalSource = entry with { Destination = destination }
        }).ToArray(), null, 0);

    internal bool MatchesRecycle(RecycleDropSnapshot batch) =>
        batch.Paths.Count == _entries.Length && _entries.All(e => batch.MatchesIdentity(e.Path, e.Identity));
}
