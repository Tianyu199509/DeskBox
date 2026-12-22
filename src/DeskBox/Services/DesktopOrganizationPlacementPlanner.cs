using DeskBox.Models;
using Windows.Graphics;

namespace DeskBox.Services;

public sealed class DesktopOrganizationPlacementPlanner
{
    public const double DefaultEdgeMargin = 16;
    public const double DefaultGap = 12;

    public bool TryAssignBounds(
        DesktopOrganizationPlan plan,
        DesktopOrganizationRect workArea,
        IReadOnlyCollection<DesktopOrganizationRect> occupiedBounds,
        double widgetWidth,
        double widgetHeight,
        double edgeMargin = DefaultEdgeMargin,
        double gap = DefaultGap)
    {
        return TryAssignPhysicalBounds(plan, Physical(workArea),
            occupiedBounds.Select(b => new WidgetPlacementPlanner.Obstacle(Physical(b))).ToList(),
            widgetWidth, widgetHeight, edgeMargin, gap);
    }

    internal static bool TryAssignPhysicalBounds(DesktopOrganizationPlan plan, RectInt32 workArea,
        List<WidgetPlacementPlanner.Obstacle> occupied, double widgetWidth, double widgetHeight,
        double edgeMargin, double gap, int titleHeight = 32, RectInt32? learned = null)
    {
        if (!double.IsFinite(widgetWidth) || !double.IsFinite(widgetHeight) ||
            widgetWidth <= 0 || widgetHeight <= 0 || workArea.Width <= 0 || workArea.Height <= 0)
        {
            foreach (var target in plan.Targets) target.PlannedBounds = null;
            return false;
        }
        int margin = Math.Max(0, (int)Math.Round(edgeMargin));
        int width = Math.Max(1, (int)Math.Round(widgetWidth));
        var preferred = new RectInt32(workArea.X + workArea.Width - margin - width,
            workArea.Y + margin, width, Math.Max(1, (int)Math.Round(widgetHeight)));
        var targets = plan.Targets.Where(t => t.CreatesWidget).ToArray();
        var scene = new Display.WorkspaceLayout(workArea, occupied, (int)Math.Round(gap), titleHeight);
        if (!scene.TryCreate(targets.Length, preferred, out var batch, learned))
        {
            foreach (var target in targets) target.PlannedBounds = null;
            return false;
        }
        for (int i = 0; i < targets.Length; i++)
        {
            var bounds = batch[i];
            targets[i].PlannedBounds = new DesktopOrganizationRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            DisplayLayoutTrace.Write($"stage=organize index={i} count={targets.Length} unit={DisplayLayoutTrace.Id(targets[i].TargetWidgetId)} boundsPx={DisplayLayoutTrace.Rect(bounds)}");
        }
        return true;
    }

    private static RectInt32 Physical(DesktopOrganizationRect r) =>
        new((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
}
