namespace DeskBox.Services;

// Match native soft deletion: only the versioned tombstone goes on disk. A host restart
// or an intervening local change invalidates the undo capability.
internal sealed class PersonalUndo<T> where T : class
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (DateTimeOffset Version, long Until, T Snapshot)> _entries = [];

    internal IEnumerable<T> Snapshots
    {
        get { Expire(); return _entries.Values.Select(value => value.Snapshot); }
    }

    private void Expire()
    {
        foreach (var key in _entries.Where(pair => pair.Value.Until <= Environment.TickCount64)
                     .Select(pair => pair.Key).ToArray()) _entries.Remove(key);
    }

    internal void Keep(string id, DateTimeOffset version, T value)
    {
        Expire();
        if (_entries.Count >= 64) _entries.Remove(_entries.MinBy(p => p.Value.Until).Key);
        _entries[id] = (version, Environment.TickCount64 + (long)Lifetime.TotalMilliseconds, value);
    }

    internal T? Find(string id, DateTimeOffset version)
    {
        Expire();
        return _entries.TryGetValue(id, out var saved) && saved.Version == version ? saved.Snapshot : null;
    }

    internal void Forget(string id) => _entries.Remove(id);
}
