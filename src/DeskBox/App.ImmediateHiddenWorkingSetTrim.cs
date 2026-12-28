using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox;

public partial class App
{
    // Native visibility and the tray animation completion may arrive in
    // either order. Only the last fully-hidden transition starts the quiet
    // clock. The ordinary quiescence timer owns the delay and the actual trim.
    private readonly HiddenWorkingSetTrimTracker _hiddenTrimTransition = new();

    internal void ObserveWidgetVisibilityForMemoryMaintenance(WidgetMemoryVisibilitySnapshot visibility)
    {
        if (_hiddenTrimTransition.Observe(visibility, IsQuiescenceWorkingSetTrimEnabled)
            is not long generation)
        {
            return;
        }

        s_memoryMaintenance.Invalidate();
        _quiescenceWorkingSetTrimTimer?.Stop();
        if (!UiDispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                () => SafeFireAndForget(() => StartHiddenQuietPeriodAsync(generation))))
        {
            _hiddenTrimTransition.TryConsume(generation);
        }
    }

    private async Task StartHiddenQuietPeriodAsync(long generation)
    {
        if (!_hiddenTrimTransition.IsPending(generation)) return;
        try
        {
            if (WidgetManager is { } manager)
                await manager.WaitForTrayAnimationsIdleAsync();
        }
        finally
        {
            if (_hiddenTrimTransition.TryConsume(generation) && !IsShuttingDown)
                NoteQuiescenceWorkingSetTrimActivity();
        }
    }
}
