using DeskBox.Models;
using Windows.Graphics;

namespace DeskBox.Services.Display;

// Allocate only the interior of an already placed column. The work area,
// horizontal layout, outer insets and inter-widget gaps come from the shared
// planner and are never reconstructed from a previous projection.
internal static class ColumnHeightPlanner
{
    internal static bool Usable(ColumnHeightReference? column) =>
        column is { Screen.Length: > 0, Members.Length: >= 3 and <= AdaptiveDisplayPlan.MaxComponent } &&
        column.Members.All(m => m is { Id.Length: > 0, Height: > 0 and <= 100000 }) &&
        column.Members.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() == column.Members.Length;

    internal static ColumnHeightReference? Capture(DisplayArrangement frame, string editedId)
    {
        if (frame.Members.GetValueOrDefault(editedId) is not { Capsule: false } origin) return null;
        var peers = frame.Members.Where(p => p.Value is { } b &&
            SameColumn(origin.X, origin.Width, b.X, b.Width, 1))
            .OrderBy(p => p.Value.Y).ThenBy(p => p.Key, StringComparer.Ordinal).ToArray();
        int first = Array.FindIndex(peers, p => p.Key == editedId);
        if (first < 0) return null;
        int last = first;
        bool Joined(int i) => peers[i + 1].Value.Y - peers[i].Value.Y - peers[i].Value.Height
            is >= -.5 and <= WidgetElasticLayout.SpacingThresholdDips;
        while (first > 0 && Joined(first - 1)) first--;
        while (last + 1 < peers.Length && Joined(last)) last++;
        if (last - first < 2 || last - first >= AdaptiveDisplayPlan.MaxComponent) return null;
        return new(frame.Screen, peers[first..(last + 1)]
            .Select(p => new ColumnHeightMember(p.Key, p.Value.Height, p.Value.Capsule)).ToArray());
    }

    private static bool SameColumn(double x, double width, double otherX, double otherWidth, double tolerance) =>
        Math.Min(width, otherWidth) >= .75 * Math.Max(width, otherWidth) &&
        (Math.Abs(x - otherX) <= tolerance || Math.Abs(x + width - otherX - otherWidth) <= tolerance);

    internal static void Apply(IReadOnlyList<ColumnHeightReference> columns, AdaptiveItem[] items,
        RectInt32[] slots, int width, int height, double scale)
    {
        if (items.Length < 3 || items.Length > AdaptiveDisplayPlan.MaxComponent) return;
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < items.Length; i++)
            if (!index.TryAdd(items[i].Id, i)) return;
        foreach (var column in columns)
        {
            if (!Usable(column)) continue;
            var indices = column.Members.Select(m => index.GetValueOrDefault(m.Id, -1)).ToArray();
            if (indices.Any(i => i < 0)) continue;
            var trial = (RectInt32[])slots.Clone();
            if (!Allocate(column.Members, indices, items, trial, scale) ||
                !WorkspaceLayout.Valid(trial, width, height)) continue;
            foreach (int i in indices)
            {
                DisplayLayoutTrace.Write($"stage=columnHeight unit={DisplayLayoutTrace.Id(items[i].Id)} count={indices.Length} priorPx={slots[i].Height} resultPx={trial[i].Height}");
                slots[i] = trial[i];
            }
        }
    }

    private static bool Allocate(ColumnHeightMember[] source, int[] ids, AdaptiveItem[] items,
        RectInt32[] slots, double scale)
    {
        var first = slots[ids[0]];
        var gaps = new int[ids.Length];
        var sizes = new int[ids.Length];
        int available = 0;
        var flex = new List<int>();
        for (int j = 0; j < ids.Length; j++)
        {
            int i = ids[j];
            var slot = slots[i];
            if (source[j].Capsule != items[i].Capsule ||
                !SameColumn(first.X, first.Width, slot.X, slot.Width, Math.Max(1, scale))) return false;
            if (j > 0)
            {
                var above = slots[ids[j - 1]];
                gaps[j] = slot.Y - above.Y - above.Height;
                if (gaps[j] < 0 || gaps[j] > Math.Ceiling(WidgetElasticLayout.SpacingThresholdDips * scale)) return false;
            }
            if (items[i].Locked || items[i].Capsule) sizes[j] = slot.Height;
            else { flex.Add(j); available += slot.Height; }
        }
        if (flex.Count < 2) return false;

        // Remove panels that would fall below their minimum and redistribute
        // the remaining pixels among the others using the original weights.
        while (flex.Count > 0)
        {
            double weight = flex.Sum(j => source[j].Height);
            int shortPanel = flex.FindIndex(j =>
                available * source[j].Height / weight < items[ids[j]].MinimumHeight);
            if (shortPanel < 0)
            {
                var quotas = flex.Select(j => (Index: j, Size: available * source[j].Height / weight)).ToArray();
                foreach (var q in quotas) sizes[q.Index] = (int)Math.Floor(q.Size);
                int spare = available - flex.Sum(j => sizes[j]);
                foreach (var q in quotas.OrderByDescending(q => q.Size - sizes[q.Index]).ThenBy(q => q.Index).Take(spare))
                    sizes[q.Index]++;
                available = 0;
                break;
            }
            int k = flex[shortPanel];
            sizes[k] = items[ids[k]].MinimumHeight;
            available -= sizes[k];
            if (available < 0) return false;
            flex.RemoveAt(shortPanel);
        }
        if (available != 0) return false;
        int y = first.Y;
        int bottom = slots[ids[^1]].Y + slots[ids[^1]].Height;
        for (int j = 0; j < ids.Length; j++)
        {
            y += gaps[j];
            int i = ids[j];
            if (items[i].Pinned && slots[i].Y != y) return false;
            slots[i].Y = y;
            slots[i].Height = sizes[j];
            y += sizes[j];
        }
        return y == bottom;
    }
}
