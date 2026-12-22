using Windows.Graphics;

namespace DeskBox.Services.Display;

// Everything in this file is monitor-local physical pixels. Source is normalized
// to the target area only for ordering. Gaps come from the authored DIP frame.
internal readonly record struct AdaptiveItem(
    string Id, ElasticRect Source, double FrameWidth, double FrameHeight,
    RectInt32 Preferred, bool Locked, bool Pinned, bool Tuned, bool FixedContent,
    double? InitialSpacing, int SnapEdges, int MinimumWidth, int MinimumHeight, bool Capsule = false, int WorkAreaEdges = 0,
    int ManualHeight = 0);

internal enum AdaptiveFit { Exact, Compressed, Reordered, Limited, Conflict }

internal static class AdaptiveDisplayPlan
{
    // Bound closure work even for imported configurations with thousands of items.
    internal const int MaxComponent = 64;

    internal static AdaptiveFit Compute(
        AdaptiveItem[] items, int width, int height, double scale, double? snap,
        bool grow, out RectInt32[] result) =>
        WorkspaceLayout.Restore(items, width, height, scale, snap, grow, out result);

    internal static AdaptiveFit SolveAxes(AdaptiveItem[] items, int width, int height, double scale,
        double? snap, bool grow, out RectInt32[] result)
    {
        result = items.Select(i => Clamp(i.Preferred, width, height)).ToArray();
        if (items.Length == 0) return AdaptiveFit.Exact;
        if (items.Length > MaxComponent) return Pack(items, result, width, height, scale, snap);
        var x = new Axis(items, width, scale, snap, grow, false);
        var y = new Axis(items, height, scale, snap, grow, true);
        bool repaired = false;
        for (int i = 0; i < items.Length; i++)
            for (int j = i + 1; j < items.Length; j++)
            {
                var a = items[i];
                var b = items[j];
                bool mixed = Math.Abs(a.FrameWidth - b.FrameWidth) > .5 || Math.Abs(a.FrameHeight - b.FrameHeight) > .5;
                // Never derive ordering from ratios in unrelated reference frames.
                double dx = mixed ? x.ProjectedGap(i, j) / (double)width : x.Gap(i, j);
                double dy = mixed ? y.ProjectedGap(i, j) / (double)height : y.Gap(i, j);
                if (dx < 0 && dy < 0)
                {
                    // Old overlaps are not evidence of deliberate stacking.
                    var smaller = x.NormalizedIntrusion(i, j) < y.NormalizedIntrusion(i, j) ? x : y;
                    smaller.Separate(i, j, false, true);
                    repaired = true;
                    continue;
                }
                bool diagonal = dx >= 0 && dy >= 0;
                var axis = dx >= 0 && (!diagonal || dx >= dy) ? x : y;
                axis.Separate(i, j, !diagonal, mixed);
            }

        if (!x.Solve(result) || !y.Solve(result))
            return Pack(items, result, width, height, scale, snap);
        if (items.Any(i => i.Locked && (i.Preferred.Width > width || i.Preferred.Height > height)))
            return AdaptiveFit.Limited;
        if (items.Any(i => i.Preferred.Width > width || i.Preferred.Height > height))
            return AdaptiveFit.Compressed;
        return repaired || x.Relaxed || y.Relaxed ? AdaptiveFit.Compressed : AdaptiveFit.Exact;
    }

    private static RectInt32 Clamp(RectInt32 r, int width, int height)
    {
        int w = Math.Clamp(r.Width, 1, width), h = Math.Clamp(r.Height, 1, height);
        return new(Math.Clamp(r.X, 0, width - w), Math.Clamp(r.Y, 0, height - h), w, h);
    }

    private readonly record struct Distance(int A, int B, int Value, bool FollowsSnap = false);
    private sealed class Axis
    {
        private readonly AdaptiveItem[] _items;
        private readonly int _limit;
        private readonly double _scale;
        private readonly double? _snap;
        private readonly bool _vertical, _grow;
        private readonly List<Distance> _order = [], _aligned = [], _gaps = [];
        private readonly List<Distance> _screen = [];
        private readonly double[] _start, _end;
        private readonly byte[]? _verticalNeighbours;
        private bool PreferHeight(int i) => _verticalNeighbours?[i] == 3 &&
            _items[i].ManualHeight > 0 && !_items[i].Locked && !_items[i].Capsule;
        internal bool Relaxed { get; private set; }

