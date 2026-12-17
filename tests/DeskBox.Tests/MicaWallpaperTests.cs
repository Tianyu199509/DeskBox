using DeskBox.Contracts;
using DeskBox.Platform;
using DeskBox.Services;
using System.Text.Json;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class MicaWallpaperTests
{
    [Fact]
    public void BlackClassifier_ProtectsStarsColorAndDarkGradients()
    {
        byte[] pixels = new byte[4096];
        for (int i = 0; i < pixels.Length; i += 4) pixels[i + 3] = 255;
        Assert.True(WallpaperSample.IsBlank(pixels));
        pixels[0] = 120;
        Assert.False(WallpaperSample.IsBlank(pixels));
        for (int i = 0; i < pixels.Length; i += 4) pixels[i] = 18;
        Assert.False(WallpaperSample.IsBlank(pixels));
        for (int i = 0; i < pixels.Length; i += 4) pixels[i] = (byte)((i / 4) % 18);
        Assert.False(WallpaperSample.IsBlank(pixels));
        Array.Fill(pixels, (byte)7);
        Assert.True(WallpaperSample.IsBlank(pixels));
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("Auto", false, false)]
    [InlineData("System", true, false)]
    [InlineData("BuiltIn", false, true)]
    [InlineData("invalid", true, true)]
    public void SelectionPreservesExplicitPreferences(string? value, bool missing, bool expected) =>
        Assert.Equal(expected, WallpaperSample.UseBuiltIn(value, missing));

    [Fact]
    public async Task MissingAndBlackSourcesUseFallback()
    {
        var black = Color.FromArgb(255, 0, 0, 0);
        foreach (string? path in new[] { null, string.Empty, "gone.png" })
        {
            var sample = await WallpaperSample.ReadAsync(new(path, black), default, null, default);
            Assert.True(sample.NeedsFallback);
        }
    }

    [Fact]
    public async Task OneMonitorSharesOneProbeUntilWallpaperOrDisplayChanges()
    {
        var cache = new MicaWallpaper();
        var monitor = new Win32Helper.RECT { Left = -1920, Right = 0, Bottom = 1080 };
        var left = cache.Probe(monitor);
        Assert.Same(left, cache.Probe(monitor));
        var right = cache.Probe(new Win32Helper.RECT { Right = 1920, Bottom = 1080 });
        Assert.NotSame(left, right);
        cache.Invalidate();
        var refreshed = cache.Probe(monitor);
        Assert.NotSame(left, refreshed);
        cache.Invalidate();
        await Task.WhenAll(left, right, refreshed);
        Assert.True(WallpaperSample.IsWallpaperChange(0x001A, 0x0014));
        Assert.True(WallpaperSample.IsWallpaperChange(0x007E, 0));
        Assert.False(WallpaperSample.IsWallpaperChange(0x0200, 0));
    }

    [Fact]
    public async Task AutoRecoversAfterBlackWallpaperIsReplacedInPlace()
    {
        string directory = Directory.CreateTempSubdirectory("MicaWallpaper-").FullName;
        string file = Path.Combine(directory, "TranscodedWallpaper");
        try
        {
            // 1x1 bottom-up 24-bit BMP, with one padded BGR row.
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write((ushort)0x4d42);
                writer.Write(58);
                writer.Write(0);
                writer.Write(54);
                writer.Write(40);
                writer.Write(1);
                writer.Write(1);
                writer.Write((ushort)1);
                writer.Write((ushort)24);
                writer.Write(new byte[28]);
            }
            var first = await WallpaperSample.ReadAsync(new(file, null), default, null, default, classifyOnly: true);
            using var black = first.Bitmap;
            Assert.NotNull(black);
            Assert.True(first.NeedsFallback);
            Assert.Null(first.AcrylicPixels);
            File.Copy(WallpaperSample.BuiltInPath(true), file, overwrite: true);
            var next = await WallpaperSample.ReadAsync(new(file, null), default, first.Source, default, classifyOnly: true);
            using var restored = next.Bitmap;
            Assert.NotNull(restored);
            Assert.False(next.NeedsFallback);
            Assert.Null(next.AcrylicPixels);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task BothAssetsProduceSmallDistinctOpaqueTextures()
    {
        int[] totals = new int[2];
        for (int i = 0; i < 2; i++)
        {
            var file = WallpaperSample.BuiltInPath(i == 0);
            Assert.True(File.Exists(file), file);
            var preview = await WallpaperSample.ReadAsync(new(file, null), default, null, default);
            using var thumb = preview.Bitmap;
            Assert.NotNull(thumb);
            Assert.Equal((576, 324), (thumb.PixelWidth, thumb.PixelHeight));
            Assert.False(preview.NeedsFallback);
            var material = await WallpaperSample.ReadAsync(new(file, null), default, null, default, micaTexture: true);
            using var texture = material.Bitmap;
            Assert.NotNull(texture);
            Assert.Equal((192, 108), (texture.PixelWidth, texture.PixelHeight));
            var pixels = material.AcrylicPixels!;
            for (int p = 0; p < pixels.Length; p += 4)
            {
                Assert.Equal(255, pixels[p + 3]);
                totals[i] += pixels[p] + pixels[p + 1] + pixels[p + 2];
            }
        }
        Assert.True(totals[0] < totals[1]);
    }

    [Fact]
    public void SystemEffectsTakePriorityAndIntensityIsMonotonic()
    {
        Assert.True(MicaWallpaper.EffectsAllowed(false, true, false));
        Assert.False(MicaWallpaper.EffectsAllowed(true, true, false));
        Assert.False(MicaWallpaper.EffectsAllowed(false, false, false));
        Assert.False(MicaWallpaper.EffectsAllowed(false, true, true));
        foreach (bool dark in new[] { true, false })
        foreach (bool alt in new[] { true, false })
        {
            Assert.True(MicaWallpaper.ImageOpacity(dark, alt, 0) > MicaWallpaper.ImageOpacity(dark, alt, 0.65));
            Assert.True(MicaWallpaper.ImageOpacity(dark, alt, 0.65) > MicaWallpaper.ImageOpacity(dark, alt, 1));
        }
    }

    [Fact]
    public void OptionalSource_RoundTripsWithoutChangingOldDefaults()
    {
        var context = SettingsJsonContext.Default.AppSettings;
        var settings = JsonSerializer.Deserialize("{}", context)!;
        Assert.DoesNotContain("widgetMicaSource", JsonSerializer.Serialize(settings, context));
        settings.WidgetShell.WidgetMicaSource = MicaSourceKinds.BuiltIn;
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!;
        Assert.Equal(MicaSourceKinds.BuiltIn, restored.WidgetShell.WidgetMicaSource);
        Assert.Null(MicaSourceKinds.Stored("future"));
    }
}
