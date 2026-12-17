using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Overlaps asynchronous content readiness without dispatching WinUI creation
/// to worker threads. The caller's synchronization context is retained.
/// </summary>
internal static class StartupWidgetRestoreRunner
{
    internal const int MaximumPendingRestores = 2;

    // OrderBy is stable. Order only the startup view, never the persisted layout.
    internal static IReadOnlyList<WidgetConfig> Prioritize(IReadOnlyList<WidgetConfig> configs, bool hidden) =>
        hidden ? configs : configs.OrderBy(static widget => widget.WidgetKind switch
        {
            WidgetKind.File => 0,
            WidgetKind.QuickCapture or WidgetKind.Todo or WidgetKind.Glance or WidgetKind.Search => 1,
            _ => 2
        }).ToArray();

    internal static bool CanShowPendingShell(WidgetConfig config, bool hidden, bool grouped) =>
        !hidden && !grouped && !config.IsDisabled && !config.IsCollapsed &&
        config.WidgetKind == WidgetKind.File;

    internal static async Task RestoreAsync<T>(
        IReadOnlyList<T> widgets,
        Func<T, Task> restore,
        Action<T, Exception> reportFailure)
    {
        var pending = new List<Task>(MaximumPendingRestores);
        foreach (T widget in widgets)
        {
            if (pending.Count == MaximumPendingRestores)
            {
                Task completed = await Task.WhenAny(pending);
                await completed;
                pending.Remove(completed);
            }

            pending.Add(RestoreOneAsync(widget));
            // Let content Loaded events and the first rendered frame progress.
            await Task.Yield();
        }

        await Task.WhenAll(pending);

        async Task RestoreOneAsync(T widget)
        {
            try
            {
                await restore(widget);
            }
            catch (Exception ex)
            {
                reportFailure(widget, ex);
            }
        }
    }
}
