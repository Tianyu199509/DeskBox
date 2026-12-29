using System.Runtime.InteropServices;
using DeskBox.Contracts;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class LiquidGlassTests
{
    [Theory]
    [InlineData(null, 0.2)]
    [InlineData(double.NaN, 0.2)]
    [InlineData(-0.5, 0)]
    [InlineData(0d, 0d)]
    [InlineData(0.36, 0.36)]
    [InlineData(2d, 1d)]
    public void GlassBlurKeepsClearDistinctFromTheDefault(double? stored, double expected) =>
        Assert.Equal(expected, WidgetMaterialKinds.GlassBlur(stored));

    [Theory]
    [InlineData(-1920, -400, 2560, 1440, 4480, 1840, true)]
    [InlineData(0, 0, 3840, 2160, 3840, 2160, true)]
    [InlineData(0, 0, 3840, 2160, 1920, 1080, false)]
    [InlineData(0, 0, 0, 1080, 0, 1080, false)]
    [InlineData(0, 0, 16384, 8192, 16384, 8192, false)]
    public void OnlyMatchingBoundedDesktopFramesAreSampled(
        int left, int top, int right, int bottom, int width, int height, bool accepted)
    {
        var rect = new Win32Helper.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        Assert.Equal(accepted, LiquidGlassScene.AcceptsFrame(rect, width, height));
    }

    [Fact]
    public void LensBufferMatchesFiveShaderRegisters()
    {
        Assert.Equal(80, Marshal.SizeOf<LiquidGlassDevice.Lens>());
        Assert.Equal(64, Marshal.OffsetOf<LiquidGlassDevice.Lens>(nameof(LiquidGlassDevice.Lens.Blur)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<LiquidGlassDevice.Lens>(nameof(LiquidGlassDevice.Lens.DesktopOrigin)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<LiquidGlassDevice.Lens>(nameof(LiquidGlassDevice.Lens.Radius)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<LiquidGlassDevice.Lens>(nameof(LiquidGlassDevice.Lens.Tint)).ToInt32());
        using var shader = typeof(LiquidGlassDevice).Assembly.GetManifestResourceStream("DeskBox.LiquidGlass.hlsl");
        Assert.NotNull(shader);
        Assert.True(shader.Length > 0);
    }

    [Fact]
    public void SwatchBendsBothEdgesAndLeavesItsCentreAligned()
    {
        const int width = LiquidGlassPreview.Width, height = LiquidGlassPreview.Height;
        var image = new byte[(width + 24) * (height + 24) * 4];
        for (int i = 0; i < image.Length; i += 4)
        {
            image[i] = (byte)(i / 4 % (width + 24));
            image[i + 1] = (byte)(i / 4 / (width + 24));
            image[i + 3] = 255;
        }
        var data = LiquidGlassPreview.Create(image, image, width + 24, height + 24);
        int Pixel(int x, int y) => (y * width + x) * 4;
        Assert.Equal(width * height * 4, data.Length);
        Assert.Equal(width / 2 + 12, data[Pixel(width / 2, height / 2)]);
        Assert.Equal(height / 2 + 12, data[Pixel(width / 2, height / 2) + 1]);
        Assert.True(data[Pixel(0, 30)] > data[Pixel(8, 30)]);
        Assert.True(data[Pixel(width - 1, 30)] < data[Pixel(width - 9, 30)]);
        Assert.True(data[Pixel(30, 0) + 1] > data[Pixel(30, 8) + 1]);
        Assert.Equal(255, data[Pixel(0, 0) + 3]);
    }

    [Fact]
    public void SwatchHandlesFlatColorAndRejectsBrokenInput()
    {
        byte[] color = [12, 24, 32, 128];
        var result = LiquidGlassPreview.Create(color, color, 1, 1);
        Assert.Equal(color, result[..4]);
        Assert.Equal(color, result[^4..]);
        Assert.Throws<ArgumentException>(() => LiquidGlassPreview.Create(color, [], 1, 1));
    }
}
