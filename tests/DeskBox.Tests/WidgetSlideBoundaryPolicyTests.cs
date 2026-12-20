using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetSlideBoundaryPolicyTests
{
    [Theory]
    [InlineData(SettingsService.WidgetAnimationSlideDirectionLeft)]
    [InlineData(SettingsService.WidgetAnimationSlideDirectionRight)]
    [InlineData(SettingsService.WidgetAnimationSlideDirectionUp)]
    [InlineData(SettingsService.WidgetAnimationSlideDirectionDown)]
    public void EdgeSlide_AtAnySharedSeam_RemainsOnScreenAndUsesShortFade(string direction)
    {
        var bounds = new Windows.Graphics.RectInt32(-1920, -100, 1920, 1080);
        var adjacent = new WidgetSlideBoundaryPolicy.AdjacentDisplaySides(true, true, true, true);
        var resting = new Windows.Foundation.Rect(-1912, -92, 1904, 1064);
        var plan = WidgetSlideBoundaryPolicy.ResolveScreenEdgeSlide(
            direction, resting, bounds, bounds, adjacent, 16, 48);
        Assert.True(plan.UseShortFadeFallback);
        Assert.Equal(8d, Math.Abs(plan.OffsetX) + Math.Abs(plan.OffsetY));
        Assert.InRange(resting.Left + plan.OffsetX, bounds.X, bounds.X + 16);
        Assert.InRange(resting.Top + plan.OffsetY, bounds.Y, bounds.Y + 16);
    }

    [Fact]
    public void ShortSlide_ClampsInsideMonitorWhenSlidingTowardAdjacentSeam()
    {
        var outerBounds = new Windows.Graphics.RectInt32(0, 0, 1920, 1080);
        // Widget right edge is at 1908 -> only 12px from the right seam at 1920.
        var resting = new Windows.Foundation.Rect(1608, 200, 300, 400);
        var adjacentRight = new WidgetSlideBoundaryPolicy.AdjacentDisplaySides(
            Left: false, Right: true, Up: false, Down: false);

        var (seamX, seamY) = WidgetSlideBoundaryPolicy.ResolveShortSlideOffset(
            SettingsService.WidgetAnimationSlideDirectionRight,
            resting,
            outerBounds,
            adjacentRight,
            desiredThrowPx: 36);
        Assert.Equal(12, seamX);
        Assert.Equal(0, seamY);
        Assert.True(resting.Right + seamX <= outerBounds.X + outerBounds.Width);

        // Sliding left (non-adjacent outer bezel) keeps the full 36px throw.
        var (bezelX, bezelY) = WidgetSlideBoundaryPolicy.ResolveShortSlideOffset(
            SettingsService.WidgetAnimationSlideDirectionLeft,
            resting,
            outerBounds,
            adjacentRight,
            desiredThrowPx: 36);
        Assert.Equal(-36, bezelX);
        Assert.Equal(0, bezelY);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1920)]
    public void AutoSlideNextToSeamDoesNotTravelAcrossTheDisplay(int origin)
    {
        var bounds = new Windows.Graphics.RectInt32(origin, 0, 1920, 1080);
        var rect = new Windows.Foundation.Rect(origin + 4, 400, 240, 280);
        var adjacent = new WidgetSlideBoundaryPolicy.AdjacentDisplaySides(true, false, true, true);
        var plan = WidgetSlideBoundaryPolicy.ResolveScreenEdgeSlide(
            SettingsService.WidgetAnimationSlideDirectionAuto, rect, bounds, bounds, adjacent);
        Assert.True(plan.UseShortFadeFallback);
        Assert.Equal(-4, plan.OffsetX);
        Assert.Equal(0, plan.OffsetY);
    }

    [Theory]
    [InlineData(0, 90000, false, false)]
    [InlineData(1000, 30000, false, false)]
    [InlineData(1000, 31000, false, true)]
    [InlineData(0, 10, true, true)]
    public void OnlyColdRevealsWaitForSurfaceFrame(long hiddenSince, long now, bool hibernated, bool expected) =>
        Assert.Equal(expected, WidgetTrayAnimationPreparation.NeedsColdFrame(hiddenSince, now, hibernated));

    [Fact]
    public void ScreenEdgeSlide_AutoAvoidsAdjacentMonitorSeamAndPicksNearestBezel()
    {
        var outerBounds = new Windows.Graphics.RectInt32(0, 0, 1920, 1080);
        var workArea = new Windows.Graphics.RectInt32(0, 0, 1920, 1032);
        // Widget sits near the right seam (gap=20) and near the top bezel (gap=40),
        // with a second monitor attached on the right. Auto must skip Right and
        // slide out through the Top physical bezel!
        var resting = new Windows.Foundation.Rect(1600, 40, 300, 400);
        var adjacentRight = new WidgetSlideBoundaryPolicy.AdjacentDisplaySides(
            Left: false, Right: true, Up: false, Down: false);

        var autoPlan = WidgetSlideBoundaryPolicy.ResolveScreenEdgeSlide(
            SettingsService.WidgetAnimationSlideDirectionAuto,
            resting,
            workArea,
            outerBounds,
            adjacentRight,
            offscreenPaddingPx: 16,
            fallbackShortThrowPx: 48);

        Assert.Equal(SettingsService.WidgetAnimationSlideDirectionUp, autoPlan.ResolvedDirection);
        Assert.False(autoPlan.UseShortFadeFallback);
        Assert.Equal(0, autoPlan.OffsetX);
        Assert.Equal(-(440 + 16), autoPlan.OffsetY);
    }

    [Fact]
    public void ScreenEdgeSlide_ForcedTowardAdjacentSeam_FallsBackToContainedShortFade()
    {
        var outerBounds = new Windows.Graphics.RectInt32(0, 0, 1920, 1080);
        var workArea = new Windows.Graphics.RectInt32(0, 0, 1920, 1032);
        var resting = new Windows.Foundation.Rect(1600, 200, 300, 400);
        var adjacentRight = new WidgetSlideBoundaryPolicy.AdjacentDisplaySides(
            Left: false, Right: true, Up: false, Down: false);

        var blockedPlan = WidgetSlideBoundaryPolicy.ResolveScreenEdgeSlide(
            SettingsService.WidgetAnimationSlideDirectionRight,
            resting,
            workArea,
            outerBounds,
            adjacentRight,
            offscreenPaddingPx: 16,
            fallbackShortThrowPx: 48);

        Assert.Equal(SettingsService.WidgetAnimationSlideDirectionRight, blockedPlan.ResolvedDirection);
        Assert.True(blockedPlan.UseShortFadeFallback);
        Assert.Equal(20, blockedPlan.OffsetX);
        Assert.True(resting.Right + blockedPlan.OffsetX <= outerBounds.X + outerBounds.Width);
    }
}
