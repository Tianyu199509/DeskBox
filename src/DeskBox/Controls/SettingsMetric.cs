using DeskBox.Services;

namespace DeskBox.Controls;

public enum SettingsMetricKind
{
    TextSize,
    FileFont,
    IconSize,
    LayoutDensityScale,
    HorizontalSpacingScale,
    VerticalSpacingScale,
    FileNameWidthScale
}

/// <summary>Editor ranges are in display units. The model stores percentages as fractions.</summary>
internal readonly record struct SettingsMetric(
    double Minimum, double Maximum, double Step, double DefaultValue, string Unit)
{
    public bool IsPercent => Unit == "%";

    public static SettingsMetric For(SettingsMetricKind kind) => kind switch
    {
        SettingsMetricKind.TextSize => new(SettingsService.MinTextSize, SettingsService.MaxTextSize,
            0.5, SettingsService.DefaultTextSize, "px"),
        SettingsMetricKind.FileFont => new(12, 20, 0.5, 12, "px"),
        SettingsMetricKind.IconSize => new(SettingsService.MinIconSize, SettingsService.MaxIconSize,
            2, SettingsService.DefaultIconSize, "px"),
        SettingsMetricKind.LayoutDensityScale => Percent(SettingsService.DefaultLayoutDensityScale),
        SettingsMetricKind.HorizontalSpacingScale => Percent(SettingsService.DefaultHorizontalSpacingScale),
        SettingsMetricKind.VerticalSpacingScale => Percent(SettingsService.DefaultVerticalSpacingScale),
        SettingsMetricKind.FileNameWidthScale => Percent(SettingsService.DefaultFileNameWidthScale),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static SettingsMetric Percent(double defaultValue) => new(0, 100, 2, defaultValue, "%");

    public double DisplayValue(double model) => IsPercent ? Math.Round(model * 100, 6) : model;

    public double FromInput(double input, double previous)
    {
        double value = Normalize(input, DisplayValue(previous), Minimum, Maximum, Step);
        return IsPercent ? value / 100 : value;
    }

    internal static double Normalize(double input, double previous, double min, double max, double step)
    {
        if (!double.IsFinite(input)) return previous;
        double snapped = Math.Round(Math.Clamp(input, min, max) / step, MidpointRounding.AwayFromZero) * step;
        return Math.Clamp(snapped, min, max);
    }
}