        internal Axis(AdaptiveItem[] items, int limit, double scale, double? snap, bool grow, bool vertical)
        {
            _items = items;
            _limit = limit;
            _scale = scale;
            _snap = snap;
            _vertical = vertical;
            if (vertical && items.Any(t => t.ManualHeight > 0))
                _verticalNeighbours = new byte[items.Length];
            _grow = grow;
            _start = new double[items.Length];
            _end = new double[items.Length];
            for (int i = 0; i < items.Length; ++i)
            {
                var r = items[i].Source;
                double frame = Frame(i);
                _start[i] = (vertical ? r.Top : r.Left) / frame;
                _end[i] = (vertical ? r.Bottom : r.Right) / frame;
                double left = _start[i] * frame, right = frame * (1 - _end[i]);
                // A fixed-size layout opens up in the middle when the screen grows.
                if (Docked(i, false))
                    _screen.Add(new(0, L(i), Pixel(_snap!.Value)));
                else if (grow || Docked(i, true) || limit <= Pixel(frame) || left <= right)
                    AddGap(0, L(i), left, false);
                if (Docked(i, true))
                    _screen.Add(new(R(i), 1, Pixel(_snap!.Value)));
                else if (grow || Docked(i, false) || limit <= Pixel(frame) || right < left)
                    AddGap(R(i), 1, right, false);
                for (int j = 0; j < i; ++j)
                {
                    if (Math.Abs(frame - Frame(j)) > .5)
                    {
                        // The capsule and its column may have been tuned in
                        // different modes. Compare only their live edges.
                        if (!_vertical && items[i].Capsule != items[j].Capsule &&
                            items[i].Tuned != items[j].Tuned &&
                            Math.Abs(Size(i) - Size(j)) <= Pixel(32) &&
                            (Math.Abs(Start(i) - Start(j)) <= 1 ||
                             Math.Abs(Start(i) + Size(i) - Start(j) - Size(j)) <= 1))
                        {
                            _aligned.Add(new(L(i), L(j), 0));
                            _aligned.Add(new(R(i), R(j), 0));
                        }
                        continue;
                    }
                    if (Math.Abs(_start[i] - _start[j]) * frame < .5)
                        _aligned.Add(new(L(i), L(j), 0));
                    if (Math.Abs(_end[i] - _end[j]) * frame < .5)
                        _aligned.Add(new(R(i), R(j), 0));
                }
            }
        }

        private static int L(int i) => 2 + 2 * i;
        private static int R(int i) => 3 + 2 * i;
        private double Frame(int i) => _vertical ? _items[i].FrameHeight : _items[i].FrameWidth;
        // Normalizing two endpoints then subtracting can turn a half-pixel
        // (e.g. 5 DIP at 150%) into 7.49999999999. Match the snap overlay.
        private int Pixel(double d) => (int)Math.Round(Math.Round(d * _scale, 8));
        private int Start(int i) => _vertical ? _items[i].Preferred.Y : _items[i].Preferred.X;
        private int Size(int i) => Math.Clamp(_vertical ? _items[i].Preferred.Height : _items[i].Preferred.Width, 1, _limit);
        private bool Docked(int i, bool far) => _snap.HasValue &&
            (_items[i].WorkAreaEdges & ((_vertical ? 4 : 1) * (far ? 2 : 1))) != 0;
        private bool HasDock(int i) => Docked(i, false) || Docked(i, true);

        private bool Attached(int i, bool far, double gap)
        {
            var item = _items[i];
            int bit = (_vertical ? 4 : 1) * (far ? 2 : 1);
            return (item.SnapEdges & bit) != 0 && item.InitialSpacing is double spacing &&
                Math.Abs(gap - spacing) <= 1.01;
        }

        private void AddGap(int a, int b, double d, bool attached)
        {
            if (d < -.5 || d > WidgetElasticLayout.SpacingThresholdDips + .01) return;
            bool follows = attached && _snap.HasValue;
            _gaps.Add(new(a, b, Pixel(Math.Max(0, follows ? _snap!.Value : d)), follows));
        }

        internal double Gap(int i, int j)
        {
            double gap = Math.Max(_start[j] - _end[i], _start[i] - _end[j]);
            return Math.Abs(gap) < .0000001 ? 0 : gap;
        }

        internal int ProjectedGap(int i, int j) =>
            Math.Max(Start(i) - Start(j) - Size(j), Start(j) - Start(i) - Size(i));

        internal double NormalizedIntrusion(int i, int j) =>
            -ProjectedGap(i, j) / (double)Math.Max(1, Size(i) + Size(j));

