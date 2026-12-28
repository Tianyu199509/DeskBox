using DeskBox.Helpers;
using DeskBox.Services.DragDrop;
using System.Runtime.InteropServices;

namespace DeskBox.Tests;

public sealed class Win10DragArtTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(129)]
    [InlineData(130)]
    [InlineData(132)]
    [InlineData(136)]
    [InlineData(0xC5)]
    public void MouseIsNotDisabledByDigitizerCapabilities(int capabilities)
    {
        Assert.True(Win10FileDragPolicy.IsMousePress(2, 0, capabilities, false));
        Assert.True(Win10FileDragPolicy.IsMousePress(16, 0, capabilities, false));
        Assert.False(Win10FileDragPolicy.IsMousePress(4, 0, capabilities, true));
        Assert.False(Win10FileDragPolicy.IsMousePress(8, 0, capabilities, true));
        Assert.False(Win10FileDragPolicy.IsMousePress(2, 0xFF515780u, capabilities, false));
        Assert.False(Win10FileDragPolicy.IsMousePress(2, 0xFF51570Au, capabilities, true));
        Assert.Equal(capabilities == 0, Win10FileDragPolicy.IsMousePress(0, 0, capabilities, false));
        Assert.True(Win10FileDragPolicy.IsMousePress(0, 0, capabilities, true));
    }

    [Fact]
    public void ConserveAllItemsEvenWhenOnlyThreeIconsAreDisplayed()
    {
        const string folder = @"D:\测试目录";
        string[] items = Enumerable.Range(0, 257).Select(i => Path.Combine(folder, $"{i} 文件.jpg")).ToArray();
        Assert.True(Win10FileDragPolicy.SameFolder(folder, items[..256]));
        Assert.False(Win10FileDragPolicy.SameFolder(folder, items));
        Assert.False(Win10FileDragPolicy.SameFolder(folder, []));
        Assert.False(Win10FileDragPolicy.SameFolder(null, items[..1]));
        Assert.False(Win10FileDragPolicy.SameFolder(folder, [items[0], @"D:\测试目录二\2.jpg"]));
        Assert.False(Win10FileDragPolicy.SameFolder(folder, [items[0], folder + @"\file."]));
        Assert.False(Win10FileDragPolicy.SameFolder(folder, [items[0], folder + @"\file "]));
        Assert.True(Win10FileDragPolicy.SameFolder(folder, [@"D:\测试目录\1.jpg", @"D:\测试目录\没扩展名"]));
    }

    [Fact]
    public void RegularLocalFilesKeepTheirIdentityUntilDrop()
    {
        var dir = Directory.CreateTempSubdirectory("drag-local-");
        try
        {
            string file = Path.Combine(dir.FullName, "1.jpg");
            File.WriteAllText(file, "test");
            Assert.True(Win10FileDragPolicy.CanUseFolder(dir.FullName));
            Assert.True(Win10FileDragPolicy.CanUseItem(file));
            Assert.True(Win10FileDragPolicy.NormalSelection([file], dir.FullName));
            string? stamp = FileDragSelectionStamp.Capture([file]);
            Assert.True(FileDragSelectionStamp.IsUnchangedLocalBatch([file], stamp));
            File.Move(file, file + ".old");
            Assert.False(Win10FileDragPolicy.NormalSelection([file], dir.FullName));
            File.WriteAllText(file, "test");
            Assert.False(FileDragSelectionStamp.IsUnchangedLocalBatch([file], stamp));
            Assert.False(Win10FileDragPolicy.NormalSelection([file, file + ".gone"], dir.FullName));
        }
        finally { dir.Delete(true); }
    }

    private static readonly DragIconFrame Red = new([0, 0, 255, 255], 1, 1);
    private static readonly DragIconFrame Green = new([0, 255, 0, 255], 1, 1);
    private static readonly DragIconFrame Blue = new([255, 0, 0, 255], 1, 1);

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void LayersBehindThePressedIconAreVisibleAndNeverClip(double scale)
    {
        var single = DragIconComposer.Compose([Red], scale);
        var pair = DragIconComposer.Compose([Red, Green], scale);
        var three = DragIconComposer.Compose([Red, Green, Blue], scale);
        var max = DragIconComposer.Compose([Red, Green, Blue, Red], scale);
        Assert.True(single.Width < pair.Width && pair.Width < three.Width);
        Assert.True(three.Pixels.AsSpan().SequenceEqual(max.Pixels));
        Assert.Equal(three.Height, three.Width);
        Assert.Equal(three.Pixels.Length, three.Width * three.Height * 4);
        Assert.InRange(three.OffsetX, 0, three.Width - 1);
        Assert.InRange(three.OffsetY, 0, three.Height - 1);
        Assert.Equal(0, three.Pixels[3]);
        Assert.Equal(0, three.Pixels[^1]);
        int Index(double x, double y) => ((int)(y * scale) * three.Width + (int)(x * scale)) * 4;
        Assert.Equal(255, three.Pixels[Index(25, 35) + 2]);
        Assert.True(three.Pixels[Index(30, 17) + 1] > 200);
        Assert.True(three.Pixels[Index(35, 7)] > 200);
    }

    [Theory]
    [InlineData(576, 324, 112, 112, 63)]
    [InlineData(324, 576, 112, 63, 112)]
    [InlineData(1, 8000, 56, 1, 56)]
    [InlineData(128, 128, 56, 56, 56)]
    [InlineData(0, 96, 56, 0, 0)]
    [InlineData(1, 1, 513, 0, 0)]
    public void RenderTargetKeepsDecodedAspectBeforeCompositing(int w, int h, int edge, int width, int height)
        => Assert.Equal((width, height), DragIconComposer.RenderSize(w, h, edge));

    [Fact]
    public void WideImageKeepsItsAspectAndTransparentBorder()
    {
        var wide = new DragIconFrame([1,2,3,255, 90,100,110,255], 2, 1);
        var a = DragIconComposer.Compose([wide], 1);
        int At(int x, int y) => (y * a.Width + x) * 4;
        Assert.Equal(0, a.Pixels[At(31, 8) + 3]);
        Assert.Equal(0, a.Pixels[At(31, 54) + 3]);
        Assert.Equal(1, a.Pixels[At(5, 20)]);
        Assert.Equal(90, a.Pixels[At(56, 20)]);
        Assert.InRange(a.Pixels[At(31, 20)], 40, 52);
        Assert.Equal(0, a.Pixels[At(0, 20) + 3]);
    }

    [Fact]
    public void StraightConversionDoesNotDarkenEdgesOrExposeHiddenRgb()
    {
        byte[] original = [0,0,0,0, 96,48,8,128, 7,25,34,255];
        var straight = new byte[original.Length];
        DragIconComposer.WriteStraight(original, straight);
        Assert.Equal(new byte[] {0,0,0,0,191,96,16,128,7,25,34,255}, straight);
        Assert.Throws<ArgumentException>(() => DragIconComposer.WriteStraight(new byte[12], new byte[4]));
    }

    [Fact]
    public void InvalidFramesUseARealPlaceholderAndUnsupportedInputsRemainBounded()
    {
        Assert.False(default(DragIconFrame).Valid);
        Assert.False(new DragIconFrame(new byte[1], int.MaxValue, int.MaxValue).Valid);
        Assert.Null(DragIconComposer.Compose([], 1).Pixels);
        Assert.Null(DragIconComposer.Compose([Red], double.NaN).Pixels);
        Assert.Null(DragIconComposer.Compose([Red], -1).Pixels);
        var image = DragIconComposer.Compose([default], 1000);
        Assert.Equal(248, image.Width);
        Assert.Contains(image.Pixels, p => p != 0);
        foreach (var kind in Enum.GetValues<FileIconArtwork.Kind>())
        {
            var fallback = DragIconFrame.Fallback(kind);
            Assert.True(fallback.Valid);
            Assert.True(MemoryMarshal.Cast<byte, uint>(fallback.Pixels).IndexOfAnyExcept(0u) >= 0);
        }
    }
}
