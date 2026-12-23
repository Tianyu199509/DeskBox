using DeskBox.Models;
using DeskBox.Services.Display;
using Windows.Graphics;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // Previous versions kept the last projected capsule anchor alongside the
    // expanded panel, even if it came from another mode. Only compare two actual
    // edits made in the SAME frame. Never infer adjacency from coincident ratios.
    private static bool RestoreLegacyColumns(AdaptiveItem[] items, List<WidgetSurfaceLayoutProfile> layouts,
        int width, int height, double scale)
    {
        if (items.Length > AdaptiveDisplayPlan.MaxComponent) return false;
        bool linked = false;
        var consumed = new HashSet<int>();
        for (int i = 0; i < items.Length; i++)
        {
            var capsule = items[i];
            if (!capsule.Capsule || capsule.Pinned || capsule.Tuned ||
                layouts[i].FrameReferences is not { Count: > 0 } edits) continue;
            foreach (var (key, compact) in edits.Where(e => WidgetFrameReferences.IsUsable(e.Value))
                         .OrderByDescending(e => e.Value.AuthoredAtUtc).ThenBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!IsCornerAnchor(compact.CompactPositionAnchor) ||
                    compact.CompactPositionMarginX is not { } mx || compact.CompactPositionMarginY is not { } my ||
                    !double.IsFinite(mx) || !double.IsFinite(my)) continue;
                var c = compact.Clone();
                c.PositionAnchor = compact.CompactPositionAnchor;
                c.PositionMarginX = mx; c.PositionMarginY = my;
                c.Width = capsule.Preferred.Width / scale;
                c.Height = capsule.Preferred.Height / scale;
                var bar = PlaceRect(c, c.FrameWidth, c.FrameHeight);
                for (int j = 0; j < items.Length; j++)
                {
                    var panel = items[j];
                    if (panel.Capsule || consumed.Contains(j) ||
                        layouts[j].FrameReferences?.GetValueOrDefault(key) is not { CompactOnly: false } peer ||
                        !WidgetFrameReferences.IsUsable(peer) ||
                        !WidgetFrameReferences.IsSameFrame(peer, c.FrameWidth, c.FrameHeight)) continue;
                    var rect = PlaceRect(peer, c.FrameWidth, c.FrameHeight);
                    bool below = bar.Top >= rect.Bottom - .5;
                    double distance = below ? bar.Top - rect.Bottom : rect.Top - bar.Bottom;
                    if (distance is < -.5 or > 32 || Math.Abs(rect.Left - bar.Left) > 1 ||
                        Math.Abs(peer.Width - c.Width) > 32) continue;

                    // A later, explicitly edited full panel fixes the column's
                    // origin. Its companion inherits the gap, not an unrelated
                    // bottom or left margin from the last projection.
                    var origin = panel.Preferred;
                    if (!panel.Tuned && !panel.Pinned)
                    {
                        int w = panel.Locked ? origin.Width : WidgetPositioningService.ToPhysicalPixels(peer.Width, scale);
                        int h = panel.Locked ? origin.Height : WidgetPositioningService.ToPhysicalPixels(peer.Height, scale);
                        int x = (int)Math.Round(rect.Left * scale), y = (int)Math.Round(rect.Top * scale);
                        if (IsFarAnchorX(peer.PositionAnchor)) x = width - w - (int)Math.Round(peer.PositionMarginX * scale);
                        if (IsFarAnchorY(peer.PositionAnchor)) y = height - h - (int)Math.Round(peer.PositionMarginY * scale);
                        origin = new(x, y, w, h);
                    }
                    int gap = (int)Math.Round(Math.Max(0, distance) * scale);
                    var next = new RectInt32(origin.X, below ? origin.Y + origin.Height + gap :
                        origin.Y - capsule.Preferred.Height - gap, capsule.Preferred.Width, capsule.Preferred.Height);
                    int shiftX = Math.Min(0, width - origin.X - Math.Max(origin.Width, next.Width));
                    int shiftY = Math.Min(0, height - Math.Max(origin.Y + origin.Height, next.Y + next.Height));
                    if (!panel.Tuned && !panel.Pinned)
                    {
                        origin.X += shiftX; next.X += shiftX; origin.Y += shiftY; next.Y += shiftY;
                    }
                    items[j] = panel with { Source = rect, Preferred = origin, FrameWidth = c.FrameWidth, FrameHeight = c.FrameHeight };
                    items[i] = capsule with { Source = bar, Preferred = next, FrameWidth = c.FrameWidth, FrameHeight = c.FrameHeight };
                    DisplayLayoutTrace.Write($"stage=legacyColumn panel={DisplayLayoutTrace.Id(panel.Id)} capsule={DisplayLayoutTrace.Id(capsule.Id)} gapPx={gap}");
                    consumed.Add(j);
                    linked = true;
                    break;
                }
                // A more recent independent placement supersedes older pairs.
                break;
            }
        }
        return linked;
    }
}
