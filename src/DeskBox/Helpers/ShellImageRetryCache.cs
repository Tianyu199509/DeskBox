namespace DeskBox.Helpers;

using ShellImageMode = ShellThumbnailProxy.ShellImageMode;

/// <summary>Backs off failed Shell image requests independently by file, mode and size.</summary>
internal sealed class ShellImageRetryCache(int capacity)
{
    private readonly record struct Failure(string Path, long DelayMs, long RetryAt);

    private readonly Dictionary<string, Failure> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private static string Key(string path, ShellImageMode mode, int size) => $"{mode}:{size}:{path}";

    internal bool IsCoolingDown(string path, ShellImageMode mode, int size, long now) =>
        RetryAt(path, mode, size) > now;

    internal long RetryAt(string path, ShellImageMode mode, int size)
    {
        lock (_gate)
            return _entries.GetValueOrDefault(Key(path, mode, size)).RetryAt;
    }

    internal void Record(string path, ShellImageMode mode, int size, long now)
    {
        string key = Key(path, mode, size);
        long delay = ShellThumbnailProxy.GetFailureRetryDelayMilliseconds(mode);
        long maxDelay = mode == ShellImageMode.Thumbnail ? 300_000 : 30_000;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var previous))
            {
                // A coalesced extraction can notify several callers about one failure.
                if (now < previous.RetryAt) return;
                if (now - previous.RetryAt < maxDelay)
                    delay = Math.Min(previous.DelayMs * 2, maxDelay);
            }
            else if (_entries.Count >= capacity)
            {
                _entries.Remove(_entries.MinBy(pair => pair.Value.RetryAt).Key);
            }
            _entries[key] = new(path, delay, now + delay);
        }
    }

    internal void Forget(string path, ShellImageMode mode, int size)
    {
        lock (_gate) _entries.Remove(Key(path, mode, size));
    }

    internal void Invalidate(string path)
    {
        lock (_gate)
        {
            foreach (var pair in _entries)
                if (StringComparer.OrdinalIgnoreCase.Equals(pair.Value.Path, path))
                    _entries.Remove(pair.Key);
        }
    }

    internal void Clear()
    {
        lock (_gate) _entries.Clear();
    }
}
