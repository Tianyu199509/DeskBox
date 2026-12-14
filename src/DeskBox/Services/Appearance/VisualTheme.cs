using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

// The same narrow value is used for apply, matching, save and undo. Older
// saved themes deserialize into this subset without restoring layout or behavior.
internal sealed record VisualTheme(
    string Material = WidgetMaterialKinds.Mica,
    double Opacity = .80,
    double Intensity = .65,
    string Corner = WidgetCornerKinds.Round,
    string Border = WidgetBorderKinds.ColorNeutral,
    string Weight = WidgetBorderKinds.StyleThin,
    string Foreground = WidgetForegroundKinds.FollowTheme,
    string ForegroundColor = WidgetForegroundKinds.DefaultCustomColorHex,
    bool Shadow = false)
{
    public static VisualTheme Capture(AppSettings settings)
    {
        var w = settings.WidgetShell;
        return new()
        {
            Material = w.WidgetMaterialType, Opacity = w.WidgetOpacity, Intensity = w.WidgetMaterialIntensity,
            Corner = w.WidgetCornerPreference, Border = w.WidgetBorderColorMode, Weight = w.WidgetBorderStyle,
            Foreground = w.WidgetForegroundMode, ForegroundColor = w.WidgetForegroundColor,
            Shadow = w.WidgetTextShadowEnabled
        };
    }

    // Inactive slider values and remembered custom colors don't affect the
    // appearance. Keep them for undo, but don't let them deselect a preset.
    public bool Matches(VisualTheme other) =>
        Material == other.Material && Corner == other.Corner && Border == other.Border &&
        Shadow == other.Shadow && Foreground == other.Foreground &&
        (Border == WidgetBorderKinds.ColorNone || Weight == other.Weight) &&
        (Foreground != WidgetForegroundKinds.Custom ||
            string.Equals(ForegroundColor, other.ForegroundColor, StringComparison.OrdinalIgnoreCase)) &&
        (!WidgetMaterialKinds.SupportsOpacity(Material) || Math.Abs(Opacity - other.Opacity) < .0001) &&
        (!WidgetMaterialKinds.SupportsMaterialIntensity(Material) || Math.Abs(Intensity - other.Intensity) < .0001);

    public void Apply(AppSettings settings)
    {
        var w = settings.WidgetShell;
        w.WidgetMaterialType = Material;
        w.WidgetOpacity = Opacity;
        w.WidgetMaterialIntensity = Intensity;
        w.WidgetCornerPreference = Corner;
        w.WidgetBorderColorMode = Border;
        w.WidgetBorderStyle = Weight;
        w.WidgetForegroundMode = Foreground;
        w.WidgetForegroundColor = ForegroundColor;
        w.WidgetTextShadowEnabled = Shadow;
    }

    internal static IReadOnlyList<VisualThemeOption> BuiltIn { get; } =
    [
        new("Settings.Material.Solid", new() { Material = WidgetMaterialKinds.Solid, Opacity = 1 }),
        new("Settings.Material.Mica", new()),
        new("Settings.Personalize.Frost", new()
        {
            Material = WidgetMaterialKinds.Acrylic, Opacity = .30, Shadow = true
        }),
        new("Settings.Personalize.Clear", new()
        {
            Material = WidgetMaterialKinds.Solid, Opacity = 0,
            Corner = WidgetCornerKinds.Square, Border = WidgetBorderKinds.ColorNone,
            Foreground = WidgetForegroundKinds.Light, Shadow = true
        })
    ];
}

internal sealed record VisualThemeOption(string NameKey, VisualTheme Style);
