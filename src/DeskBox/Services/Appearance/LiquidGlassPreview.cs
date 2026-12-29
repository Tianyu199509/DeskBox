namespace DeskBox.Services;

/// <summary>
/// The settings process only needs a small swatch. Use the gallery's existing
/// wallpaper and blur samples, without creating another GPU or capture session.
/// </summary>
internal static class LiquidGlassPreview
{
    internal const int Width = 144;
    internal const int Height = 88;
    private const int Inset = 12; // 6-DIP gallery margin at 2x

    internal static byte[] Create(ReadOnlySpan<byte> original, ReadOnlySpan<byte> soft, int width, int height)
    {
        if (width < 1 || height < 1 || original.Length != checked(width * height * 4) || soft.Length != original.Length)
            throw new ArgumentException("Inconsistent wallpaper sample.");

        var pixels = new byte[Width * Height * 4];
        double scale = Math.Min((double)width / (Width + 2 * Inset), (double)height / (Height + 2 * Inset));
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            // An inward bend over the outer six DIPs. At gallery scale,
            // separable axes round the corners without a full shader pass.
            double px = x + 0.5 - Width / 2d;
            double py = y + 0.5 - Height / 2d;
            double dx = Math.Max(0, 1 - (Width / 2d - Math.Abs(px)) / Inset);
            double dy = Math.Max(0, 1 - (Height / 2d - Math.Abs(py)) / Inset);
            double edge = Math.Max(dx, dy);
            int sx = Math.Clamp((int)(width / 2d + (px - Math.CopySign(dx * dx * 14, px)) * scale), 0, width - 1);
            int sy = Math.Clamp((int)(height / 2d + (py - Math.CopySign(dy * dy * 14, py)) * scale), 0, height - 1);
            int source = 4 * (sy * width + sx);
            int output = 4 * (y * Width + x);
            double sharp = 0.48 * edge;
            for (int c = 0; c < 4; c++)
                pixels[output + c] = (byte)Math.Round(original[source + c] * sharp + soft[source + c] * (1 - sharp));
        }
        return pixels;
    }
}
