using Windows.Graphics;
using Obstacle = DeskBox.Services.WidgetPlacementPlanner.Obstacle;

namespace DeskBox.Services.Display;

// All authoritative rectangles are monitor-local physical pixels. The boundary
// adapters are the only places which translate desktop coordinates.
internal sealed class WorkspaceLayout
{
    private readonly RectInt32 _area;
    private readonly int _gap;
    private readonly int _title;
    private readonly List<Obstacle> _reserved;
    private readonly List<RectInt32> _solid;
    private RectInt32 Local(RectInt32 r) => new(r.X - _area.X, r.Y - _area.Y, r.Width, r.Height);
    private RectInt32 Global(RectInt32 r) => new(r.X + _area.X, r.Y + _area.Y, r.Width, r.Height);

    internal WorkspaceLayout(RectInt32 area, IEnumerable<Obstacle> occupied, int gap, int titleHeight)
    {
        _area = area;
        _gap = Math.Max(0, gap);
        _title = Math.Max(1, titleHeight);
        _reserved = occupied.Where(o => Intersects(area, o.Bounds)).ToList();
        _solid = _reserved.Where(o => !o.ExpandedPreview).Select(o => Local(o.Bounds)).ToList();
    }

    internal static bool Intersects(RectInt32 a, RectInt32 b) =>
        (long)a.X < (long)b.X + b.Width && (long)b.X < (long)a.X + a.Width &&
        (long)a.Y < (long)b.Y + b.Height && (long)b.Y < (long)a.Y + a.Height;

    internal static bool Inside(RectInt32 r, int w, int h) =>
        r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 &&
        (long)r.X + r.Width <= w && (long)r.Y + r.Height <= h;

    // Manual arrangements only require accessible rectangles. Proposals made
    // by the automatic solver additionally require disjoint slots.
    internal static bool InBounds(IReadOnlyList<RectInt32> rectangles, int width, int height) =>
        rectangles.All(r => Inside(r, width, height));

    internal static bool Valid(IReadOnlyList<RectInt32> rectangles, int width, int height)
    {
        for (int i = 0; i < rectangles.Count; i++)
        {
            if (!Inside(rectangles[i], width, height)) return false;
            for (int j = 0; j < i; j++)
                if (Intersects(rectangles[i], rectangles[j])) return false;
        }
        return true;
    }

    private bool Free(RectInt32 r, List<RectInt32> occupied) =>
        Inside(r, _area.Width, _area.Height) && !occupied.Any(b => Intersects(r, b));

    // Project all items first. Pair order must never be derived from fractions
    // belonging to different monitors, resolutions or individual tuning frames.
    internal static AdaptiveFit Restore(AdaptiveItem[] items, int width, int height, double scale,
        double? snap, bool grow, out RectInt32[] result)
    {
        var fit = AdaptiveDisplayPlan.SolveAxes(items, width, height, scale, snap, grow, out result);
        if (Valid(result, width, height)) return fit;
        if (items.Length > 256) return AdaptiveFit.Conflict;
        var order = Enumerable.Range(0, items.Length).OrderByDescending(i => items[i].Locked)
            .ThenByDescending(i => items[i].Tuned || items[i].Pinned)
            .ThenBy(i => items[i].Id, StringComparer.Ordinal);
        var placed = new List<RectInt32>();
        var fixedRects = new RectInt32[items.Length];
        var workspace = new WorkspaceLayout(new(0, 0, width, height), [], (int)Math.Round((snap ?? 0) * scale),
            WidgetPositioningService.ToPhysicalPixels(32, scale));
        foreach (int i in order)
        {
            var item = items[i];
            if (!workspace.Fit(result[i], placed, item.Locked, item.MinimumWidth, item.MinimumHeight,
                    out var slot)) return AdaptiveFit.Conflict;
            placed.Add(slot);
            fixedRects[i] = slot;
        }
        if (!Valid(fixedRects, width, height)) return AdaptiveFit.Conflict;
        result = fixedRects;
        return AdaptiveFit.Reordered;
    }

