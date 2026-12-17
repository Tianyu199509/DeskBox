using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Platform;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace DeskBox.Services;

/// <summary>A small, in-memory sample shared by every material on the settings page.</summary>
internal static class WallpaperSample
{
    internal readonly record struct Stamp(string Path, long Length, long Modified, Win32Helper.RECT Monitor, Win32Helper.RECT? Span);
    internal readonly record struct Result(SoftwareBitmap? Bitmap, Color? Color, Stamp? Source,
        byte[]? AcrylicPixels = null, bool NeedsFallback = false);

    internal static bool UseBuiltIn(string? preference, bool needsFallback) =>
        MicaSourceKinds.Normalize(preference) switch
        {
            MicaSourceKinds.System => false,
            MicaSourceKinds.BuiltIn => true,
            _ => needsFallback
        };

    internal static string BuiltInPath(bool dark) => Path.Combine(AppContext.BaseDirectory,
        "Assets", "Materials", dark ? "Wallpaper-dark.png" : "Wallpaper-light.png");

    internal static bool IsWallpaperChange(uint message, nuint wParam) =>
        message is 0x031A or 0x0015 or 0x007E || // theme, system colors, display
        (message == 0x001A && wParam is 0 or 0x0014 or 0x0043); // settings, wallpaper, high contrast

    // Only classify a nearly uniform black image. Even a few bright highlights
    // or a saturated channel are evidence that a night scene has real detail.
    internal static bool IsBlank(ReadOnlySpan<byte> bgra)
    {
        long sum = 0, squares = 0;
        int count = bgra.Length / 4;
        if (count == 0) return true;
        for (int i = 0; i < count * 4; i += 4)
        {
            int peak = Math.Max(bgra[i], Math.Max(bgra[i + 1], bgra[i + 2]));
            if (peak > 32) return false;
            sum += peak;
            squares += peak * peak;
        }
        double mean = (double)sum / count;
        return mean <= 12 && (double)squares / count - mean * mean <= 9;
    }

    // Invoked on a worker. No wallpaper file or path is written into DeskBox settings.
    internal static async Task<Result> LoadAsync(Win32Helper.RECT monitor, Stamp? cached, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wallpaper = DesktopWallpaperReadOps.ForMonitor(monitor);
        token.ThrowIfCancellationRequested();
        return await ReadAsync(wallpaper, monitor, cached, token).ConfigureAwait(false);
    }

    internal static async Task<Result> ReadAsync(DesktopWallpaperReadOps.Wallpaper wallpaper,
        Win32Helper.RECT monitor, Stamp? cached, CancellationToken token, bool classifyOnly = false,
        bool micaTexture = false)
    {
        token.ThrowIfCancellationRequested();
        bool usableSolid = wallpaper.FileName == string.Empty &&
            wallpaper.Background is { } color && Math.Max(color.R, Math.Max(color.G, color.B)) > 12;
        var fallback = new Result(null, wallpaper.Background, null, NeedsFallback: !usableSolid);
        try
        {
            string? path = wallpaper.FileName;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(path)) return fallback;
            var file = new FileInfo(path);
            if (file.Length is <= 0 or > 64 * 1024 * 1024) return fallback;
            var stamp = new Stamp(path, file.Length, file.LastWriteTimeUtc.Ticks, monitor, wallpaper.Span);
            if (cached == stamp) return new(null, wallpaper.Background, stamp);

            using var input = DesktopWallpaperReadOps.TryOpenSharedReadStream(path);
            if (input is null) return fallback;
            using var stream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
                (ulong)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) return fallback;

            var (w, h) = WicBuiltInThumbnailDecoder.ComputeScaledDimensions(
                decoder.PixelWidth, decoder.PixelHeight, micaTexture ? 192 : wallpaper.Span is null ? 576 : 1536);
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Fant
            };
            if (wallpaper.Span is { } desktop)
                transform.Bounds = SpanBounds(monitor, desktop, w, h);

            var image = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            try
            {
                var pixels = new byte[checked(image.PixelWidth * image.PixelHeight * 4)];
                image.CopyToBuffer(pixels.AsBuffer());
                bool blank = IsBlank(pixels);
                if (!classifyOnly) AcrylicPreview.Soften(pixels, image.PixelWidth, image.PixelHeight, token, micaTexture);
                return new(image, wallpaper.Background, stamp, classifyOnly ? null : pixels, blank);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // A slideshow can replace the file between lookup and decode.
            return fallback;
        }
    }

    internal static BitmapBounds SpanBounds(Win32Helper.RECT monitor, Win32Helper.RECT desktop, int width, int height)
    {
        // Windows spans a centered, aspect-filled image over the virtual desktop.
        // The WIC crop is in the coordinates of the scaled image.
        double spanWidth = Math.Max(1, (double)desktop.Right - desktop.Left);
        double spanHeight = Math.Max(1, (double)desktop.Bottom - desktop.Top);
        double scale = Math.Min(width / spanWidth, height / spanHeight);
        int X(int edge) => (int)Math.Round(width / 2d + (edge - (double)desktop.Left - spanWidth / 2) * scale);
        int Y(int edge) => (int)Math.Round(height / 2d + (edge - (double)desktop.Top - spanHeight / 2) * scale);
        int left = Math.Clamp(X(monitor.Left), 0, width - 1);
        int top = Math.Clamp(Y(monitor.Top), 0, height - 1);
        return new BitmapBounds
        {
            X = (uint)left, Y = (uint)top,
            Width = (uint)(Math.Clamp(X(monitor.Right), left + 1, width) - left),
            Height = (uint)(Math.Clamp(Y(monitor.Bottom), top + 1, height) - top)
        };
    }
}
