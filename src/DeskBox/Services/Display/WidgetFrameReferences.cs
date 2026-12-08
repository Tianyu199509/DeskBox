using DeskBox.Models;

namespace DeskBox.Services.Display;

/// <summary>
/// Pure helpers for per-resolution hand-tuned placements
/// (<see cref="WidgetSurfaceLayoutProfile.FrameReferences"/>).
/// <para>
/// One topology profile covers a monitor set at every resolution (v4 key), and
/// each surface keeps one authored reference projected elastically onto the
/// live frame. A hand edit at a non-reference resolution used to be inverted
/// back into that single reference, so tuning a widget for 1440×900 silently
/// changed its 1920×1080 size. Such edits are now kept per frame; untouched
/// frames still use the elastic projection.
/// </para>
/// </summary>
internal static class WidgetFrameReferences
{
    /// <summary>Bound on retained per-resolution entries per surface.</summary>
    internal const int MaxEntriesPerSurface = 6;

    internal static string FrameKey(double frameWidth, double frameHeight) =>
        FormattableString.Invariant($"{(long)Math.Round(frameWidth)}x{(long)Math.Round(frameHeight)}");

    internal static bool IsSameFrame(
        WidgetSurfaceLayoutReference reference,
        double frameWidth,
        double frameHeight) =>
        (long)Math.Round(reference.FrameWidth) == (long)Math.Round(frameWidth) &&
        (long)Math.Round(reference.FrameHeight) == (long)Math.Round(frameHeight);

    internal static bool IsUsable(WidgetSurfaceLayoutReference? reference) =>
        reference is not null &&
        double.IsFinite(reference.FrameWidth) && reference.FrameWidth > 0 &&
        double.IsFinite(reference.FrameHeight) && reference.FrameHeight > 0 &&
        double.IsFinite(reference.Width) && reference.Width > 0 &&
        double.IsFinite(reference.Height) && reference.Height > 0 &&
        double.IsFinite(reference.PositionMarginX) &&
        double.IsFinite(reference.PositionMarginY);

    /// <summary>
    /// The tuned entry for the live frame, if any. Never returned when the
    /// live frame is the authored reference frame itself: the reference is
    /// authoritative there.
    /// </summary>
    internal static WidgetSurfaceLayoutReference? Resolve(
        WidgetSurfaceLayoutProfile entry,
        double frameWidth,
        double frameHeight)
    {
        if (entry.FrameReferences is not { Count: > 0 } map ||
            (entry.Reference is { } authored && IsSameFrame(authored, frameWidth, frameHeight)) ||
            !map.TryGetValue(FrameKey(frameWidth, frameHeight), out WidgetSurfaceLayoutReference? tuned) ||
            !IsUsable(tuned))
        {
            return null;
        }

        return tuned;
    }

    internal static Dictionary<string, WidgetSurfaceLayoutReference>? Clone(
        Dictionary<string, WidgetSurfaceLayoutReference>? source)
    {
        if (source is not { Count: > 0 })
        {
            return null;
        }

        var clone = new Dictionary<string, WidgetSurfaceLayoutReference>(source.Count, StringComparer.Ordinal);
        foreach ((string key, WidgetSurfaceLayoutReference value) in source)
        {
            if (value is not null)
            {
                clone[key] = value.Clone();
            }
        }

        return clone.Count == 0 ? null : clone;
    }

    /// <summary>Drops the least recently tuned entries beyond the bound.</summary>
    internal static void Trim(Dictionary<string, WidgetSurfaceLayoutReference> map, int maxEntries = MaxEntriesPerSurface)
    {
        if (map.Count <= maxEntries)
        {
            return;
        }

        foreach (string key in map
                     .OrderByDescending(pair => pair.Value?.AuthoredAtUtc ?? DateTimeOffset.MinValue)
                     .Skip(Math.Max(0, maxEntries))
                     .Select(pair => pair.Key)
                     .ToList())
        {
            map.Remove(key);
        }
    }
}
