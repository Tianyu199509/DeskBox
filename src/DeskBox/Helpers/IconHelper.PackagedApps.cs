using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Helpers;

public static partial class IconHelper
{
    private static AppDisplayInfo? TryGetPackagedDisplayInfo(string appId)
    {
        try
        {
            return AppInfo.GetFromAppUserModelId(appId)?.DisplayInfo;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[IconHelper] Package registration unavailable: {ex.GetType().Name}");
            return null;
        }
    }

    internal static Task<byte[]?> LoadPackagedAppLogoAsync(
        string sourceAppUserModelId, bool fitSearchIcon = false) =>
        ReadPackagedAppLogoAsync(TryGetPackagedDisplayInfo(sourceAppUserModelId), fitSearchIcon);

    private static async Task<byte[]?> ReadPackagedAppLogoAsync(
        AppDisplayInfo? displayInfo, bool fitSearchIcon, int size = 48)
    {
        if (displayInfo is null) return null;
        try
        {
            int width = Math.Clamp(size, 48, 256);
            RandomAccessStreamReference logoRef = displayInfo.GetLogo(new Windows.Foundation.Size(width, width));
            using IRandomAccessStreamWithContentType stream = await logoRef.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 2 * 1024 * 1024)
            {
                return null;
            }

            byte[] buffer = new byte[(int)stream.Size];
            var input = await stream.ReadAsync(buffer.AsBuffer(), (uint)buffer.Length, InputStreamOptions.None);
            if (input.Length != buffer.Length) return null;
            if (!fitSearchIcon) return buffer;

            // AppDisplayInfo can return a 150/300px Start tile with the artwork
            // occupying only its middle third, even when asked for a small logo.
            try
            {
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelWidth is < 48 or > 1024 || decoder.PixelHeight is < 48 or > 1024)
                    return buffer;

                var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                using var bitmap = new IconPngEncoder.IconPixelBuffer(
                    (int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
                return TryFitSearchIcon(bitmap) ?? buffer;
            }
            catch (Exception)
            {
                // A failed optional fit must not replace a usable logo with a placeholder.
                return buffer;
            }
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? TryFitSearchIcon(IconPngEncoder.IconPixelBuffer bitmap)
    {
        if (!IconPngEncoder.TryGetVisibleBounds(bitmap, out int x, out int y, out int width, out int height) ||
            !IconBitmapQuality.IsLikelyPadded(bitmap.Width, bitmap.Height, width, height))
            return null;

        // Only after establishing that the whole logo is padded, discount
        // the faint fringe of the tile's shadow for sizing. Keep the original
        // alpha in the crop and leave room around the artwork on all sides.
        if (IconPngEncoder.TryGetVisibleBounds(bitmap, out var ax, out var ay, out var aw, out var ah,
                minimumAlpha: 24) && aw >= width * .65 && ah >= height * .65)
        {
            (x, y, width, height) = (ax, ay, aw, ah);
        }
        int size = Math.Max(width, height);
        int side = Math.Min(size + 2 * Math.Max(1, size / 18), Math.Min(bitmap.Width, bitmap.Height));
        if (side < size) return null;
        int left = Math.Clamp(x - (side - width) / 2, 0, bitmap.Width - side);
        int top = Math.Clamp(y - (side - height) / 2, 0, bitmap.Height - side);
        return IconPngEncoder.EncodeRegionAsPng(bitmap, left, top, side, side);
    }
}
