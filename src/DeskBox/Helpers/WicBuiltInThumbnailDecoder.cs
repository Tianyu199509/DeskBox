using System.Collections.Concurrent;

namespace DeskBox.Helpers;

/// <summary>
/// In-process last-resort thumbnail decode for the formats every Windows
/// install can read with a built-in WIC decoder (png/jpg/jpeg/tiff/tif/bmp).
/// Used when the native media provider or isolated Shell proxy cannot return
/// a preview, or when the native provider must not see the file.
/// <see cref="DecodeAsync"/> always creates the decoder through
/// <c>BitmapDecoder.CreateAsync(decoderId, stream)</c> with one of the
/// built-in decoder identifiers, which per the Windows documentation
/// "explicitly selects the bitmap decoder to be used and bypasses any
/// automatic codec arbitration" — no third-party WIC codec is ever loaded
/// into the DeskBox process by this fallback.
/// </summary>
internal static class WicBuiltInThumbnailDecoder
{
    private const long FailureRetryDelayMilliseconds = 30_000;
    private const int MaximumFailureEntries = 256;
    // Bound the transient decode allocation. The in-host XAML media path has
    // no such cap, so this stays at the same order of magnitude: 64 MP is an
    // 8000x8000 photo and costs ~256 MB of BGRA while scaling down.
    private const ulong MaximumSourcePixels = 64_000_000;
    // Absurd image files (embedded payloads in a renamed container) are not
    // worth streaming at all.
    private const long MaximumFileBytes = 512L * 1024 * 1024;

    internal enum DecodeStatus { Success, Unsupported, Restricted, Transient }
    internal readonly record struct DecodeResult(DecodeStatus Status, byte[]? Bytes = null, long RetryAt = 0);