        internal void Separate(int i, int j, bool adjacent, bool projected)
        {
            if (projected ? (long)Start(i) * 2 + Size(i) > (long)Start(j) * 2 + Size(j) : _start[i] > _start[j])
                (i, j) = (j, i);
            _order.Add(new(R(i), L(j), 0));
            if (!adjacent)
            {
                if (projected && ProjectedGap(i, j) < 0 && _snap is { } inset)
                    _gaps.Add(new(R(i), L(j), Pixel(inset), false));
                return;
            }
            // Use only vertical neighbours that overlap horizontally and have
            // a real shared gutter. A floating panel or the last row of a
            // column must remain free to follow the screen edge.
            if (_verticalNeighbours is not null)
            {
                double distance = projected ? ProjectedGap(i, j) / _scale : (_start[j] - _end[i]) * Frame(i);
                if (distance is >= -.5 and <= WidgetElasticLayout.SpacingThresholdDips)
                {
                    _verticalNeighbours[i] |= 2;
                    _verticalNeighbours[j] |= 1;
                }
            }
            if (projected)
            {
                // No historical gutter connects different source frames.
                // Only enforce near contacts; unrelated diagonals are order only.
                double d = ProjectedGap(i, j) / _scale;
                if (_snap is { } gapDip && d < gapDip)
                    _gaps.Add(new(R(i), L(j), Pixel(gapDip)));
                return;
            }
            if (Math.Abs(Frame(i) - Frame(j)) > .5) return;
            double gap = (_start[j] - _end[i]) * Frame(i);
            AddGap(R(i), L(j), gap, Attached(i, true, gap) || Attached(j, false, gap));
        }

        internal bool Solve(RectInt32[] output)
        {
            // Prefer fitting the content before relaxing the minimum. The only
            // exception to a size lock is a panel larger than this work area.
            var limits = Constraints(false);
            if (limits is null)
            {
                Relaxed = true;
                limits = Constraints(true);
                if (limits is null) return false;
            }
            // A conflicting saved pair needs room for the gap before a
            // stale tuned height can consume every remaining pixel.
            foreach (var link in _order)
            {
                int i = (link.A - 2) / 2, j = (link.B - 2) / 2;
                if (_snap is { } snap && ProjectedGap(i, j) < 0)
                    limits.AtMost(link.B, link.A, -Pixel(snap));
            }
            var priority = Enumerable.Range(0, _items.Length)
                .OrderByDescending(i => _items[i].Tuned)
                .ThenByDescending(i => _items[i].Pinned)
                .ThenByDescending(i => _items[i].Locked).ToArray();
            foreach (int i in priority)
            {
                if (_items[i].Tuned && !HasDock(i) && !PreferHeight(i))
                {
                    limits.Prefer(L(i), R(i), Size(i));
                    limits.Prefer(0, L(i), Start(i));
                }
                else if (_items[i].Pinned) limits.Prefer(0, L(i), Start(i));
            }
            foreach (var link in _aligned) Relaxed |= !limits.TryEqual(link.A, link.B, 0);
            // Find the largest common gutter that fits rather than spending
            // all the slack on whichever widget happens to enumerate first.
            int requested = _gaps.Where(g => g.FollowsSnap).Select(g => g.Value).DefaultIfEmpty(0).Max();
            int allowed = requested;
            // A rigid row on a large display or a locked column on a narrow
            // one may fit its gutters only if we release the outside margins.
            bool keepEdges = _screen.Count == 0 && TestGaps(limits, requested, true);
            if (requested > 0 && !TestGaps(limits, requested, keepEdges))
            {
                int low = 0, high = requested;
                while (low < high)
                {
                    int mid = (low + high + 1) / 2;
                    if (TestGaps(limits, mid, keepEdges)) low = mid;
                    else high = mid - 1;
                }
                allowed = low;
                Relaxed = true;
            }
            // Keep the row or column connected. When a locked panel makes
            // the full chain too long, release only the infeasible screen
            // contacts. Manual margins must not consume a snapped edge.
            if (_screen.Count > 0)
            {
                foreach (var link in _gaps.Where(g => g.A != 0 && g.B != 1).OrderBy(g => g.FollowsSnap))
                    Relaxed |= !limits.TryEqual(link.A, link.B, link.FollowsSnap ? allowed : link.Value);
                foreach (var link in _screen)
                    Relaxed |= !limits.TryEqual(link.A, link.B, link.Value);
            }
            foreach (var link in _gaps.Where(g => _screen.Count == 0 || g.A == 0 || g.B == 1)
                         .OrderBy(g => !keepEdges && (g.A == 0 || g.B == 1))
                         .ThenBy(g => !keepEdges && (_vertical ? g.B == 1 : g.A == 0))
                         .ThenBy(g => g.FollowsSnap))
                Relaxed |= !limits.TryEqual(link.A, link.B, link.FollowsSnap ? allowed : link.Value);
            // Locks, order, margins and spacing are already constrained.
            // Reserve the last hand-resized middle height before the bottom
            // panel consumes the remainder. Prefer clamps to the feasible
            // interval and never changes the saved DIP value.
            if (_verticalNeighbours is not null)
                foreach (int i in priority)
                    if (PreferHeight(i)) limits.Prefer(L(i), R(i), _items[i].ManualHeight);
            foreach (int i in priority)
            {
                // On shrink a flexible panel can yield to a locked neighbour.
                // Preserve its opposite edge where possible.
                int start = Start(i), end = start + Size(i);
                if (_items[i].Locked || !_grow && _limit > Pixel(Frame(i)))
                    limits.Prefer(L(i), R(i), Size(i));
                if (start > _limit - end)
                {
                    limits.Prefer(0, R(i), end);
                    limits.Prefer(0, L(i), start);
                }
                else
                {
                    limits.Prefer(0, L(i), start);
                    limits.Prefer(0, R(i), end);
                }
            }
            for (int i = 0; i < output.Length; i++)
            {
                int start = limits.Position(L(i)), size = limits.Position(R(i)) - start;
                if (_vertical) { output[i].Y = start; output[i].Height = size; }
                else { output[i].X = start; output[i].Width = size; }
            }
            return true;
        }

