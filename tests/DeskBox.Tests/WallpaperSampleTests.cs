using DeskBox.Platform;
using DeskBox.Services;
using Windows.UI;
using Rect = DeskBox.Platform.Win32Helper.RECT;

namespace DeskBox.Tests;

public sealed class WallpaperSampleTests
{
    private static Rect Bounds(int left, int top, int width, int height) =>
        new() { Left = left, Top = top, Right = left + width, Bottom = top + height };

    [Fact]
    public void SpannedWallpaper_UsesTheCorrectHalfOnANegativeOriginDesktop()
    {
        var desktop = Bounds(-1920, 0, 3840, 1080);
        var left = WallpaperSample.SpanBounds(Bounds(-1920, 0, 1920, 1080), desktop, 1536, 432);
        var right = WallpaperSample.SpanBounds(Bounds(0, 0, 1920, 1080), desktop, 1536, 432);
        Assert.Equal((0u, 0u, 768u, 432u), (left.X, left.Y, left.Width, left.Height));
        Assert.Equal((768u, 0u, 768u, 432u), (right.X, right.Y, right.Width, right.Height));
    }

    [Fact]
    public void SpannedWallpaper_CentersWideImagesAndRespectsVerticalOffsets()
    {
        var desktop = Bounds(0, -1080, 1920, 2160);
        var bottom = WallpaperSample.SpanBounds(Bounds(0, 0, 1920, 1080), desktop, 1500, 900);
        Assert.Equal((350u, 450u, 800u, 450u), (bottom.X, bottom.Y, bottom.Width, bottom.Height));
    }

    [Fact]
    public async Task SolidDesktop_DoesNotDisplayThePreviousWallpaper()
    {
        var color = Color.FromArgb(255, 22, 52, 95);
        var monitor = Bounds(0, 0, 1920, 1080);
        var previous = new WallpaperSample.Stamp("previous.jpg", 24, 4, monitor, null);
        var current = await WallpaperSample.ReadAsync(new("", color), monitor, previous, CancellationToken.None);
        Assert.Null(current.Bitmap);
        Assert.Null(current.Source);
        Assert.Equal(color, current.Color);
    }

    [Fact]
    public async Task SharedCachedFile_IsReleasedAndReloadedWhenReplaced()
    {
        string folder = Directory.CreateTempSubdirectory("DeskBox-Wallpaper-").FullName;
        string file = Path.Combine(folder, "TranscodedWallpaper");
        try
        {
            File.Copy(TestPaths.FromRepository("src/DeskBox/Assets/Store/StoreLogo.png"), file);
            var source = new DesktopWallpaperReadOps.Wallpaper(file, null);
            var monitor = Bounds(0, 0, 1920, 1080);
            var initial = await WallpaperSample.ReadAsync(source, monitor, null, CancellationToken.None);
            using var first = initial.Bitmap;
            Assert.NotNull(first);
            Assert.InRange(first.PixelWidth, 1, 576);
            Assert.InRange(first.PixelHeight, 1, 576);
            Assert.NotNull(initial.Source);
            var unchanged = await WallpaperSample.ReadAsync(source, monitor, initial.Source, CancellationToken.None);
            Assert.Null(unchanged.Bitmap);
            Assert.Equal(initial.Source, unchanged.Source);
            var moved = await WallpaperSample.ReadAsync(source, Bounds(-1920, 0, 1920, 1080),
                initial.Source, CancellationToken.None);
            using var second = moved.Bitmap;
            Assert.NotNull(second);
            Assert.NotEqual(initial.Source, moved.Source);
            File.WriteAllText(file, "partial");
            var broken = await WallpaperSample.ReadAsync(source, monitor, initial.Source, CancellationToken.None);
            Assert.Null(broken.Bitmap);
            Assert.Null(broken.Source);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task CancelledRequest_DoesNotQueryTheShell()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WallpaperSample.LoadAsync(default, null, new CancellationToken(canceled: true)));
    }
}
