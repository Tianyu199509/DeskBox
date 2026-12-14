namespace DeskBox.Services;

internal static class StudioWorkspaceLayout
{
    internal const double MinStage = 300;
    internal const double MaxStage = 840;

    internal static double Maximum(double width) =>
        Math.Clamp(Math.Min(width - 424, width * 0.62), MinStage, MaxStage);

    internal static double StageWidth(double width, double widgetWidth, double? preferredRatio = null)
    {
        if (!double.IsFinite(width) || width <= 0) width = 1100;
        if (!double.IsFinite(widgetWidth)) widgetWidth = 320;

        double max = Maximum(width);
        if (preferredRatio is double ratio && double.IsFinite(ratio))
            return Math.Clamp(Math.Round(width * ratio), MinStage, max);

        // Give the widget room for its frame, while reserving most of the space for conversation.
        double desired = Math.Max(Math.Clamp(widgetWidth + 40, 340, 640), Math.Max(380, Math.Round(width * 0.33)));
        double ceiling = Math.Min(max, Math.Max(340, Math.Round(width * 0.40)));
        return Math.Clamp(desired, MinStage, ceiling);
    }

    // Each normal field gets at least 240 DIPs plus the 16 DIP gutters.
    internal static int InspectorColumns(double width) => width >= 752 ? 3 : width >= 496 ? 2 : 1;

    internal static int PaletteColumns(double width) => width >= 640 ? 4 : width >= 300 ? 2 : 1;

    internal static string PickExample(string existing, string example, IEnumerable<string> samples)
    {
        static string Lines(string text) => text.ReplaceLineEndings("\n").Trim();
        string draft = Lines(existing);
        string requested = Lines(example);
        if (draft.Length == 0) return example;
        foreach (string candidate in samples)
        {
            string prior = Lines(candidate);
            if (prior.Length == 0) continue;
            if (draft == prior) return example;
            if (draft.EndsWith("\n" + prior, StringComparison.Ordinal))
                return draft[..^prior.Length] + example;
        }
        return draft.Contains(requested, StringComparison.Ordinal) ? existing : existing + "\n" + example;
    }

    // Plain Enter may be the keystroke that just selected an IME candidate. Ctrl+Enter is
    // explicit, and can send immediately once the input method has finished composition.
    internal static bool ShouldSubmit(bool sendOnEnter, bool control, bool shift, bool alt,
        bool imeOwnsKey = false, bool justComposed = false) =>
        !imeOwnsKey && !shift && !alt && (control || (sendOnEnter && !justComposed));
}
