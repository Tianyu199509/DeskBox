using DeskBox.Models;
using Windows.Graphics;

namespace DeskBox.Services.Display;

// A screen is projected from one immutable set of rectangles. The union of
// aligned edges and adjacent rows/columns determines which edge a run follows.
// Only if translation cannot fit do we solve for new sizes and release margins.
internal static class ArrangementPlanner
{
    private static int Px(double dip, double scale) => (int)Math.Round(dip * scale);
    private static int Size(double dip, double scale) => WidgetPositioningService.ToPhysicalPixels(dip, scale);

    internal static bool Valid(DisplayArrangement f, double scale, bool checkPixels = true)
    {
        if (f.Width is not (> 0 and <= 100000) || f.Height is not (> 0 and <= 100000) ||
            f.Spacing is not (>= 0 and <= 1024) || f.Members.Count is 0 or > 256) return false;
        var boxes = new List<RectInt32>();
        foreach (var b in f.Members.Values)
        {
            if (b is null || !(b.Width > 0 && b.Height > 0 && b.X >= -1 && b.Y >= -1 &&
                b.X + b.Width <= f.Width + 1 && b.Y + b.Height <= f.Height + 1)) return false;
            if (checkPixels) boxes.Add(new(Px(b.X, scale), Px(b.Y, scale), Size(b.Width, scale), Size(b.Height, scale)));
        }
        return !checkPixels || WorkspaceLayout.InBounds(boxes, Px(f.Width, scale), Px(f.Height, scale));
    }

    // Only a single, explicitly captured display frame can express layering.
    // Unrelated per-widget references are still repaired by the legacy solver.
    internal static bool HasOverlap(IEnumerable<ArrangedSurface> members)
    {
        var boxes = members.ToArray();
        for (int i = 0; i < boxes.Length; i++)
        for (int j = 0; j < i; j++)
        {
            var a = boxes[i];
            var b = boxes[j];
            if (a.X < b.X + b.Width && b.X < a.X + a.Width &&
                a.Y < b.Y + b.Height && b.Y < a.Y + a.Height) return true;
        }
        return false;
    }

    internal static AdaptiveFit Project(DisplayArrangement frame, AdaptiveItem[] live,
        int width, int height, double scale, double? snap, bool grow, out RectInt32[] result)
    {
        var matched = new List<int>();
        var source = new List<ElasticRect>();
        for (int i = 0; i < live.Length; i++)
        {
            var item = live[i];
            if (!frame.Members.TryGetValue(item.Id, out var b) || item.Capsule != b.Capsule) continue;
            double cap = item.Locked ? 1 : item.FixedContent ? WidgetElasticLayout.FixedContentMaxGrowScale : double.PositiveInfinity;
            source.Add(new(b.X, b.Y, b.X + b.Width, b.Y + b.Height, cap));
            matched.Add(i);
        }

        var right = FarAnchors(source, frame.Width, false);
        var bottom = FarAnchors(source, frame.Height, true);
        bool sameFrame = Px(frame.Width, scale) == width && Px(frame.Height, scale) == height;
        var elastic = grow && !sameFrame ? ElasticDisplayPlan.Create(frame.Width, frame.Height, width / scale, height / scale,
            source, allowGrow: true) : null;
        var projected = new AdaptiveItem[matched.Count];
        bool changedGap = snap.HasValue && Math.Abs(snap.Value - frame.Spacing) > .01;
        for (int i = 0; i < matched.Count; i++)
        {
            var item = live[matched[i]];
            var b = frame.Members[item.Id];
            var r = source[i];
            int x = Px(b.X, scale), y = Px(b.Y, scale);
            int w = Size(b.Width, scale), h = Size(b.Height, scale);
            if (elastic is not null && !item.Pinned)
            {
                var horizontal = elastic.X.MapItem(r.Left, r.Right, right[i], r.MaxGrowScale);
                var vertical = elastic.Y.MapItem(r.Top, r.Bottom, bottom[i], r.MaxGrowScale);
                x = Px(horizontal.Start, scale);
                y = Px(vertical.Start, scale);
                if (!item.Locked)
                {
                    w = Math.Max(Math.Min(w, item.MinimumWidth), Px(horizontal.End, scale) - x);
                    h = Math.Max(Math.Min(h, item.MinimumHeight), Px(vertical.End, scale) - y);
                }
            }
            else
            {
                if (right[i]) x += width - Px(frame.Width, scale);
                if (bottom[i]) y += height - Px(frame.Height, scale);
            }
            // Respect current locks, including ones set after the snapshot.
            if (item.Pinned) { x = item.Preferred.X; y = item.Preferred.Y; }
            if (item.Locked && !item.Capsule) { w = item.Preferred.Width; h = item.Preferred.Height; }
            if (item.Capsule) h = item.Preferred.Height;
            projected[i] = item with { Source = r, FrameWidth = frame.Width, FrameHeight = frame.Height,
                Preferred = new(x, y, w, h), InitialSpacing = frame.Spacing, SnapEdges = b.SnapEdges, Tuned = false };
        }

        var slots = projected.Select(p => p.Preferred).ToArray();
        var fit = AdaptiveFit.Exact;
        if (HasOverlap(matched.Select(i => frame.Members[live[i].Id])))
        {
            // Preserve offsets within a stack, including on mixed DPI desktops.
            // A stack that crosses the work area edge shifts as one unit first.
            fit = FitLayeredFrame(projected, slots, width, height);
        }
        else if (!sameFrame || changedGap || projected.Any(p => p.WorkAreaEdges != 0) ||
            !WorkspaceLayout.Valid(slots, width, height))
            fit = AdaptiveDisplayPlan.Compute(projected, width, height, scale, snap, grow, out slots);

        // A newly enabled surface or a changed collapse state must not supply
        // a second reference frame for the rest of the screen.
        result = new RectInt32[live.Length];
        for (int i = 0; i < matched.Count; i++) result[matched[i]] = slots[i];
        if (matched.Count == live.Length) return fit;
        if (fit == AdaptiveFit.Conflict)
            return AdaptiveDisplayPlan.Compute(live, width, height, scale, snap, grow, out result);
        var obstacles = slots.Select(r => new WidgetPlacementPlanner.Obstacle(r)).ToList();
        foreach (int i in Enumerable.Range(0, live.Length).Where(i => !matched.Contains(i))
                     .OrderByDescending(i => live[i].Pinned).ThenByDescending(i => live[i].Locked))
        {
            var extra = live[i];
            var space = new WorkspaceLayout(new(0, 0, width, height), obstacles, Px(snap ?? 0, scale), Size(32, scale));
            if (!space.TryCommit(extra.Preferred, extra.Locked, extra.MinimumWidth, extra.MinimumHeight, out var next))
                return AdaptiveDisplayPlan.Compute(live, width, height, scale, snap, grow, out result);
            result[i] = next;
            obstacles.Add(new(next));
        }
        return fit;
    }

