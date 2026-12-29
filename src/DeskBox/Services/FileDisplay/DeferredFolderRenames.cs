using DeskBox.Models;

namespace DeskBox.Services;

// A hidden widget has no incremental projection. Retain rename evidence,
// never the full event stream or a file object, until its next good snapshot.
// An editor can rename a.docx to a backup, replace a.docx, and discard the
// backup in separate watcher batches. Following each edge eagerly loses the
// user's manual stack even though the original path survived.
internal sealed class DeferredFolderRenames
{
    private readonly Dictionary<string, (string? Source, string LastFrom)> _origins = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingTargets = new(StringComparer.OrdinalIgnoreCase);
    private bool _overflow;
    private bool _expired;

    // A -> B can be delivered after B already became C. Only a subsequent
    // rename from B may continue that chain. Finding a new B is insufficient.
    internal bool WaitingForContinuation => _missingTargets.Count != 0;
    internal bool MarkMissing(string path)
    {
        if (_expired || !_origins.TryGetValue(path, out var origin) || string.IsNullOrEmpty(origin.Source)) return false;
        _missingTargets.Add(path);
        return true;
    }

    internal void ExpireMissingTargets()
    {
        foreach (var path in _missingTargets) _origins.Remove(path);
        _missingTargets.Clear();
        _expired = true;
    }

    internal static bool NeedsFinalSnapshot(IReadOnlyList<FolderChange> changes)
    {
        if (changes.Count < 2 || !changes.Any(c => c.ChangeType == WatcherChangeTypes.Renamed)) return false;
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refreshed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            string path = change.FullPath;
            if (change.ChangeType == WatcherChangeTypes.Deleted)
            {
                if (targets.Contains(path)) return true;
                removed.Add(path);
            }
            else if (change.ChangeType is WatcherChangeTypes.Changed or WatcherChangeTypes.Created) refreshed.Add(path);
            else if (change.ChangeType == WatcherChangeTypes.Renamed &&
                     change.OldFullPath is { Length: > 0 } source &&
                     !source.Equals(path, StringComparison.OrdinalIgnoreCase))
            {
                if (sources.TryGetValue(source, out string? seen))
                {
                    if (seen.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
                    return true;
                }
                // When A -> B -> C arrives together, B is already gone. A
                // per-edge refresh would prune A before ever seeing C.
                if (targets.Contains(source) || sources.ContainsKey(path) || !targets.Add(path) ||
                    removed.Contains(source) || refreshed.Contains(path)) return true;
                sources.Add(source, path);
            }
        }
        return false;
    }

    internal void Observe(FolderChangeBatch batch)
    {
        if (_overflow) return;
        if (batch.RequiresFullReload)
        {
            // Overflow means we may have missed a replacement or a deletion.
            Discard();
            return;
        }

        foreach (var change in batch.Changes)
        {
            // The Shell can repeat a rename as a create at its destination.
            // A confirmed deletion breaks the chain before any recreation.
            if (change.ChangeType == WatcherChangeTypes.Deleted)
            {
                // Keep the last edge as a tombstone until this snapshot. A
                // delayed duplicate from the other watcher must not revive it.
                if (_origins.TryGetValue(change.FullPath, out var deleted))
                    _origins[change.FullPath] = (null, deleted.LastFrom);
                _missingTargets.Remove(change.FullPath);
                continue;
            }
            if (change.ChangeType != WatcherChangeTypes.Renamed ||
                change.OldFullPath is not { Length: > 0 } oldPath ||
                change.FullPath is not { Length: > 0 } newPath ||
                string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) ||
                !IsChild(oldPath, batch.WatchedPath) || !IsChild(newPath, batch.WatchedPath)) continue;

            // Native and Shell watchers may both report the same edge.
            _missingTargets.Remove(oldPath);
            string source = _origins.Remove(oldPath, out var origin) ? origin.Source ?? string.Empty : oldPath;
            if (_origins.TryGetValue(newPath, out var previous))
            {
                if (previous.LastFrom.Equals(oldPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (previous.Source is not null && !previous.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
                    source = string.Empty; // Two different sources claim this name.
            }
            _origins[newPath] = (source, oldPath);
            if (_origins.Count <= FolderWatcherService.MaxBufferedChangesBeforeReload) continue;
            Discard();
            return;
        }
    }

    private void Discard()
    {
        _origins.Clear();
        _missingTargets.Clear();
        _overflow = true;
    }

    private static bool IsChild(string path, string root) =>
        Path.GetDirectoryName(path.AsSpan()).Equals(Path.TrimEndingDirectorySeparator(root.AsSpan()),
            StringComparison.OrdinalIgnoreCase);

    internal bool TryReconcile(IReadOnlyList<WidgetItem> items, string[] confirmedRoots,
        IReadOnlyDictionary<string, DateTimeOffset> previous, Action<string, string> rebase)
    {
        if (_origins.Count == 0) return true;
        var present = items.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Desktop and interacting batches use a snapshot instead of per-item
        // classification. Do not prune an origin before the next watcher tick.
        foreach (var (destination, origin) in _origins)
        {
            if (origin.Source is { Length: > 0 } source && !present.Contains(destination) && !present.Contains(source) &&
                previous.ContainsKey(source) && !previous.ContainsKey(destination) &&
                confirmedRoots.Any(root => IsChild(destination, root)))
                MarkMissing(destination);
        }
        if (WaitingForContinuation) return false;
        foreach (var (destination, origin) in _origins)
        {
            if (origin.Source is not { Length: > 0 } source || !confirmedRoots.Any(root => IsChild(destination, root)) ||
                !present.Contains(destination) || present.Contains(source) ||
                !previous.ContainsKey(source) || previous.ContainsKey(destination)) continue;
            rebase(source, destination);
        }
        return true;
    }
}
