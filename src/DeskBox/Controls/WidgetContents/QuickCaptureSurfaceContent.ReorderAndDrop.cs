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
        var sourceModel = ViewModel;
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
            if (_isDisposed || !IsLoaded || !border.IsLoaded || !ReferenceEquals(border.DataContext, item) ||
                sourceModel != ViewModel || batch.SkippedCount > 0 || batch.Files.Count == 0)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            QuickCaptureItemViewModel? updated = await ViewModel.AddAttachmentsAsync(item, batch.Files);
            e.AcceptedOperation = updated is null
                ? DataPackageOperation.None
                : DeskBoxDragData.GetFileAssociationDropCompletionOperation(e.DataView, allowedOperations, WidgetId);
            if (updated is not null && !_isDisposed && sourceModel == ViewModel)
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

    private enum DropSurface { List, Inline, Detail }
    private readonly record struct DropTarget(DropSurface Surface, Func<bool> Current);

    private DropTarget CaptureDropTarget(Point? point)
    {
        DropSurface Resolve()
        {
            if (_isInlineComposerOpen && point is { } inline && IsPointWithinElement(InlineComposerCard, this, inline))
                return DropSurface.Inline;
            return (_isCreatingDetail || _detailItem is not null) &&
                ((!_isDualPane && _showDetailInSinglePane) ||
                 point is { } detail && IsPointWithinElement(DetailPage, this, detail))
                    ? DropSurface.Detail : DropSurface.List;
        }

        var model = ViewModel;
        var view = model.SelectedView;
        var surface = Resolve();
        Func<bool>? current = surface switch
        {
            DropSurface.Inline => CaptureInlineAttachmentTarget(),
            DropSurface.Detail => CaptureDetailAttachmentTarget(),
            _ => null
        };
        return new(surface, () => !_isDisposed && model == ViewModel && model.SelectedView == view &&
            (current is null || current()) && surface == Resolve());
    }

    // null denotes a list drop. A stale or rejected draft cannot silently
    // become a new standalone note.
    private async Task<bool?> TryRouteDroppedFilesToActiveSurfaceAsync(
        IReadOnlyList<DroppedFilePath> files, DropTarget target)
    {
        if (files.Count == 0 || !target.Current()) return false;
        if (target.Surface == DropSurface.List) return null;
        if (target.Surface == DropSurface.Inline)
        {
            if (!await QuickCapturePaste.AppendToDraftAsync(_pendingInlineAttachments, files, null, target.Current))
                return false;
            RefreshInlineComposerAttachments();
            RaiseFeedback(T("QuickCapture.Dropped"), WidgetFeedbackSeverity.Success, "quick-inline-attach");
            return true;
        }

        if (_isCreatingDetail)
        {
            if (!await QuickCapturePaste.AppendToDraftAsync(_pendingDetailAttachments, files, null, target.Current))
                return false;
            MarkDetailDirty();
            RefreshDetailAttachments();
            RefreshDetailPresentation();
            RaiseFeedback(T("QuickCapture.Dropped"), WidgetFeedbackSeverity.Success, "quick-detail-draft-attach");
            return true;
        }

        if (_detailItem is not { } item) return false;
        var updated = await ViewModel.AddAttachmentsAsync(item, files);
        if (updated is null) return false;
        if (target.Current())
        {
            RefreshOpenDetailIfMatchingTarget(updated);
            RaiseFeedback(T("QuickCapture.Dropped"), WidgetFeedbackSeverity.Success, "quick-detail-attach");
        }
        return true;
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
        var target = CaptureDropTarget(dropPointInControl);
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
            if (batch.SkippedCount > 0) return DataPackageOperation.None;
            if (await TryRouteDroppedFilesToActiveSurfaceAsync(batch.Files, target) is { } routed)
            {
                return routed ? DeskBoxDragData.GetFileAssociationDropCompletionOperation(dataView, allowedOperations, WidgetId)
                    : DataPackageOperation.None;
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
        if (target.Current() && !string.IsNullOrWhiteSpace(text))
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
            var target = CaptureDropTarget(dropPoint);
            NativeFileOleSession.TryReceive(e, WidgetId, NativeFileOleSession.Host(this),
                () => !_isDisposed && IsLoaded && ReferenceEquals(model, ViewModel) && target.Current() &&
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
