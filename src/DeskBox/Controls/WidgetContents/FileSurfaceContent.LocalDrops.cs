using DeskBox.Platform;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    // Never await WinRT materialization or a file operation inside our own
    // synchronous OLE loop. This branch only runs for this live drag source.
    private bool RouteLocalFileDrop(DragEventArgs e, DragPayloadSnapshot payload,
        SurfaceDropInput drop, WidgetItem? target = null, int? insertion = null,
        WidgetVisibleInsertionAnchor? anchor = null)
    {
        if (NativeFileOleSession.Current is not { } session) return false;
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        try
        {
            if (_isDisposed || _isImportBusy || _isFolderNavigationOperationActive ||
                !string.Equals(payload.DragSessionId, session.Id, StringComparison.Ordinal) ||
                !string.Equals(payload.SourceWidgetId, session.WidgetId, StringComparison.Ordinal) ||
                !session.IsReleaseTarget(_hostWindowHandle) ||
                !session.Observe(e.DataView) ||
                !payload.Paths.SequenceEqual(session.Paths, StringComparer.OrdinalIgnoreCase) ||
                !drop.Allowed.HasFlag(DataPackageOperation.Copy) ||
                HasTransferConflict(session.Paths, drop.Destination))
            {
                App.Log($"[DragC] stage=InternalRejected session={session.Id} reason=target-or-payload");
                return true;
            }
            var intent = ResolveSurfaceDropIntent(e.DataView, drop.Allowed, forceCopy: session.Allowed == 1,
                destinationFolderPath: target is null ? null : drop.Destination,
                sourcePathsOverride: session.Paths,
                probeBudget: PathOriginClassifier.DefaultDropProbeBudget, drop: drop);
            if (intent is not (FileDropIntent.Move or FileDropIntent.Copy or FileDropIntent.Shortcut) ||
                (session.Allowed == 1 && intent != FileDropIntent.Copy)) return true;
            string folder = SurfaceDestination;
            string widget = WidgetId;
            nint handle = _hostWindowHandle;
            var model = ViewModel;
            string? itemPath = target?.Path;
            // Copy acknowledges receipt only. No permission to remove a source
            // is sent to the shell. The accepted target starts its own transfer.
            if (!session.Defer(widget, async () =>
            {
                if (_isDisposed || _isImportBusy || _isFolderNavigationOperationActive ||
                    _hostWindowHandle != handle || !ReferenceEquals(model, ViewModel) || WidgetId != widget ||
                    !string.Equals(folder, SurfaceDestination, StringComparison.OrdinalIgnoreCase) ||
                    (target != null && (!ViewModel.Items.Contains(target) || target.Path != itemPath ||
                        !ItemDropBehaviorPolicy.TryGetFolderDropDestinationPath(target, out var destination) ||
                        !string.Equals(destination, drop.Destination, StringComparison.OrdinalIgnoreCase))) ||
                    HasTransferConflict(session.Paths, drop.Destination) ||
                    !FileDragSelectionStamp.IsUnchangedLocalBatch(session.Paths, session.Stamp))
                    return false;
                _pendingNativeDropInsertionIndex = insertion;
                _pendingNativeDropInsertionAnchor = anchor;
                try
                {
                    return await ImportNativeDroppedFilesAsync(session.Paths, false,
                        targetItem: target, forcedIntent: intent, allowedEffects: session.Allowed,
                        sourceWidgetIdOverride: session.WidgetId);
                }
                finally { ClearPendingNativeDropInsertion(); }
            })) return true;
            e.AcceptedOperation = DataPackageOperation.Copy;
            App.Log($"[DragC] stage=InternalQueued session={session.Id} widget={WidgetId} folder={target != null} intent={intent}");
        }
        catch (Exception ex)
        {
            App.Log($"[DragC] stage=InternalError session={session.Id} hr={ex.HResult:X8} message={ex.Message}");
        }
        finally { ResetDragPayloadCache(); }
        return true;
    }

    private bool RejectUnsupportedLocalDrop(DragEventArgs e)
    {
        if (NativeFileOleSession.Current is not { } session) return false;
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        ResetDragPayloadCache();
        App.Log($"[DragC] stage=InternalRejected session={session.Id} reason=unsupported");
        return true;
    }
}
