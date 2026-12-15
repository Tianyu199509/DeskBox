using DeskBox.Contracts;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Helpers;

/// <summary>
/// In-app preview of a widget surface over a local background. Window-level
/// Mica cannot target a child element, so sample the image under the swatch
/// with the same tint, luminosity and fallback as the desktop controller.
/// </summary>
internal static class WidgetMaterialPreviewBrush
{
    public static Brush Create(string requestedMaterial, bool dark, Color accent, double opacity, double intensity,
        Brush? reuse = null)
    {
        string material = WindowsCompatibilityService.ResolveWidgetMaterialType(requestedMaterial);
        if (!SettingsService.IsMicaMaterial(material) && !SettingsService.IsAcrylicMaterial(material))
        {
            var solid = reuse as SolidColorBrush ?? new SolidColorBrush();
            solid.Color = WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(dark, accent, opacity);
            return solid;
        }

        bool mica = SettingsService.IsMicaMaterial(material);
        bool alt = material == WidgetMaterialKinds.MicaAlt;
        var profile = mica
            ? WidgetMaterialVisualCalculator.CalculateMica(dark, alt, intensity)
            : WidgetMaterialVisualCalculator.CalculateAcrylic(
                dark, material == WidgetMaterialKinds.AcrylicBase, opacity, intensity);
        Color tint = WidgetMaterialVisualCalculator.BuildContentTintColor(dark, accent);
        // The picker owns one brush per tile. Keep its composition resources
        // alive while dragging an intensity or transparency slider.
        var glass = reuse as AcrylicBrush ?? new AcrylicBrush();
        glass.TintColor = tint;
        glass.TintOpacity = profile.TintOpacity;
        glass.TintLuminosityOpacity = profile.LuminosityOpacity;
        glass.FallbackColor = mica ? WidgetMaterialVisualCalculator.BuildMicaFallbackColor(dark, alt) : tint;
        return glass;
    }
}
