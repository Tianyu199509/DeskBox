using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

// Only global visual properties participate. In particular, no widget instances,
// hotkeys, layer/collapse behaviour, storage paths or background assets are replaced.
internal sealed record VisualTheme
{
    public string Mode { get; init; } = "Dark";
    public string AccentMode { get; init; } = "Custom";
    public string Accent { get; init; } = "#0078D4";
    public string Material { get; init; } = WidgetMaterialKinds.Mica;
    public double Opacity { get; init; } = .85;
    public double Intensity { get; init; } = .65;
    public string Background { get; init; } = WidgetBackgroundModeKinds.Material;
    public string? Image { get; init; }
    public string? ImageFit { get; init; }
    public double? ImageDim { get; init; }
    public string Corner { get; init; } = WidgetCornerKinds.Round;
    public string Border { get; init; } = WidgetBorderKinds.ColorNeutral;
    public string Weight { get; init; } = WidgetBorderKinds.StyleThin;
    public string Foreground { get; init; } = WidgetForegroundKinds.FollowTheme;
    public string ForegroundColor { get; init; } = WidgetForegroundKinds.DefaultCustomColorHex;
    public bool Shadow { get; init; }
    public string TitleIcon { get; init; } = WidgetTitleIconKinds.Color;
    public LayoutDensityPresetValues Spacing { get; init; } = Preset(LayoutDensityKinds.Standard);
    public string Effect { get; init; } = WidgetAnimationKinds.EffectScreenEdgeSlide;
    public string Speed { get; init; } = WidgetAnimationKinds.SpeedRelaxed;
    public string Direction { get; init; } = WidgetAnimationKinds.DirectionRight;
    public string Easing { get; init; } = WidgetAnimationKinds.EasingStandard;
    public bool Stagger { get; init; }

    private static LayoutDensityPresetValues Preset(string name) =>
        LayoutDensityKinds.TryGetPresetValues(name, out var value)
            ? value : throw new ArgumentOutOfRangeException(nameof(name));

    public static VisualTheme Capture(AppSettings settings)
    {
        var c = settings.Core;
        var w = settings.WidgetShell;
        string background = WidgetBackgroundModeKinds.Normalize(w.WidgetBackgroundMode);
        return new()
        {
            Mode = c.Theme, AccentMode = c.AccentColorMode, Accent = c.CustomAccentColor,
            Material = w.WidgetMaterialType, Opacity = w.WidgetOpacity, Intensity = w.WidgetMaterialIntensity,
            Background = background,
            Image = background switch
            {
                WidgetBackgroundModeKinds.UnifiedImage => w.WidgetBackgroundUnifiedImage,
                WidgetBackgroundModeKinds.Panorama => w.WidgetBackgroundPanoramaImage,
                _ => null
            },
            ImageFit = background == WidgetBackgroundModeKinds.UnifiedImage ? w.WidgetBackgroundUnifiedFit : null,
            ImageDim = background == WidgetBackgroundModeKinds.Material ? null : w.WidgetBackgroundDim,
            Corner = w.WidgetCornerPreference, Border = w.WidgetBorderColorMode, Weight = w.WidgetBorderStyle,
            Foreground = w.WidgetForegroundMode, ForegroundColor = w.WidgetForegroundColor,
            Shadow = w.WidgetTextShadowEnabled, TitleIcon = w.WidgetTitleIconMode,
            Spacing = new(w.IconSize, w.TextSize, w.LayoutDensityScale, w.HorizontalSpacingScale,
                          w.VerticalSpacingScale, settings.FileWidget.FileNameWidthScale),
            Effect = w.WidgetAnimationEffect, Speed = w.WidgetAnimationSpeed,
            Direction = w.WidgetAnimationSlideDirection, Easing = w.WidgetAnimationEasingIntensity,
            Stagger = w.WidgetAnimationStaggerEnabled
        };
    }

