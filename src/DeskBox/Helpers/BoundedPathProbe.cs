namespace DeskBox.Helpers;

/// <summary>
/// Windows filesystem calls can outlive their caller. Keep the slot and join
/// repeat requests until the worker actually finishes. Never cache the result.
/// Each instance represents one kind of check, keyed by its immutable inputs.
/// </summary>
internal sealed class BoundedPathProbe<T>(int capacity = 8)
{
    private readonly Dictionary<string, Task<T>> _pending = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<T> RunAsync(
        string key, Func<T> read, T unavailable, int timeoutMs, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Task<T> probe;
        lock (_pending)
        {
            if (!_pending.TryGetValue(key, out var pending))
            {
                if (_pending.Count >= capacity) return unavailable;

                pending = Task.Run(() =>
                {
                    try { return read(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                        ArgumentException or NotSupportedException or System.Security.SecurityException)
                    {
                        return unavailable;
                    }
                    finally
                    {
                        lock (_pending) _pending.Remove(key);
                    }
                });
                _pending.Add(key, pending);
            }
            probe = pending;
        }

        try
        {
            return await probe.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return unavailable;
        }
    }
}
