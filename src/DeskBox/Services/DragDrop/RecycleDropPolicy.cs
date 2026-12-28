using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services.DragDrop;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Services;

/// <summary>
/// A bin is a destructive destination. A preferred transfer effect (for
/// instance default Copy on a USB drive) is distinct from permission to move.
/// All channels need a positive grant and a real, writable set of sources.
/// </summary>
internal static class RecycleDropPolicy
{
    internal static bool AllowsEffect(uint? effects, FileDropIntent? intent = null) =>
        effects.HasValue && (effects.Value & NativeDropEffectPolicy.Move) != 0 &&
        intent is null or FileDropIntent.Move;

    internal static bool AllowsXaml(DataPackageOperation allowed, Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers modifiers) =>
        (allowed & DataPackageOperation.Move) != 0 &&
        (modifiers & (Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control |
                      Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Alt)) == 0;

    internal static bool AllowsOrigin(SourceOriginSnapshot origin) =>
        !origin.IsMoveProtectedSystemOrSharedSource &&
        !origin.HasTransientTempOrMsixCacheSource && !origin.HasApplicationCacheSource;

    internal static bool AllowsBatch(
        IReadOnlyList<string> paths,
        string? binPath,
        bool temporary = false,
        IReadOnlyList<DroppedItemOriginKind>? origins = null,
        string? stackKey = null,
        int skipped = 0)
    {
        if (paths.Count == 0 || temporary || skipped != 0 || !string.IsNullOrWhiteSpace(stackKey) ||
            (origins is { Count: > 0 } && (origins.Count != paths.Count ||
                origins.Any(static item => item != DroppedItemOriginKind.RealFileSystemPath))))
            return false;

        try
        {
            string? bin = string.IsNullOrWhiteSpace(binPath) ? null : Normalize(binPath);
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
                string source = Normalize(path);
                if (string.Equals(source, bin, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(source, Path.GetPathRoot(source), StringComparison.OrdinalIgnoreCase) ||
                    DropStagingFileOps.IsAnyDeskBoxStagingPath(source) ||
                    StoreVirtualizedPathPolicy.IsWriteBlockedDestination(source))
                    return false;
            }
            return !ActiveDeskBoxDragRegistry.TryMatchDetailed(paths, out var active) ||
                (!active.IncompleteSelection && string.IsNullOrWhiteSpace(active.StackReorderKey));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    internal static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(DriveMediaInterop.StripExtendedPathPrefix(path)));

    // Run outside the UI thread. Capture before the Shell operation, then
    // check the same file id again in PreDeleteItem after any modal prompt.
    internal static RecycleDropSnapshot? Capture(IReadOnlyList<string> paths, string? binPath)
    {
        if (!AllowsBatch(paths, binPath)) return null;
        var canonical = paths.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!AllowsOrigin(PathOriginClassifier.ClassifyRecycleSources(canonical))) return null;

        var identities = new Dictionary<string, FileService.FileTransferSourceIdentity>(StringComparer.OrdinalIgnoreCase);
        var binIdentity = string.IsNullOrWhiteSpace(binPath) ? null : FileService.TryCaptureSourceIdentity(binPath);
        foreach (string path in canonical)
        {
            if (FileService.TryCaptureSourceIdentity(path) is not { FileId: not null } id ||
                (binIdentity.HasValue && FileService.DirectoryFileIdMatches(id, binIdentity.Value)))
                return null;
            identities.Add(path, id);
        }
        return new RecycleDropSnapshot(canonical, identities);
    }
}

/// <summary>
/// Destructive native drops need the same surface and element at release
/// and commit. A hover flag or a later hit on a different tab is insufficient.
/// </summary>
internal readonly record struct RecycleDropTarget(object? Surface, object? Item, long Generation)
{
    internal bool Requested => Item is not null;

    internal bool Matches(RecycleDropTarget live) =>
        !Requested && !live.Requested ||
        Requested && Surface is not null && Generation == live.Generation &&
        ReferenceEquals(Surface, live.Surface) && ReferenceEquals(Item, live.Item);
}

internal sealed class RecycleDropSnapshot(
    IReadOnlyList<string> paths, IReadOnlyDictionary<string, FileService.FileTransferSourceIdentity> identities)
{
    internal IReadOnlyList<string> Paths => paths;

    internal bool MatchesIdentity(string path, FileService.FileTransferSourceIdentity expected) =>
        identities.TryGetValue(RecycleDropPolicy.Normalize(path), out var actual) && actual == expected;

    internal bool Matches(string path)
    {
        string normalized = RecycleDropPolicy.Normalize(path);
        return identities.TryGetValue(normalized, out var expected) &&
            !StoreVirtualizedPathPolicy.IsWriteBlockedDestination(normalized) &&
            FileService.SourceFileMatchesIdentity(normalized, expected);
    }
}
