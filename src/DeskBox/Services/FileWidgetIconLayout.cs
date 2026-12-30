using DeskBox.Models;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

/// <summary>Shared icon geometry for desktop widgets and organization previews.</summary>
internal readonly record struct FileWidgetIconLayout(
    double ImageSize,
    double LabelFontSize,
    double LabelMaxWidth,
    int LabelMaxLines,
    bool ShowLabel,
    double TileWidth,
    double TileHeight,
    Thickness TileMargin,
    Thickness TilePadding,
    double ContentSpacing,
    int DecodePixelWidth)
{
    public double CellWidth => Math.Ceiling(TileWidth + TileMargin.Left + TileMargin.Right);
    public double CellHeight => Math.Ceiling(TileHeight + TileMargin.Top + TileMargin.Bottom);

    public static FileWidgetIconLayout Calculate(
        AppSettings settings,
        double? iconSizeOverride = null,
        double systemTextScaleFactor = 1,
        double rasterizationScale = 1)
    {
        var profile = settings.FileWidget.FileIconProfile;
        double iconSize = SettingsService.NormalizeIconSize(iconSizeOverride ?? profile?.IconSize ?? settings.IconSize);
        double textSize = profile?.FontSize ?? Math.Clamp(settings.TextSize, SettingsService.MinTextSize, SettingsService.MaxTextSize);
        double horizontal = NormalizeSpacing(profile?.Horizontal ?? settings.HorizontalSpacingScale);
        double vertical = NormalizeSpacing(profile?.Vertical ?? settings.VerticalSpacingScale);
        double density = Math.Clamp(profile?.Density ?? settings.WidgetShell.LayoutDensityScale,
            SettingsService.MinLayoutDensityScale, SettingsService.MaxLayoutDensityScale);
        // Keep the standard grid unchanged. Scale the space around content,
        // never the icon bitmap or the user's filename measure.
        double spacingFactor = 1 + (density - SettingsService.DefaultLayoutDensityScale) * 1.25;
        double marginX = Lerp(0, 2, horizontal) * spacingFactor;
        double marginY = Lerp(0, 2, vertical) * spacingFactor;
        double paddingX = Lerp(1, 5, horizontal) * spacingFactor;
        double paddingY = Lerp(1, 6, vertical) * spacingFactor;
        double nameWidth = NormalizeSpacing(profile?.NameWidth ?? settings.FileNameWidthScale);
        int lines = SettingsService.NormalizeFileNameLineCount(profile?.Lines ?? settings.FileNameLineCount);
        double labelWidth = Math.Max(iconSize, Lerp(iconSize, textSize * 10.5, nameWidth));
        bool showLabel = lines != SettingsService.HiddenFileNameLineCount;
        // Keep the filename measure for hover and for re-enabling labels.
        // Only a visible label can impose its width on the resting grid.
        double tileWidth = iconSize + Lerp(6, 28, horizontal) * spacingFactor;
        if (showLabel)
            tileWidth = Math.Max(tileWidth, labelWidth + Lerp(4, 16, horizontal) * spacingFactor);
        return new FileWidgetIconLayout(
            iconSize,
            textSize,
            labelWidth,
            Math.Max(SettingsService.MinFileNameLineCount, lines),
            showLabel,
            tileWidth,
            ResolveTileHeight(iconSize, textSize, lines, vertical, systemTextScaleFactor, spacingFactor),
            new Thickness(marginX, marginY, marginX, marginY),
            new Thickness(paddingX, paddingY, paddingX, paddingY),
            Lerp(1, 7, vertical) * spacingFactor,
            ResolveDecodePixelWidth(iconSize, rasterizationScale));
    }

    internal static double ResolveTileHeight(
        double iconSize, double textSize, int fileNameLineCount,
        double verticalScale, double systemTextScaleFactor, double spacingFactor = 1)
    {
        int lines = SettingsService.NormalizeFileNameLineCount(fileNameLineCount);
        double vertical = Math.Clamp(verticalScale, 0, 1);
        double textScale = WindowsCompatibilityService.NormalizeSystemTextScaleFactor(systemTextScaleFactor);
        double twoLineMinimum = iconSize + Lerp(24, 70, vertical);
        double oneLineMinimum = Math.Max(iconSize + textSize + 8, twoLineMinimum - textSize - 3);
        double visualMinimum = lines switch
        {
            SettingsService.HiddenFileNameLineCount => Math.Max(iconSize + 8, oneLineMinimum - textSize - 3),
            SettingsService.MinFileNameLineCount => oneLineMinimum,
            _ => twoLineMinimum
        };
        visualMinimum = iconSize + (visualMinimum - iconSize) * spacingFactor;
        double spacing = lines == SettingsService.HiddenFileNameLineCount ? 0 : Lerp(1, 7, vertical) * spacingFactor;
        double labelHeight = lines == SettingsService.HiddenFileNameLineCount
            ? 0 : Math.Ceiling(textSize * 1.4 * textScale) * lines;
        return Math.Ceiling(Math.Max(visualMinimum,
            Lerp(1, 6, vertical) * 2 * spacingFactor + iconSize + spacing + labelHeight + 2));
    }

    internal static int ResolveDecodePixelWidth(double iconSize, double rasterizationScale = 1)
    {
        double scale = double.IsFinite(rasterizationScale) && rasterizationScale > 0 ? rasterizationScale : 1;
        double pixels = Math.Ceiling(iconSize * scale);
        return pixels switch
        {
            <= 24 => 24,
            <= 32 => 32,
            <= 48 => 48,
            <= 64 => 64,
            <= 96 => 96,
            <= 128 => 128,
            <= 192 => 192,
            _ => 256
        };
    }

    private static double NormalizeSpacing(double value) =>
        (Math.Clamp(value, SettingsService.MinSpacingScale, SettingsService.MaxSpacingScale) -
         SettingsService.MinSpacingScale) / (SettingsService.MaxSpacingScale - SettingsService.MinSpacingScale);

    private static double Lerp(double min, double max, double value) => min + (max - min) * value;
}
