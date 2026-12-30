namespace DeskBox.Services;

/// <summary>Compare only matching adapters across adjacent samples, on the sampler's lock.</summary>
internal sealed class WidgetNetworkThroughput
{
    private Dictionary<Guid, (ulong Received, ulong Sent)> _previous = [];
    private long? _timestamp;

    internal Dictionary<Guid, (ulong Received, ulong Sent)> Pending { get; private set; } = [];

    internal bool IsDue(long now) => _timestamp is not long last || now - last >= 100;

    internal void Reset()
    {
        _timestamp = null;
        _previous.Clear();
        Pending.Clear();
    }

    internal (double Download, double Upload, bool HasDelta) Commit(long now)
    {
        long elapsed = now - (_timestamp ?? now);
        double received = 0;
        double sent = 0;
        bool observed = false;
        if (elapsed > 0)
        {
            foreach (var (id, current) in Pending)
            {
                // A new NIC, a reconnect or a reset supplies a baseline only.
                // Its lifetime counter is never a peak in the last interval.
                if (!_previous.TryGetValue(id, out var previous) ||
                    current.Received < previous.Received || current.Sent < previous.Sent)
                    continue;
                received += current.Received - previous.Received;
                sent += current.Sent - previous.Sent;
                observed = true;
            }
        }
        (_previous, Pending) = (Pending, _previous);
        Pending.Clear();
        _timestamp = now;
        return observed
            ? (received * 1000 / elapsed, sent * 1000 / elapsed, true)
            : (0, 0, false);
    }
}