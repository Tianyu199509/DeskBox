namespace DeskBox.Helpers;

internal sealed class OutboundSourceAvailabilityProbe(Func<string, bool> pathExists, Func<string, bool>? confirmLocal = null)
{
    private readonly BoundedPathProbe<bool> _checks = new(isolateBlockingReads: true);
    private readonly BoundedPathProbe<bool>? _localChecks = confirmLocal is null ? null : new();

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
        if (_localChecks is not null && !snapshot.Any(path => path.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            long start = Environment.TickCount64;
            if (await _localChecks.RunAsync(key, () => snapshot.All(confirmLocal!), false, timeoutMs)
                    .ConfigureAwait(false)) return true;
            timeoutMs -= (int)Math.Min(timeoutMs, Environment.TickCount64 - start);
            if (timeoutMs <= 0) return false;
        }
        return await _checks.RunAsync(key, () => snapshot.All(pathExists), false, timeoutMs).ConfigureAwait(false);
    }
}
