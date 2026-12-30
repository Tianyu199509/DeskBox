using DeskBox.Helpers;

namespace DeskBox.Services.DragDrop;

// Pixels are top-down premultiplied BGRA, the same convention as a XAML
// render target and the ShellDragImageBits reader. No paths or names are drawn.
internal readonly record struct DragIconFrame(byte[] Pixels, int Width, int Height)
{
    internal bool Valid => Width is > 0 and <= 512 && Height is > 0 and <= 512 &&
        Pixels?.Length == Width * Height * 4;

    internal static DragIconFrame Fallback(FileIconArtwork.Kind kind)
    {
        string name = kind switch
        {
            FileIconArtwork.Kind.Folder => "folder",
            FileIconArtwork.Kind.Application => "application",
            FileIconArtwork.Kind.Picture => "picture",
            _ => "document"
        };
        using var stream = typeof(FileIconArtwork).Assembly.GetManifestResourceStream(
            $"DeskBox.FilePlaceholders.{name}.bgra.gz");
        return new(FileIconArtwork.ReadPixels(stream), FileIconArtwork.Size, FileIconArtwork.Size);
    }
}

internal static class DragIconComposer
{
    internal const int MaxLayers = 3;
    internal const int IconDip = 56;

    // RenderTargetBitmap stretches its input to the requested rectangle,
    // even for a XAML Image with Stretch=Uniform. Scale the long side only.
    internal static (int Width, int Height) RenderSize(int width, int height, int edge)
    {
        if (width <= 0 || height <= 0 || edge is < 1 or > 512) return default;
        double ratio = (double)edge / Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * ratio)), Math.Max(1, (int)Math.Round(height * ratio)));
    }

    // Index 0 is the item under the pointer. Layering never changes the
    // payload order, the actual item count, or selection validation.
    internal static ShellDragImage Compose(IReadOnlyList<DragIconFrame> frames, double scale)
    {
        if (frames.Count == 0 || !double.IsFinite(scale) || scale <= 0) return default;
        scale = Math.Clamp(scale, 1, 4);
        int Px(int dip) => (int)Math.Round(dip * scale);
        int count = Math.Min(MaxLayers, frames.Count);
        int side = Px(IconDip);
        int stride = Px(10);
        int margin = Px(3);
        int size = side + stride * (count - 1) + 2 * margin;
        byte[] output = new byte[size * size * 4];
        for (int layer = count - 1; layer >= 0; layer--)
        {
            var frame = frames[layer];
            if (!frame.Valid) frame = DragIconFrame.Fallback(FileIconArtwork.Kind.Document);
            int x = margin + layer * stride;
            int y = margin + (count - 1 - layer) * stride;
            Draw(output, size, frame, x, y, side, layer == 0 ? 255 : 224, Px(1));
        }
        return new(output, size, size, margin + side / 2, size - margin - Px(4));
    }

    private static void Draw(byte[] target, int size, DragIconFrame frame,
        int left, int top, int edge, int opacity, int shadow)
    {
        var (width, height) = RenderSize(frame.Width, frame.Height, edge);
        left += (edge - width) / 2;
        top += (edge - height) / 2;
        var source = frame.Pixels;
        // A small silhouette offsets the sheets without placing them on a
        // rectangular card. Preserve clear areas, including transparent corners.
        for (int y = 0; y < height; y++)
        {
            int ty = (top + y + shadow) * size + left + shadow;
            int sy = y * frame.Height / height * frame.Width;
            for (int x = 0; x < width; x++)
            {
                int a = source[(sy + x * frame.Width / width) * 4 + 3] * 42 / 255;
                if (a > 0) Over(target, (ty + x) * 4, 0, 0, 0, a);
            }
        }

        for (int y = 0; y < height; y++)
        {
            var (y0, y1, by) = Axis(y, height, frame.Height);
            int dest = ((top + y) * size + left) * 4;
            for (int x = 0; x < width; x++, dest += 4)
            {
                var (x0, x1, bx) = Axis(x, width, frame.Width);
                int i = (y0 * frame.Width + x0) * 4;
                int j = (y1 * frame.Width + x0) * 4;
                int step = (x1 - x0) * 4;
                int Channel(int c)
                {
                    int upper = source[i + c] * (256 - bx) + source[i + step + c] * bx;
                    int lower = source[j + c] * (256 - bx) + source[j + step + c] * bx;
                    int sample = (upper * (256 - by) + lower * by + 32768) >> 16;
                    return (sample * opacity + 127) / 255;
                }
                int alpha = Channel(3);
                if (alpha != 0)
                    Over(target, dest, Channel(0), Channel(1), Channel(2), alpha);
            }
        }
    }

    private static (int First, int Second, int Blend) Axis(int offset, int length, int extent)
    {
        int pos = Math.Clamp((2 * offset + 1) * 128 * extent / length - 128, 0, (extent - 1) * 256);
        return (pos >> 8, Math.Min(extent - 1, (pos >> 8) + 1), pos & 255);
    }

    private static void Over(byte[] destination, int offset, int b, int g, int r, int a)
    {
        int inverse = 255 - a;
        byte Blend(int value, int index) =>
            (byte)(Math.Min(value, a) + (destination[index] * inverse + 127) / 255);
        destination[offset] = Blend(b, offset);
        destination[offset + 1] = Blend(g, offset + 1);
        destination[offset + 2] = Blend(r, offset + 2);
        destination[offset + 3] = Blend(a, offset + 3);
    }

    // IDragSourceHelper multiplies RGB by alpha. Do this conversion only at
    // the GDI boundary, never for the premultiplied WinUI preview.
    internal static void WriteStraight(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.Length % 4 != 0 || source.Length != destination.Length) throw new ArgumentException();
        for (int i = 0; i < source.Length; i += 4)
        {
            int alpha = source[i + 3];
            destination[i + 3] = (byte)alpha;
            for (int c = 0; c < 3; c++)
                destination[i + c] = alpha == 0 ? (byte)0 :
                    (byte)Math.Min(255, (source[i + c] * 255 + alpha / 2) / alpha);
        }
    }
}
