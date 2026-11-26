using DeskBox.Models;

namespace DeskBox.Platform;

public static partial class StudioImageAttachmentProcessor
{
    public static partial bool ClipboardHasImageOrImageFile() => false;

    public static partial Task<IReadOnlyList<StudioImageIngestResult>> IngestFromClipboardAsync(
        string destinationDirectory,
        int remainingSlots,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StudioImageIngestResult>>([]);

    public static partial Task<StudioImageIngestResult> IngestFromFileAsync(
        string sourceFilePath,
        string destinationDirectory,
        CancellationToken cancellationToken) =>
        Task.FromResult(new StudioImageIngestResult(false, null, "Not implemented"));

    public static partial Task<StudioImageIngestResult> IngestFromBytesAsync(
        byte[] rawImageBytes,
        string destinationDirectory,
        string? displayName,
        CancellationToken cancellationToken) =>
        Task.FromResult(new StudioImageIngestResult(false, null, "Not implemented"));

    public static partial AiChatImagePart? TryLoadAsChatImagePart(
        StudioReferenceImageAttachment attachment,
        string? fallbackDirectory) => null;
}
