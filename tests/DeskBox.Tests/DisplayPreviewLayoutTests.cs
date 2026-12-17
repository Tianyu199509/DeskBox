using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class DisplayPreviewLayoutTests
{
    private static WidgetScreenInfo Screen(int number, int x, int y, int width, int height, bool main = false,
        double dpi = 1) => new(number, $"stable-{number}", $"Panel {number}",
            new RectInt32(x, y, width, height), new RectInt32(x, y, width, height - 40), main, dpi);

    [Fact]
    public void PrimaryIsSelectedByDefault_SurvivingIdBeatsNumberAndEnumerationOrder()
    {
        var main = Screen(2, 0, 0, 2560, 1440, main: true);
        var left = Screen(1, -1920, 160, 1920, 1080);
        Assert.Same(main, DisplayPreviewLayout.Select([left, main], null));
        var renumbered = left with { Number = 3 };
        Assert.Same(renumbered, DisplayPreviewLayout.Select([main, renumbered], left.StableId));
        Assert.Same(main, DisplayPreviewLayout.Select([main], left.StableId));
        Assert.Same(left, DisplayPreviewLayout.Select([left], null));
        Assert.Null(DisplayPreviewLayout.Select([], left.StableId));
    }

    [Theory]
    [InlineData(330, 200)]
    [InlineData(650, 222)]
    [InlineData(960, 260)]
    public void UnequalDpiAndNegativeOrigin_FitWithoutOverlappingOrReordering(int width, int height)
    {
        var left = Screen(2, -1920, 180, 1920, 1080, dpi: 1.5);
        var main = Screen(1, 0, 0, 2560, 1440, main: true);
        var tiles = DisplayPreviewLayout.Fit([main, left], width, height);
        Assert.Equal(2, tiles.Length);
        Assert.Same(main, tiles[0].Screen);
        var a = tiles[1];
        var b = tiles[0];
        Assert.InRange(b.X - (a.X + a.Width), 2, 3);
        Assert.Equal(a.X, width - (b.X + b.Width), 6);
        Assert.Equal(a.Y + a.Height / 2, b.Y + b.Height / 2, 6);
        Assert.Equal(.75, (a.Width + 2.5) / (b.Width + 2.5), 6);
        Assert.Equal(height / 2d, b.Y + b.Height / 2, 6);
    }

    [Fact]
    public void PortraitAboveAndRightRemainInBounds()
    {
        var tiles = DisplayPreviewLayout.Fit([
            Screen(1, 0, 0, 1920, 1080, main: true),
            Screen(2, 0, -1920, 1080, 1920),
            Screen(3, 1920, 0, 1440, 2560)], 384, 220);
        Assert.All(tiles, t =>
        {
            Assert.InRange(t.X, 0, 384 - t.Width);
            Assert.InRange(t.Y, 0, 220 - t.Height);
        });
        Assert.True(tiles[1].Y + tiles[1].Height < tiles[0].Y);
        Assert.True(tiles[0].X + tiles[0].Width < tiles[2].X);
        Assert.True(tiles[2].Height > tiles[2].Width);
    }

    [Fact]
    public void SingleDisplayIsCenteredAndTransientMeasurementsAreSafe()
    {
        var screen = Screen(1, 0, 0, 3840, 2160);
        var t = Assert.Single(DisplayPreviewLayout.Fit([screen], 740, 180));
        Assert.Equal(370, t.X + t.Width / 2, 6);
        Assert.Equal(90, t.Y + t.Height / 2, 6);
        Assert.Equal(16d / 9d, t.Width / t.Height, 6);
        Assert.Empty(DisplayPreviewLayout.Fit([], 740, 180));
        Assert.Empty(DisplayPreviewLayout.Fit([screen], double.NaN, 180));
        Assert.Empty(DisplayPreviewLayout.Fit([screen], 0, 180));
        Assert.Single(DisplayPreviewLayout.Fit([screen, Screen(2, 1, 0, 0, 0)], 740, 180));
    }
}
