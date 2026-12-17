namespace DeskBox.Contracts;

/// <summary>Sizes are logical pixels. Auto preserves the content-dependent size of older layouts.</summary>
public static class WidgetLayoutOptions
{
    public const int MinimumHeight = 36;
    public const int MaximumHeight = 80;
    public const int MinimumFontSize = 14;
    public const int MaximumFontSize = 20;
    public const string Left = "Left";
    public const string Center = "Center";
    public const string Right = "Right";

    public static string Alignment(string? value) => value is Center or Right ? value : Left;
    public static double Opacity(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
    public static double FontSize(double value) => AutoOrSize(value, MinimumFontSize, MaximumFontSize);
    public static double Height(double value) => AutoOrSize(value, MinimumHeight, MaximumHeight);

    private static double AutoOrSize(double value, int min, int max) =>
        !double.IsFinite(value) || value <= 0 ? 0 : Math.Clamp(Math.Round(value), min, max);
}

public readonly record struct TitleTextSettings(string Alignment, double FontSize, double Opacity)
{
    public TitleTextSettings Normalized() => new(
        WidgetLayoutOptions.Alignment(Alignment),
        WidgetLayoutOptions.FontSize(FontSize),
        WidgetLayoutOptions.Opacity(Opacity));
}
