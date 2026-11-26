using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using DeskBox.Models;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Platform;

public static partial class StudioImageAttachmentProcessor
{
    private const uint CfDib = 8;
    private const uint CfHdrop = 15;
    private const uint CfDibV5 = 17;
    private const uint DropEffectCopy = 1;
    private const uint DropEffectMove = 2;

    private const long MaxSourceFileBytes = 64L * 1024 * 1024; // 64 MB raw input guard
    private const long MaxDecodedPixels = 64_000_000L;          // 64 MP decode allocation guard
    private const long MaxChatPartReadBytes = 2L * 1024 * 1024; // 2 MB wire safety cap
    private const int FallbackDownscaleDimensionPx = 1152;
    private const int EmergencyDownscaleDimensionPx = 896;

    private static readonly double[] JpegQualityLadder = [0.88, 0.78, 0.66];

    private static readonly object s_clipboardFormatGate = new();
    private static volatile bool s_clipboardFormatsInitialized;
    private static uint s_pngClipboardFormat;
    private static uint s_mimePngClipboardFormat;
    private static uint s_preferredDropEffectFormat;

    private static void EnsureClipboardFormatsRegistered()
    {
        if (s_clipboardFormatsInitialized)
        {
            return;
        }

        lock (s_clipboardFormatGate)
        {
            if (s_clipboardFormatsInitialized)
            {
                return;
            }

            s_pngClipboardFormat = ClipboardNativeMethods.RegisterClipboardFormat("PNG");
            s_mimePngClipboardFormat = ClipboardNativeMethods.RegisterClipboardFormat("image/png");
            s_preferredDropEffectFormat = ClipboardNativeMethods.RegisterClipboardFormat("Preferred DropEffect");
            s_clipboardFormatsInitialized = true;
        }
    }

    public static partial bool ClipboardHasImageOrImageFile()
    {
        try
        {
            EnsureClipboardFormatsRegistered();

            if ((s_pngClipboardFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_pngClipboardFormat)) ||
                (s_mimePngClipboardFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_mimePngClipboardFormat)) ||
                ClipboardNativeMethods.IsClipboardFormatAvailable(CfDib) ||
                ClipboardNativeMethods.IsClipboardFormatAvailable(CfDibV5))
            {
                return true;
            }

            if (!ClipboardNativeMethods.IsClipboardFormatAvailable(CfHdrop))
            {
                return false;
            }

            if (!ClipboardNativeMethods.OpenClipboard(IntPtr.Zero))
            {
                return false;
            }

