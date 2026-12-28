using DeskBox.Services.DragDrop;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private string? _lastRenderedDetailSignature;

    internal bool HasActiveOutboundDrag => _isInternalQuickCaptureDrag;

    internal event EventHandler? OutboundDragCompleted;

    private void ClearStaleQuickCaptureOutboundDrag(bool raiseCompleted)
    {
        bool wasDragging = _isInternalQuickCaptureDrag;
        FileDragSourceGuardDataObject.ClearActiveManagedRoot();
        ResetInternalQuickCaptureDrag();
        if (wasDragging && raiseCompleted)
        {
            OutboundDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string ComputeDetailRenderSignature(QuickCaptureItemViewModel? item)
    {
        if (item is null)
        {
            return string.Empty;
        }

        string attachmentsKey = item.Attachments.Count == 0
            ? string.Empty
            : string.Join(
                "|",
                item.Attachments.Select(a => $"{a.Id}:{a.FilePath}"));
        return $"{item.Id}\u001F{item.AppearancePreset}\u001F{item.ContentFormat}\u001F{item.IsPinned}\u001F{item.ImagePath}\u001F{item.Body}\u001F{attachmentsKey}";
    }

    private void RecordRenderedDetailSignature(QuickCaptureItemViewModel? item)
    {
        _lastRenderedDetailSignature = ComputeDetailRenderSignature(item);
    }

    private bool HasRenderedDetailSignatureChanged(QuickCaptureItemViewModel item) =>
        !string.Equals(
            _lastRenderedDetailSignature,
            ComputeDetailRenderSignature(item),
            StringComparison.Ordinal);

    private bool TryResolveQuickCaptureListReorderTarget(
        Point listPosition,
        out Border? targetBorder,
        out QuickCaptureItemViewModel? targetItem,
        out bool insertAfter)
    {
        targetBorder = null;
        targetItem = null;
        insertAfter = false;
        if (!_internalQuickCaptureDragCanReorder ||
            !ViewModel.CanReorderVisibleItems ||
            string.IsNullOrWhiteSpace(_draggedQuickCaptureItemId) ||
            _internalQuickCaptureDragView != ViewModel.SelectedView)
        {
            return false;
        }

        return ListReorderGeometry.TryResolveRealizedListTarget(
            ItemsList,
            "QuickCaptureSurfaceItemRoot",
            listPosition.Y,
            static _ => true,
            out targetBorder,
            out targetItem,
            out insertAfter);
    }

    private void ItemsList_DragOver(object sender, DragEventArgs e)
    {
        if (!_isInternalQuickCaptureDrag)
        {
            return;
        }

        e.Handled = true;
        if (TryResolveQuickCaptureListReorderTarget(
                e.GetPosition(ItemsList),
                out Border? targetBorder,
                out _,
                out bool insertAfter) &&
            targetBorder is not null)
        {
            e.AcceptedOperation =
                DeskBoxDragData.ResolveInternalMetadataOperation(
                    e.AllowedOperations);
            e.DragUIOverride.IsGlyphVisible = true;
            ApplyQuickCaptureReorderDropState(
                targetBorder,
                active: true,
                insertAfter);
            return;
        }

        e.AcceptedOperation = DataPackageOperation.None;
        ClearQuickCaptureReorderDropState();
    }

    private void ItemsList_DragLeave(object sender, DragEventArgs e)
    {
        if (_isInternalQuickCaptureDrag)
        {
            ClearQuickCaptureReorderDropState();
        }
    }

    private async void QuickCaptureItem_Drop(
        object sender,
        DragEventArgs e)
    {
        if (sender is not Border
            {
                DataContext: QuickCaptureItemViewModel item
            } border)
        {
            return;
        }

        if (_isInternalQuickCaptureDrag)
        {
            await DropQuickCaptureItemAtRowAsync(border, item, e);
            return;
        }

        if (!DeskBoxDragData.HasDroppedFiles(e.DataView))
        {
            return;
        }

        e.Handled = true;
        ApplyQuickCaptureItemDropState(border, active: false);
        if (NativeFileOleSession.Current != null)
        {
            var model = ViewModel;
            string rowId = item.Id;
            NativeFileOleSession.TryReceive(e, WidgetId, NativeFileOleSession.Host(this),
                () => !_isDisposed && IsLoaded && border.IsLoaded && ReferenceEquals(model, ViewModel) &&
                    ReferenceEquals(border.DataContext, item) && item.Id == rowId,
                batch => ImportNativeDroppedFilesAsync(batch.Files, item));
            return;
        }
        if (NativeFileOleSession.IsRetired(e)) return;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        var deferral = e.GetDeferral();
        try
        {
            using DroppedFileBatch batch = await DeskBoxDragData.TryGetDroppedFilesAsync(e.DataView);
            QuickCaptureItemViewModel? updated = await ViewModel.AddAttachmentsAsync(item, batch.Files);
            e.AcceptedOperation = updated is null
                ? DataPackageOperation.None
                : DeskBoxDragData.GetFileAssociationDropCompletionOperation(e.DataView, allowedOperations, WidgetId);
            if (updated is not null)
            {
                RefreshOpenDetailIfMatchingTarget(updated);
                RaiseFeedback(
                    T("QuickCapture.Dropped"),
                    WidgetFeedbackSeverity.Success,
                    "quick-attach");
            }
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetSurface] Quick Capture item drop failed " +
                $"id={WidgetId}: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
            RaiseFeedback(
                T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-attach-error");
        }
        finally
        {
            ApplyQuickCaptureItemDropState(border, active: false);
            deferral.Complete();
        }
    }

    private async void ItemsList_Drop(object sender, DragEventArgs e)
    {
        if (!_isInternalQuickCaptureDrag)
        {
            return;
        }

        e.Handled = true;
        if (TryResolveQuickCaptureListReorderTarget(
                e.GetPosition(ItemsList),
                out Border? targetBorder,
                out QuickCaptureItemViewModel? targetItem,
                out bool insertAfter) &&
            targetBorder is not null &&
            targetItem is not null)
        {
            await DropQuickCaptureItemAtBoundaryAsync(
                targetBorder,
                targetItem,
                insertAfter,
                e);
            return;
        }

        e.AcceptedOperation = DataPackageOperation.None;
        ClearQuickCaptureReorderDropState();
    }

    private bool CanStartElevatedQuickCaptureReorder() =>
        !_isDisposed && ViewModel.CanReorderVisibleItems;

    private async Task CommitElevatedQuickCaptureReorderAsync(
        QuickCaptureItemViewModel draggedItem,
        QuickCaptureItemViewModel targetItem,
        bool insertAfter)
    {
        if (_isDisposed || !CanStartElevatedQuickCaptureReorder())
        {
            return;
        }

        QuickCaptureViewMode dragView = ViewModel.SelectedView;
        int targetIndex = QuickCaptureDragPackage.ResolveManualDropTargetIndex(
            ViewModel.Items,
            draggedItem.Id,
            targetItem.Id,
            insertAfter);
        if (targetIndex < 0)
        {
            return;
        }

        QuickCaptureItemViewModel? liveDragged = ViewModel.Items.FirstOrDefault(
            entry => string.Equals(entry.Id, draggedItem.Id, StringComparison.Ordinal));
        if (liveDragged is null)
        {
            return;
        }

        if (dragView == QuickCaptureViewMode.Pinned)
        {
            await ViewModel.MovePinnedItemToIndexAsync(liveDragged, targetIndex);
        }
        else
        {
            await ViewModel.MoveItemAsync(liveDragged, targetIndex);
        }

        await ViewModel.RefreshItemsAsync();
    }

    private void ApplyQuickCaptureReorderDropState(
        Border border,
        bool active,
        bool insertAfter)
    {
        if (active &&
            _activeReorderDropBorder is { } previousBorder &&
            !ReferenceEquals(previousBorder, border))
        {
            ResetQuickCaptureReorderBorder(previousBorder);
        }

        if (active)
        {
            border.BorderBrush = new SolidColorBrush(NeutralInteractionBrush.Line(border));
            border.BorderThickness = insertAfter
                ? new Thickness(0, 0, 0, 2)
                : new Thickness(0, 2, 0, 0);
            _activeReorderDropBorder = border;
            return;
        }

        ResetQuickCaptureReorderBorder(border);
        if (ReferenceEquals(_activeReorderDropBorder, border))
        {
            _activeReorderDropBorder = null;
        }
    }

    private void ClearQuickCaptureReorderDropState()
    {
        if (_activeReorderDropBorder is not { } border)
        {
            return;
        }

        _activeReorderDropBorder = null;
        ResetQuickCaptureReorderBorder(border);
    }

    private void ResetQuickCaptureReorderBorder(Border border)
    {
        border.BorderBrush = new SolidColorBrush(Colors.Transparent);
        border.BorderThickness = new Thickness(0);
        ApplyItemSelectionFocusVisual(border, HasOwnerKeyboardFocus());
    }

    private void ApplyQuickCaptureItemDropState(
        Border border,
        bool active)
    {
        if (active)
        {
            border.Background = new SolidColorBrush(NeutralInteractionBrush.Fill(border));
            border.BorderBrush = new SolidColorBrush(NeutralInteractionBrush.Line(border));
            border.BorderThickness = new Thickness(1);
            return;
        }

        border.BorderBrush = new SolidColorBrush(Colors.Transparent);
        border.BorderThickness = new Thickness(0);
        ApplyQuickCaptureItemMaterialSurface(
            border,
            border.DataContext as QuickCaptureItemViewModel);
    }

    private static bool IsPointWithinElement(FrameworkElement? element, UIElement reference, Point pointInReference)
    {
        if (element is null ||
            element.Visibility != Visibility.Visible ||
            !double.IsFinite(element.ActualWidth) ||
            !double.IsFinite(element.ActualHeight) ||
            element.ActualWidth <= 0 ||
            element.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            Point topLeft = element.TransformToVisual(reference).TransformPoint(default);
            return pointInReference.X >= topLeft.X &&
                   pointInReference.X <= topLeft.X + element.ActualWidth &&
                   pointInReference.Y >= topLeft.Y &&
                   pointInReference.Y <= topLeft.Y + element.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private Point? TryMapScreenPointToControl(int? screenX, int? screenY, IntPtr hostHwnd)
    {
        if (screenX is not int sx ||
            screenY is not int sy ||
            hostHwnd == IntPtr.Zero ||
            !IsLoaded ||
            XamlRoot is null)
        {
            return null;
        }

        var clientPoint = new Win32Helper.POINT { X = sx, Y = sy };
        if (!Win32Helper.ScreenToClient(hostHwnd, ref clientPoint))
        {
            return null;
        }

        double scale = XamlRoot.RasterizationScale > 0 ? XamlRoot.RasterizationScale : 1.0;
        Point rootDip = new(clientPoint.X / scale, clientPoint.Y / scale);
        if (XamlRoot.Content is UIElement rootContent)
        {
            try
            {
                return rootContent.TransformToVisual(this).TransformPoint(rootDip);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private async Task<bool> TryRouteDroppedFilesToActiveSurfaceAsync(
        IReadOnlyList<DroppedFilePath> files,
        Point? dropPointInControl)
    {
        if (files.Count == 0 || _isDisposed)
        {
            return false;
        }

        bool overInlineComposer = _isInlineComposerOpen &&
            dropPointInControl is { } inlinePt &&
            IsPointWithinElement(InlineComposerCard, this, inlinePt);
        if (overInlineComposer)
        {
            int added = 0;
            foreach (DroppedFilePath file in files)
            {
                if (await TryAddPendingDropAttachmentAsync(_pendingInlineAttachments, file))
                {
                    added++;
                }
            }

            if (added > 0)
            {
                RefreshInlineComposerAttachments();
                RaiseFeedback(
                    T("QuickCapture.Dropped"),
                    WidgetFeedbackSeverity.Success,
                    "quick-inline-attach");
                return true;
            }

            return false;
        }

        bool overDetailSurface =
            (!_isDualPane && _showDetailInSinglePane) ||
            (dropPointInControl is { } detailPt && IsPointWithinElement(DetailPage, this, detailPt));
        if (!overDetailSurface)
        {
            return false;
        }

        if (_isCreatingDetail || _detailItem is null)
        {
            if (!_isCreatingDetail)
            {
                return false;
            }

            int staged = 0;
            foreach (DroppedFilePath file in files)
            {
                if (await TryAddPendingDropAttachmentAsync(_pendingDetailAttachments, file))
                {
                    staged++;
                }
            }

            if (staged > 0)
            {
                MarkDetailDirty();
                RefreshDetailAttachments();
                RefreshDetailPresentation();
                RaiseFeedback(
                    T("QuickCapture.Dropped"),
                    WidgetFeedbackSeverity.Success,
                    "quick-detail-draft-attach");
                return true;
            }

            return false;
        }

        QuickCaptureItemViewModel? updated = await ViewModel.AddAttachmentsAsync(_detailItem, files);
        if (updated is null)
        {
            return false;
        }

        _detailItem = updated;
        RefreshDetailAttachments();
        RefreshDetailPresentation();
        RecordRenderedDetailSignature(_detailItem);
        RaiseFeedback(
            T("QuickCapture.Dropped"),
            WidgetFeedbackSeverity.Success,
            "quick-detail-attach");
        return true;
    }

    private static async Task<bool> TryAddPendingDropAttachmentAsync(
        List<DroppedFilePath> pending,
        DroppedFilePath file)
    {
        DroppedFilePath staged = await StageDropFileForPendingAttachmentAsync(file);
        // The fallback entry still belongs to the drop batch. The pending
        // draft must never keep it beyond the batch's lifetime.
        if (string.IsNullOrWhiteSpace(staged.Path) ||
            (file.IsProviderTemporary && string.Equals(file.Path, staged.Path, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (pending.Any(existing =>
                string.Equals(existing.Path, staged.Path, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        pending.Add(staged);
        return true;
    }

    /// <summary>
    /// A drop batch owns the staging directory behind provider-temporary files
    /// (materialized streams, archive/cache staging) and deletes it as soon as
    /// the batch is disposed. A file that is only staged for a later save must be
    /// re-staged into the Quick Capture paste temp directory first: pending
    /// attachments live there until the view model copies them into managed
    /// storage and removes them on save.
    /// </summary>
    internal static async Task<DroppedFilePath> StageDropFileForPendingAttachmentAsync(
        DroppedFilePath file)
    {
        if (!file.IsProviderTemporary ||
            string.IsNullOrWhiteSpace(file.Path))
        {
            return file;
        }

        try
        {
            string stagedPath = await Task.Run(() =>
            {
                string destination = FileService.GetAvailablePath(
                    Path.Combine(
                        QuickCaptureWidgetViewModel.GetQuickCapturePasteTempDirectory(),
                        Path.GetFileName(file.Path)));
                ClipboardStorageFileOps.CopyFileOverwrite(file.Path, destination);
                return destination;
            });
            return new DroppedFilePath(stagedPath, file.DisplayName, ForceManagedCopy: true);
        }
        catch (Exception ex)
        {
            // Staging failed: hand on the original entry so the save path sees
            // the same input it would have seen without re-staging.
            App.Log($"[WidgetSurface] Quick Capture pending attachment staging failed: {ex.Message}");
            return file;
        }
    }

    private void RefreshOpenDetailIfMatchingTarget(QuickCaptureItemViewModel? updatedItem)
    {
        if (updatedItem is null ||
            _detailItem is null ||
            !string.Equals(_detailItem.Id, updatedItem.Id, StringComparison.Ordinal))
        {
            return;
        }

        _detailItem = updatedItem;
        RefreshDetailAttachments();
        RefreshDetailPresentation();
        RecordRenderedDetailSignature(_detailItem);
    }

    internal static bool CanImportExternalDrop(DataPackageView? dataView)
    {
        if (dataView is null)
        {
            return false;
        }

        return DeskBoxDragData.TryGetTodoDragItems(dataView) is { Count: > 0 } ||
               DeskBoxDragData.HasDroppedFiles(dataView) ||
               dataView.Contains(DeskBoxDragData.TextFormat) ||
               dataView.Contains(StandardDataFormats.Text) ||
               dataView.Contains(StandardDataFormats.WebLink);
    }

    internal async Task<bool> ImportExternalDropAsync(DataPackageView? dataView)
    {
        if (dataView is null || _isDisposed)
        {
            return false;
        }

        DataPackageOperation op = await ImportExternalDropCoreAsync(
            dataView,
            DataPackageOperation.Copy | DataPackageOperation.Move | DataPackageOperation.Link);
        return op != DataPackageOperation.None;
    }

    private Task<DataPackageOperation> ImportExternalDropCoreAsync(
        DataPackageView dataView,
        DataPackageOperation allowedOperations) =>
        ImportExternalDropCoreAsync(dataView, allowedOperations, dropPointInControl: null);

    private async Task<DataPackageOperation> ImportExternalDropCoreAsync(
        DataPackageView dataView,
        DataPackageOperation allowedOperations,
        Point? dropPointInControl)
    {
        if (DeskBoxDragData.TryGetTodoDragItems(dataView) is { Count: > 0 } todoItems)
        {
            int imported = await ViewModel.ImportTodoItemsAsync(todoItems);
            if (imported <= 0)
            {
                return DataPackageOperation.None;
            }

            RaiseFeedback(
                T("QuickCapture.Dropped"),
                WidgetFeedbackSeverity.Success,
                "quick-todo-drop");
            return allowedOperations.HasFlag(DataPackageOperation.Copy)
                ? DataPackageOperation.Copy
                : DeskBoxDragData.ResolveInternalMetadataOperation(allowedOperations);
        }

        if (DeskBoxDragData.HasDroppedFiles(dataView))
        {
            using DroppedFileBatch batch =
                await DeskBoxDragData.TryGetDroppedFilesAsync(dataView);
            if (await TryRouteDroppedFilesToActiveSurfaceAsync(batch.Files, dropPointInControl))
            {
                return DeskBoxDragData.GetFileAssociationDropCompletionOperation(dataView, allowedOperations, WidgetId);
            }

            QuickCaptureItemViewModel? created =
                await ViewModel.AddItemWithAttachmentsAsync(batch.Files);
            if (created is null)
            {
                return DataPackageOperation.None;
            }

            RaiseFeedback(
                T("QuickCapture.Dropped"),
                WidgetFeedbackSeverity.Success,
                "quick-drop");
            return DeskBoxDragData.GetFileAssociationDropCompletionOperation(dataView, allowedOperations, WidgetId);
        }

        string? text = await DeskBoxDragData.TryGetTextAsync(dataView);
        if (!string.IsNullOrWhiteSpace(text))
        {
            QuickCaptureWriteResult result = await ViewModel.AddTextAsync(text);
            ReportBodyTruncation(result);
            if (result.Saved)
            {
                RaiseFeedback(
                    T("QuickCapture.Dropped"),
                    WidgetFeedbackSeverity.Success,
                    "quick-drop");
                return DataPackageOperation.Copy;
            }
        }

        return DataPackageOperation.None;
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (_isInternalQuickCaptureDrag)
        {
            ClearQuickCaptureReorderDropState();
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }

        if (!CanImportExternalDrop(e.DataView))
        {
            return;
        }

        if (DeskBoxDragData.TryGetTodoDragItems(e.DataView) is { Count: > 0 })
        {
            e.AcceptedOperation = e.AllowedOperations.HasFlag(DataPackageOperation.Copy)
                ? DataPackageOperation.Copy
                : DeskBoxDragData.ResolveInternalMetadataOperation(e.AllowedOperations);
            e.DragUIOverride.IsContentVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = T("Widget.Compact.QuickCaptureDropHint");
            e.Handled = true;
            return;
        }

        bool hasFiles = DeskBoxDragData.HasDroppedFiles(e.DataView);
        e.AcceptedOperation = hasFiles
            ? DeskBoxDragData.GetFileAssociationOperation(
                e.DataView,
                e.AllowedOperations)
            : DataPackageOperation.Copy;
        if (hasFiles)
        {
            ApplyFileAssociationDragFeedback(e);
        }
        else
        {
            e.DragUIOverride.IsCaptionVisible = false;
        }
        e.Handled = true;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (_isInternalQuickCaptureDrag)
        {
            return;
        }

        e.Handled = true;
        Point dropPoint = e.GetPosition(this);
        if (NativeFileOleSession.Current != null)
        {
            var model = ViewModel;
            var item = _detailItem;
            bool composing = _isInlineComposerOpen, creating = _isCreatingDetail;
            bool detail = _showDetailInSinglePane, dual = _isDualPane;
            NativeFileOleSession.TryReceive(e, WidgetId, NativeFileOleSession.Host(this),
                () => !_isDisposed && IsLoaded && ReferenceEquals(model, ViewModel) &&
                    ReferenceEquals(item, _detailItem) && composing == _isInlineComposerOpen &&
                    creating == _isCreatingDetail && detail == _showDetailInSinglePane && dual == _isDualPane,
                batch => ImportNativeDroppedFilesCoreAsync(batch.Files, null, dropPoint));
            return;
        }
        if (NativeFileOleSession.IsRetired(e)) return;
        var deferral = e.GetDeferral();
        try
        {
            e.AcceptedOperation = await ImportExternalDropCoreAsync(
                e.DataView,
                e.AllowedOperations,
                dropPoint);
        }
        catch (Exception ex)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            App.Log($"[WidgetSurface] Quick Capture drop failed id={WidgetId}: {ex}");
            RaiseFeedback(
                T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-drop-error");
        }
        finally
        {
            deferral.Complete();
        }
    }
}
