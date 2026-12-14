namespace DeskBox.Services;

// Positions are physical desktop coordinates, including negative origins. Fit
// them into one DIP canvas using a shared scale. DPI is informational only.
internal static class DisplayPreviewLayout
{
    internal readonly record struct Tile(WidgetScreenInfo Screen, double X, double Y, double Width, double Height);

    internal static WidgetScreenInfo? Select(IReadOnlyList<WidgetScreenInfo> screens, string? selectedId) =>
        WidgetScreenCatalog.TryFindScreen(screens, selectedId) ??
        screens.FirstOrDefault(s => s.IsPrimary) ?? screens.FirstOrDefault();

    internal static Tile[] Fit(IReadOnlyList<WidgetScreenInfo> screens, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return [];
        var connected = screens.Where(s => s.Monitor is { Width: > 0, Height: > 0 }).ToArray();
        if (connected.Length == 0) return [];

        double left = connected.Min(s => s.Monitor.X);
        double top = connected.Min(s => s.Monitor.Y);
        double spanX = connected.Max(s => (double)s.Monitor.X + s.Monitor.Width) - left;
        double spanY = connected.Max(s => (double)s.Monitor.Y + s.Monitor.Height) - top;
        double maxWidth = connected.Length == 1 ? Math.Min(width * .62, 254) :
            width * (connected.Length == 2 ? .68 : .86);
        double scale = Math.Min(maxWidth / spanX, height * .76 / spanY);
        double x = (width - spanX * scale) / 2;
        double y = (height - spanY * scale) / 2;
        return connected.Select(s =>
        {
            var rect = s.Monitor;
            double w = rect.Width * scale;
            double h = rect.Height * scale;
            double inset = connected.Length == 1 ? 0 : Math.Min(1.25, Math.Min(w, h) * .04);
            return new Tile(s, x + (rect.X - left) * scale + inset, y + (rect.Y - top) * scale + inset,
                w - 2 * inset, h - 2 * inset);
        }).ToArray();
    }
}
