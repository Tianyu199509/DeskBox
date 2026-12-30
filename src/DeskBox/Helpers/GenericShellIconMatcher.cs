using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DeskBox.Helpers;

internal static class GenericShellIconMatcher
{
    private const int PixelOffset = 14 + 124;

    internal enum FrameKind { Unverified, Generic, NearGeneric, Artwork }

    // A 96/256px request can return a native 48/32/24px frame instead.
    // Keep the set of cached references bounded even for a cropped BMP.
    internal static int ReferenceSize(byte[] frame, int requested) =>
        TryReadPixels(frame, out int width, out var pixels) && pixels.Length == width * width &&
        width is 24 or 32 or 48 or 64 or 96 or 128 or 256 or 512 ? width : requested;

    public static bool IsUsableReference(byte[]? bitmap) =>
        bitmap is not null && TryReadPixels(bitmap, out _, out var pixels) && HasDetail(pixels);

    /// <summary>Only exact matches can suppress an ordinary executable icon.</summary>
    public static bool Matches(byte[] candidate, byte[] reference)
        => Compare(candidate, reference, packaged: false) == FrameKind.Generic;

    internal static FrameKind Compare(byte[]? candidate, byte[]? reference, bool packaged)
    {
        if (!TryReadPixels(candidate, out int width, out var pixels) ||
            !TryReadPixels(reference, out int referenceWidth, out var referencePixels) ||
            !HasDetail(referencePixels))
            return FrameKind.Unverified;

        if (width == referenceWidth && pixels.Length == referencePixels.Length)
        {
            if (pixels.SequenceEqual(referencePixels)) return FrameKind.Generic;
            if (packaged && HasOnlyRoundingDifferences(pixels, referencePixels))
                return FrameKind.NearGeneric;
            return FrameKind.Artwork;
        }

        // The Shell can center the same frame on a larger canvas. Strip only
        // fully transparent margins; never resample or discard even faint marks.
        var a = GetBounds(pixels, width);
        var b = GetBounds(referencePixels, referenceWidth);
        if (a.Width <= 0 || a.Width != b.Width || a.Height != b.Height)
        {
            return FrameKind.Unverified;
        }

        for (int y = 0; y < a.Height; y++)
        {
            if (!pixels.Slice(a.Start + y * width, a.Width).SequenceEqual(
                    referencePixels.Slice(b.Start + y * referenceWidth, b.Width)))
            {
                return FrameKind.Unverified;
            }
        }

        return FrameKind.Generic;
    }

    // Shell can round RGB differently when painting an old Applications
    // shortcut. Treat this only as a reason to consult its registered logo.
    // Never use it as proof to discard artwork or filter non-package links.
    private static bool HasOnlyRoundingDifferences(ReadOnlySpan<uint> pixels, ReadOnlySpan<uint> reference)
    {
        int visible = 0;
        int changed = 0;
        for (int i = 0; i < pixels.Length; i++)
        {
            uint a = pixels[i], b = reference[i];
            if (a >> 24 != b >> 24) return false;
            if ((a >> 24) == 0) continue;
            visible++;
            if (a == b) continue;
            if (Math.Abs((byte)a - (byte)b) > 2 ||
                Math.Abs((byte)(a >> 8) - (byte)(b >> 8)) > 2 ||
                Math.Abs((byte)(a >> 16) - (byte)(b >> 16)) > 2)
                return false;
            changed++;
        }
        // At most one percent of the visible pixels. An all-over tint or
        // differently colored emblem remains distinct, however light.
        return visible > 0 && changed * 100 <= visible;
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
