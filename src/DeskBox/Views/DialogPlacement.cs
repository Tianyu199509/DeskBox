using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace DeskBox.Views;

internal static class DialogPlacement
{
    internal static RectInt32 CenteredBounds(RectInt32 area, double scale, int widthDip, int heightDip, int marginDip)
    {
        int margin = (int)Math.Round(marginDip * scale);
        int width = Math.Min((int)Math.Round(widthDip * scale), Math.Max(0, area.Width - margin));
        int height = Math.Min((int)Math.Round(heightDip * scale), Math.Max(0, area.Height - margin));
        return new RectInt32(
            area.X + Math.Max(0, (area.Width - width) / 2),
            area.Y + Math.Max(0, (area.Height - height) / 2),
            width, height);
    }

    internal static void ResizeAndCenter(
        AppWindow window, WindowId id, double scale, int widthDip, int heightDip, int marginDip)
    {
        var area = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary).WorkArea;
        var bounds = CenteredBounds(area, scale, widthDip, heightDip, marginDip);
        window.Resize(new SizeInt32(bounds.Width, bounds.Height));
        window.Move(new PointInt32(bounds.X, bounds.Y));
    }
}
