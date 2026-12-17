using DeskBox.Features.Search;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class SearchResumeBubbleTests
{
    [Fact]
    public void OneOpening_DismissalSurvivesClearingTheInputAndImeCancellation()
    {
        var bubble = new SearchResumeBubble();
        bool Visible(string text = "") => bubble.CanShow(true, true, false, text);
        Assert.False(Visible());
        bubble.BeginOpening(null);
        Assert.True(Visible());
        Assert.False(Visible("a"));
        bubble.Dismiss();
        Assert.False(Visible());
        bubble.BeginOpening("");
        Assert.True(Visible());
        bubble.Dismiss(); // IME preedit may never commit a character.
        Assert.False(Visible());
        bubble.BeginOpening("already searching");
        Assert.False(Visible());
        bubble.BeginOpening(null);
        Assert.True(Visible());
    }

    [Fact]
    public void DisabledHiddenOrScopedInputNeverClaimsTab()
    {
        var bubble = new SearchResumeBubble();
        bubble.BeginOpening(null);
        Assert.False(bubble.CanShow(false, true, false, ""));
        Assert.False(bubble.CanShow(true, false, false, ""));
        Assert.False(bubble.CanShow(true, true, true, ""));
        Assert.False(bubble.CanShow(true, true, false, " "));
        Assert.True(bubble.CanShow(true, true, false, ""));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Placement_FollowsTextAndFlipsBelowTheWholeWindowNearTheTop(double scale)
    {
        var work = new RectInt32(-1920, -200, 1920, 1080);
        var above = SearchResumeBubble.Place(work, new PointInt32(-1450, 100), scale, 47, 320, 192, 48);
        Assert.False(above.Below);
        Assert.InRange(above.X, 46.5, 47.5);
        Assert.InRange(above.Y + 48 - 6, -10.5, -9.5);
        var below = SearchResumeBubble.Place(work, new PointInt32(-1450, -198), scale, 47, 320, 192, 48);
        Assert.True(below.Below);
        Assert.InRange(below.Y + 6, 329.5, 330.5);
        var right = SearchResumeBubble.Place(work, new PointInt32(-120, 100), scale, 47, 56, 192, 48);
        Assert.True(-120 + (right.X + 192) * scale <= 0);
    }
}
