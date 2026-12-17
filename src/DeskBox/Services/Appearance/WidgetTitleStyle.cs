using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

internal readonly record struct WidgetTitleStyle(string IconMode, TitleTextSettings Text)
{
    internal static TitleTextSettings Read(WidgetShellSettingsSlice shell) =>
        new TitleTextSettings(shell.WidgetTitleAlignment, shell.WidgetTitleFontSize, shell.WidgetTitleOpacity).Normalized();

    internal static WidgetTitleStyle Resolve(WidgetShellSettingsSlice shell, WidgetConfig config)
    {
        string mode = WidgetTitleIconModeNames.NormalizeSettingValue(shell.WidgetTitleIconMode);
        mode = config.TitleIconVisibleOverride switch
        {
            false => WidgetTitleIconModeNames.Hidden,
            true when mode == WidgetTitleIconModeNames.Hidden => WidgetTitleIconModeNames.Color,
            _ => mode
        };
        return new(mode, new TitleTextSettings(
            config.TitleAlignmentOverride ?? shell.WidgetTitleAlignment,
            config.TitleFontSizeOverride ?? shell.WidgetTitleFontSize,
            config.TitleOpacityOverride ?? shell.WidgetTitleOpacity).Normalized());
    }

    internal static bool Normalize(WidgetShellSettingsSlice shell)
    {
        var text = Read(shell);
        double height = WidgetLayoutOptions.Height(shell.WidgetCompactHeight);
        bool custom = height > 0 && (shell.WidgetCompactHeightIsCustom || height is not (36 or 52 or 64));
        double last = custom ? height : WidgetLayoutOptions.Height(shell.WidgetCompactCustomHeight);
        if (shell.WidgetCompactHeightIsCustom == custom && shell.WidgetCompactCustomHeight == last &&
            shell.WidgetTitleAlignment == text.Alignment && shell.WidgetTitleFontSize == text.FontSize &&
            shell.WidgetTitleOpacity == text.Opacity && shell.WidgetCompactHeight == height)
            return false;
        shell.WidgetTitleAlignment = text.Alignment;
        shell.WidgetTitleFontSize = text.FontSize;
        shell.WidgetTitleOpacity = text.Opacity;
        shell.WidgetCompactHeight = height;
        shell.WidgetCompactHeightIsCustom = custom;
        shell.WidgetCompactCustomHeight = last;
        return true;
    }

    internal static bool Normalize(WidgetConfig config)
    {
        string? alignment = config.TitleAlignmentOverride is WidgetLayoutOptions.Left or
            WidgetLayoutOptions.Center or WidgetLayoutOptions.Right ? config.TitleAlignmentOverride : null;
        double? size = config.TitleFontSizeOverride is double font && font > 0 && double.IsFinite(font)
            ? WidgetLayoutOptions.FontSize(font) : null;
        double? opacity = config.TitleOpacityOverride is double alpha && double.IsFinite(alpha)
            ? WidgetLayoutOptions.Opacity(alpha) : null;
        if (config.TitleAlignmentOverride == alignment && config.TitleFontSizeOverride == size &&
            config.TitleOpacityOverride == opacity)
            return false;
        config.TitleAlignmentOverride = alignment;
        config.TitleFontSizeOverride = size;
        config.TitleOpacityOverride = opacity;
        return true;
    }
}
