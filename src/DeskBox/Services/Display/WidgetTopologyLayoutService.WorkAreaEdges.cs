using DeskBox.Models;
using DeskBox.Services.Display;

namespace DeskBox.Services;

internal sealed partial class WidgetTopologyLayoutService
{
    // A snap to the desktop is distinct from a snap to a peer on the same
    // side. Read the last hand-authored geometry, never a projected rectangle.
    // This also recovers the intent of previously saved v2 layouts.
    private static int WorkAreaEdges(WidgetSurfaceLayoutProfile layout, WidgetShellSettingsSlice shell,
        WidgetConfig config, bool compact, double? spacing)
    {
        if (spacing is null) return 0;
        WidgetSurfaceLayoutReference? latest = null;
        Consider(layout.Reference);
        if (layout.FrameReferences is { } history)
            foreach (var candidate in history.Values) Consider(candidate);
        if (latest is null) return 0;
        var reference = compact ? CompactReference(shell, config, layout, latest) : latest;
        var r = PlaceRect(reference, reference.FrameWidth, reference.FrameHeight);
        double original = reference.InitialSnapSpacing ?? spacing.Value;
        double scale = RecordedScale(reference.DisplayMode);
        // Compare pixels at capture DPI, matching the resize guide rounding.
        // In particular, a deliberately different 6px margin is not 5px.
        bool Matches(double distance) => distance >= -.001 &&
            Math.Round(Math.Round(distance * scale, 8)) == Math.Round(original * scale);
        return (Matches(r.Left) ? 1 : 0) | (Matches(reference.FrameWidth - r.Right) ? 2 : 0) |
               (Matches(r.Top) ? 4 : 0) | (Matches(reference.FrameHeight - r.Bottom) ? 8 : 0);

        void Consider(WidgetSurfaceLayoutReference? candidate)
        {
            if (candidate is null || !WidgetFrameReferences.IsUsable(candidate) ||
                !IsCornerAnchor(candidate.PositionAnchor) || (!compact && candidate.CompactOnly)) return;
            if (compact && !IsCornerAnchor(candidate.CompactPositionAnchor)) return;
            if (latest is null || (candidate.AuthoredAtUtc ?? DateTimeOffset.MinValue) >
                (latest.AuthoredAtUtc ?? DateTimeOffset.MinValue)) latest = candidate;
        }
    }

    private static double RecordedScale(string? mode)
    {
        if (mode is null) return 1;
        int start = mode.IndexOf('@');
        if (start >= 0)
        {
            int end = mode.IndexOf('/', start + 1);
            if (end > start + 1 && int.TryParse(mode.AsSpan(start + 1, end - start - 1), out int dpi) &&
                dpi is >= 48 and <= 960) return dpi / 96d;
        }
        return 1;
    }
}
