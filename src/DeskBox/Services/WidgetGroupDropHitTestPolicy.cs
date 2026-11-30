using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// Which part of a merge target the dragged widget's pointer rests on.
/// </summary>
internal enum WidgetGroupDropZone
{
    None,

    /// <summary>
    /// The visible title strip: the fast lane, armed after a short dwell.
    /// </summary>
    Title,

    /// <summary>
    /// The inner half of the target surface: the large, forgiving zone,
    /// armed after a longer dwell. The outer ring stays reserved for edge
    /// snapping so arranging widgets side by side never merges them.
    /// </summary>
    Center
}

internal static class WidgetGroupDropHitTestPolicy
{
    /// <summary>Fraction of each surface edge excluded from the center zone.</summary>
    public const double CenterZoneInsetFraction = 0.14;

    /// <summary>Maximum logical (DIP) edge inset for the center zone on large targets.</summary>
    public const int CenterZoneMaxInsetLogical = 36;

    /// <summary>Logical (DIP) floor for the center zone on small targets.</summary>
    public const int CenterZoneMinimumLogicalSize = 80;

    /// <summary>Logical (DIP) outer stay margin around the surface once merge is ready.</summary>
    public const int ReadyStayMarginLogical = 8;

    public static readonly TimeSpan TitleDwell = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan CenterDwell = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan BlockedDwell = TimeSpan.FromMilliseconds(80);

    public static bool Contains(RectInt32? bounds, int screenX, int screenY)
    {
        if (bounds is not { Width: > 0, Height: > 0 } value)
        {
            return false;
        }

        long right = (long)value.X + value.Width;
        long bottom = (long)value.Y + value.Height;
        return screenX >= value.X &&
               screenX < right &&
               screenY >= value.Y &&
               screenY < bottom;
    }

    /// <summary>
    /// The inner rectangle of <paramref name="surface"/> left after insetting
    /// each edge by <see cref="CenterZoneInsetFraction"/>, grown back to
    /// <paramref name="minimumSize"/> on small targets and never exceeding
    /// the surface itself.
    /// </summary>
    public static RectInt32? GetCenterZone(RectInt32? surface, int minimumSize) =>
        GetCenterZone(surface, title: null, minimumSize, maxInset: int.MaxValue);

    /// <summary>
    /// Computes the center drop zone with capped edge insets and seamless
    /// continuity below any top title strip so no dead band sits between Title
    /// and Center.
    /// </summary>
    public static RectInt32? GetCenterZone(
        RectInt32? surface,
        RectInt32? title,
        int minimumSize,
        int maxInset)
    {
        if (surface is not { Width: > 0, Height: > 0 } value)
        {
            return null;
        }

        int safeMaxInset = Math.Max(0, maxInset);
        int width = ResolveCenterExtent(value.Width, minimumSize, safeMaxInset);
        int x = value.X + ((value.Width - width) / 2);

        int insetBottom = Math.Min(
            safeMaxInset,
            (int)Math.Round(value.Height * CenterZoneInsetFraction));
        int surfaceBottom = value.Y + value.Height;
        int bottom = Math.Max(value.Y + 1, surfaceBottom - insetBottom);

        bool hasTopTitleStrip =
            title is { Width: > 0, Height: > 0 } t &&
            t.Y < surfaceBottom &&
            (long)t.Y + t.Height > value.Y &&
            t.Y <= value.Y + Math.Max(8, value.Height / 4) &&
            t.Height < value.Height * 0.6;
        int top = hasTopTitleStrip
            ? Math.Clamp(title!.Value.Y + title.Value.Height, value.Y, surfaceBottom)
            : value.Y + Math.Min(
                safeMaxInset,
                (int)Math.Round(value.Height * CenterZoneInsetFraction));

        int minHeight = Math.Min(value.Height, Math.Max(1, minimumSize));
        if (bottom - top < minHeight)
        {
            if (top + minHeight <= surfaceBottom)
            {
                bottom = top + minHeight;
            }
            else
            {
                bottom = surfaceBottom;
                top = Math.Max(value.Y, bottom - minHeight);
            }
        }

        int height = Math.Max(1, bottom - top);
        return new RectInt32(x, top, width, height);
    }

    /// <summary>
    /// Resolves the zone under the pointer. The title strip wins over the
    /// center zone where they overlap (small or collapsed targets) because it
    /// is the more deliberate aim and has the shorter dwell.
    /// </summary>
    public static WidgetGroupDropZone ResolveZone(
        RectInt32? surface,
        RectInt32? title,
        int screenX,
        int screenY,
        int minimumCenterSize) =>
        ResolveZone(
            surface,
            title,
            screenX,
            screenY,
            minimumCenterSize,
            maxCenterInset: int.MaxValue,
            stayEngaged: false,
            stayOuterMargin: 0);

    /// <summary>
    /// Resolves the drop zone with hysteresis: once a target is engaged,
    /// keeping the pointer over its visible surface (plus any Ready jitter
    /// margin) retains the engagement instead of dropping out near edges.
    /// </summary>
    public static WidgetGroupDropZone ResolveZone(
        RectInt32? surface,
        RectInt32? title,
        int screenX,
        int screenY,
        int minimumCenterSize,
        int maxCenterInset,
        bool stayEngaged = false,
        int stayOuterMargin = 0)
    {
        if (Contains(title, screenX, screenY))
        {
            return WidgetGroupDropZone.Title;
        }

        if (stayEngaged && surface is { Width: > 0, Height: > 0 } s)
        {
            int margin = Math.Max(0, stayOuterMargin);
            var expanded = new RectInt32(
                s.X - margin,
                s.Y - margin,
                s.Width + (2 * margin),
                s.Height + (2 * margin));
            if (Contains(expanded, screenX, screenY))
            {
                return WidgetGroupDropZone.Center;
            }
        }

        return Contains(GetCenterZone(surface, title, minimumCenterSize, maxCenterInset), screenX, screenY)
            ? WidgetGroupDropZone.Center
            : WidgetGroupDropZone.None;
    }

    public static TimeSpan GetDwell(WidgetGroupDropZone zone) =>
        GetDwell(zone, canJoin: true);

    public static TimeSpan GetDwell(WidgetGroupDropZone zone, bool canJoin) =>
        !canJoin
            ? BlockedDwell
            : zone == WidgetGroupDropZone.Title
                ? TitleDwell
                : CenterDwell;

    private static int ResolveCenterExtent(int surfaceExtent, int minimumSize, int maxInset)
    {
        int inset = Math.Min(maxInset, (int)Math.Round(surfaceExtent * CenterZoneInsetFraction));
        int extent = Math.Max(1, surfaceExtent - (2 * inset));
        return Math.Min(surfaceExtent, Math.Max(extent, Math.Max(1, minimumSize)));
    }
}
