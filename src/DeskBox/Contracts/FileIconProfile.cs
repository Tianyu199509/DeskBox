namespace DeskBox.Contracts;

/// <summary>Absent means inherit the original global metrics. A profile never writes back to them.</summary>
public sealed record FileIconProfile(double IconSize, double FontSize, double Density,
    double Horizontal, double Vertical, double NameWidth, int Lines, bool Custom = false)
{
    public static FileIconProfile FromPreset(string preset)
    {
        if (!LayoutDensityKinds.IsDesktop(preset) || !LayoutDensityKinds.TryGetPresetValues(preset, out var value))
            throw new ArgumentOutOfRangeException(nameof(preset));
        return new(value.IconSize, value.TextSize, value.DensityScale, value.HorizontalSpacingScale,
            value.VerticalSpacingScale, value.FileNameWidthScale, LayoutDensityKinds.DefaultFileNameLineCount);
    }

    public string ResolveName() => Custom ? LayoutDensityKinds.Custom : LayoutDensityKinds.ResolvePreset(IconSize, FontSize,
        Density, Horizontal, Vertical, NameWidth, Lines, fileOnly: true);

    public FileIconProfile Normalized()
    {
        static double Unit(double value, double fallback) =>
            double.IsFinite(value) ? Math.Clamp(value, 0, 1) : fallback;
        return new(double.IsFinite(IconSize) ? Math.Clamp(Math.Round(IconSize / 2) * 2, 24, 96) : 48,
            double.IsFinite(FontSize) ? Math.Clamp(Math.Round(FontSize * 2) / 2, 12, 20) : 12,
            Unit(Density, .56), Unit(Horizontal, 0), Unit(Vertical, .58), Unit(NameWidth, .32),
            LayoutDensityKinds.NormalizeFileNameLineCount(Lines), Custom);
    }
}
