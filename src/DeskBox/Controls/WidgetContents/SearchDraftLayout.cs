namespace DeskBox.Controls.WidgetContents;

// Both input modes share the same editor. Allocate the editable text first,
// then fit the optional command caption into what the visible actions leave.
internal readonly record struct SearchDraftLayout(
    bool CompactSpacing, bool UseOverflow, double CaptionWidth)
{
    internal const double EditorWidth = 68; // WinUI's 64 DIP minimum plus rounding at fractional DPI.
    internal double ColumnGap => CompactSpacing ? 2 : 6;
    internal double ButtonGap => CompactSpacing ? 0 : 4;
    internal double LeftPadding => CompactSpacing ? 1 : 10;
    internal double RightPadding => CompactSpacing ? 1 : 5;

    internal static SearchDraftLayout Resolve(
        double innerWidth, double backWidth, double iconWidth, double submitWidth,
        bool literal, bool schedule, bool clear, bool submit)
    {
        int tools = (literal ? 1 : 0) + (schedule ? 1 : 0) + (clear ? 1 : 0);
        double occupied = backWidth + tools * iconWidth + (submit ? submitWidth : 0);
        int gaps = Math.Max(0, tools + (submit ? 1 : 0) - 1);

        double Space(SearchDraftLayout layout) =>
            innerWidth - layout.LeftPadding - layout.RightPadding - 2 * layout.ColumnGap
            - occupied - gaps * layout.ButtonGap;

        // Keep room for a four-character mode label before giving the
        // surrounding gaps their full width. At least two characters
        // must fit for the abbreviated label to be useful.
        const double decoration = 7 + 1 + 6; // caption margins, divider, spacing
        double caption = Space(default) - EditorWidth - decoration;
        if (caption >= 56) return new(false, false, Math.Min(154, caption));
        var tight = new SearchDraftLayout(true, false, 0);
        double remaining = Space(tight) - EditorWidth;
        if (literal && clear && remaining < 0) return tight with { UseOverflow = true };
        return remaining >= decoration + 30 ? tight with { CaptionWidth = remaining - decoration } : tight;
    }
}
