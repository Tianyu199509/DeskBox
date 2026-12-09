namespace DeskBox.Helpers;

internal sealed class OutboundSourceAvailabilityProbe(Func<string, bool> pathExists, Func<string, bool>? confirmLocal = null)
{
    // Keep timed-out filesystem calls registered until they actually finish.
    // Retrying the same selection joins that work instead of starting another SMB call.
    private readonly Dictionary<string, Task<bool>> _pending =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly OutboundSourceAvailabilityProbe? _localChecks =
        confirmLocal is null ? null : new(confirmLocal);

    internal async Task<bool> CheckAsync(
        IReadOnlyList<string> sourcePaths,
        int timeoutMs = 3000)
    {
        if (sourcePaths.Count == 0)
        {
            return false;
        }

        string[] snapshot = sourcePaths.ToArray();
        if (_localChecks is not null && !snapshot.Any(path => path.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            long start = Environment.TickCount64;
            if (await _localChecks.CheckAsync(snapshot, timeoutMs).ConfigureAwait(false)) return true;
            timeoutMs -= (int)Math.Min(timeoutMs, Environment.TickCount64 - start);
            if (timeoutMs <= 0) return false;
        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