    private readonly record struct Failure(FileThumbnailStamp Stamp, long RetryAt);
    private static readonly ConcurrentDictionary<string, Failure> s_recentFailures =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the file extension matches a container format that a
    /// built-in WIC decoder can read. This whitelist is deliberately narrow:
    /// anything not on it keeps going through the proxy (or falls back to the
    /// icon path) rather than risking a third-party codec in-process.
    /// </summary>
    internal static bool TryGetBuiltInDecoderId(string path, out Guid decoderId)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        decoderId = extension switch
        {
            ".png" => Windows.Graphics.Imaging.BitmapDecoder.PngDecoderId,
            ".jpg" or ".jpeg" => Windows.Graphics.Imaging.BitmapDecoder.JpegDecoderId,
            ".tiff" or ".tif" => Windows.Graphics.Imaging.BitmapDecoder.TiffDecoderId,
            ".bmp" => Windows.Graphics.Imaging.BitmapDecoder.BmpDecoderId,
            _ => Guid.Empty,
        };
        return decoderId != Guid.Empty;
    }

    /// <summary>
    /// Only failed attempts to decode a known version enter cooldown. A hit
    /// carries the original deadline, not a new 30 seconds on every lookup.
    /// </summary>
    internal static async Task<DecodeResult> DecodeAsync(string path, int requestedSize)
    {
        if (!TryGetBuiltInDecoderId(path, out Guid decoderId))
            return new(DecodeStatus.Unsupported);

        string normalizedPath = NormalizePath(path);
        FileThumbnailStamp stamp = default;
        bool attempted = false, success = false;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new(DecodeStatus.Transient);
            if (IsRestricted(file.Length, (uint)file.Attributes)) return new(DecodeStatus.Restricted);

            // Match the backing file opened by ClipboardStorageFileOps. A logical
            // path can be redirected to a different physical entry in a package.
            string physical = DeskBox.Platform.Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
            if (!string.Equals(path, physical, StringComparison.OrdinalIgnoreCase) && File.Exists(physical))
            {
                file = new FileInfo(physical);
                if (IsRestricted(file.Length, (uint)file.Attributes)) return new(DecodeStatus.Restricted);
            }
            stamp = new(file.Length, file.LastWriteTimeUtc.Ticks, false);
            long retryAt = RetryAt(normalizedPath, stamp, Environment.TickCount64);
            if (retryAt > 0) return new(DecodeStatus.Transient, RetryAt: retryAt);

            attempted = true;
            var result = await DecodeWhitelistedImageAsync(path, decoderId, requestedSize);
            if (result.Status != DecodeStatus.Success) return result;
            success = result.Bytes is { } payload && ShellThumbnailProxy.IsVisibleBitmapPayload(payload);
            if (success)
            {
                s_recentFailures.TryRemove(normalizedPath, out _);
                return result;
            }
        }
        catch (Exception ex) when (ex is NotSupportedException ||
            unchecked((uint)ex.HResult) is 0x88982F80 or 0x88982F81) // WIC unsupported pixel format/operation
        {
            return new(DecodeStatus.Unsupported);
        }
        catch (Exception ex)
        {
            App.LogVerbose(
                $"[WicBuiltInThumbnailDecoder] Decode failed path={normalizedPath}: " +
                $"{ex.Message}");
        }
        finally
        {
            if (attempted) DeskBox.Services.IconDeliveryDiagnostics.RecordWic(success);
        }

        return new(DecodeStatus.Transient, RetryAt: RecordFailure(normalizedPath, stamp, Environment.TickCount64));
    }

    internal static bool IsRestricted(long length, uint attributes) =>
        length > MaximumFileBytes || DeskBox.Platform.DriveMediaInterop.HasUnhydratedCloudFileAttributes(attributes);

    // Optional Microsoft WebP extension. This is deliberately separate
    // from codecs guaranteed to exist, and never uses codec arbitration.
    internal static Task<DecodeResult> DecodeSystemWebpAsync(string path, int size) =>
        DecodeWhitelistedImageAsync(path, Windows.Graphics.Imaging.BitmapDecoder.WebpDecoderId, size);

    private static async Task<DecodeResult> DecodeWhitelistedImageAsync(
        string path,
        Guid decoderId,
        int requestedSize)
    {
        using Windows.Storage.Streams.IRandomAccessStream stream =
            DeskBox.Platform.ClipboardStorageFileOps.OpenReadRandomAccessStream(path);
        // The Guid overload pins the exact built-in decoder; the plain
        // CreateAsync(stream) overload would run automatic codec arbitration
        // and must never be used here.
        Windows.Graphics.Imaging.BitmapDecoder decoder =
            await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(decoderId, stream);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            return new(DecodeStatus.Unsupported);

        if ((ulong)decoder.PixelWidth * decoder.PixelHeight > MaximumSourcePixels)
            return new(DecodeStatus.Restricted);

        (int scaledWidth, int scaledHeight) = ComputeScaledDimensions(
            decoder.PixelWidth,
            decoder.PixelHeight,
            requestedSize);
        var transform = new Windows.Graphics.Imaging.BitmapTransform
        {
            ScaledWidth = (uint)scaledWidth,
            ScaledHeight = (uint)scaledHeight,
        };
        Windows.Graphics.Imaging.PixelDataProvider pixels =
            await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                transform,
                Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb);
        byte[] bgra = pixels.DetachPixelData();

        // EXIF rotation swaps the frame's aspect, so the scaled rectangle
        // comes back rotated when the oriented dimensions are transposed.
        (int outputWidth, int outputHeight) = ResolveOutputDimensions(
            decoder.PixelWidth,
            decoder.PixelHeight,
            decoder.OrientedPixelWidth,
            decoder.OrientedPixelHeight,
            scaledWidth,
            scaledHeight);
        if (bgra.Length != checked(outputWidth * outputHeight * 4))
            return new(DecodeStatus.Unsupported);

        return new(DecodeStatus.Success, EncodeBgraAsBitmapV5(outputWidth, outputHeight, bgra));
    }

    /// <summary>
    /// Fits the frame inside the requested box without upscaling: sources
    /// already at or below the box keep their native size.
    /// </summary>
    internal static (int Width, int Height) ComputeScaledDimensions(
        uint pixelWidth,
        uint pixelHeight,
        int boxSize)
    {
        int width = (int)Math.Min(pixelWidth, int.MaxValue);
        int height = (int)Math.Min(pixelHeight, int.MaxValue);
        if (width <= boxSize && height <= boxSize)
        {
            return (width, height);
        }

        double scale = Math.Min(
            (double)boxSize / width,
            (double)boxSize / height);
        return (
            Math.Max(1, (int)Math.Round(width * scale)),
            Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>
    /// Maps the pre-orientation scaled rectangle onto the post-orientation
    /// output: the 90-degree EXIF rotations transpose width and height.
    /// Square frames are unaffected either way.
    /// </summary>
    internal static (int Width, int Height) ResolveOutputDimensions(
        uint pixelWidth,
        uint pixelHeight,
        uint orientedPixelWidth,
        uint orientedPixelHeight,
        int scaledWidth,
        int scaledHeight) =>
        orientedPixelWidth == pixelHeight && orientedPixelHeight == pixelWidth
            ? (scaledHeight, scaledWidth)
            : (scaledWidth, scaledHeight);

    /// <summary>
    /// Encodes top-down 32-bit BGRA pixels in the same BMPv5 layout the
    /// native proxy emits (BITMAP_PIXEL_OFFSET 138, BI_BITFIELDS masks,
    /// sRGB color space), so downstream payload validation and the XAML
    /// decode path are shared with proxy results.
    /// </summary>
    internal static byte[] EncodeBgraAsBitmapV5(int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
        {
            throw new InvalidOperationException(
                "Invalid BGRA payload for the built-in decoder.");
        }

        const int pixelOffset = 138;
        byte[] output = new byte[checked(pixelOffset + bgra.Length)];
        output[0] = (byte)'B';
        output[1] = (byte)'M';
        WriteInt32(output, 2, output.Length);
        WriteInt32(output, 10, pixelOffset);
        WriteInt32(output, 14, 124); // BITMAPV5HEADER
        WriteInt32(output, 18, width);
        WriteInt32(output, 22, -height); // top-down
        output[26] = 1; // planes
        output[28] = 32; // bits per pixel
        WriteInt32(output, 30, 3); // BI_BITFIELDS
        WriteInt32(output, 34, bgra.Length);
        WriteInt32(output, 54, 0x00FF_0000); // red mask
        WriteInt32(output, 58, 0x0000_FF00); // green mask
        WriteInt32(output, 62, 0x0000_00FF); // blue mask
        WriteInt32(output, 66, unchecked((int)0xFF00_0000)); // alpha mask
        WriteInt32(output, 70, 0x7352_4742); // LCS_sRGB ('sRGB')
        WriteInt32(output, 122, 4); // LCS_GM_IMAGES intent
        Buffer.BlockCopy(bgra, 0, output, pixelOffset, bgra.Length);
        return output;
    }

    internal static void Invalidate(string path)
    {
        WebpThumbnailDecoder.Invalidate(path);
        s_recentFailures.TryRemove(NormalizePath(path), out _);
    }

    internal static void ClearTransientFailures()
    {
        WebpThumbnailDecoder.ClearFailures();
        s_recentFailures.Clear();
    }

    internal static long RetryAt(string normalizedPath, FileThumbnailStamp stamp, long now) =>
        s_recentFailures.TryGetValue(normalizedPath, out var failure) &&
        failure.Stamp == stamp && failure.RetryAt > now ? failure.RetryAt : 0;

    internal static long RecordFailure(string normalizedPath, FileThumbnailStamp stamp, long now)
    {
        if (!stamp.IsValid) return 0;
        if (s_recentFailures.Count >= MaximumFailureEntries &&
            !s_recentFailures.ContainsKey(normalizedPath))
        {
            s_recentFailures.Clear();
        }

        long retryAt = now + FailureRetryDelayMilliseconds;
        s_recentFailures[normalizedPath] = new(stamp, retryAt);
        return retryAt;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static void WriteInt32(byte[] bytes, int offset, int value)
    {
        BitConverter.GetBytes(value).CopyTo(bytes, offset);
    }
}
