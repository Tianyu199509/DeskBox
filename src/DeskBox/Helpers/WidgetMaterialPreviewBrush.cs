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
    public static Brush Create(string requestedMaterial, bool dark, Color accent, double opacity, double intensity)
    {
        string material = WindowsCompatibilityService.ResolveWidgetMaterialType(requestedMaterial);
        if (!SettingsService.IsMicaMaterial(material) && !SettingsService.IsAcrylicMaterial(material))
        {
            return new SolidColorBrush(WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
                dark, accent, opacity));
        }

        bool mica = SettingsService.IsMicaMaterial(material);
        bool alt = material == WidgetMaterialKinds.MicaAlt;
        var profile = mica
            ? WidgetMaterialVisualCalculator.CalculateMica(dark, alt, intensity)
            : WidgetMaterialVisualCalculator.CalculateAcrylic(
                dark, material == WidgetMaterialKinds.AcrylicBase, opacity, intensity);
        Color tint = WidgetMaterialVisualCalculator.BuildContentTintColor(dark, accent);
        return new AcrylicBrush
        {
            TintColor = tint,
            TintOpacity = profile.TintOpacity,
            TintLuminosityOpacity = profile.LuminosityOpacity,
            FallbackColor = mica ? WidgetMaterialVisualCalculator.BuildMicaFallbackColor(dark, alt) : tint
        };
    }
}