    public void Apply(AppSettings settings)
    {
        var c = settings.Core;
        var w = settings.WidgetShell;
        c.Theme = Mode;
        c.AccentColorMode = AccentMode;
        c.CustomAccentColor = Accent;
        w.WidgetMaterialType = Material;
        w.WidgetOpacity = Opacity;
        w.WidgetMaterialIntensity = Intensity;
        w.WidgetBackgroundMode = Background == WidgetBackgroundModeKinds.Material ? null : Background;
        if (Background == WidgetBackgroundModeKinds.UnifiedImage)
        {
            w.WidgetBackgroundUnifiedImage = Image;
            w.WidgetBackgroundUnifiedFit = ImageFit;
        }
        if (Background == WidgetBackgroundModeKinds.Panorama) w.WidgetBackgroundPanoramaImage = Image;
        if (Background != WidgetBackgroundModeKinds.Material) w.WidgetBackgroundDim = ImageDim;
        w.WidgetCornerPreference = Corner;
        w.WidgetBorderColorMode = Border;
        w.WidgetBorderStyle = Weight;
        w.WidgetForegroundMode = Foreground;
        w.WidgetForegroundColor = ForegroundColor;
        w.WidgetTextShadowEnabled = Shadow;
        w.WidgetTitleIconMode = TitleIcon;
        w.IconSize = Spacing.IconSize;
        w.TextSize = Spacing.TextSize;
        w.LayoutDensityScale = Spacing.DensityScale;
        w.HorizontalSpacingScale = Spacing.HorizontalSpacingScale;
        w.VerticalSpacingScale = Spacing.VerticalSpacingScale;
        settings.FileWidget.FileNameWidthScale = Spacing.FileNameWidthScale;
        w.LayoutDensity = LayoutDensityKinds.ResolvePreset(Spacing.IconSize, Spacing.TextSize,
            Spacing.DensityScale, Spacing.HorizontalSpacingScale, Spacing.VerticalSpacingScale, Spacing.FileNameWidthScale);
        w.WidgetAnimationEffect = Effect;
        w.WidgetAnimationSpeed = Speed;
        w.WidgetAnimationSlideDirection = Direction;
        w.WidgetAnimationEasingIntensity = Easing;
        w.WidgetAnimationStaggerEnabled = Stagger;
    }

    internal static IReadOnlyList<VisualThemeOption> BuiltIn { get; } = CreateBuiltIns();

    private static VisualThemeOption[] CreateBuiltIns()
    {
        var dark = new VisualTheme();
        var soft = dark with { Effect = WidgetAnimationKinds.EffectFade,
            Direction = WidgetAnimationKinds.DirectionNone };
        var light = dark with { Mode = "Light", Opacity = .9 };
        return
        [
            new("Dark", @"Windows\img19.jpg", dark),
            new("Glow", @"ThemeB\img24.jpg", soft with
            {
                Material = WidgetMaterialKinds.Acrylic, Accent = "#DA1539", Opacity = .52,
                Corner = WidgetCornerKinds.Large, Shadow = true, Intensity = .78,
                Spacing = Preset(LayoutDensityKinds.Relaxed)
            }),
            new("Dusk", @"ThemeA\img20.jpg", dark with
            {
                Material = WidgetMaterialKinds.Acrylic, Accent = "#8B0095", Opacity = .7, Intensity = .48,
                Border = WidgetBorderKinds.ColorNone, Shadow = true, Spacing = Preset(LayoutDensityKinds.Compact),
                Speed = WidgetAnimationKinds.SpeedFast, Direction = WidgetAnimationKinds.DirectionDown
            }),
            new("Light", @"Windows\img0.jpg", light),
            new("Mist", @"ThemeD\img32.jpg", soft with
            {
                Mode = "Light", Material = WidgetMaterialKinds.Solid, Accent = "#486C9F", Opacity = 1,
                Corner = WidgetCornerKinds.Small, Border = WidgetBorderKinds.ColorNone,
                Spacing = Preset(LayoutDensityKinds.Relaxed)
            }),
            new("Clear", @"ThemeC\img28.jpg", soft with
            {
                Material = WidgetMaterialKinds.Solid, Accent = "#038387", Opacity = 0, Intensity = 0,
                Corner = WidgetCornerKinds.Square, Border = WidgetBorderKinds.ColorNone,
                Foreground = WidgetForegroundKinds.Light, Shadow = true
            })
        ];
    }
}

internal sealed record VisualThemeOption(string Id, string Wallpaper, VisualTheme Style)
{
    public string NameKey => "Settings.Personalize." + Id;
}
