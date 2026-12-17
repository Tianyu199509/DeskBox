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
        Assert.Null(current.AcrylicPixels);
        Assert.Null(current.Source);
        Assert.Equal(color, current.Color);
        Assert.False(current.NeedsFallback);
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
            Assert.Equal(first.PixelWidth * first.PixelHeight * 4, initial.AcrylicPixels!.Length);
            Assert.InRange(first.PixelWidth, 1, 576);
            Assert.InRange(first.PixelHeight, 1, 576);
            Assert.NotNull(initial.Source);
            var unchanged = await WallpaperSample.ReadAsync(source, monitor, initial.Source, CancellationToken.None);
            Assert.Null(unchanged.Bitmap);
            Assert.Null(unchanged.AcrylicPixels);
            Assert.Equal(initial.Source, unchanged.Source);
            var moved = await WallpaperSample.ReadAsync(source, Bounds(-1920, 0, 1920, 1080),
                initial.Source, CancellationToken.None);
            using var second = moved.Bitmap;
            Assert.NotNull(second);
            Assert.NotEqual(initial.Source, moved.Source);
            File.WriteAllText(file, "partial");
            var broken = await WallpaperSample.ReadAsync(source, monitor, initial.Source, CancellationToken.None);
            Assert.Null(broken.Bitmap);
            Assert.True(broken.NeedsFallback);
            Assert.Null(broken.AcrylicPixels);
            Assert.Null(broken.Source);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public void FrostedThumbnail_PreservesLargeShapesAndSoftensSharpEdges()
    {
        const int width = 80, height = 56;
        var image = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            image[offset] = x < width / 2 ? (byte)0 : (byte)255;
            image[offset + 1] = y < height / 2 ? (byte)255 : (byte)0;
            image[offset + 2] = (x + y) % 2 == 0 ? (byte)255 : (byte)0;
            image[offset + 3] = 255;
        }

        AcrylicPreview.Soften(image, width, height, CancellationToken.None);

        byte Channel(int x, int y, int c) => image[(y * width + x) * 4 + c];
        Assert.Equal(0, Channel(10, 28, 0));
        Assert.Equal(255, Channel(70, 28, 0));
        Assert.InRange(Channel(39, 28, 0), 1, 126);
        Assert.InRange(Channel(40, 28, 0), 129, 254);
        Assert.InRange(Channel(40, 27, 1), 129, 254);
        Assert.InRange(Channel(40, 28, 1), 1, 126);
        Assert.InRange(Channel(40, 28, 2), 122, 133);
        Assert.Equal(255, Channel(0, 0, 3));
        Assert.Equal(255, Channel(width - 1, height - 1, 3));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 80)]
    [InlineData(80, 1)]
    [InlineData(73, 64)]
    public void FrostedThumbnail_PreservesUniformPremultipliedPixels(int width, int height)
    {
        byte[] original = Enumerable.Repeat(new byte[] { 0, 48, 93, 104 }, width * height)
            .SelectMany(pixel => pixel).ToArray();
        byte[] image = original.ToArray();
        AcrylicPreview.Soften(image, width, height, CancellationToken.None);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(68, 44, 576, 324)]
    [InlineData(82, 44, 324, 576)]
    [InlineData(74, 44, 480, 300)]
    public void FrostedInset_UsesTheSameWallpaperCropAsTheOuterTile(
        double width, double height, int imageWidth, int imageHeight)
    {
        double zoom = AcrylicPreview.InsetZoom(width, height, 6, imageWidth, imageHeight);
        double innerScale = Math.Max(width / imageWidth, height / imageHeight);
        double outerScale = Math.Max((width + 12) / imageWidth, (height + 12) / imageHeight);
        Assert.Equal(outerScale, zoom * innerScale, 8);
    }

    [Fact]
    public async Task CancelledRequest_DoesNotQueryTheShell()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WallpaperSample.LoadAsync(default, null, new CancellationToken(canceled: true)));
    }
}
