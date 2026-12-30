using DeskBox.Controls.WidgetContents;

namespace DeskBox.Tests;

public sealed class SearchDraftLayoutTests
{
    [Theory]
    [InlineData(190, 58)]
    [InlineData(215, 58)]
    [InlineData(230, 60)]
    [InlineData(244, 60)]
    [InlineData(275, 64)]
    [InlineData(300, 64)]
    [InlineData(244, 95)]
    [InlineData(450, 238)]
    public void DatedTodoKeepsEditableTextAndAccessibleActions(int width, int height)
    {
        var row = Check(width, height, literal: true, hasDate: true, hasBody: true);
        Assert.Equal(width < 215 && height < 84, row.UseOverflow);
    }

    [Fact]
    public void EveryDraftCombinationFitsAtEachTransitionBetweenWidgetTiers()
    {
        foreach (int height in new[] { 58, 83, 84, 117, 118, 149, 150, 240 })
        foreach (bool literal in new[] { false, true })
        foreach (bool date in new[] { false, true })
        foreach (bool body in new[] { false, true })
        {
            for (int width = height < 84 ? 190 : 230; width < 550; width++)
                Check(width, height, literal, date, body);
        }
    }

    private static SearchDraftLayout Check(int width, int height, bool literal, bool hasDate, bool hasBody)
    {
        bool submit = height < 84;
        bool date = hasDate && height < 118;
        double inner = width - (submit ? 12 : 20) - 2;
        var layout = SearchDraftLayout.Resolve(inner, 28, 24, 26, literal, date, hasBody, submit);

        if (layout.UseOverflow) Assert.True(literal && hasBody);
        int tools = (layout.UseOverflow ? 1 : (literal ? 1 : 0) + (hasBody ? 1 : 0)) + (date ? 1 : 0);
        int gaps = Math.Max(0, tools + (submit ? 1 : 0) - 1);
        double caption = layout.CaptionWidth > 0 ? layout.CaptionWidth + 14 : 0;
        double actions = tools * 24 + (submit ? 26 : 0) + gaps * layout.ButtonGap;
        double editor = inner - layout.LeftPadding - layout.RightPadding
            - 2 * layout.ColumnGap - 28 - caption - actions;
        Assert.True(editor >= 64, $"Editor is {editor} DIPs at {width} x {height}.");
        return layout;
    }
}
