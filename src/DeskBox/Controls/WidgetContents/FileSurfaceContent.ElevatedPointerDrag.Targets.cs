using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private void NotifyStackPopoverContentTreeDetaching(UIElement? detachingSelectionHost)
    {
        if (detachingSelectionHost is not null &&
            _elevatedDragSession is { } activeSession &&
            ReferenceEquals(activeSession.CaptureHost, detachingSelectionHost) &&
            IsSessionDragButtonDown(activeSession))
        {
            activeSession.PointerCaptured = false;
            activeSession.DetachedContinueByPolling = true;
        }
    }

    internal T RunWithDialogOwner<T>(string? sourcePath, Func<IntPtr, T> operation)
    {
        using var dialog = InteractionManager?.BeginWidgetInteraction(
            "extension-confirm", WidgetInteractionKind.Choice, _hostWindowHandle);
        bool fromStackPopover = !string.IsNullOrWhiteSpace(sourcePath) &&
            _stackPopoverPopupOpen &&
            _stackPopoverItemsView?.Items
                .OfType<WidgetItem>()
                .Any(candidate => string.Equals(candidate.Path, sourcePath, StringComparison.OrdinalIgnoreCase)) == true;
        IntPtr popoverHwnd = fromStackPopover ? ActiveStackPopoverWindowHandle : IntPtr.Zero;
        if (popoverHwnd == IntPtr.Zero)
        {
            return operation(_hostWindowHandle);
        }

        long generation = _stackPopoverShowGeneration;
        if (_modalPopoverGeneration != generation)
        {
            _modalPopoverGeneration = generation;
            _modalDepth = 0;
            _restorePopoverTopMost = false;
        }
        _modalDepth++;
        TryBringStackPopoverToForeground();
        try
        {
            return operation(popoverHwnd);
        }
        finally
        {
            if (_modalPopoverGeneration == generation && --_modalDepth == 0 &&
                _stackPopoverShowGeneration == generation)
            {
                SchedulePopoverDismissIfDeactivated();
            }
        }
    }

    private static Windows.Graphics.RectInt32 ResolveClampedStackPopoverBounds(
        int left,
        int top,
        double dipWidth,
        double dipHeight,
        double initialScale)
    {
        int probeX = left + (int)Math.Round((dipWidth * initialScale) / 2);
        int probeY = top + (int)Math.Round((dipHeight * initialScale) / 2);
        double targetScale = Math.Max(0.5, DeskBox.Platform.Win32Helper.GetDpiScaleForPoint(probeX, probeY));
        int widthPx = StackPopoverPixelCalculator.ToCoveringPhysicalPixels(dipWidth, targetScale);
        int heightPx = StackPopoverPixelCalculator.ToCoveringPhysicalPixels(dipHeight, targetScale);
        if (DeskBox.Platform.Win32Helper.TryGetMonitorWorkArea(
                probeX,
                probeY,
                out _,
                out DeskBox.Platform.Win32Helper.RECT workArea))
        {
            int marginPx = Math.Max(4, (int)Math.Round(8 * targetScale));
            int minLeft = workArea.Left + marginPx;
            int maxLeft = Math.Max(minLeft, workArea.Right - widthPx - marginPx);
            int minTop = workArea.Top + marginPx;
            int maxTop = Math.Max(minTop, workArea.Bottom - heightPx - marginPx);
            left = Math.Clamp(left, minLeft, maxLeft);
            top = Math.Clamp(top, minTop, maxTop);
        }

        return new Windows.Graphics.RectInt32(left, top, widthPx, heightPx);
    }

    private string EvaluateOtherQuickCapturePopoutHover(
        ElevatedPointerDragSession session,
        QuickCapturePopoutWindow popoutWindow,
        out bool canDrop)
    {
        if (session.SourcePaths.Length == 0 || popoutWindow.IsClosed)
        {
            canDrop = false;
            session.Route = ElevatedDragTargetRoute.Blocked;
            return string.Empty;
        }

        session.HoveredQuickCapturePopoutWindow = popoutWindow;
        session.Route = ElevatedDragTargetRoute.OtherQuickCapturePopoutWindow;
        canDrop = true;
        return T("Widget.Compact.QuickCaptureDropHint");
    }

    private async Task ReconcilePartialElevatedOutboundResultsAsync(
        IReadOnlyList<FileService.FileTransferResult> completedResults,
        bool move,
        bool isDesktop,
        IReadOnlyDictionary<string, HashSet<string>?> preExistingMergeSnapshots)
    {
        if (completedResults.Count == 0)
        {
            return;
        }

        string[] destinations = completedResults
            .Select(static item => item.DestinationPath)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (isDesktop && destinations.Length > 0)
        {
            SuppressDesktopDragOutArrivals(destinations);
        }

        if (!move)
        {
            return;
        }

        await ViewModel.RecordSubfolderMoveUndoAsync(
            completedResults,
            preExistingMergeSnapshots,
            sourceWidgetId: WidgetId);
    }

    private async Task StageElevatedOutboundClipboardAsync(string[] validPaths)
    {
        if (validPaths.Length == 0)
        {
            return;
        }

        string clipboardText = string.Join(Environment.NewLine, validPaths);
        var request = Platform.ClipboardAccess.BeginWrite();
        bool shellClipboardSet =
            await ShellClipboardHelper.TrySetFileDropListAsync(validPaths, cut: false, request: request);
        if (!shellClipboardSet)
        {
            var package = new DataPackage
            {
                RequestedOperation = DataPackageOperation.Copy,
            };
            IReadOnlyList<IStorageItem> storageItems =
                await _fileService.GetStorageItemsAsync(validPaths);
            if (!FileItemDragPackage.TrySetCompleteStorageItems(package, storageItems, validPaths.Length))
            {
                ShowFeedback(new WidgetFeedbackRequest(T("Widget.Error.ClipboardWrite"),
                    WidgetFeedbackSeverity.Warning, "elevated-outbound-clipboard-incomplete"));
                App.Log($"[DragProtocol] stage=ElevatedOutboundClipboardIncomplete expected={validPaths.Length} resolved={storageItems.Count}");
                return;
            }

            package.Properties["DeskBoxSourceWidgetId"] = WidgetId;
            package.Properties["DeskBoxSourcePaths"] = validPaths;
            if (!await Platform.ClipboardAccess.TryWriteAsync(package, request: request))
            {
                ShowFeedback(new(T("Widget.Error.ClipboardWrite"), WidgetFeedbackSeverity.Error, "file-drag-copy"));
                return;
            }
        }

        DeskBoxClipboardWriteScope.MarkWrite(text: clipboardText, paths: validPaths);
        _cutClipboardPaths = [];
        ApplyCutState();
        ShowFeedback(new WidgetFeedbackRequest(
            _localizationService.Format(
                "Widget.ElevatedDragOut.BridgeClipboardReady",
                validPaths.Length),
            WidgetFeedbackSeverity.Info,
            "elevated-outbound-clipboard-bridge"));
        App.Log(
            $"[DragProtocol] stage=ElevatedOutboundClipboardStaged widget={WidgetId} " +
            $"count={validPaths.Length} shell={shellClipboardSet}");
    }
}