    private static AdaptiveFit FitLayeredFrame(AdaptiveItem[] items, RectInt32[] slots, int width, int height)
    {
        var roots = Enumerable.Range(0, items.Length).ToArray();
        int Root(int i)
        {
            while (roots[i] != i) i = roots[i];
            return i;
        }
        for (int i = 0; i < items.Length; i++)
        for (int j = 0; j < i; j++)
        {
            var a = items[i].Source;
            var b = items[j].Source;
            if (a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom)
                roots[Root(i)] = Root(j);
        }
        var fit = AdaptiveFit.Exact;
        foreach (var stack in Enumerable.Range(0, slots.Length).GroupBy(Root))
        {
            int left = stack.Min(i => slots[i].X), top = stack.Min(i => slots[i].Y);
            int right = stack.Max(i => slots[i].X + slots[i].Width);
            int bottom = stack.Max(i => slots[i].Y + slots[i].Height);
            int dx = right - left > width ? 0 : Math.Clamp(0, -left, width - right);
            int dy = bottom - top > height ? 0 : Math.Clamp(0, -top, height - bottom);
            foreach (int i in stack)
            {
                var r = slots[i];
                int w = Math.Clamp(r.Width, 1, width), h = Math.Clamp(r.Height, 1, height);
                if (w != r.Width || h != r.Height)
                    fit = items[i].Locked || fit == AdaptiveFit.Limited ? AdaptiveFit.Limited : AdaptiveFit.Compressed;
                slots[i] = new(Math.Clamp(r.X + (items[i].Pinned ? 0 : dx), 0, width - w),
                    Math.Clamp(r.Y + (items[i].Pinned ? 0 : dy), 0, height - h), w, h);
            }
        }
        return fit;
    }

    private static bool[] FarAnchors(List<ElasticRect> members, double limit, bool vertical)
    {
        double Begin(ElasticRect r) => vertical ? r.Top : r.Left;
        double End(ElasticRect r) => vertical ? r.Bottom : r.Right;
        double CrossStart(ElasticRect r) => vertical ? r.Left : r.Top;
        double CrossEnd(ElasticRect r) => vertical ? r.Right : r.Bottom;
        int[] roots = Enumerable.Range(0, members.Count).ToArray();
        int Root(int index)
        {
            while (roots[index] != index) index = roots[index];
            return index;
        }
        for (int i = 0; i < members.Count; i++)
        for (int j = 0; j < i; j++)
        {
            var a = members[i]; var b = members[j];
            double gap = Math.Max(Begin(a) - End(b), Begin(b) - End(a));
            bool adjacent = gap <= WidgetElasticLayout.SpacingThresholdDips &&
                Math.Min(CrossEnd(a), CrossEnd(b)) > Math.Max(CrossStart(a), CrossStart(b));
            if (adjacent)
                roots[Root(i)] = Root(j);
        }
        var result = new bool[members.Count];
        foreach (var run in Enumerable.Range(0, members.Count).GroupBy(Root))
        {
            double near = run.Min(i => Begin(members[i]));
            double far = limit - run.Max(i => End(members[i]));
            // When a column spans almost the full height, changes in
            // resolution should not detach its top from shorter neighbours.
            bool useFar = near > far && !(vertical && near <= WidgetElasticLayout.SpacingThresholdDips);
            foreach (int i in run) result[i] = useFar;
        }
        return result;
    }
}