    // A coordinated drag has one degree of freedom per axis. Clip at the
    // last in-bounds displacement along the pointer vector. A stationary
    // window (including a locked one) does not constrain the formation.
    internal static PointInt32 SettleFormation(RectInt32 area, RectInt32[] original, PointInt32 delta)
    {
        bool Fits(PointInt32 d)
        {
            foreach (var r in original)
            {
                var moved = new RectInt32(r.X - area.X + d.X, r.Y - area.Y + d.Y, r.Width, r.Height);
                if (!Inside(moved, area.Width, area.Height)) return false;
            }
            return true;
        }
        if (Fits(delta)) return delta;
        if (!Fits(default)) return default;
        int low = 0, high = Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y));
        if (high == 0) return default;
        double length = high;
        PointInt32 Offset(int distance) => new((int)Math.Round(delta.X * (distance / length)),
            (int)Math.Round(delta.Y * (distance / length)));
        while (low + 1 < high)
        {
            int mid = low + (high - low) / 2;
            if (Fits(Offset(mid))) low = mid;
            else high = mid;
        }
        return Offset(low);
    }

    internal static bool TryPlaceGesture(RectInt32 area, RectInt32 requested, bool locked,
        int minW, int minH, out RectInt32 accepted)
    {
        accepted = requested;
        if (area.Width <= 0 || area.Height <= 0 || requested.Width <= 0 || requested.Height <= 0)
            return false;
        if (Inside(new(requested.X - area.X, requested.Y - area.Y, requested.Width, requested.Height),
                area.Width, area.Height)) return true;
        // Keep existing clipping and minimum-size rules for off-screen drops.
        return new WorkspaceLayout(area, [], 0, 1).TryCommit(requested, locked, minW, minH, out accepted);
    }

    internal bool TryCommit(RectInt32 requested, bool locked, int minW, int minH, out RectInt32 accepted)
    {
        var r = Local(requested);
        if (!locked && !Inside(r, _area.Width, _area.Height))
        {
            int x = Math.Max(0, r.X), y = Math.Max(0, r.Y);
            var clipped = new RectInt32(x, y, Math.Min(_area.Width, r.X + r.Width) - x,
                Math.Min(_area.Height, r.Y + r.Height) - y);
            if (clipped.Width >= minW && clipped.Height >= minH && Free(clipped, _solid))
            {
                accepted = Global(clipped);
                return true;
            }
        }
        bool found = Fit(r, _solid, locked, minW, minH, out var slot);
        accepted = Global(slot);
        return found;
    }

    // Keep the existing desktop immutable. Prefer full size, then a tighter
    // layout, then a usable smaller size. On a full display allow layering.
    internal bool TryCreate(int count, RectInt32 preferred, out RectInt32[] batch)
    {
        batch = [];
        if (count == 0) return true;
        if (count < 0 || count > 256 || _area.Width <= 0 || _area.Height <= 0 ||
            preferred.Width <= 0 || preferred.Height <= 0) return false;
        if (TryCreateDisjoint(count, preferred, out batch)) return true;

        // Do not squeeze a new widget into an unusable sliver. Place it at
        // normal size, keeping the headers of this batch accessible.
        var occupied = new List<Obstacle>(_reserved);
        var layered = new RectInt32[count];
        for (int i = 0; i < count; i++)
        {
            var rect = WidgetPlacementPlanner.Place(_area, preferred, occupied, _gap, _title);
            if (i > 0 && layered.AsSpan(0, i).Contains(rect))
            {
                // Even the best slot is already used. Cascade the batch
                // from the top down so each title can still be grabbed.
                return TryCascade(count, preferred, out batch);
            }
            layered[i] = rect;
            occupied.Add(new(rect));
        }
        batch = layered;
        return true;
    }

    private bool TryCascade(int count, RectInt32 preferred, out RectInt32[] batch)
    {
        batch = [];
        int w = Math.Min(preferred.Width, _area.Width), h = Math.Min(preferred.Height, _area.Height);
        int step = Math.Clamp(_title, 1, h);
        int columns = _area.Width / w;
        int rows = (count + columns - 1) / columns;
        h = Math.Min(h, _area.Height - (rows - 1) * step);
        if (h < Math.Min(preferred.Height, 3 * step)) return false;
        batch = Enumerable.Range(0, count).Select(i => new RectInt32(
            _area.X + _area.Width - (1 + i / rows) * w, _area.Y + i % rows * step, w, h)).ToArray();
        return true;
    }

    private bool TryCreateDisjoint(int count, RectInt32 preferred, out RectInt32[] batch)
    {
        batch = [];
        int w = Math.Min(_area.Width, preferred.Width), h = Math.Min(_area.Height, preferred.Height);
        int minW = Math.Min(w, Math.Max(w / 2, (int)Math.Round(_title * 4.375)));
        int minH = Math.Min(h, Math.Max(h / 2, _title * 3));
        if (w <= 0 || h <= 0 || (long)minW * minH * count > (long)_area.Width * _area.Height) return false;
        RectInt32[]? best = null;
        long bestArea = -1;
        // An exact full-size batch wins. If it fails, compare whole-column
        // heights/widths with a layout that only shortens the last free slot.
        var options = new HashSet<(int W, int H)> { (w, h) };
        for (int n = 2; n <= Math.Min(count, 12); n++)
        {
            int rowH = Math.Min(h, Math.Max(minH, (_area.Height - (n + 1) * _gap) / n));
            int colW = Math.Min(w, Math.Max(minW, (_area.Width - (n + 1) * _gap) / n));
            options.Add((w, rowH));
            options.Add((colW, h));
            options.Add((colW, rowH));
        }
        options.Add((minW, minH));
        foreach (var size in options.OrderByDescending(o => (long)o.W * o.H).ThenByDescending(o => o.W))
        {
            if ((long)size.W * size.H * count <= bestArea) break;
            var occupied = new List<Obstacle>(_reserved);
            var solid = new List<RectInt32>(_solid);
            var current = new RectInt32[count];
            long usable = 0;
            for (int i = 0; i < count; i++)
            {
                var request = new RectInt32(preferred.X + w - size.W, preferred.Y, size.W, size.H);
                var next = WidgetPlacementPlanner.Place(_area, request, occupied, _gap, _title);
                var slot = Local(next);
                // Preview-only regions are a preference, never a hard reservation.
                if (!Free(slot, solid) && !Fit(slot, solid, false, minW, minH, out slot))
                {
                    usable = -1;
                    break;
                }
                current[i] = slot;
                usable += (long)slot.Width * slot.Height;
                solid.Add(slot);
                occupied.Add(new(Global(slot)));
            }
            if (usable > bestArea && Valid(current, _area.Width, _area.Height))
            {
                best = current;
                bestArea = usable;
                if (usable == (long)count * w * h) break;
            }
        }
        if (best is null) return false;
        batch = best.Select(Global).ToArray();
        return true;
    }

    private bool Fit(RectInt32 r, List<RectInt32> occupied, bool locked, int minW, int minH, out RectInt32 slot)
    {
        if (AdaptiveDisplayPlan.TrySlot(r, occupied, _area.Width, _area.Height, _gap, out slot)) return true;
        if (locked) return false;
        // On a fixed column inspect the free vertical intervals, and then
        // transpose the problem. This preserves full width or height if possible.
        RectInt32 chosen = default;
        long best = long.MinValue;
        foreach (int gap in new[] { _gap, 0 }.Distinct())
        {
            Search(false, gap);
            Search(true, gap);
            if (best != long.MinValue) break;
        }
        if (best == long.MinValue)
        {
            var min = new RectInt32(r.X, r.Y, Math.Min(r.Width, minW), Math.Min(r.Height, minH));
            return AdaptiveDisplayPlan.TrySlot(min, occupied, _area.Width, _area.Height, _gap, out slot);
        }
        slot = chosen;
        return true;

        void Search(bool transpose, int gap)
        {
            static RectInt32 Flip(RectInt32 v) => new(v.Y, v.X, v.Height, v.Width);
            var pref = transpose ? Flip(r) : r;
            int width = transpose ? _area.Height : _area.Width;
            int height = transpose ? _area.Width : _area.Height;
            int extent = Math.Min(width, pref.Width);
            var obs = (transpose ? occupied.Select(Flip) : occupied.AsEnumerable()).OrderBy(o => o.Y).ToArray();
            var xs = new HashSet<int> { Math.Clamp(pref.X, 0, width - extent), 0, width - extent };
            foreach (var o in obs)
            {
                xs.Add(o.X); xs.Add(o.X + o.Width - extent); xs.Add(o.X - extent - gap); xs.Add(o.X + o.Width + gap);
            }
            foreach (int x in xs.Order())
            {
                if (x < 0 || x + extent > width) continue;
                int from = 0;
                for (int j = 0; j <= obs.Length; j++)
                {
                    bool last = j == obs.Length;
                    var o = last ? default : obs[j];
                    if (!last && (x + extent + gap <= o.X || o.X + o.Width + gap <= x)) continue;
                    int to = last ? height : o.Y - gap;
                    int use = Math.Min(pref.Height, to - from);
                    if (use >= Math.Min(pref.Height, transpose ? minW : minH))
                    {
                        int y = Math.Clamp(pref.Y, from, to - use);
                        var candidate = new RectInt32(x, y, extent, use);
                        if (transpose) candidate = Flip(candidate);
                        // Preserve column edges when two free rectangles offer the same capacity.
                        long alignment = occupied.Any(o => o.X == candidate.X &&
                            (o.Y + o.Height + gap == candidate.Y || candidate.Y + candidate.Height + gap == o.Y))
                            ? _area.Width : 0;
                        long value = (long)extent * use * 8 + alignment - Math.Abs(candidate.X - r.X) - Math.Abs(candidate.Y - r.Y);
                        if (value > best && Free(candidate, occupied)) { best = value; chosen = candidate; }
                    }
                    if (!last) from = Math.Max(from, o.Y + o.Height + gap);
                }
            }
        }
    }
}
