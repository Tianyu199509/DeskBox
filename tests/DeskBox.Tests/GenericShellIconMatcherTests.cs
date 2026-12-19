using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DeskBox.Helpers;

namespace DeskBox.Tests;

public sealed class GenericShellIconMatcherTests
{
    private const int PixelOffset = 138;

    [Theory]
    [InlineData(48, 34, 44)]
    [InlineData(96, 64, 84)]
    public void Matches_RequiresExactArtworkNotJustASimilarPage(int size, int width, int height)
    {
        var reference = Page(size, width, height);
        var candidate = Page(size, width, height);
        candidate[38] = 1; // Resolution metadata does not change the pixels.
        Assert.True(GenericShellIconMatcher.Matches(candidate, reference));

        int center = (size / 2) * size + size / 2;
        Pixels(candidate)[center] ^= 1;
        Assert.False(GenericShellIconMatcher.Matches(candidate, reference));
        Pixels(candidate)[center] = 0xFEFAFAFA;
        Assert.False(GenericShellIconMatcher.Matches(candidate, reference));
    }

    [Fact]
    public void Matches_AllowsOnlyTransparentPaddingAroundTheSameFrame()
    {
        var reference = Page(48, 34, 44);
        var padded = Page(256, 34, 44);
        Assert.True(GenericShellIconMatcher.Matches(padded, reference));
        Assert.True(GenericShellIconMatcher.Matches(reference, padded));
        Assert.False(GenericShellIconMatcher.Matches(Page(96, 64, 84), reference));

        Pixels(padded)[128 * 256 + 128] = 0xFF1278DC;
        Assert.False(GenericShellIconMatcher.Matches(padded, reference));
        Pixels(padded)[128 * 256 + 128] = 0xFFFAFAFA;
        Pixels(padded)[0] = 0x01000000;
        Assert.False(GenericShellIconMatcher.Matches(padded, reference));
    }

    [Fact]
    public void Matches_RejectsIdenticalBlankOrInvisibleReferences()
    {
        var bmp = Bitmap(48);
        Assert.False(GenericShellIconMatcher.IsUsableReference(null));
        Assert.False(GenericShellIconMatcher.IsUsableReference(bmp));
        Assert.True(GenericShellIconMatcher.IsUsableReference(Page(48, 34, 44)));
        Assert.False(GenericShellIconMatcher.Matches(bmp, bmp));
        Pixels(bmp)[0] = 0x00FFFFFF;
        Assert.False(GenericShellIconMatcher.Matches(bmp, bmp));
        Pixels(bmp).Fill(0xFFFFFFFF);
        Assert.False(GenericShellIconMatcher.Matches(bmp, bmp));
        Pixels(bmp)[0] = 0;
        Assert.False(GenericShellIconMatcher.Matches(bmp, bmp));
        Assert.False(GenericShellIconMatcher.Matches(Bitmap(96), Bitmap(48)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 138)]
    [InlineData(10, 54)]
    [InlineData(14, 40)]
    [InlineData(18, int.MaxValue)]
    [InlineData(22, int.MinValue)]
    [InlineData(22, 48)]
    [InlineData(28, 24)]
    [InlineData(30, 0)]
    [InlineData(34, 4)]
    [InlineData(66, 0)]
    public void Matches_RejectsMalformedHeadersEvenWhenIdentical(int offset, int value)
    {
        var bmp = Page(48, 34, 44);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(offset), value);
        Assert.False(GenericShellIconMatcher.Matches(bmp, bmp));
    }

    [Fact]
    public void Matches_RejectsMissingOrTruncatedInput()
    {
        var reference = Page(48, 34, 44);
        Assert.False(GenericShellIconMatcher.Matches(null!, reference));
        Assert.False(GenericShellIconMatcher.Matches(reference, []));
        Assert.False(GenericShellIconMatcher.Matches(reference[..137], reference));
        Assert.False(GenericShellIconMatcher.Matches(reference, reference[..^1]));
    }

    internal static byte[] Page(int size, int width, int height)
    {
        var bmp = Bitmap(size);
        var pixels = Pixels(bmp);
        int start = (size - height) / 2 * size + (size - width) / 2;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(start + y * size, width);
            row.Fill(0xFF797774);
            if (y > 0 && y < height - 1)
            {
                row[1..^1].Fill(0xFFFAFAFA);
            }
        }

        return bmp;
    }

    private static Span<uint> Pixels(byte[] bmp) => MemoryMarshal.Cast<byte, uint>(bmp.AsSpan(PixelOffset));

    private static byte[] Bitmap(int size)
    {
        var bmp = new byte[PixelOffset + size * size * 4];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), PixelOffset);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 124);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), size);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), -size);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(30), 3);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), bmp.Length - PixelOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(54), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(58), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(62), 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(66), 0xFF000000);
        return bmp;
    }
}