            try
            {
                if (IsMoveOnlyClipboardDrop())
                {
                    return false;
                }

                IntPtr hDrop = ClipboardNativeMethods.GetClipboardData(CfHdrop);
                if (hDrop == IntPtr.Zero)
                {
                    return false;
                }

                uint count = Math.Min(ClipboardNativeMethods.QueryDroppedFileCount(hDrop), 64u);
                for (uint i = 0; i < count; i++)
                {
                    string? path = ClipboardNativeMethods.TryQueryDroppedFilePath(hDrop, i);
                    if (IsSupportedImageFilePath(path))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                ClipboardNativeMethods.CloseClipboard();
            }
        }
        catch
        {
            return false;
        }
    }

    public static async partial Task<IReadOnlyList<StudioImageIngestResult>> IngestFromClipboardAsync(
        string destinationDirectory,
        int remainingSlots,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        int maxSlots = Math.Min(
            Math.Max(0, remainingSlots),
            StudioReferenceImageAttachment.MaxAttachmentsPerTurn);
        if (maxSlots == 0 || string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return [];
        }

        EnsureClipboardFormatsRegistered();

        List<string>? copiedImagePaths = null;
        byte[]? rawClipboardImageBytes = null;
        string? rawDisplayName = null;

        int[] retryDelays = [0, 15, 35, 75];
        bool opened = false;
        for (int attempt = 0; attempt < retryDelays.Length; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retryDelays[attempt] > 0)
            {
                await Task.Delay(retryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }

            if (!ClipboardNativeMethods.OpenClipboard(IntPtr.Zero))
            {
                continue;
            }

            opened = true;
            try
            {
                // Priority 1: Copied image file paths on CF_HDROP (up to remainingSlots)
                if (ClipboardNativeMethods.IsClipboardFormatAvailable(CfHdrop) && !IsMoveOnlyClipboardDrop())
                {
                    IntPtr hDrop = ClipboardNativeMethods.GetClipboardData(CfHdrop);
                    if (hDrop != IntPtr.Zero)
                    {
                        uint count = Math.Min(ClipboardNativeMethods.QueryDroppedFileCount(hDrop), 128u);
                        for (uint i = 0; i < count; i++)
                        {
                            string? candidatePath = ClipboardNativeMethods.TryQueryDroppedFilePath(hDrop, i);
                            if (!string.IsNullOrWhiteSpace(candidatePath) && IsSupportedImageFilePath(candidatePath))
                            {
                                (copiedImagePaths ??= new List<string>(maxSlots)).Add(candidatePath);
                                if (copiedImagePaths.Count >= maxSlots)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                // Priority 2: Raw PNG clipboard payload or CF_DIB / CF_DIBV5 synthesized BMP
                if (copiedImagePaths is not { Count: > 0 })
                {
                    if (s_pngClipboardFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_pngClipboardFormat))
                    {
                        rawClipboardImageBytes = TryCopyClipboardGlobalBytes(s_pngClipboardFormat, MaxSourceFileBytes);
                        if (rawClipboardImageBytes is { Length: >= 24 })
                        {
                            rawDisplayName = "clipboard.png";
                        }
                        else
                        {
                            rawClipboardImageBytes = null;
                        }
                    }

                    if (rawClipboardImageBytes is null &&
                        s_mimePngClipboardFormat != 0 &&
                        ClipboardNativeMethods.IsClipboardFormatAvailable(s_mimePngClipboardFormat))
                    {
                        rawClipboardImageBytes = TryCopyClipboardGlobalBytes(s_mimePngClipboardFormat, MaxSourceFileBytes);
                        if (rawClipboardImageBytes is { Length: >= 24 })
                        {
                            rawDisplayName = "clipboard.png";
                        }
                        else
                        {
                            rawClipboardImageBytes = null;
                        }
                    }

                    if (rawClipboardImageBytes is null && ClipboardNativeMethods.IsClipboardFormatAvailable(CfDib))
                    {
                        byte[]? dibBytes = TryCopyClipboardGlobalBytes(CfDib, MaxSourceFileBytes);
                        if (dibBytes is { Length: >= 12 } &&
                            ClipboardPlatformInterop.TryBuildBmpFromDib(dibBytes, out byte[]? bmpBytes) &&
                            bmpBytes is { Length: > 14 })
                        {
                            rawClipboardImageBytes = bmpBytes;
                            rawDisplayName = "clipboard.png";
                        }
                    }

                    if (rawClipboardImageBytes is null && ClipboardNativeMethods.IsClipboardFormatAvailable(CfDibV5))
                    {
                        byte[]? dibV5Bytes = TryCopyClipboardGlobalBytes(CfDibV5, MaxSourceFileBytes);
                        if (dibV5Bytes is { Length: >= 40 } &&
                            ClipboardPlatformInterop.TryBuildBmpFromDib(dibV5Bytes, out byte[]? bmpV5Bytes) &&
                            bmpV5Bytes is { Length: > 14 })
                        {
                            rawClipboardImageBytes = bmpV5Bytes;
                            rawDisplayName = "clipboard.png";
                        }
                    }
                }
            }
            finally
            {
                ClipboardNativeMethods.CloseClipboard();
            }

            break;
        }

        if (!opened)
        {
            return [];
        }

        if (copiedImagePaths is { Count: > 0 })
        {
            var results = new List<StudioImageIngestResult>(copiedImagePaths.Count);
            foreach (string path in copiedImagePaths)
            {
                StudioImageIngestResult res = await IngestFromFileAsync(
                    path,
                    destinationDirectory,
                    cancellationToken).ConfigureAwait(false);
                results.Add(res);
            }

            return results;
        }

        if (rawClipboardImageBytes is { Length: > 0 })
        {
            StudioImageIngestResult single = await IngestFromBytesAsync(
                rawClipboardImageBytes,
                destinationDirectory,
                rawDisplayName,
                cancellationToken).ConfigureAwait(false);
            return [single];
        }

        return [];
    }

    public static async partial Task<StudioImageIngestResult> IngestFromFileAsync(
        string sourceFilePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return new StudioImageIngestResult(false, null, "Image file path is empty.");
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new StudioImageIngestResult(false, null, "Destination directory is empty.");
        }

        if (!IsSupportedImageFilePath(sourceFilePath))
        {
            return new StudioImageIngestResult(false, null, "Unsupported image file format.");
        }

        try
        {
            string resolvedPath = Win32Helper.ResolveUnvirtualizedPhysicalPath(sourceFilePath);
            string targetPath = !string.Equals(resolvedPath, sourceFilePath, StringComparison.OrdinalIgnoreCase) &&
                                File.Exists(resolvedPath)
                ? resolvedPath
                : sourceFilePath;

            if (!File.Exists(targetPath))
            {
                return new StudioImageIngestResult(false, null, "Image file does not exist.");
            }

            var info = new FileInfo(targetPath);
            if (info.Length <= 0)
            {
                return new StudioImageIngestResult(false, null, "Image file is empty.");
            }

            if (info.Length > MaxSourceFileBytes)
            {
                return new StudioImageIngestResult(false, null, "Image file exceeds the 64 MB size limit.");
            }

            byte[] rawBytes;
            await using (var fs = new FileStream(
                             targetPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.ReadWrite | FileShare.Delete,
                             bufferSize: 16_384,
                             useAsync: true))
            {
                using var ms = new MemoryStream((int)Math.Min(info.Length, int.MaxValue));
                await fs.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                rawBytes = ms.ToArray();
            }

            string fileDisplayName = Path.GetFileName(sourceFilePath.Trim());
            return await IngestFromBytesAsync(
                rawBytes,
                destinationDirectory,
                fileDisplayName,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new StudioImageIngestResult(false, null, $"Failed to read image file: {ex.Message}");
        }
    }

    public static async partial Task<StudioImageIngestResult> IngestFromBytesAsync(
        byte[] rawImageBytes,
        string destinationDirectory,
        string? displayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (rawImageBytes is not { Length: > 0 })
        {
            return new StudioImageIngestResult(false, null, "Image payload is empty.");
        }

        if (rawImageBytes.Length < 12)
        {
            return new StudioImageIngestResult(false, null, "Image payload is truncated or invalid.");
        }

        if (rawImageBytes.Length > MaxSourceFileBytes)
        {
            return new StudioImageIngestResult(false, null, "Image payload exceeds the 64 MB size limit.");
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new StudioImageIngestResult(false, null, "Destination directory is empty.");
        }

        if (!TryDetectBuiltInDecoderId(rawImageBytes, out Guid decoderId))
        {
            return new StudioImageIngestResult(false, null, "Unsupported or corrupted image header.");
        }

        try
        {
            byte[] bgra;
            int outWidth;
            int outHeight;

            using (var inputMemory = new MemoryStream(rawImageBytes, writable: false))
            using (IRandomAccessStream inputStream = inputMemory.AsRandomAccessStream())
            {
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(decoderId, inputStream)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);

                uint srcW = decoder.PixelWidth;
                uint srcH = decoder.PixelHeight;
                uint orientedW = decoder.OrientedPixelWidth;
                uint orientedH = decoder.OrientedPixelHeight;
                if (srcW == 0 || srcH == 0 || orientedW == 0 || orientedH == 0)
                {
                    return new StudioImageIngestResult(false, null, "Image has zero width or height.");
                }

                long totalPixels = (long)srcW * srcH;
                long totalOrientedPixels = (long)orientedW * orientedH;
                if (totalPixels > MaxDecodedPixels || totalOrientedPixels > MaxDecodedPixels)
                {
                    return new StudioImageIngestResult(false, null, "Image dimensions exceed the 64 MP safety limit.");
                }

                (int scaledPreOrientW, int scaledPreOrientH) = ComputeAspectPreservingSize(
                    (int)srcW,
                    (int)srcH,
                    StudioReferenceImageAttachment.MaxImageDimensionPx);

                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)scaledPreOrientW,
                    ScaledHeight = (uint)scaledPreOrientH,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };

                PixelDataProvider pixelProvider = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Straight,
                        transform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.ColorManageToSRgb)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);

                bgra = pixelProvider.DetachPixelData();
                bool transposedByExif = orientedW == srcH && orientedH == srcW && srcW != srcH;
                outWidth = transposedByExif ? scaledPreOrientH : scaledPreOrientW;
                outHeight = transposedByExif ? scaledPreOrientW : scaledPreOrientH;

                if (outWidth <= 0 || outHeight <= 0 || bgra.Length != checked(outWidth * outHeight * 4))
                {
                    return new StudioImageIngestResult(false, null, "Decoded pixel buffer did not match expected dimensions.");
                }
            }

            bool hasTransparency = HasNonOpaqueAlpha(bgra);
            byte[]? encodedBytes = null;
            string mimeType = "image/jpeg";
            string fileExtension = ".jpg";
            int finalWidth = outWidth;
            int finalHeight = outHeight;

            if (hasTransparency)
            {
                byte[] pngCandidate = await EncodePixelsAsync(
                        BitmapEncoder.PngEncoderId,
                        bgra,
                        outWidth,
                        outHeight,
                        targetWidth: outWidth,
                        targetHeight: outHeight,
                        isPng: true,
                        jpegQuality: null,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (pngCandidate.Length > 0 &&
                    pngCandidate.Length <= StudioReferenceImageAttachment.MaxEncodedBytes)
                {
                    encodedBytes = pngCandidate;
                    mimeType = "image/png";
                    fileExtension = ".png";
                }
            }

            if (encodedBytes is null)
            {
                byte[] opaqueBgra = hasTransparency ? CompositeOverWhite(bgra) : bgra;

                foreach (double quality in JpegQualityLadder)
                {
                    byte[] jpegCandidate = await EncodePixelsAsync(
                            BitmapEncoder.JpegEncoderId,
                            opaqueBgra,
                            outWidth,
                            outHeight,
                            targetWidth: outWidth,
                            targetHeight: outHeight,
                            isPng: false,
                            jpegQuality: quality,
                            cancellationToken)
                        .ConfigureAwait(false);
                    encodedBytes = jpegCandidate;
                    if (jpegCandidate.Length <= StudioReferenceImageAttachment.MaxEncodedBytes)
                    {
                        break;
                    }
                }

                if (encodedBytes is null || encodedBytes.Length > StudioReferenceImageAttachment.MaxEncodedBytes)
                {
                    (int stepW, int stepH) = ComputeAspectPreservingSize(
                        outWidth,
                        outHeight,
                        FallbackDownscaleDimensionPx);
                    encodedBytes = await EncodePixelsAsync(
                            BitmapEncoder.JpegEncoderId,
                            opaqueBgra,
                            outWidth,
                            outHeight,
                            targetWidth: stepW,
                            targetHeight: stepH,
                            isPng: false,
                            jpegQuality: 0.72,
                            cancellationToken)
                        .ConfigureAwait(false);
                    finalWidth = stepW;
                    finalHeight = stepH;
                }

                if (encodedBytes.Length > StudioReferenceImageAttachment.MaxEncodedBytes)
                {
                    (int emergencyW, int emergencyH) = ComputeAspectPreservingSize(
                        outWidth,
                        outHeight,
                        EmergencyDownscaleDimensionPx);
                    encodedBytes = await EncodePixelsAsync(
                            BitmapEncoder.JpegEncoderId,
                            opaqueBgra,
                            outWidth,
                            outHeight,
                            targetWidth: emergencyW,
                            targetHeight: emergencyH,
                            isPng: false,
                            jpegQuality: 0.56,
                            cancellationToken)
                        .ConfigureAwait(false);
                    finalWidth = emergencyW;
                    finalHeight = emergencyH;
                }

                mimeType = "image/jpeg";
                fileExtension = ".jpg";
            }

            if (encodedBytes is not { Length: > 0 } ||
                encodedBytes.Length > StudioReferenceImageAttachment.MaxEncodedBytes)
            {
                return new StudioImageIngestResult(false, null, "Image could not be compressed within the 800 KB studio limit.");
            }

            byte[] sha = SHA256.HashData(encodedBytes);
            string hash12 = Convert.ToHexStringLower(sha)[..12];
            string attachmentId = $"ref-{hash12}";
            string fileName = $"{attachmentId}{fileExtension}";
            string fullDirectory = Path.GetFullPath(destinationDirectory);
            string fullFilePath = Path.Combine(fullDirectory, fileName);

            await ClipboardStorageFileOps.WriteBytesAtomicallyAsync(fullFilePath, encodedBytes, cancellationToken)
                .ConfigureAwait(false);

            string cleanDisplayName = SanitizeDisplayName(displayName, fileName);
            var attachment = new StudioReferenceImageAttachment(
                Id: attachmentId,
                FileName: fileName,
                MimeType: mimeType,
                Width: finalWidth,
                Height: finalHeight,
                ByteLength: encodedBytes.Length,
                DisplayName: cleanDisplayName,
                FullFilePath: fullFilePath);

            return new StudioImageIngestResult(true, attachment, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new StudioImageIngestResult(false, null, $"Failed to decode or normalize image: {ex.Message}");
        }
    }

    public static partial AiChatImagePart? TryLoadAsChatImagePart(
        StudioReferenceImageAttachment attachment,
        string? fallbackDirectory)
    {
        if (attachment is null)
        {
            return null;
        }

        string? resolvedPath = ResolveExistingAttachmentPath(attachment, fallbackDirectory);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(resolvedPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxChatPartReadBytes)
            {
                return null;
            }

            using var fs = new FileStream(
                resolvedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16_384);
            if (fs.Length <= 0 || fs.Length > MaxChatPartReadBytes)
            {
                return null;
            }

            byte[] bytes = new byte[(int)fs.Length];
            fs.ReadExactly(bytes);

            string mimeType = NormalizeWireMimeType(attachment.MimeType, resolvedPath);
            return new AiChatImagePart(
                MimeType: mimeType,
                Base64Data: Convert.ToBase64String(bytes),
                Width: attachment.Width,
                Height: attachment.Height);
        }
        catch
        {
            return null;
        }
    }

    public static partial List<StudioReferenceImageAttachment> MigrateStagingAttachments(
        string sourceAttachmentDir,
        string targetAttachmentDir,
        IReadOnlyList<StudioReferenceImageAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(targetAttachmentDir))
        {
            return [.. attachments];
        }

        string fullTargetDir;
        try
        {
            fullTargetDir = Path.GetFullPath(targetAttachmentDir);
        }
        catch
        {
            return [.. attachments];
        }

        var migrated = new List<StudioReferenceImageAttachment>(attachments.Count);
        foreach (StudioReferenceImageAttachment att in attachments)
        {
            if (att is null)
            {
                continue;
            }

            string safeFileName = SanitizeSingleFileName(att.FileName);
            if (string.IsNullOrEmpty(safeFileName))
            {
                migrated.Add(att);
                continue;
            }

            string targetFilePath = Path.Combine(fullTargetDir, safeFileName);
            string? sourceFilePath = ResolveExistingAttachmentPath(att, sourceAttachmentDir);

            try
            {
                if (!string.IsNullOrWhiteSpace(sourceFilePath) &&
                    File.Exists(sourceFilePath) &&
                    !string.Equals(
                        Path.GetFullPath(sourceFilePath),
                        targetFilePath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(fullTargetDir);
                    if (!File.Exists(targetFilePath))
                    {
                        File.Copy(sourceFilePath, targetFilePath, overwrite: true);
                    }
                }
            }
            catch
            {
                // Keep existing attachment metadata if a concurrent file operation raced.
            }

            string resolvedFull = File.Exists(targetFilePath)
                ? targetFilePath
                : (att.FullFilePath ?? targetFilePath);
            migrated.Add(att with
            {
                FileName = safeFileName,
                FullFilePath = resolvedFull
            });
        }

        return migrated;
    }

    internal static string? ResolveExistingAttachmentPath(
        StudioReferenceImageAttachment attachment,
        string? fallbackDirectory)
    {
        if (!string.IsNullOrWhiteSpace(attachment.FullFilePath))
        {
            try
            {
                string full = Path.GetFullPath(attachment.FullFilePath);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
            }
        }

        string safeFileName = SanitizeSingleFileName(attachment.FileName);
        if (string.IsNullOrEmpty(safeFileName) || string.IsNullOrWhiteSpace(fallbackDirectory))
        {
            return null;
        }

        try
        {
            string directCandidate = Path.GetFullPath(Path.Combine(fallbackDirectory, safeFileName));
            if (File.Exists(directCandidate))
            {
                return directCandidate;
            }

            string nestedCandidate = Path.GetFullPath(
                Path.Combine(fallbackDirectory, StudioReferenceImageAttachment.SubdirectoryName, safeFileName));
            if (File.Exists(nestedCandidate))
            {
                return nestedCandidate;
            }
        }
        catch
        {
        }

        return null;
    }

    internal static (int Width, int Height) ComputeAspectPreservingSize(int width, int height, int maxDimensionPx)
    {
        int clampedMax = Math.Max(1, maxDimensionPx);
        if (width <= clampedMax && height <= clampedMax)
        {
            return (Math.Max(1, width), Math.Max(1, height));
        }

        double scale = (double)clampedMax / Math.Max(width, height);
        int outW = Math.Max(1, (int)Math.Round(width * scale));
        int outH = Math.Max(1, (int)Math.Round(height * scale));
        return (Math.Min(outW, clampedMax), Math.Min(outH, clampedMax));
    }

    private static bool TryDetectBuiltInDecoderId(ReadOnlySpan<byte> bytes, out Guid decoderId)
    {
        decoderId = Guid.Empty;
        if (bytes.Length < 12)
        {
            return false;
        }

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        ReadOnlySpan<byte> pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes[..8].SequenceEqual(pngSig))
        {
            decoderId = BitmapDecoder.PngDecoderId;
            return true;
        }

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            decoderId = BitmapDecoder.JpegDecoderId;
            return true;
        }

        // BMP: 'B' 'M'
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            if (bytes.Length < 26)
            {
                return false;
            }

            decoderId = BitmapDecoder.BmpDecoderId;
            return true;
        }

        // GIF: "GIF87a" / "GIF89a"
        if (bytes[0] == (byte)'G' &&
            bytes[1] == (byte)'I' &&
            bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'8' &&
            (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') &&
            bytes[5] == (byte)'a')
        {
            decoderId = BitmapDecoder.GifDecoderId;
            return true;
        }

        // WebP: "RIFF" .... "WEBP"
        if (bytes[0] == (byte)'R' &&
            bytes[1] == (byte)'I' &&
            bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' &&
            bytes[9] == (byte)'E' &&
            bytes[10] == (byte)'B' &&
            bytes[11] == (byte)'P')
        {
            decoderId = BitmapDecoder.WebpDecoderId;
            return true;
        }

        return false;
    }

    private static bool HasNonOpaqueAlpha(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] < 255)
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] CompositeOverWhite(ReadOnlySpan<byte> straightBgra)
    {
        byte[] result = new byte[straightBgra.Length];
        for (int i = 0; i + 3 < straightBgra.Length; i += 4)
        {
            int a = straightBgra[i + 3];
            if (a >= 255)
            {
                result[i] = straightBgra[i];
                result[i + 1] = straightBgra[i + 1];
                result[i + 2] = straightBgra[i + 2];
                result[i + 3] = 255;
            }
            else if (a <= 0)
            {
                result[i] = 255;
                result[i + 1] = 255;
                result[i + 2] = 255;
                result[i + 3] = 255;
            }
            else
            {
                int invA = 255 - a;
                result[i] = (byte)(((straightBgra[i] * a) + (255 * invA) + 127) / 255);
                result[i + 1] = (byte)(((straightBgra[i + 1] * a) + (255 * invA) + 127) / 255);
                result[i + 2] = (byte)(((straightBgra[i + 2] * a) + (255 * invA) + 127) / 255);
                result[i + 3] = 255;
            }
        }

        return result;
    }

    private static async Task<byte[]> EncodePixelsAsync(
        Guid encoderId,
        byte[] bgraPixels,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        bool isPng,
        double? jpegQuality,
        CancellationToken cancellationToken)
    {
        using var outStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;
        if (!isPng && jpegQuality.HasValue)
        {
            var props = new BitmapPropertySet
            {
                ["ImageQuality"] = new BitmapTypedValue(
                    (float)Math.Clamp(jpegQuality.Value, 0.1, 1.0),
                    PropertyType.Single)
            };
            encoder = await BitmapEncoder.CreateAsync(encoderId, outStream, props)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            encoder = await BitmapEncoder.CreateAsync(encoderId, outStream)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);
        }

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            isPng ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
            (uint)sourceWidth,
            (uint)sourceHeight,
            96.0,
            96.0,
            bgraPixels);

        if (targetWidth != sourceWidth || targetHeight != sourceHeight)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)targetWidth;
            encoder.BitmapTransform.ScaledHeight = (uint)targetHeight;
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }

        await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);

        int byteLen = checked((int)outStream.Size);
        byte[] encoded = new byte[byteLen];
        outStream.Seek(0);
        await outStream.ReadAsync(encoded.AsBuffer(), (uint)byteLen, InputStreamOptions.None)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);
        return encoded;
    }

    private static bool IsMoveOnlyClipboardDrop()
    {
        if (s_preferredDropEffectFormat == 0 ||
            !ClipboardNativeMethods.IsClipboardFormatAvailable(s_preferredDropEffectFormat))
        {
            return false;
        }

        IntPtr handle = ClipboardNativeMethods.GetClipboardData(s_preferredDropEffectFormat);
        if (handle == IntPtr.Zero || ClipboardNativeMethods.GlobalSize(handle) < sizeof(uint))
        {
            return false;
        }

        IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            uint effect = unchecked((uint)Marshal.ReadInt32(locked));
            return (effect & DropEffectMove) != 0 && (effect & DropEffectCopy) == 0;
        }
        finally
        {
            ClipboardNativeMethods.GlobalUnlock(handle);
        }
    }

    private static byte[]? TryCopyClipboardGlobalBytes(uint format, long maxBytes)
    {
        IntPtr handle = ClipboardNativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        nuint size = ClipboardNativeMethods.GlobalSize(handle);
        if (size == 0 || size > (nuint)maxBytes || size > int.MaxValue)
        {
            return null;
        }

        IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new byte[(int)size];
            Marshal.Copy(locked, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            ClipboardNativeMethods.GlobalUnlock(handle);
        }
    }

    private static string SanitizeSingleFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        string trimmed = fileName.Trim();
        string justName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(justName) ||
            !string.Equals(justName, trimmed, StringComparison.Ordinal) ||
            justName is "." or "..")
        {
            return string.Empty;
        }

        return justName;
    }

    private static string SanitizeDisplayName(string? rawDisplayName, string fallbackFileName)
    {
        if (string.IsNullOrWhiteSpace(rawDisplayName))
        {
            return fallbackFileName;
        }

        string cleaned = rawDisplayName
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (cleaned.Length == 0)
        {
            return fallbackFileName;
        }

        return cleaned.Length <= 80 ? cleaned : cleaned[..80].TrimEnd();
    }

    private static string NormalizeWireMimeType(string? mimeType, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(mimeType))
        {
            string m = mimeType.Trim().ToLowerInvariant();
            if (m is "image/png" or "image/jpeg" or "image/webp" or "image/gif")
            {
                return m;
            }
            if (m == "image/jpg")
            {
                return "image/jpeg";
            }
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/jpeg"
        };
    }
}
