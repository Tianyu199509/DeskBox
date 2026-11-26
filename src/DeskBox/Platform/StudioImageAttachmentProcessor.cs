using System.IO;
using DeskBox.Models;

namespace DeskBox.Platform;

/// <summary>
/// NativeAOT-safe image ingestion, clipboard extraction, WIC/WinRT resizing, and base64 wire loading
/// for Custom Widget Studio reference images.
/// </summary>
public static partial class StudioImageAttachmentProcessor
{
    private static readonly string[] SupportedExtensions =
        [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];

    public static bool IsSupportedImageFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path.Trim());
        foreach (string candidate in SupportedExtensions)
        {
            if (string.Equals(ext, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static partial bool ClipboardHasImageOrImageFile();

    public static partial Task<IReadOnlyList<StudioImageIngestResult>> IngestFromClipboardAsync(
        string destinationDirectory,
        int remainingSlots,
        CancellationToken cancellationToken = default);

    public static partial Task<StudioImageIngestResult> IngestFromFileAsync(
        string sourceFilePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default);

    public static partial Task<StudioImageIngestResult> IngestFromBytesAsync(
        byte[] rawImageBytes,
        string destinationDirectory,
        string? displayName = null,
        CancellationToken cancellationToken = default);

    public static partial AiChatImagePart? TryLoadAsChatImagePart(
        StudioReferenceImageAttachment attachment,
        string? fallbackDirectory = null);

    public static partial List<StudioReferenceImageAttachment> MigrateStagingAttachments(
        string sourceAttachmentDir,
        string targetAttachmentDir,
        IReadOnlyList<StudioReferenceImageAttachment>? attachments);
}
