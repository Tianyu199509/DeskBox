using System.Numerics;
using DeskBox.Contracts;

namespace DeskBox.Services;

/// <summary>Small CPU swatch. No capture session or GPU device in Settings.</summary>
internal sealed class LiquidGlassPreview
{
    internal const int Width = 144;
    internal const int Height = 88;
    private const int Inset = 12; // 6-DIP gallery margin at 2x
    private const int Columns = Width + 2 * Inset;
    private const int Rows = Height + 2 * Inset;
    private readonly Vector4[] _source = new Vector4[Columns * Rows];
    private readonly Vector4[] _horizontal = new Vector4[Columns * Rows];
    private readonly byte[] _pixels = new byte[Width * Height * 4];
    private double _lastBlur = -1;

    internal LiquidGlassPreview(ReadOnlySpan<byte> image, int width, int height)
    {
        if (width < 1 || height < 1 || image.Length != checked(width * height * 4))
            throw new ArgumentException("Inconsistent wallpaper sample.");

        double scale = Math.Min((double)width / Columns, (double)height / Rows);
        for (int y = 0; y < Rows; y++)
        for (int x = 0; x < Columns; x++)
        {
            float sx = (float)Math.Clamp((width - 1) / 2d + (x + 0.5 - Columns / 2d) * scale, 0, width - 1);
            float sy = (float)Math.Clamp((height - 1) / 2d + (y + 0.5 - Rows / 2d) * scale, 0, height - 1);
            int x0 = (int)sx, y0 = (int)sy;
            int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
            var top = Vector4.Lerp(Read(image, y0 * width + x0), Read(image, y0 * width + x1), sx - x0);
            var bottom = Vector4.Lerp(Read(image, y1 * width + x0), Read(image, y1 * width + x1), sx - x0);
            _source[y * Columns + x] = Vector4.Lerp(top, bottom, sy - y0);
        }

        static Vector4 Read(ReadOnlySpan<byte> bytes, int pixel)
        {
            int i = 4 * pixel;
            return new(bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]);
        }
    }

    // Only the small inset area is displayed. A 3-sigma margin covers the
    // entire kernel, so the swatch never samples outside its wallpaper.
    internal bool TryRender(double value, out byte[] pixels)
    {
        pixels = _pixels;
        double blur = WidgetMaterialKinds.GlassBlur(value);
        if (blur == _lastBlur) return false;
        _lastBlur = blur;
        double sigma = blur * (Inset / 3d);
        int radius = (int)Math.Ceiling(3 * sigma);
        Span<float> weights = stackalloc float[Inset + 1];
        weights[0] = 1;
        float sum = 1;
        for (int i = 1; i <= radius; i++)
        {
            weights[i] = (float)Math.Exp(-0.5 * i * i / (sigma * sigma));
            sum += 2 * weights[i];
        }
        for (int i = 0; i <= radius; i++) weights[i] /= sum;

        if (radius > 0)
        {
            for (int y = 0; y < Rows; y++)
            for (int x = Inset; x < Columns - Inset; x++)
            {
                int p = y * Columns + x;
                _horizontal[p] = Filter(_source, p, 1, weights[..(radius + 1)]);
            }
        }
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int sx = Bend(x, Width, out float dx);
            int sy = Bend(y, Height, out float dy);
            int p = sy * Columns + sx;
            Vector4 color = _source[p];
            if (radius > 0)
            {
                Vector4 soft = Filter(_horizontal, p, Columns, weights[..(radius + 1)]);
                color = Vector4.Lerp(soft, color, 0.48f * Math.Max(dx, dy));
            }
            int output = 4 * (y * Width + x);
            for (int c = 0; c < 4; c++)
                pixels[output + c] = (byte)MathF.Round(color[c]);
        }
        return true;
    }

    private static Vector4 Filter(Vector4[] input, int p, int stride, ReadOnlySpan<float> weights)
    {
        Vector4 result = input[p] * weights[0];
        for (int i = 1; i < weights.Length; i++)
            result += (input[p - i * stride] + input[p + i * stride]) * weights[i];
        return result;
    }

    private static int Bend(int x, int size, out float edge)
    {
        float offset = x + 0.5f - size / 2f;
        edge = Math.Max(0, 1 - (size / 2f - Math.Abs(offset)) / Inset);
        return Inset + (int)(x + 0.5f - MathF.CopySign(14 * edge * edge, offset));
    }
}
