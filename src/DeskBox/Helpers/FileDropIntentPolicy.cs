using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

internal enum FileDropIntent
{
    None,
    Copy,
    Move,
    Shortcut,
    Reference,
    Reorder,
    Organize
}

/// <summary>
/// Resolves the semantic intent of a file drop before individual XAML and OLE
/// adapters translate it into their platform-specific operation flags.
/// </summary>
internal static class FileDropIntentPolicy
{
    // Visible and hibernated surfaces receive the same release snapshot.
    // A forced choice describes intent. It cannot grant a missing operation.
    internal static FileDropIntent ResolveNativeBatch(
        IReadOnlyList<DroppedFilePath> files, SourceOriginSnapshot origin,
        bool hasDestination, bool internalSource, uint? allowedEffects, FileDropIntent? forcedIntent,
        bool defaultMove, bool followWindows, bool sameVolume)
    {
        if (files.Count == 0) return FileDropIntent.None;
        bool temporary = files.Any(static file => file.IsProviderTemporary);
        bool Supports(uint effect) => internalSource || allowedEffects is null || (allowedEffects & effect) != 0;
        bool canCopy = !origin.HasAppExecutionAliasSource &&
            (Supports(NativeDropEffectPolicy.Copy) ||
             (files.All(static file => file.IsProviderTemporary) && Supports(NativeDropEffectPolicy.Link)));
        bool canMove = !temporary && !origin.IsMoveProtectedSystemOrSharedSource &&
            Supports(NativeDropEffectPolicy.Move);
        bool canLink = !temporary && Supports(NativeDropEffectPolicy.Link);

        if (forcedIntent is { } requested)
        {
            return requested switch
            {
                FileDropIntent.Move when !canMove => FileDropIntent.None,
                FileDropIntent.Copy when !canCopy => FileDropIntent.None,
                FileDropIntent.Shortcut when !canLink => FileDropIntent.None,
                _ => requested
            };
        }

        return ResolveMappedTransfer(hasDestination, temporary,
            controlDown: false, shiftDown: false, defaultMove: followWindows || defaultMove,
            canCopy: canCopy, canMove: canMove, canLink: canLink,
            followWindows: followWindows, sameVolume: sameVolume,
            protectDefaultMoveAsCopy: origin.IsProtectedCopyByDefault, sourceOrigin: origin,
            domain: internalSource ? TransferDomain.InternalDeskBox : TransferDomain.ExternalInbound);
    }

    public static FileDropIntent ResolveMappedTransfer(
        bool hasMappedFolder,
        bool forceCopy,
        bool controlDown,
        bool shiftDown,
        bool defaultMove,
        bool canCopy = true,
        bool canMove = true,
        bool altDown = false,
        bool followWindows = false,
        bool sameVolume = true,
        bool canLink = true,
        bool protectDefaultMoveAsCopy = false,
        SourceOriginSnapshot? sourceOrigin = null,
        TransferDomain domain = TransferDomain.ExternalInbound)
    {
        uint allowedEffects =
            (canCopy ? NativeDropEffectPolicy.Copy : 0u) |
            (canMove ? NativeDropEffectPolicy.Move : 0u) |
            (canLink ? NativeDropEffectPolicy.Link : 0u);
        SourceOriginSnapshot origin = sourceOrigin ?? new SourceOriginSnapshot(
            protectDefaultMoveAsCopy
                ? InboundSourceProtectionKind.ExternalRemovableOrNetwork
                : InboundSourceProtectionKind.None,
            HasMoveProtectedRoot: !canMove,
            HasUnhydratedCloudPlaceholder: false,
            HasApplicationCacheSource: false,
            HasTransientTempOrMsixCacheSource: false);
        return TransferIntentEngine.Evaluate(new TransferIntentRequest(
            Domain: domain,
            TargetKind: TransferTargetKind.DirectorySurface,
            HasFileData: true,
            HasVirtualFileData: false,
            HasShellApplicationOrNamespaceData: false,
            ForceCopy: forceCopy,
            HasMappedFolder: hasMappedFolder,
            ControlDown: controlDown,
            ShiftDown: shiftDown,
            AltDown: altDown,
            AllowedEffects: allowedEffects,
            NoOperationMetadata: false,
            DefaultMove: defaultMove,
            FollowWindows: followWindows,
            SameVolume: sameVolume,
            CanLink: canLink,
            SourceOrigin: origin)).Intent;
    }

    public static bool AreSameVolume(string sourcePath, string destinationPath) =>
        PathOriginClassifier.AreSameVolume(sourcePath, destinationPath);

    public static bool AreAllOnSameVolume(
        IEnumerable<string> sourcePaths,
        string destinationPath) =>
        PathOriginClassifier.AreAllOnSameVolume(sourcePaths, destinationPath);
}
