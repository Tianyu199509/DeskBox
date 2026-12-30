namespace DeskBox.Models;

// The popup measures rows including their vertical margins. The desktop
// widget uses the same density but keeps its shorter list and smaller icons.
internal readonly record struct SearchResultMetrics(
    int Height, int Icon, int Title, int Detail, int InlineHeight, int InlineIcon)
{
    internal int Stride => Height + 2;
    internal static SearchResultMetrics For(string? density) => density switch
    {
        "compact" => new(36, 20, 13, 11, 26, 18),
        "large" => new(54, 32, 16, 14, 38, 28),
        _ => new(44, 24, 14, 12, 30, 22)
    };
}
