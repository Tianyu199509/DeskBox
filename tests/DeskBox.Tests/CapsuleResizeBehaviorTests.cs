using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class CapsuleResizeBehaviorTests
{
    [Fact]
    public void RefusedCaptureLeavesTheNextGestureAvailable()
    {
        var gesture = new WidgetResizeGesture();
        Assert.False(gesture.TryStart(() => false));
        Assert.False(gesture.IsActive);
        gesture.Finish(() => throw new Exception("unexpected frame"),
            _ => throw new Exception("unexpected write"), () => throw new Exception("unexpected cleanup"));
        Assert.True(gesture.TryStart(() => true));
    }

    [Theory]
    [InlineData("frame")]
    [InlineData("read")]
    [InlineData("persist")]
    [InlineData("success")]
    public void FinalFrameAndCaptureLossFinishExactlyOnce(string failure)
    {
        var gesture = new WidgetResizeGesture();
        Assert.True(gesture.TryStart(() => true));
        var bounds = new RectInt32(31, 13, 719, 65);
        int frames = 0, writes = 0, releases = 0;

        void CaptureLost() => gesture.Finish(
            () => throw new Exception("duplicate final frame"),
            _ => throw new Exception("duplicate write"), () => throw new Exception("duplicate cleanup"));

        void Finish() => gesture.Finish(
            () =>
            {
                Assert.True(gesture.IsActive);
                frames++;
                CaptureLost();
                if (failure == "frame") throw new InvalidOperationException("frame");
                if (failure == "read") throw new InvalidOperationException("read");
                return bounds;
            },
            actual =>
            {
                Assert.False(gesture.IsActive);
                Assert.Equal(bounds, actual);
                writes++;
                if (failure == "persist") throw new InvalidOperationException("persist");
            },
            () =>
            {
                releases++;
                Assert.False(gesture.IsActive);
                CaptureLost();
            });

        if (failure == "success") Finish();
        else Assert.Equal(failure, Assert.Throws<InvalidOperationException>(Finish).Message);

        CaptureLost();
        Assert.Equal(1, frames);
        Assert.Equal(failure is "frame" or "read" ? 0 : 1, writes);
        Assert.Equal(1, releases);
        Assert.True(gesture.TryStart(() => true));
    }

    [Theory]
    [InlineData(52, 106, 67)]
    [InlineData(42, 106, 56)]
    [InlineData(52, 120, 75)]
    public void MinimumResizeSurvivesPlacementRoundTrip(double capsule, int dpi, int expectedPixels)
    {
        double scale = dpi / 96.0;
        int pixels = WidgetCompactBoundsCalculator.MinimumExpandedPhysicalHeight(capsule, scale);
        Assert.Equal(expectedPixels, pixels);
        var config = new WidgetConfig();
        WidgetPositioningService.UpdateConfigFromPhysicalBoundsForTest(config,
            new RectInt32(20, 20, 300, pixels), new RectInt32(0, 0, 1920, 1080), _ => scale);
        Assert.False(WidgetCompactBoundsCalculator.IsExpandedHeightDegenerate(config.Height, capsule));
        Assert.Equal(pixels, WidgetPositioningService.ToPhysicalPixels(config.Height, scale));
    }
}
