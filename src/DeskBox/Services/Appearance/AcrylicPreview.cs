using System.Buffers;

namespace DeskBox.Services;

/// <summary>Scale the wallpaper detail to the small material swatch, in premultiplied BGRA.</summary>
internal static class AcrylicPreview
{
    // A normal Windows acrylic kernel covers most of a 56-DIP thumbnail.
    // Two separable box passes give a soft edge of about 2 DIPs at preview size.
    internal static void Soften(byte[] pixels, int width, int height, CancellationToken token, bool micaTexture = false)
    {
        token.ThrowIfCancellationRequested();
        if (width < 1 || height < 1 || pixels.Length != checked(width * height * 4))
            throw new ArgumentException("Invalid wallpaper dimensions.", nameof(pixels));

        int radius = Math.Max(1, (int)Math.Round((micaTexture ? 7.0 : 2.4) * Math.Min(width / 80d, height / 56d)));
        byte[] scratch = ArrayPool<byte>.Shared.Rent(pixels.Length);
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                BlurRowsAndTranspose(pixels, scratch, width, height, radius, token);
                BlurRowsAndTranspose(scratch, pixels, height, width, radius, token);
            }
            if (micaTexture)
            {
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int gray = (pixels[i] + 6 * pixels[i + 1] + 3 * pixels[i + 2]) / 10;
                    for (int c = i; c < i + 3; c++)
                        pixels[c] = (byte)((pixels[c] * 3 + gray) / 4);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
        }
    }

    private static void BlurRowsAndTranspose(byte[] input, byte[] output, int width, int height,
        int radius, CancellationToken token)
    {
        int diameter = 2 * radius + 1;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int channel = 0; channel < 4; channel++)
            {
                int row = y * width * 4 + channel;
                int sum = input[row] * (radius + 1);
                for (int i = 1; i <= radius; i++)
                    sum += input[row + 4 * Math.Min(i, width - 1)];
                for (int x = 0; x < width; x++)
                {
                    output[(x * height + y) * 4 + channel] = (byte)((sum + radius) / diameter);
                    sum += input[row + 4 * Math.Min(x + radius + 1, width - 1)]
                         - input[row + 4 * Math.Max(x - radius, 0)];
                }
            }
        }
    }

    // Both brushes use centered UniformToFill. Match the outer image's scale
    // so the blurred region shows exactly the wallpaper behind the inset.
    internal static double InsetZoom(double width, double height, double inset, int imageWidth, int imageHeight)
    {
        if (width <= 0 || height <= 0 || imageWidth <= 0 || imageHeight <= 0) return 1;
        double outer = Math.Max((width + 2 * inset) / imageWidth, (height + 2 * inset) / imageHeight);
        return outer / Math.Max(width / imageWidth, height / imageHeight);
    }
}
