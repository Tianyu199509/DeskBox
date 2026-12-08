namespace DeskBox.Helpers;

internal sealed class OutboundSourceAvailabilityProbe(Func<string, bool> pathExists)
{
    // Keep timed-out filesystem calls registered until they actually finish.
    // Retrying the same selection joins that work instead of starting another SMB call.
    private readonly Dictionary<string, Task<bool>> _pending =
        new(StringComparer.OrdinalIgnoreCase);

    internal async Task<bool> CheckAsync(
        IReadOnlyList<string> sourcePaths,
        int timeoutMs = 3000)
    {
        if (sourcePaths.Count == 0)
        {
            return false;
        }

        string[] snapshot = sourcePaths.ToArray();
        string key = string.Join('\0', snapshot.Order(StringComparer.OrdinalIgnoreCase));
        Task<bool> probe;
        lock (_pending)
        {
            if (!_pending.TryGetValue(key, out var pending))
            {
                // Distinct unresponsive shares must not exhaust the thread pool.
                if (_pending.Count >= 8)
                {
                    return false;
                }

                pending = Task.Run(() =>
                {
                    try
                    {
                        return snapshot.All(pathExists);
                    }
                    finally
                    {
                        lock (_pending)
                        {
                            _pending.Remove(key);
                        }
                    }
                });
                _pending.Add(key, pending);
            }
            probe = pending;
        }

        try
        {
            return await probe.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
