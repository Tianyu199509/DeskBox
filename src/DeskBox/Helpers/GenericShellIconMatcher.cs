using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DeskBox.Helpers;

internal static class GenericShellIconMatcher
{
    private const int PixelOffset = 14 + 124;

    public static bool IsUsableReference(byte[]? bitmap) =>
        bitmap is not null && TryReadPixels(bitmap, out _, out var pixels) && HasDetail(pixels);

    /// <summary>Compares proxy artwork against a same-request-size Shell reference.</summary>
    public static bool Matches(byte[] candidate, byte[] reference)
    {
        if (!TryReadPixels(candidate, out int width, out var pixels) ||
            !TryReadPixels(reference, out int referenceWidth, out var referencePixels))
        {
            return false;
        }

        if (width == referenceWidth && pixels.Length == referencePixels.Length)
        {
            return pixels.SequenceEqual(referencePixels) && HasDetail(referencePixels);
        }

        // The Shell can center the same frame on a larger canvas. Strip only
        // fully transparent margins; never resample or discard even faint marks.
        var a = GetBounds(pixels, width);
        var b = GetBounds(referencePixels, referenceWidth);
        if (a.Width <= 0 || a.Width != b.Width || a.Height != b.Height)
        {
            return false;
        }

        for (int y = 0; y < a.Height; y++)
        {
            if (!pixels.Slice(a.Start + y * width, a.Width).SequenceEqual(
                    referencePixels.Slice(b.Start + y * referenceWidth, b.Width)))
            {
                return false;
            }
        }

        return HasDetail(referencePixels);
    }

    private static bool TryReadPixels(ReadOnlySpan<byte> bmp, out int width, out ReadOnlySpan<uint> pixels)
    {
        width = 0;
        pixels = default;
        // Only accept the proxy's top-down, 32-bit BI_BITFIELDS BMP V5 layout.
        if (bmp.Length < PixelOffset || !bmp.StartsWith("BM"u8) ||
            BinaryPrimitives.ReadInt32LittleEndian(bmp[2..]) != bmp.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(bmp[10..]) != PixelOffset ||
            BinaryPrimitives.ReadInt32LittleEndian(bmp[14..]) != 124 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bmp[26..]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bmp[28..]) != 32 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp[30..]) != 3 ||
            BinaryPrimitives.ReadInt32LittleEndian(bmp[34..]) != bmp.Length - PixelOffset ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp[54..]) != 0x00FF0000 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp[58..]) != 0x0000FF00 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp[62..]) != 0x000000FF ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp[66..]) != 0xFF000000)
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32LittleEndian(bmp[18..]);
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bmp[22..]);
        if (width is <= 0 or > 1024 || signedHeight is >= 0 or < -1024 ||
            width * -signedHeight * 4 != bmp.Length - PixelOffset)
        {
            return false;
        }

        pixels = MemoryMarshal.Cast<byte, uint>(bmp[PixelOffset..]);
        return true;
    }

    private static bool HasDetail(ReadOnlySpan<uint> pixels)
    {
        // A blank, uniform or barely visible reference must never suppress an icon.
        // Require distinct opaque colors (e.g. the page and its outline).
        uint firstOpaque = 0;
        foreach (uint pixel in pixels)
        {
            if ((pixel >> 24) != 255)
            {
                continue;
            }

            if (firstOpaque != 0 && pixel != firstOpaque)
            {
                return true;
            }

            firstOpaque = pixel;
        }

        return false;
    }

    private static (int Start, int Width, int Height) GetBounds(ReadOnlySpan<uint> pixels, int width)
    {
        int height = pixels.Length / width;
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * width, width);
            const uint minVisible = 0x01000000; // Alpha is the high byte of BGRA.
            int first = row.IndexOfAnyInRange(minVisible, uint.MaxValue);
            if (first < 0)
            {
                continue;
            }

            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyInRange(minVisible, uint.MaxValue));
            top = Math.Min(top, y);
            bottom = y;
        }

        return (top * width + left, right - left + 1, bottom - top + 1);
    }
}
