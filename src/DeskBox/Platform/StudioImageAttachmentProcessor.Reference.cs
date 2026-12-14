using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics.Imaging;

namespace DeskBox.Platform;

public static partial class StudioImageAttachmentProcessor
{
    internal static async Task<WidgetReferenceProfile> AnalyzeReferenceAsync(string base64, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > (StudioReferenceImageAttachment.MaxEncodedBytes+2)/3*4)
            throw new ArgumentException("Expected an encoded image of at most 800 KiB.");
        byte[] bytes = Convert.FromBase64String(base64);
        if (bytes.Length > StudioReferenceImageAttachment.MaxEncodedBytes) throw new ArgumentException("Reference image too large.");
        return await AnalyzePixelsAsync(bytes,ct);
    }

    internal static async Task<WidgetReferenceProfile> AnalyzePixelsAsync(byte[] bytes,CancellationToken ct)
    {
        if (!TryDetectBuiltInDecoderId(bytes,out var codec)) throw new ArgumentException("Unsupported reference image.");
        using var memory = new MemoryStream(bytes,writable:false);
        using var stream = memory.AsRandomAccessStream();
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(codec,stream).AsTask(ct).ConfigureAwait(false);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            (long)decoder.PixelWidth * decoder.PixelHeight > MaxDecodedPixels)
            throw new ArgumentException("Reference image exceeds the decoder limits.");
        var transform = new BitmapTransform
        {
            ScaledWidth = WidgetReferenceProfile.Side,
            ScaledHeight = WidgetReferenceProfile.Side,
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(ct).ConfigureAwait(false);
        return new WidgetReferenceProfile((int)decoder.OrientedPixelWidth,(int)decoder.OrientedPixelHeight,pixels.DetachPixelData());
    }
}