        private bool TestGaps(Bounds bounds, int pixels, bool includeEdges)
        {
            var trial = bounds.Copy();
            foreach (var link in _gaps)
            {
                if (!includeEdges && (link.A == 0 || link.B == 1)) continue;
                if (!trial.TryEqual(link.A, link.B, link.FollowsSnap ? pixels : link.Value)) return false;
            }
            return true;
        }

        private Bounds? Constraints(bool compact)
        {
            var b = new Bounds(2 + _items.Length * 2);
            b.TryEqual(0, 1, _limit);
            for (int i = 0; i < _items.Length; i++)
            {
                var item = _items[i];
                // Widths/heights use the same rounding as the window and its
                // locked neighbour. Snap distances still use overlay rounding.
                var source = item.Source;
                double extent = _vertical ? source.Bottom - source.Top : source.Right - source.Left;
                int natural = WidgetPositioningService.ToPhysicalPixels(Math.Round(extent, 8), _scale);
                // Only an attached, resizable edge may absorb spare space
                // beyond the saved fixed-size extent on this axis.
                int max = item.Locked ? Size(i) : HasDock(i) ? _limit :
                    !_grow ? natural : item.FixedContent ? (int)Math.Round(1.5 * natural) : _limit;
                if (PreferHeight(i)) max = Math.Max(max, item.ManualHeight);
                max = Math.Clamp(max, 1, _limit);
                int min = item.Locked ? max : Math.Clamp(compact ? Pixel(50) :
                    (_vertical ? item.MinimumHeight : item.MinimumWidth), 1, max);
                if (!b.AtMost(L(i), 0, 0) || !b.AtMost(1, R(i), 0) ||
                    !b.AtMost(L(i), R(i), max) || !b.AtMost(R(i), L(i), -min)) return null;
            }
            foreach (var link in _order)
                if (!b.AtMost(link.B, link.A, 0)) return null;
            return b;
        }
    }

    // d[a,b] is the tightest upper bound on position[b] - position[a].
    // Closure after adding one edge only needs paths through that edge.
    // Integer limits keep shared edges identical even under fractional DPI.
    private sealed class Bounds
    {
        private const int Infinity = 1 << 27;
        private readonly int[] _d;
        private readonly int _n;
        internal Bounds(int n)
        {
            _n = n;
            _d = new int[n * n];
            Array.Fill(_d, Infinity);
            for (int i = 0; i < n; i++) _d[i * n + i] = 0;
        }

        private Bounds(Bounds b) { _n = b._n; _d = (int[])b._d.Clone(); }
        internal Bounds Copy() => new(this);
        internal int Position(int index) => _d[index];
        internal bool TryEqual(int a, int b, int value) =>
            value <= _d[a * _n + b] && -value <= _d[b * _n + a] &&
            AtMost(a, b, value) && AtMost(b, a, -value);
        internal void Prefer(int a, int b, int value) =>
            TryEqual(a, b, Math.Clamp(value, -_d[b * _n + a], _d[a * _n + b]));

