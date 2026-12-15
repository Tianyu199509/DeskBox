using Windows.Graphics;

namespace DeskBox.Features.Search;

/// <summary>The hint is eligible once per fresh opening, including before the first IME commit.</summary>
internal sealed class SearchResumeBubble
{
    private bool _dismissed = true;

    internal void BeginOpening(string? initialQuery) => _dismissed = !string.IsNullOrEmpty(initialQuery);
    internal void Dismiss() => _dismissed = true;

    internal bool CanShow(bool enabled, bool visible, bool hasPrefix, string? text) =>
        enabled && visible && !_dismissed && !hasPrefix && string.IsNullOrEmpty(text);

    // Window bounds and the monitor work area are physical pixels. Popup offsets are DIPs.
    // Prefer above the input. If it would cross the work area, go below the entire
    // search window, leaving the first recommendation row clickable.
    internal static (double X, double Y, bool Below) Place(
        RectInt32 workArea, PointInt32 origin, double scale, double inputX,
        double windowHeight, double bubbleWidth, double bubbleHeight)
    {
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        const double inset = 4;
        const double gap = 10;
        const double pointer = 6;
        double left = (workArea.X - origin.X) / scale + inset;
        double right = (workArea.X + workArea.Width - origin.X) / scale - inset;
        double top = (workArea.Y - origin.Y) / scale + inset;
        double bottom = (workArea.Y + workArea.Height - origin.Y) / scale - inset;
        double x = Math.Clamp(inputX, left, Math.Max(left, right - bubbleWidth));
        double aboveY = -gap - bubbleHeight + pointer;
        double belowY = windowHeight + gap - pointer;
        bool below = aboveY < top && (belowY + bubbleHeight <= bottom || bottom - windowHeight > -top);
        double y = Math.Clamp(below ? belowY : aboveY, top, Math.Max(top, bottom - bubbleHeight));
        return (Math.Round(x * scale) / scale, Math.Round(y * scale) / scale, below);
    }
}
