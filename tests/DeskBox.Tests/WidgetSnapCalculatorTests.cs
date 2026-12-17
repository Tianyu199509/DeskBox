using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class WidgetSnapCalculatorTests
{
    private static readonly WidgetSnapTarget s_target = new(
        new RectInt32(202, 202, 100, 100),
        new IntPtr(42));

    [Fact]
    public void Move_RightEdgeKeepsConfiguredGapBeforeTarget()
    {
        WidgetMoveSnapResult result = ResolveMove(new RectInt32(96, 220, 100, 60));

        Assert.Equal(97, result.Bounds.X);
        WidgetSnapMatch match = AssertSnap(result.HorizontalMatch);
        Assert.Equal(WidgetSnapEdge.Right, match.SourceEdge);
        Assert.Equal(WidgetSnapEdge.Left, match.TargetEdge);
        Assert.True(match.UsesSpacing);
        Assert.Equal(197, match.Coordinate);
    }

    [Fact]
    public void Move_LeftEdgeKeepsConfiguredGapAfterTarget()
    {
        var target = new WidgetSnapTarget(
            new RectInt32(0, 20, 100, 100),
            new IntPtr(43));

        WidgetMoveSnapResult result = WidgetSnapCalculator.ResolveMove(
            new RectInt32(104, 40, 100, 60),
            [target],
            workArea: null,
            spacing: 5,
            engageThreshold: 8,
            releaseThreshold: 12);

        Assert.Equal(105, result.Bounds.X);
        WidgetSnapMatch match = AssertSnap(result.HorizontalMatch);
        Assert.Equal(WidgetSnapEdge.Left, match.SourceEdge);
        Assert.Equal(WidgetSnapEdge.Right, match.TargetEdge);
        Assert.True(match.UsesSpacing);
    }

    [Fact]
    public void Move_BottomEdgeKeepsConfiguredGapAboveTarget()
    {
        WidgetMoveSnapResult result = ResolveMove(new RectInt32(220, 96, 60, 100));

        Assert.Equal(97, result.Bounds.Y);
        WidgetSnapMatch match = AssertSnap(result.VerticalMatch);
        Assert.Equal(WidgetSnapEdge.Bottom, match.SourceEdge);
        Assert.Equal(WidgetSnapEdge.Top, match.TargetEdge);
        Assert.True(match.UsesSpacing);
    }

    [Fact]
    public void Move_TopEdgeKeepsConfiguredGapBelowTarget()
    {
        var target = new WidgetSnapTarget(
            new RectInt32(20, 0, 100, 100),
            new IntPtr(44));

        WidgetMoveSnapResult result = WidgetSnapCalculator.ResolveMove(
            new RectInt32(40, 104, 60, 100),
            [target],
            workArea: null,
            spacing: 5,
            engageThreshold: 8,
            releaseThreshold: 12);

        Assert.Equal(105, result.Bounds.Y);
        WidgetSnapMatch match = AssertSnap(result.VerticalMatch);
        Assert.Equal(WidgetSnapEdge.Top, match.SourceEdge);
        Assert.Equal(WidgetSnapEdge.Bottom, match.TargetEdge);
        Assert.True(match.UsesSpacing);
    }

    [Fact]
    public void Move_SameEdgeAlignmentDoesNotAddSpacing()
    {
        WidgetMoveSnapResult result = ResolveMove(new RectInt32(205, 220, 80, 60));

        Assert.Equal(202, result.Bounds.X);
        WidgetSnapMatch match = AssertSnap(result.HorizontalMatch);
        Assert.Equal(WidgetSnapEdge.Left, match.SourceEdge);
        Assert.Equal(WidgetSnapEdge.Left, match.TargetEdge);
        Assert.False(match.UsesSpacing);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(32)]
    public void Move_WorkAreaRightAndBottomEdgesUseConfiguredGap(int spacing)
    {
        WidgetMoveSnapResult result = WidgetSnapCalculator.ResolveMove(
            new RectInt32(901, 701, 100, 100),
            [],
            new RectInt32(0, 0, 1000, 800),
            spacing,
            engageThreshold: 8,
            releaseThreshold: 12);

        Assert.Equal(900 - spacing, result.Bounds.X);
        Assert.Equal(700 - spacing, result.Bounds.Y);
        Assert.Equal(spacing > 0, AssertSnap(result.HorizontalMatch).UsesSpacing);
        Assert.Equal(IntPtr.Zero, AssertSnap(result.HorizontalMatch).TargetWindowHandle);
        Assert.Equal(IntPtr.Zero, AssertSnap(result.VerticalMatch).TargetWindowHandle);
    }

    [Fact]
    public void Move_UsesWorkAreaOriginOnNegativeMonitorAndClearsStaleMonitorMatch()
    {
        var area = new RectInt32(-1920, 48, 1920, 1032);
        var proposed = new RectInt32(-1919, 51, 200, 150);
        var snapped = WidgetSnapCalculator.ResolveMove(proposed, [], area, 15, 12, 18);

        Assert.Equal(-1905, snapped.Bounds.X);
        Assert.Equal(63, snapped.Bounds.Y);
        Assert.Equal(WidgetSnapEdge.Left, AssertSnap(snapped.HorizontalMatch).SourceEdge);
        Assert.Equal(WidgetSnapEdge.Top, AssertSnap(snapped.VerticalMatch).SourceEdge);

        var other = WidgetSnapCalculator.ResolveMove(
            new RectInt32(0, 51, 200, 150), [], new RectInt32(0, 0, 1920, 1032),
            15, 12, 18, snapped.HorizontalMatch, snapped.VerticalMatch);
        Assert.Equal(15, other.Bounds.X);
        Assert.Equal(51, other.Bounds.Y);
        Assert.Null(other.VerticalMatch);
    }

    [Fact]
    public void Move_WideGapStaysEngagedThroughMarginAndReleasesOnBothSides()
    {
        var area = new RectInt32(0, 0, 1000, 800);
        WidgetMoveSnapResult Move(int x, WidgetSnapMatch? held = null) =>
            WidgetSnapCalculator.ResolveMove(new RectInt32(x, 200, 100, 100), [], area,
                spacing: 32, engageThreshold: 8, releaseThreshold: 12, stickyHorizontal: held);

        Assert.Null(Move(41).HorizontalMatch);
        var sticky = AssertSnap(Move(40).HorizontalMatch);
        foreach (int x in new[] { 44, 32, 16, 0, -12 })
        {
            var result = Move(x, sticky);
            Assert.Equal(32, result.Bounds.X);
            Assert.Equal(32, AssertSnap(result.HorizontalMatch).Coordinate);
        }
        Assert.Null(Move(45, sticky).HorizontalMatch);
        Assert.Null(Move(-13, sticky).HorizontalMatch);
    }

    [Fact]
    public void Move_LimitedRoomCapsTheInsetWithoutChangingWidgetSize()
    {
        var result = WidgetSnapCalculator.ResolveMove(
            new RectInt32(0, 0, 990, 800), [], new RectInt32(0, 0, 1000, 800),
            spacing: 32, engageThreshold: 8, releaseThreshold: 12);
        Assert.Equal(new RectInt32(5, 0, 990, 800), result.Bounds);
    }

    [Fact]
    public void Resize_InsetAppliesOnlyToTheDraggedEdgeAndHonorsSizeLimits()
    {
        var area = new RectInt32(-1000, 40, 1000, 760);
        foreach (var (edge, expected) in new[]
        {
            (WidgetSnapEdge.Left, -968), (WidgetSnapEdge.Top, 72),
            (WidgetSnapEdge.Right, -32), (WidgetSnapEdge.Bottom, 768)
        })
        {
            var match = AssertSnap(WidgetSnapCalculator.ResolveResizeEdge(
                area, edge, [], area, spacing: 32, threshold: 8));
            Assert.Equal(expected, match.Coordinate);
            Assert.True(match.UsesSpacing);
            Assert.Equal(edge, match.SourceEdge);
            Assert.Equal(IntPtr.Zero, match.TargetWindowHandle);
        }

        Assert.Null(WidgetSnapCalculator.ResolveResizeEdge(
            new RectInt32(-300, 700, 300, 100), WidgetSnapEdge.Bottom, [], area,
            spacing: 32, threshold: 8, minimumSize: 90));
        Assert.Null(WidgetSnapCalculator.ResolveResizeEdge(
            new RectInt32(-300, 700, 290, 100), WidgetSnapEdge.Right, [], area,
            spacing: 5, threshold: 8, maximumSize: 290));
    }

    [Fact]
    public void Move_StickyMatchHoldsUntilReleaseThreshold()
    {
        WidgetMoveSnapResult engaged = ResolveMove(new RectInt32(96, 220, 100, 60));
        WidgetSnapMatch sticky = AssertSnap(engaged.HorizontalMatch);

        WidgetMoveSnapResult held = WidgetSnapCalculator.ResolveMove(
            new RectInt32(108, 220, 100, 60),
            [s_target],
            workArea: null,
            spacing: 5,
            engageThreshold: 8,
            releaseThreshold: 12,
            stickyHorizontal: sticky);
        WidgetMoveSnapResult released = WidgetSnapCalculator.ResolveMove(
            new RectInt32(110, 220, 100, 60),
            [s_target],
            workArea: null,
            spacing: 5,
            engageThreshold: 8,
            releaseThreshold: 12,
            stickyHorizontal: sticky);

        Assert.Equal(97, held.Bounds.X);
        Assert.NotNull(held.HorizontalMatch);
        Assert.Equal(110, released.Bounds.X);
        Assert.Null(released.HorizontalMatch);
    }

    [Fact]
    public void Resize_RightEdgeUsesConfiguredGap()
    {
        WidgetSnapMatch? match = WidgetSnapCalculator.ResolveResizeEdge(
            new RectInt32(96, 220, 100, 60),
            WidgetSnapEdge.Right,
            [s_target],
            workArea: null,
            spacing: 5,
            threshold: 8);

        WidgetSnapMatch snap = AssertSnap(match);
        Assert.Equal(197, snap.Coordinate);
        Assert.True(snap.UsesSpacing);
    }

    private static WidgetMoveSnapResult ResolveMove(RectInt32 proposedBounds) =>
        WidgetSnapCalculator.ResolveMove(
            proposedBounds,
            [s_target],
            workArea: null,
            spacing: 5,
            engageThreshold: 8,
            releaseThreshold: 12);

    private static WidgetSnapMatch AssertSnap(WidgetSnapMatch? match)
    {
        Assert.True(match.HasValue);
        return match.GetValueOrDefault();
    }
}
