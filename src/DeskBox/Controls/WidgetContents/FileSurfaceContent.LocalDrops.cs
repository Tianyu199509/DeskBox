using DeskBox.Platform;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private bool MatchesLocalSession(NativeFileOleSession session, DragPayloadSnapshot payload) =>
        !_isDisposed && !_isImportBusy && payload.DragSessionId == session.Id &&
        payload.SourceWidgetId == session.WidgetId &&
        payload.Paths.SequenceEqual(session.Paths, StringComparer.OrdinalIgnoreCase);

    // Never wait for WinRT materialization or file transfers in the OLE callback.
    // In particular do not let a late Drop fall through to the ordinary importer.
    private bool RouteLocalFileDrop(DragEventArgs e, DragPayloadSnapshot payload,
        SurfaceDropInput drop, WidgetItem? target = null, int? insertion = null,
        WidgetVisibleInsertionAnchor? anchor = null, int? memberIndex = null, nint receiver = 0)
    {
        if (NativeFileOleSession.Current is not { } session) return NativeFileOleSession.IsRetired(e);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        try
        {
            if (!MatchesLocalSession(session, payload) || !AllowsNavigationDrop(target) ||
                HasTransferConflict(session.Paths, drop.Destination)) return true;

            if (session.ShiftAtRelease) drop = drop with { Keys = drop.Keys | DragDropModifiers.Shift };
            var intent = ResolveSurfaceDropIntent(e.DataView, drop.Allowed, forceCopy: session.CopyOnly,
                destinationFolderPath: drop.Destination, sourcePathsOverride: session.Paths,
                probeBudget: PathOriginClassifier.DefaultDropProbeBudget, drop: drop);
            if (intent is not (FileDropIntent.Move or FileDropIntent.Copy or FileDropIntent.Shortcut) ||
                (session.CopyOnly && intent != FileDropIntent.Copy)) return true;

            string folder = SurfaceDestination;
            string widget = WidgetId;
            nint handle = _hostWindowHandle;
            var model = ViewModel;
            string? itemPath = target?.Path;
            string? stackKey = (target as WidgetStackItem)?.StackKey;
            var originalTarget = CaptureImportTarget();
            bool SameTarget()
            {
                if (_isDisposed || !IsLoaded || _hostWindowHandle != handle ||
                    !ReferenceEquals(model, ViewModel) || !IsCurrentImportTarget(originalTarget, null) ||
                    !AllowsNavigationDrop(target) || !ManagedPath.Same(folder, SurfaceDestination))
                    return false;
                return target switch
                {
                    null => ManagedPath.Same(drop.Destination, folder),
                    FolderNavigationDrop navigation => ManagedPath.Same(navigation.Path, drop.Destination),
                    WidgetStackItem stack => stack.StackKey == stackKey &&
                        ReferenceEquals(ViewModel.FindStackByKey(stack.StackKey), stack) &&
                        ManagedPath.Same(folder, drop.Destination),
                    _ => model.Items.Contains(target) && target.Path == itemPath &&
                        ItemDropBehaviorPolicy.TryGetFolderDropDestinationPath(target, out var destination) &&
                        ManagedPath.Same(destination, drop.Destination)
                };
            }

            return NativeFileOleSession.TryReceive(e, widget, receiver == 0 ? handle : receiver, SameTarget, async batch =>
            {
                if (_isImportBusy || HasTransferConflict(session.Paths, drop.Destination)) return false;
                var handoff = new HostFileDrop(batch, SameTarget, target);
                _pendingNativeDropInsertionIndex = insertion;
                _pendingNativeDropInsertionAnchor = anchor;
                try
                {
                    return await ImportNativeDroppedFilesAsync(session.Paths, false,
                        targetItem: target, forcedIntent: intent, allowedEffects: session.Allowed,
                        itemOrigins: batch.Files.Select(file => file.OriginKind).ToArray(),
                        preferredStackMemberIndex: memberIndex, sourceWidgetIdOverride: session.WidgetId,
                        handoff: handoff);
                }
                finally { ClearPendingNativeDropInsertion(); }
            }, drop.Destination, rejected: ShowUnavailableDropFeedback);
        }
        catch (Exception ex)
        {
            App.Log($"[DragC] stage=InternalError session={session.Id} hr={ex.HResult:X8}");
            return true;
        }
        finally { ResetDragPayloadCache(); }
    }

    private bool RouteLocalRecycle(DragEventArgs e, DragPayloadSnapshot payload, WidgetItem bin, bool popover)
    {
        if (NativeFileOleSession.Current is not { } session) return NativeFileOleSession.IsRetired(e);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        string path = bin.Path;
        string widget = WidgetId;
        var model = ViewModel;
        var generation = _openStateGeneration;
        var owner = popover ? ActiveStackPopoverWindowHandle : _hostWindowHandle;
        if (!Win10FileDragPolicy.LocalForm(path) || FileDragSelectionStamp.Capture([path]) is not { } shortcut ||
            NamespaceShortcutHelper.Resolve(path).Kind != NamespaceShortcutKind.RecycleBin)
        {
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            return true;
        }
        bool CurrentBin() => !_isDisposed && IsLoaded && !_isImportBusy && generation == _openStateGeneration &&
            ReferenceEquals(model, ViewModel) && WidgetId == widget && model.Items.Contains(bin) &&
            bin.Path == path && NamespaceShortcutHelper.ResolveKind(bin) == NamespaceShortcutKind.RecycleBin &&
            owner == (popover ? ActiveStackPopoverWindowHandle : _hostWindowHandle) &&
            FileDragSelectionStamp.IsSame([path], shortcut);
        try
        {
            if (!MatchesLocalSession(session, payload) || !RecycleDropPolicy.AllowsBatch(session.Paths, path) ||
                session.Stamp == null || HasTransferConflict(session.Paths, null)) return true;
            return NativeFileOleSession.TryReceive(e, widget, owner, CurrentBin, async _ =>
            {
                var deleted = await DeleteDroppedFilesForBinAsync(session.Paths, path, session.Stamp, CurrentBin);
                if (deleted.Length > 0 && widget != session.WidgetId)
                    await NotifyFolderDropMovedOutAsync(deleted, session.WidgetId, false);
                return deleted.Length > 0;
            }, recycle: true);
        }
        finally { ResetExternalDropPreview(); ResetDragPayloadCache(); }
    }

    private bool RouteLocalLaunch(DragEventArgs e, DragPayloadSnapshot payload, object sender,
        WidgetItem launch, bool popover)
    {
        if (NativeFileOleSession.Current is not { } session) return NativeFileOleSession.IsRetired(e);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        var owner = popover ? ActiveStackPopoverWindowHandle : _hostWindowHandle;
        string path = launch.Path;
        var generation = _openStateGeneration;
        bool SameShortcut() => !_isDisposed && IsLoaded && generation == _openStateGeneration &&
            owner == (popover ? ActiveStackPopoverWindowHandle : _hostWindowHandle) &&
            TryGetLaunchDropTarget(sender, out _, out var live) && ReferenceEquals(launch, live) && live.Path == path;
        try
        {
            if (!MatchesLocalSession(session, payload) || !Win10FileDragPolicy.LocalForm(path) ||
                FileDragSelectionStamp.Capture([path]) is not { } shortcut) return true;
            return NativeFileOleSession.TryReceive(e, WidgetId, owner, SameShortcut, async batch =>
            {
                if (!FileDragSelectionStamp.IsSame([path], shortcut)) return false;
                MarkNativeLaunchConsumed();
                var outcome = await ShortcutFileLauncher.LaunchWithFilesAsync(path,
                    batch.Files.Select(file => file.Path).ToArray(), owner, _lifetimeCancellation.Token);
                if (!outcome.MayHaveLaunched() && !_isDisposed) ShowShortcutLaunchRefusedFeedback(launch.Name);
                return outcome.MayHaveLaunched();
            });
        }
        finally { ResetExternalDropPreview(); ResetDragPayloadCache(); }
    }
}
