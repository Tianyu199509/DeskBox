using DeskBox.Models;

namespace DeskBox.Services.Performance;

/// <summary>
/// Process-wide snapshot of the latest <see cref="CompositorPressureEvaluation"/>
/// published by <see cref="WidgetManager"/> so widget controls and shells can
/// react to compositor pressure changes without resolving global service locators.
/// </summary>
internal static class CompositorPressureCoordinator
{
    private static readonly object s_gate = new();
    private static CompositorPressureEvaluation s_current = new(
        IsHighCompositorPressure: false,
        ShouldParkUnfocusedDecorativeAnimations: false,
        ShouldShowMultiWindowAcrylicAdvisory: false,
        RecommendMicaAlternative: true,
        VisibleIndependentWindowCount: 0,
        VisibleAcrylicWindowCount: 0,
        MaxDisplayRefreshRateHz: 60);

    public static event Action? StateChanged;

    public static CompositorPressureEvaluation Current
    {
        get
        {
            lock (s_gate)
            {
                return s_current;
            }
        }
    }

    public static bool Update(CompositorPressureEvaluation evaluation)
    {
        bool changed;
        lock (s_gate)
        {
            changed = s_current != evaluation;
            if (changed)
            {
                s_current = evaluation;
            }
        }

        if (!changed)
        {
            return false;
        }

        Action? handlers = StateChanged;
        if (handlers is not null)
        {
            foreach (Delegate subscriber in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)subscriber)();
                }
                catch (Exception ex)
                {
                    App.LogVerbose($"[CompositorPressure] Listener failed: {ex.Message}");
                }
            }
        }

        return true;
    }
}
