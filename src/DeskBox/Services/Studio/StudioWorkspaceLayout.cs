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

        double max = Maximum(width);
        if (preferredRatio is double ratio && double.IsFinite(ratio))
            return Math.Clamp(Math.Round(width * ratio), MinStage, max);

        // Scale the workspace, never the authored widget dimensions. An explicit split
        // takes precedence until the user resets it by double-clicking the separator.
        return Math.Clamp(Math.Round(width * .35), MinStage, max);
    }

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
        bool imeOwnsKey = false, bool confirmingCandidate = false) =>
        !imeOwnsKey && !shift && !alt && (control || (sendOnEnter && !confirmingCandidate));
}
