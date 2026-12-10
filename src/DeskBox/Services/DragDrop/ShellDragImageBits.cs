using System.Buffers.Binary;

namespace DeskBox.Services.DragDrop;

/// <summary>
/// A drag image exactly as the drag source rendered it, normalized to top-down,
/// premultiplied BGRA8 rows ready for <c>SoftwareBitmap</c>.
/// </summary>
internal readonly record struct ShellDragImage(
    byte[] Pixels,
    int Width,
    int Height,
    int OffsetX,
    int OffsetY);

/// <summary>
/// Parser for the Shell <c>"DragImageBits"</c> data format, which the drag-image
/// manager (<c>IDragSourceHelper</c>, used by Explorer, browsers and most Shell
/// drag sources) stores in the data object. It is the same image
/// <c>IDropTargetHelper</c> displays, so reading it reproduces the source's own
/// visual (thumbnails, multi-item stack, cursor offset) without touching the
/// dragged files. Layout: <c>SHDRAGIMAGE { SIZE; POINT ptOffset; bitmap-handle
/// slot; COLORREF }</c> followed by <c>width * height</c> 32bpp bottom-up rows.
/// The handle slot is serialized as 4 bytes even by 64-bit sources (24-byte
/// header); a 32-byte header is accepted for pointer-sized serializers.
/// </summary>
internal static class ShellDragImageBits
{
    internal const string FormatId = "DragImageBits";
    internal const int MaxDimension = 1024;
    internal const int MaxPayloadBytes = 32 + (MaxDimension * MaxDimension * 4);

    private const int CompactHeaderBytes = 24;
    private const int PointerSizedHeaderBytes = 32;

    internal static bool TryParse(ReadOnlySpan<byte> payload, out ShellDragImage image)
    {
        image = default;
        if (payload.Length < CompactHeaderBytes || payload.Length > MaxPayloadBytes)
        {
            return false;
        }

        int width = BinaryPrimitives.ReadInt32LittleEndian(payload);
        int height = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
        {
            return false;
        }

        int stride = width * 4;
        int pixelBytes = stride * height;
        int headerBytes = payload.Length - pixelBytes;
        if (headerBytes is not (CompactHeaderBytes or PointerSizedHeaderBytes))
        {
            return false;
        }

        int offsetX = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(payload[8..]), 0, width);
        int offsetY = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(payload[12..]), 0, height);

        // DIB rows are stored bottom-up; SoftwareBitmap expects top-down.
        ReadOnlySpan<byte> source = payload[headerBytes..];
        byte[] pixels = new byte[pixelBytes];
        for (int y = 0; y < height; y++)
        {
            source.Slice((height - 1 - y) * stride, stride)
                .CopyTo(pixels.AsSpan(y * stride, stride));
        }

        bool anyVisible = false;
        bool straightAlpha = false;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            anyVisible |= a != 0;
            straightAlpha |= pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a;
        }

        // Color-key-only images (no alpha) cannot be shown faithfully; let the
        // caller fall back to the default visual instead of guessing.
        if (!anyVisible)
        {
            return false;
        }

        if (straightAlpha)
        {
            Premultiply(pixels);
        }

        image = new ShellDragImage(pixels, width, height, offsetX, offsetY);
        return true;
    }

    private static void Premultiply(Span<byte> bgra)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            bgra[i] = (byte)((bgra[i] * a + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
        }
    }
}