        internal bool AtMost(int a, int b, int value)
        {
            if (_d[a * _n + b] <= value) return true;
            if (_d[b * _n + a] < -value) return false;
            for (int i = 0; i < _n; i++)
            {
                int offset = i * _n;
                if (_d[offset + a] == Infinity) continue;
                int cost = _d[offset + a] + value;
                if (cost >= _d[offset + b]) continue;
                for (int j = 0; j < _n; j++)
                {
                    int next = _d[b * _n + j];
                    if (next != Infinity && cost + next < _d[offset + j])
                        _d[offset + j] = cost + next;
                }
            }
            return true;
        }
    }

    internal static bool Intersects(RectInt32 a, RectInt32 b) => WorkspaceLayout.Intersects(a, b);

    private static AdaptiveFit Pack(AdaptiveItem[] items, RectInt32[] output,
        int width, int height, double scale, double? snap)
    {
        for (int i = 0; i < items.Length; i++)
            output[i] = Clamp(items[i].Preferred, width, height);
        if (items.Length > 256) return AdaptiveFit.Conflict;
        var order = Enumerable.Range(0, items.Length).OrderByDescending(i => items[i].Locked)
            .ThenByDescending(i => items[i].Tuned || items[i].Pinned)
            .ThenBy(i => output[i].Y).ThenBy(i => output[i].X).ToArray();
        var placed = new List<RectInt32>();
        for (int pass = 0; pass < 3; pass++)
        {
            placed.Clear();
            int gap = pass == 0 ? (int)Math.Round((snap ?? 0) * scale) : 0;
            foreach (int i in order)
            {
                var r = Clamp(items[i].Preferred, width, height);
                if (pass != 0 && !items[i].Locked)
                {
                    r.Width = Math.Min(r.Width, pass == 1 ? items[i].MinimumWidth : (int)Math.Round(50 * scale));
                    r.Height = Math.Min(r.Height, pass == 1 ? items[i].MinimumHeight : (int)Math.Round(50 * scale));
                }
                if (!TrySlot(r, placed, width, height, gap, out var slot)) break;
                output[i] = slot;
                placed.Add(slot);
            }
            if (placed.Count == items.Length) return AdaptiveFit.Reordered;
        }
        for (int i = 0; i < items.Length; i++) output[i] = Clamp(items[i].Preferred, width, height);
        return AdaptiveFit.Conflict;
    }

    internal static bool TrySlot(RectInt32 preferred, List<RectInt32> taken, int width, int height, int gap, out RectInt32 slot)
    {
        slot = Clamp(preferred, width, height);
        var preferredSlot = slot;
        if (!taken.Any(r => Intersects(r, preferredSlot))) return true;
        // A free interval's nearest point is either the original coordinate or
        // an obstacle boundary. Search both sides before considering another row.
        long best = long.MaxValue;
        var sorted = taken.OrderBy(r => r.X).ToArray();
        foreach (int inset in gap > 0 ? new[] { gap, 0 } : new[] { 0 })
        {
            var rows = new HashSet<int> { 0, height - slot.Height, preferredSlot.Y };
            foreach (var r in sorted)
            {
                rows.Add(r.Y - slot.Height - inset);
                rows.Add(r.Y + r.Height + inset);
            }
            foreach (int y in rows.Order())
            {
                if (y < 0 || y + slot.Height > height) continue;
                int left = 0;
                for (int i = 0; i <= sorted.Length; ++i)
                {
                    bool last = i == sorted.Length;
                    var r = last ? default : sorted[i];
                    if (!last && (r.Y >= y + slot.Height + inset || r.Y + r.Height + inset <= y)) continue;
                    int right = (last ? width : r.X - inset) - slot.Width;
                    if (right >= left)
                    {
                        int x = Math.Clamp(preferredSlot.X, left, right);
                        long dx = x - preferredSlot.X, dy = y - preferredSlot.Y;
                        // Allow a tight local fit if the only full-gutter choice
                        // would send a capsule to another part of the display.
                        long penalty = inset == 0 && gap > 0 ? 2L * (gap + 1) : 0;
                        long distance = (long)Math.Round(Math.Sqrt(dx * dx + dy * dy)) + penalty;
                        if (distance < best)
                        {
                            slot = new RectInt32(x, y, preferredSlot.Width, preferredSlot.Height);
                            best = distance;
                        }
                    }
                    if (!last) left = Math.Max(left, r.X + r.Width + inset);
                    if (left + slot.Width > width) break;
                }
            }
        }
        return best != long.MaxValue;
    }
}
