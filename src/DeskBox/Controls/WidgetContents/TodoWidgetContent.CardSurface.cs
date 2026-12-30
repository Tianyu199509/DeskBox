using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private void RefreshTodoCardSurface(bool isDark)
    {
        const string key = "CardBackgroundFillColorDefaultBrush";
        if (!Resources.TryGetValue(key, out var local) || local is not SolidColorBrush brush) return;

        // Read the unmodified WinUI card through the theme overload, outside
        // this widget's override. Resolve text and overlays in the widget tree
        // so per-widget choices and the system high-contrast pair take precedence.
        var card = (NeutralInteractionBrush.ResolveThemedResource(key, ActualTheme) as SolidColorBrush)?.Color
            ?? Color.FromArgb(isDark ? (byte)0x0D : (byte)0xB3, 255, 255, 255);
        var foreground = NeutralInteractionBrush.ResolveThemedBrush("TextFillColorPrimaryBrush", this)?.Color;
        var surface = NeutralInteractionBrush.ResolveThemedBrush("WidgetOverlaySurfaceBrush", this)?.Color;
        Color next = foreground.HasValue && surface.HasValue
            ? TodoCardSurface.Resolve(card, foreground.Value, surface.Value, isDark, WindowsCompatibilityService.IsHighContrast)
            : card;
        if (!brush.Color.Equals(next)) brush.Color = next;
    }
}

internal static class TodoCardSurface
{
    internal static Color Resolve(Color card, Color text, Color overlay, bool darkTheme, bool highContrast)
    {
        if (highContrast) return overlay;
        double ink = AccentColorHelper.GetRelativeLuminance(text);
        double plate = AccentColorHelper.GetRelativeLuminance(overlay);
        if ((plate < .5) == darkTheme && Contrast(ink, plate) >= 4.5) return card;

        // A user can choose light text on a transparent Light widget, or the
        // reverse. Test the opposite extreme of the desktop behind the card.
        // Keep the plate translucent when possible, without changing widget
        // opacity, the title, tabs, row selection or completed-task styling.
        Color dark = Color.FromArgb(255, 0, 0, 0);
        Color light = Color.FromArgb(255, 255, 255, 255);
        Color backdrop = plate < .5 ? light : dark;
        // The completed row retains its 62% foreground. A 75% minimum
        // surface keeps its contrast above 3:1 even over white or black.
        for (int alpha = Math.Max(0xC0, (int)card.A); alpha < 255; alpha += 16)
        {
            var composite = AccentColorHelper.BlendOpaqueRgb(backdrop, overlay, alpha / 255d);
            if (Contrast(ink, AccentColorHelper.GetRelativeLuminance(composite)) >= 4.5)
                return Color.FromArgb((byte)alpha, overlay.R, overlay.G, overlay.B);
        }
        if (Contrast(ink, plate) >= 4.5) return overlay;
        return Contrast(ink, 0) >= Contrast(ink, 1) ? dark : light;
    }

    private static double Contrast(double a, double b) =>
        (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
}
