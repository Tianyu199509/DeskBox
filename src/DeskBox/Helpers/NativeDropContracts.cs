using DeskBox.Services;

namespace DeskBox.Helpers;

/// <summary>
/// Complete intent information captured at the native OLE Drop boundary.
/// The legacy <see cref="NativeDropTarget.DropEvent"/> remains available for
/// consumers that only need copy/move, while this event preserves modifier
/// state for asynchronous imports.
/// </summary>
public sealed record NativeDropIntentEventArgs(
    IReadOnlyList<string> Paths,
    int ScreenX,
    int ScreenY,
    bool ContainsTemporaryFiles,
    bool CopyRequested,
    bool ShortcutRequested,
    bool RightButtonDrag,
    uint FeedbackEffect,
    uint KeyState,
    uint AllowedEffects,
    long GestureId = 0,
    IReadOnlyList<DroppedItemOriginKind>? ItemOrigins = null,
    int MaterializationSkippedCount = 0);

/// <summary>
/// Everything a shortcut-launch consumer needs to delegate a drop to the
/// Shell's own drop target. Raised synchronously inside the OLE Drop callback
/// while the source data object pointer is still valid.
/// </summary>
internal sealed record NativeDropLaunchRequest(
    IReadOnlyList<string> Paths,
    nint DataObject,
    uint KeyState,
    int ScreenX,
    int ScreenY,
    uint AllowedEffects,
    bool RightButtonDrag,
    bool ContainsTemporaryFiles)
{
    internal string? ExpectedTargetPath { get; init; }
}
