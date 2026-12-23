using Windows.Graphics;

namespace DeskBox.Models;

/// <summary>Physical host insets are signed: negative extends left, positive
/// extends right. The persisted rectangle is always the original card.</summary>
internal readonly record struct WidgetStackHost(int Extension)
{
    internal const double OutsideWidth = 20;
    internal int Width => Math.Abs(Extension);
    internal RectInt32 Expand(RectInt32 card) => new(
        card.X + Math.Min(0, Extension), card.Y, card.Width + Width, card.Height);
    internal RectInt32 Card(RectInt32 host) => new(
        host.X - Math.Min(0, Extension), host.Y, Math.Max(1, host.Width - Width), host.Height);

    internal static WidgetStackHost ForCard(RectInt32 card, int workLeft, int workRight,
        double scale, bool left)
    {
        int pixels = (int)Math.Round(OutsideWidth * (double.IsFinite(scale) && scale > 0 ? scale : 1));
        int space = left ? card.X - workLeft : workRight - (card.X + card.Width);
        return space >= pixels ? new(left ? -pixels : pixels) : default;
    }

    internal bool OverlapsSide(RectInt32 card, RectInt32 other)
    {
        if (Extension == 0) return false;
        int start = Extension < 0 ? card.X - Width : card.X + card.Width;
        return other.X < start + Width && other.X + other.Width > start &&
               other.Y < card.Y + card.Height && other.Y + other.Height > card.Y;
    }
}

/// <summary>The visual, buttons and wheel hit area are independent. Hover
/// never changes the pitch or the card's viewport. Units here are DIPs.</summary>
internal readonly record struct WidgetStackLayout(double Center, double Pitch, double Height, double Clearance)
{
    internal const double ResizeInset = 8;
    internal const double ScrimWidth = 18;
    internal const double ButtonWidth = 8;
    internal const double DotDiameter = 6;
    internal const double ScrimRadius = ScrimWidth / 2;
    internal const double PitchLimit = 14;

    internal static bool NeedsScrollBarClearance(IEnumerable<WidgetKind> members, bool fileScrollBarEnabled)
    {
        foreach (var kind in members)
        {
            if (kind is WidgetKind.Glance or WidgetKind.SystemMonitor or WidgetKind.Search ||
                (kind == WidgetKind.File && !fileScrollBarEnabled))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    internal static (int First, int Count) VisibleRange(double height, int count, int active)
    {
        if (count <= 3 || height - 20 >= count * PitchLimit)
        {
            return (0, count);
        }

        return (Math.Clamp(active - 1, 0, count - 3), 3);
    }

    internal static WidgetStackLayout Measure(double width, double height, int count,
        bool outside, bool scrollBarSide)
    {
        double available = Math.Max(1, height - 20);
        double pitch = Math.Min(PitchLimit, available / Math.Max(1, count));
        // Right-aligned file lists have 8 DIPs of resize border and a scroll
        // indicator just inside that edge. Keep the actual click target within
        // the following 8 DIPs, clear of a tightly packed last column.
        double clearance = outside ? 0 : scrollBarSide ? 16 : ResizeInset;
        double center = outside ? WidgetStackHost.OutsideWidth / 2 :
            Math.Min(clearance + ButtonWidth / 2, Math.Max(12, width - 12));
        return new(center, pitch, Math.Min(available, count * pitch + 12), clearance);
    }

    internal bool ContainsWheel(double fromEdge, double fromMiddle, bool outside, bool expanded)
    {
        if (fromEdge < Clearance || (outside && fromEdge >= WidgetStackHost.OutsideWidth))
        {
            return false;
        }

        return Math.Abs(fromEdge - Center) <= (expanded ? 17 : 10) &&
               Math.Abs(fromMiddle) <= Height / 2 + (expanded ? 12 : 3);
    }
}

internal sealed class WidgetStackWheel
{
    private long? _last;
    private bool _rail;
    private bool _committed;
    private double _delta;
    private string? _member;
    private bool _blocked;

    internal static bool SupportsSmartWheel(WidgetKind kind) =>
        kind is WidgetKind.Weather or WidgetKind.Glance or WidgetKind.SystemMonitor;

    // Observe native content events too, even if a child ScrollViewer handles
    // every routed event. Changing zones or members never transfers inertia.
    internal bool Observe(long now, bool rail, string member)
    {
        if (_last is not long previous || now - previous >=
            WidgetGroupNavigationInteractionPolicy.WheelGestureQuietPeriod.TotalMilliseconds)
        {
            _rail = rail;
            _committed = false;
            _delta = 0;
            _blocked = false;
            _member = member;
        }

        _last = now;
        _blocked |= _rail != rail || _member != member;
        return !_blocked;
    }

    // Once navigation really stepped, keep the inertial tail out of the new
    // page's ScrollViewer, even if the pointer has since left the rail.
    internal bool OwnsRemainder => _committed;

    internal void Block() => _blocked = true;

    internal int Consume(double delta)
    {
        if (_blocked || _committed ||
            !WidgetGroupNavigationInteractionPolicy.TryConsumeWheelStep(ref _delta, delta, out int direction))
        {
            return 0;
        }

        _committed = true;
        return direction;
    }
}
