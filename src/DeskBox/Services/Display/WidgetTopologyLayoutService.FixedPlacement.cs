using DeskBox.Models;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // An older build may already have saved the colliding shelter. On a
    // cold start with unchanged displays use the live capture as-is. Never
    // replay a whole profile or disturb an explicit placement on this screen.
    private static bool RecoverBorrowedPlacements(AppSettings settings, WidgetTopologyLayoutProfile profile)
    {
        if (!profile.Surfaces.Values.Any(layout => layout?.IsAuthoritative != true)) return false;
        var surfaces = EnumerateSurfaces(settings)
            .Where(item => profile.Surfaces.ContainsKey(item.SurfaceId) && LayoutParticipation.Occupies(settings, item.Config))
            .Select(item =>
            {
                var layout = profile.Surfaces[item.SurfaceId];
                bool borrowed = layout.IsAuthoritative != true &&
                    IsBorrowedFallbackSurface(item.Config, item.Group, profile) &&
                    HasOfflineAuthoritativeOrigin(settings, item.SurfaceId, profile);
                return (item.SurfaceId, item.Config, item.Group, Layout: layout, IsBorrowedFallback: borrowed);
            }).ToList();
        if (!surfaces.Any(item => item.IsBorrowedFallback)) return false;
        var moved = CoordinateFixedLayouts(settings, surfaces, profile.Monitors, borrowedOnly: true);
        foreach (var item in surfaces)
            if (moved.Contains(item.Layout))
                ApplyToSurface(settings, item.Config, item.Group, item.Layout);
        return moved.Count != 0;
    }

    // Fixed-size layouts retain manual overlaps. A display change may combine
    // different reference frames, or shelter an offline screen's widgets among
    // local ones. Work in monitor-local physical pixels, like the adaptive plan.
    internal static HashSet<WidgetSurfaceLayoutProfile> CoordinateFixedLayouts(AppSettings settings,
        List<(string SurfaceId, WidgetConfig Config, WidgetGroupConfig? Group,
            WidgetSurfaceLayoutProfile Layout, bool IsBorrowedFallback)> surfaces,
        IReadOnlyList<WidgetTopologyMonitorProfile> monitors, bool borrowedOnly = false)
    {
        var moved = new HashSet<WidgetSurfaceLayoutProfile>(ReferenceEqualityComparer.Instance);
        var shell = settings.WidgetShell;
        foreach (var cohort in surfaces.Where(item => LayoutParticipation.Occupies(settings, item.Config))
                     .GroupBy(item => ResolveRealizationMonitor(item.Layout, monitors)))
        {
            if (cohort.Key is not { WorkAreaWidth: > 0, WorkAreaHeight: > 0 } monitor) continue;
            var (w, h) = EffectiveWorkArea(monitor);
            bool Projected(WidgetSurfaceLayoutProfile layout) => !borrowedOnly && UsableReference(layout, monitor) is { } reference &&
                !WidgetFrameReferences.IsSameFrame(reference, w, h);
            if (!cohort.Any(item => item.IsBorrowedFallback || Projected(item.Layout))) continue;
            double scale = NormalizeScale(monitor.DpiScale);
            int gap = shell.ResizeSnapEnabled
                ? WidgetPositioningService.ToPhysicalMargin(SettingsService.NormalizeWidgetSnapSpacing(shell.WidgetSnapSpacing), scale)
                : 0;
            var local = new List<WidgetPlacementPlanner.Obstacle>();
            var projected = new List<RestingPlacement>();
            var borrowed = new List<RestingPlacement>();
            foreach (var item in cohort.OrderBy(item => item.SurfaceId, StringComparer.Ordinal))
            {
                bool compact = LayoutParticipation.CompactAfterActivation(settings, item.Config, item.Group, monitors);
                if (compact && IsInCapsuleBar(shell)) continue;
                var placement = RestingPlacement.Resolve(shell, item.Config, item.Group, item.Layout, monitor, compact);
                if (item.IsBorrowedFallback) borrowed.Add(placement);
                else if (Projected(item.Layout)) projected.Add(placement);
                else local.Add(new(placement.Bounds));
            }

            // Only an exact current-frame obstacle justifies moving a local
            // projection. Never reinterpret overlaps within one authored frame.
            int homeCount = local.Count;
            foreach (var item in projected)
                Place(item, local.Take(homeCount).Any(other => SubstantiallyOverlaps(item.Bounds, other.Bounds)));
            foreach (var item in borrowed) Place(item, resolve: true);

            void Place(RestingPlacement item, bool resolve)
            {
                var preferred = item.Bounds;
                var slot = resolve
                    ? WidgetPlacementPlanner.Place(item.AvailableArea(monitor, preferred), preferred, local, gap,
                        item.Compact ? preferred.Height : WidgetPositioningService.ToPhysicalPixels(32, scale), restore: true)
                    : preferred;
                if (slot.X != preferred.X || slot.Y != preferred.Y)
                {
                    // The fixed-size planner can clip an oversized request to
                    // score it. Reposition the original size without shrinking.
                    slot.Width = preferred.Width;
                    slot.Height = preferred.Height;
                    item.Position(monitor, slot);
                    moved.Add(item.Layout);
                    DisplayLayoutTrace.Write($"stage=relocate fixed=true compact={item.Compact} requestedLocalPx={DisplayLayoutTrace.Rect(preferred)} chosenLocalPx={DisplayLayoutTrace.Rect(slot)}");
                }
                local.Add(new(slot));
            }
        }
        return moved;
    }

    private static bool SubstantiallyOverlaps(RectInt32 a, RectInt32 b)
    {
        int width = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        int height = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
        return width > 0 && height > 0 &&
            (long)width * height > 0.35 * Math.Min((long)a.Width * a.Height, (long)b.Width * b.Height);
    }
}
