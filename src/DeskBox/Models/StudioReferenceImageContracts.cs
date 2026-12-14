namespace DeskBox.Models;

/// <summary>
/// User-configurable vision capability mode for an AI provider channel.
/// Under <see cref="Auto"/>, DeskBox applies a conservative whitelist: only built-in known multimodal models
/// or models explicitly advertising image input in <c>/v1/models</c> (plus per-model user opt-ins) are treated as vision-capable.
/// </summary>
public enum AiVisionSupportMode
{
    Auto = 0,
    Supported = 1,
    Unsupported = 2
}

/// <summary>
/// Explains why a given <c>(provider, endpoint, model)</c> resolved as vision-capable or text-only.
/// </summary>
public enum AiVisionResolutionSource
{
    DefaultConservativeDisabled = 0,
    BuiltInWhitelist = 1,
    DiscoveredFromModelsApi = 2,
    UserOverrideSupported = 3,
    UserOverrideUnsupported = 4
}

/// <summary>
/// Result of evaluating whether a specific AI provider/model route supports multimodal image understanding.
/// </summary>
public readonly record struct AiVisionCapabilityResolution(
    bool SupportsVision,
    AiVisionResolutionSource Source);

/// <summary>
/// Represents a configured, ready-to-use vision-capable model target that the Studio UI can offer for 1-click switching.
/// </summary>
public sealed record AiVisionCapableModelOption(
    string ProviderId,
    string ProviderDisplayName,
    string Model,
    AiVisionResolutionSource Source);

/// <summary>
/// Lightweight persisted metadata for a Studio reference image stored under <c>studio-attachments/</c>.
/// Kept free of raw Base64 blobs so <c>studio-chat.json</c> and <c>studio-draft.json</c> remain compact and fast.
/// </summary>
public sealed record StudioReferenceImageAttachment(
    string Id,
    string FileName,
    string MimeType,
    int Width,
    int Height,
    int ByteLength,
    string? DisplayName = null,
    string? FullFilePath = null)
{
    public bool StructureOnly { get; init; }
    public const int MaxAttachmentsPerTurn = 4;
    public const int MaxImageDimensionPx = 1568;
    public const int MaxEncodedBytes = 800 * 1024;
    public const string SubdirectoryName = "studio-attachments";
}

/// <summary>
/// In-memory encoded image part attached to a multimodal <c>user</c> chat message on the wire.
/// </summary>
public sealed record AiChatImagePart(
    string MimeType,
    string Base64Data,
    int Width = 0,
    int Height = 0);

/// <summary>
/// Outcome of ingesting and normalizing a clipboard bitmap or local image file for Studio attachment.
/// </summary>
public sealed record StudioImageIngestResult(
    bool Success,
    StudioReferenceImageAttachment? Attachment,
    string? ErrorMessage = null);
