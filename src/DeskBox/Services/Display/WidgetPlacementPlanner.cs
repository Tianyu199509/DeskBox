using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>All rectangles and gaps are in physical pixels of the same desktop.</summary>
internal static class WidgetPlacementPlanner
{
    internal readonly record struct Obstacle(RectInt32 Bounds, bool ExpandedPreview = false);

    internal static RectInt32 Place(
        RectInt32 area, RectInt32 preferred, IReadOnlyList<Obstacle> obstacles,
        int gap, int titleHeight, bool restore = false)
    {
        if (area.Width <= 0 || area.Height <= 0) return preferred;
        int w = Math.Clamp(preferred.Width, 1, area.Width);
        int h = Math.Clamp(preferred.Height, 1, area.Height);
        int lastX = area.X + area.Width - w, lastY = area.Y + area.Height - h;
        var origin = new RectInt32(Math.Clamp(preferred.X, area.X, lastX),
            Math.Clamp(preferred.Y, area.Y, lastY), w, h);
        var occupied = obstacles.Where(o => Intersects(area, o.Bounds)).ToArray();
        if (occupied.Length == 0) return origin;

        // Never disturb a usable saved position just to enforce spacing.
        if (restore && !occupied.Any(o => !o.ExpandedPreview && Intersects(origin, o.Bounds)))
            return origin;

        gap = Math.Max(0, gap);
        if (!restore && !occupied.Any(o => Intersects(
                new RectInt32(origin.X - gap, origin.Y - gap, w + 2 * gap, h + 2 * gap), o.Bounds)))
            return origin;
        int top = occupied.Where(o => !o.ExpandedPreview).Select(o => o.Bounds.Y)
            .DefaultIfEmpty(origin.Y).Min();
        var xs = new HashSet<int> { origin.X, area.X, lastX };
        var ys = new HashSet<int> { origin.Y, area.Y, lastY };
        var alignedColumns = new HashSet<int> { origin.X };
        foreach (var obstacle in occupied)
        {
            var b = obstacle.Bounds;
            AddEdges(xs, b.X, b.Width, w, gap);
            AddEdges(ys, b.Y, b.Height, h, gap);
            if (obstacle.ExpandedPreview) continue;
            alignedColumns.Add(b.X);
            alignedColumns.Add(b.X + b.Width - w);
            alignedColumns.Add(b.X - w - gap);
            alignedColumns.Add(b.X + b.Width + gap);
        }

        // A free rectangle can slide until each axis meets a work-area or
        // obstacle edge. Include flush edges for the no-gap fallback as well.
        // Try the natural right-to-left columns before using outer margins.
        int[] columns = xs.Where(x => x >= area.X && x <= lastX)
            .OrderBy(x => restore ? Math.Abs(x - origin.X) : alignedColumns.Contains(x) ? 0 : 1)
            .ThenByDescending(x => x).ToArray();
        int[] rows = ys.Where(y => y >= area.Y && y <= lastY)
            .OrderBy(y => restore ? Math.Abs(y - origin.Y) : y < top ? int.MaxValue : y - area.Y)
            .ThenBy(y => y).ToArray();

        RectInt32 best = origin;
        var score = (int.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue);
        int header = Math.Clamp(titleHeight, 1, h);
        foreach (int x in columns)
        {
            // Only the windows intersecting this column can affect its rows.
            var nearby = occupied.Where(o => x < o.Bounds.X + o.Bounds.Width + gap &&
                x + w + gap > o.Bounds.X).ToArray();
            foreach (int y in rows)
            {
                long overlap = 0, coveredTitle = 0;
                bool tight = false, blocksExpansion = false;
                foreach (var obstacle in nearby)
                {
                    var b = obstacle.Bounds;
                    if (y >= b.Y + b.Height + gap || y + h + gap <= b.Y) continue;
                    if (obstacle.ExpandedPreview)
                    {
                        blocksExpansion |= x < b.X + b.Width && x + w > b.X &&
                            y < b.Y + b.Height && y + h > b.Y;
                        continue;
                    }
                    tight = true;
                    int dx = Math.Min(x + w, b.X + b.Width) - Math.Max(x, b.X);
                    int dy = Math.Min(y + h, b.Y + b.Height) - Math.Max(y, b.Y);
                    if (dx <= 0 || dy <= 0) continue;
                    overlap += (long)dx * dy;
                    coveredTitle += (long)dx * Math.Max(0, Math.Min(y + header, b.Y + b.Height) - Math.Max(y, b.Y));
                }

                int tier = overlap > 0 ? 4 : (tight ? 2 : 0) + (blocksExpansion ? 1 : 0);
                long distance = restore || overlap > 0
                    ? Math.Abs((long)x - origin.X) + Math.Abs((long)y - origin.Y) : 0;
                var candidate = (tier, overlap, coveredTitle, distance);
                if (candidate.CompareTo(score) >= 0) continue;
                score = candidate;
                best = new RectInt32(x, y, w, h);
                if (!restore && tier == 0) return best;
            }
        }
        return best;
    }

    private static void AddEdges(HashSet<int> points, int start, int size, int extent, int gap)
    {
        points.Add(start);
        points.Add(start + size - extent);
        points.Add(start - extent - gap);
        points.Add(start + size + gap);
        points.Add(start - extent);
        points.Add(start + size);
    }

    private static bool Intersects(RectInt32 a, RectInt32 b) =>
        a.X < b.X + b.Width && a.X + a.Width > b.X &&
        a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;
}
