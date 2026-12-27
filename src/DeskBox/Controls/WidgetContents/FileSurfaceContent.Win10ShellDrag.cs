using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using DeskBox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    internal static bool ShouldSuppressNativeShellDragVisual(
        bool hasActiveDragSession,
        bool isSurfaceReorderDragActive,
        bool isStackPopoverDragActive,
        bool isDeskBoxFileDragSnapshot,
        bool hasActiveProcessDeskBoxDrag = false) =>
        (hasActiveDragSession ||
         hasActiveProcessDeskBoxDrag ||
         isSurfaceReorderDragActive ||
         isStackPopoverDragActive ||
         isDeskBoxFileDragSnapshot);

    private static bool IsBlockedPointerDragOrigin(PointerRoutedEventArgs e) =>
        e.OriginalSource is DependencyObject source &&
        (FileItemSelectionGeometry.HasAncestor<ScrollBar>(source) ||
         FileItemSelectionGeometry.HasAncestor<ButtonBase>(source) ||
         FileItemSelectionGeometry.HasAncestor<TextBox>(source));

    private bool HandleExternalDragOutObservationAndWin10Retry(
        bool isWindows11OrLater,
        string dragOutAction,
        DataPackageOperation allowedOperations,
        DataPackageOperation dropResult,
        bool handledAsStackMembership,
        bool claimedByOtherDeskBoxWidget,
        bool win10MoveGateBlocked,
        DropReleaseSnapshot releaseSnapshot,
        ExternalDragObservation observation,
        string[] movedPaths)
    {
        bool isWin10MoveNonExplorerDrop = !claimedByOtherDeskBoxWidget &&
            (ShouldMonitorWin10MoveNonExplorerDrop(
                 isWindows11OrLater,
                 dragOutAction,
                 allowedOperations,
                 handledAsStackMembership,
                 releaseSnapshot) ||
             (win10MoveGateBlocked &&
              !isWindows11OrLater &&
              !handledAsStackMembership &&
              !releaseSnapshot.EscapePressed &&
              releaseSnapshot.TargetKind != DropTargetWindowKind.DeskBoxOwnWindow));

        bool win10MoveRejected = dropResult == DataPackageOperation.None || win10MoveGateBlocked;
        bool rejectedByNonExplorer = isWin10MoveNonExplorerDrop && win10MoveRejected;
        if (rejectedByNonExplorer && movedPaths.Length > 0)
        {
            // Arm a 15-second one-shot Copy retry for this exact file batch so
            // re-dragging immediately drops into copy-only targets (browsers,
            // third-party apps, or Explorer-hosted #32770 dialogs) without
            // changing the user's Move preference for Desktop/Explorer.
            Win10MoveCopyFallbackPolicy.Shared.ArmForRejectedPaths(movedPaths);
        }
        else if (dropResult != DataPackageOperation.None)
        {
            Win10MoveCopyFallbackPolicy.Shared.Clear();
        }

        // When our Win10 Move Target Gate already withheld the file payload and
        // the target returned None, the target never received the files: show the
        // retry hint immediately and do NOT spawn a 10-minute removal watcher
        // that would fire a false warning if the user moves the file later.
        if (win10MoveGateBlocked && dropResult == DataPackageOperation.None)
        {
            if (rejectedByNonExplorer)
            {
                ShowWin10MoveRejectedByAppHint();
            }

            return rejectedByNonExplorer;
        }

        if (observation != ExternalDragObservation.None && movedPaths.Length > 0)
        {
            DropTargetWindowKind releaseTargetKind = releaseSnapshot.TargetKind;
            Action? onSourceRemoved = isWin10MoveNonExplorerDrop
                ? () =>
                {
                    Win10MoveCopyFallbackPolicy.Shared.Clear();
                    ShowWin10MoveNonExplorerRemovalWarning();
                }
                : dropResult == DataPackageOperation.None
                    ? () => MaybeShowDragOutResultHint(
                        DataPackageOperation.Move,
                        allowedOperations,
                        observation,
                        handledAsStackMembership: false,
                        releaseTargetKind,
                        win10MoveRejectedByNonExplorer: false)
                    : null;
            Action? onFirstProbeRetained = rejectedByNonExplorer
                ? ShowWin10MoveRejectedByAppHint
                : null;
            bool forceBrief = observation == ExternalDragObservation.Brief || win10MoveGateBlocked;
            _ = ObserveExternalDragOutAsync(
                movedPaths,
                _lifetimeCancellation.Token,
                brief: forceBrief,
                onSourceRemoved: onSourceRemoved,
                onFirstProbeRetained: onFirstProbeRetained);
        }
        else if (rejectedByNonExplorer)
        {
            ShowWin10MoveRejectedByAppHint();
        }

        return rejectedByNonExplorer;
    }

    private static WidgetItem[] ExpandStackDragMembers(WidgetStackItem stack)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var members = new List<WidgetItem>(stack.Members.Count);
        foreach (WidgetItem member in stack.Members)
        {
            if (member is WidgetStackItem || string.IsNullOrWhiteSpace(member.Path))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(member.Path);
            }
            catch
            {
                continue;
            }

            if (seen.Add(fullPath))
            {
                members.Add(member);
            }
        }

        return [.. members];
    }

    /// <summary>
    /// D7: Synchronous native OLE launch drop handler for the Stack Popover's
    /// <see cref="NativeDropTarget"/>, mirroring <c>ContentWidgetWindow.NativeDragDrop</c>
    /// and using 24-hour / next-startup retention instead of a 20-second hard delete.
    /// </summary>
    private ShellDropLaunchResult HandleStackPopoverNativeLaunchDrop(
        NativeDropLaunchRequest request)
    {
        if (_isDisposed ||
            request.RightButtonDrag ||
            _stackPopoverNativeLaunchTarget is not { Path.Length: > 0 } launchTarget)
        {
            return ShellDropLaunchResult.NotAttempted;
        }

        if (ActiveDeskBoxDragRegistry.TryMatchDetailed(request.Paths, out _))
            return ShellDropLaunchResult.NotAttempted;

        if (WasLaunchConsumedRecently())
        {
            _stackPopoverNativeItemTarget = null;
            _stackPopoverNativeLaunchTarget = null;
            return ShellDropLaunchResult.AlreadyResolved;
        }

        string targetPath = launchTarget.Path;
        string appName = launchTarget.Name;
        IReadOnlyList<string> droppedPaths = request.Paths;
        bool containsTemp = request.ContainsTemporaryFiles;
        IntPtr ownerHwnd = ActiveStackPopoverWindowHandle != IntPtr.Zero
            ? ActiveStackPopoverWindowHandle
            : _hostWindowHandle;
        _stackPopoverNativeItemTarget = null;
        _stackPopoverNativeLaunchTarget = null;
        MarkNativeLaunchConsumed();
        bool closeAfterSpringDrop = ConsumeSpringLoadedPopoverDrop();
        ClearDragSessionVisualState();

        uint acknowledgement = TransferIntentEngine.LaunchEffect(request.AllowedEffects);
        if (acknowledgement == NativeDropEffectPolicy.None ||
            (request.ExpectedTargetPath is { } expected &&
             !string.Equals(targetPath, expected, StringComparison.OrdinalIgnoreCase)))
            return ShellDropLaunchResult.Refused(NativeDropEffectPolicy.None, 0);
        UiDispatch.PostAfterCallback(() =>
            _ = LaunchStackPopoverNativeDroppedFilesAsync(
                targetPath,
                appName,
                droppedPaths,
                containsTemp,
                ownerHwnd,
                closeAfterSpringDrop));
        return ShellDropLaunchResult.Launched(acknowledgement, 0);
    }

    private async Task LaunchStackPopoverNativeDroppedFilesAsync(
        string targetPath,
        string applicationName,
        IReadOnlyList<string> droppedPaths,
        bool containsTemporaryFiles,
        IntPtr ownerHwnd,
        bool closeAfterSpringDrop)
    {
        if (_isDisposed)
        {
            return;
        }

        string[] existingPaths = await Task.Run(() => droppedPaths
            .Where(static p =>
                !string.IsNullOrWhiteSpace(p) &&
                (File.Exists(p) || Directory.Exists(p)))
            .ToArray());
        if (existingPaths.Length == 0 || existingPaths.Length != droppedPaths.Count)
        {
            if (!_isDisposed)
            {
                ShowShortcutLaunchRefusedFeedback(applicationName);
            }

            if (containsTemporaryFiles)
            {
                _ = Task.Run(() => NativeDropMaterializationWorker.CleanupVirtualDropDirectories(droppedPaths));
            }

            if (closeAfterSpringDrop && _stackPopoverPopupOpen)
            {
                HideStackPopoverForReuse(restoreOwnerForeground: false);
            }

            return;
        }

        ShellLaunchOutcome outcome = await ShortcutFileLauncher.LaunchWithFilesAsync(
            targetPath,
            existingPaths,
            ownerHwnd,
            _lifetimeCancellation.Token);
        if (outcome.MayHaveLaunched() && containsTemporaryFiles)
        {
            _ = Task.Run(() => DropStagingFileOps.MarkStagingBatchLaunchedRetention(droppedPaths));
        }
        else if (containsTemporaryFiles)
        {
            _ = Task.Run(() => NativeDropMaterializationWorker.CleanupVirtualDropDirectories(droppedPaths));
        }

        if (outcome == ShellLaunchOutcome.Failed && !_isDisposed)
        {
            ShowShortcutLaunchRefusedFeedback(applicationName);
        }

        if (closeAfterSpringDrop && _stackPopoverPopupOpen)
        {
            HideStackPopoverForReuse(restoreOwnerForeground: false);
        }
    }

    private readonly List<string> _lastImportDestinationPaths = [];

    private WidgetItem[] SelectImportedStackItems(IReadOnlySet<string> preExistingNormalizedPaths) =>
        StackDropCommitHelper.SelectImportedItemsForStack(
            ViewModel.Items,
            preExistingNormalizedPaths,
            _lastImportDestinationPaths);

    private string SynchronizeResolvedStackKeyAndInsertMembers(
        string targetStackKey,
        WidgetItem[] committedItems,
        int? preferredStackMemberIndex,
        WidgetStackItem? fallbackStack = null)
    {
        string resolvedStackKey = StackDropCommitHelper.ResolveEffectiveStackKey(
            targetStackKey,
            ViewModel.LastResolvedStackKey);
        if (string.Equals(_stackPopoverKey, targetStackKey, StringComparison.Ordinal))
        {
            _stackPopoverKey = resolvedStackKey;
        }

        if (preferredStackMemberIndex is { } stackMemberIndex &&
            (ViewModel.FindStackByKey(resolvedStackKey) ?? fallbackStack) is { } updatedStack)
        {
            ApplyImportedStackMemberInsertion(
                updatedStack,
                committedItems,
                stackMemberIndex);
        }

        return resolvedStackKey;
    }

    private bool DetachStackItemsToSurfaceIndex(
        string sourceStackKey,
        WidgetItem[] detachItems,
        int detachInsertionIndex)
    {
        bool removed = false;
        ApplyStackProjectionChange(() =>
        {
            removed = detachInsertionIndex < 0
                ? ViewModel.RemoveItemsFromStack(sourceStackKey, detachItems)
                : ViewModel.DetachStackItemsToVisibleIndex(
                    sourceStackKey,
                    detachItems,
                    detachInsertionIndex);
        });
        return removed;
    }

    private void ShowCollapsedStackRecycleBinBlockedFeedback()
    {
        ShowFeedback(new WidgetFeedbackRequest(
            T("Widget.DropBlocked.CollapsedStackRecycleBin"),
            WidgetFeedbackSeverity.Warning,
            "collapsed-stack-recycle-bin-blocked"));
    }
}
