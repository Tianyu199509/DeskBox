namespace DeskBox.Controls;

// Owned by the view dispatcher. Invalidations during the settle delay share
// the next capture. Those arriving inside RenderAsync get one later capture.
internal sealed class MarkdownSnapshotQueue(Func<int, Task> capture, Func<Task> settle)
{
    private int _generation;
    private bool _requested;
    private bool _running;

    internal bool IsCurrent(int generation) => _generation == generation;

    internal void Clear()
    {
        _generation++;
        _requested = false;
    }

    internal void Request()
    {
        _generation++;
        _requested = true;
        if (!_running) _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _running = true;
        try
        {
            while (_requested)
            {
                await settle();
                if (!_requested) break;
                _requested = false;
                await capture(_generation);
            }
        }
        finally
        {
            _running = false;
        }
    }
}
