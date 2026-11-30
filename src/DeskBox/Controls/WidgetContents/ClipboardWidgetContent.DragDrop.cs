using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class ClipboardWidgetContent
{
    private readonly FileService _fileService = new();
    private bool _isInternalClipboardDragActive;

    internal bool HasActiveOutboundDrag => _isInternalClipboardDragActive;

    internal event EventHandler? OutboundDragCompleted;

    internal string? OwnerWidgetId { get; set; }

    internal static IReadOnlyList<ClipboardItemViewModel> ResolveMultiSelectDragBatch(
        ClipboardItemViewModel draggedItem,
        bool isMultiSelectMode,
        IReadOnlyList<ClipboardItemViewModel> selectedInOrder)
    {
        if (!isMultiSelectMode || !draggedItem.IsMultiSelected || selectedInOrder.Count <= 1)
        {
            return [draggedItem];
        }

        return selectedInOrder.Any(candidate => string.Equals(candidate.Id, draggedItem.Id, StringComparison.Ordinal))
            ? selectedInOrder
            : [draggedItem];
    }

    private void ItemsList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _isInternalClipboardDragActive = false;
        try
        {
            if (e.Items.FirstOrDefault() is not ClipboardItemViewModel item)
            {
                e.Cancel = true;
                return;
            }

            e.Data.Properties["DeskBoxClipboardInternalDrag"] = true;
            if (!string.IsNullOrWhiteSpace(OwnerWidgetId))
            {
                e.Data.Properties[DeskBoxDragData.SourceWidgetIdProperty] = OwnerWidgetId;
            }

            IReadOnlyList<ClipboardItemViewModel> dragBatch = ResolveMultiSelectDragBatch(
                item,
                ViewModel.IsMultiSelectMode,
                ViewModel.GetSelectedItemsInOrder());
            if (dragBatch.Count > 1)
            {
                var batchPaths = new List<string>();
                foreach (ClipboardItemViewModel entry in dragBatch)
                {
                    if (entry.Kind == ClipboardItemKind.Files)
                    {
                        batchPaths.AddRange(entry.Model.FilePaths.Where(static p =>
                            !string.IsNullOrWhiteSpace(p) &&
                            (DesktopOutboundDropCoordinator.IsFastNetworkCandidatePath(p) ||
                             File.Exists(p) ||
                             Directory.Exists(p))));
                    }
                    else if (entry.Kind == ClipboardItemKind.Image && !entry.Model.IsSensitive)
                    {
                        string? imgPath = ViewModel.ResolveOriginalImagePath(entry.Model);
                        if (!string.IsNullOrWhiteSpace(imgPath) && File.Exists(imgPath))
                        {
                            string dragImagePath = imgPath;
                            if (AppDistributionService.Current.IsPackaged ||
                                AppDistributionService.Current.IsMicrosoftStore)
                            {
                                try
                                {
                                    dragImagePath = StoreUserAssetMigrationFileOps
                                        .StageTemporaryDragExportCopy(imgPath, "ClipboardDragExports");
                                }
                                catch
                                {
                                    dragImagePath = imgPath;
                                }
                            }

                            batchPaths.Add(dragImagePath);
                        }
                    }
                }

                string[] distinctBatchPaths = batchPaths
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (distinctBatchPaths.Length > 0)
                {
                    if (!FileItemDragPackage.TryPreparePaths(
                            e.Data,
                            distinctBatchPaths,
                            _fileService.GetStorageItems,
                            paths => paths.Count == 1 ? Path.GetFileName(paths[0]) : paths.Count.ToString(),
                            "clipboard-multiselect",
                            out FileItemDragPackageResult multiDragResult))
                    {
                        e.Cancel = true;
                        return;
                    }

                    e.Data.RequestedOperation = FileItemDragPackage.ContainsAppExecutionAliasSource(multiDragResult.SourcePaths)
                        ? DataPackageOperation.Link
                        : DataPackageOperation.Copy;
                    _isInternalClipboardDragActive = true;
                    return;
                }

                e.Data.RequestedOperation = DataPackageOperation.Copy;
                e.Data.SetDataProvider(StandardDataFormats.Text, async request =>
                {
                    DataProviderDeferral deferral = request.GetDeferral();
                    try
                    {
                        string merged = await ViewModel.BuildMergedTextForSelectedAsync();
                        if (!string.IsNullOrEmpty(merged))
                        {
                            request.SetData(merged);
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[ClipboardWidgetContent] Multi-select text drag failed: {ex.Message}");
                    }
                    finally
                    {
                        deferral.Complete();
                    }
                });
                _isInternalClipboardDragActive = true;
                return;
            }

            switch (item.Kind)
            {
                case ClipboardItemKind.Files:
                {
                    string[] existing = item.Model.FilePaths
                        .Where(static p =>
                            !string.IsNullOrWhiteSpace(p) &&
                            (DesktopOutboundDropCoordinator.IsFastNetworkCandidatePath(p) ||
                             File.Exists(p) ||
                             Directory.Exists(p)))
                        .ToArray();
                    if (existing.Length == 0)
                    {
                        e.Cancel = true;
                        return;
                    }

                    if (!FileItemDragPackage.TryPreparePaths(
                            e.Data,
                            existing,
                            _fileService.GetStorageItems,
                            paths => paths.Count == 1
                                ? Path.GetFileName(paths[0])
                                : paths.Count.ToString(),
                            "clipboard",
                            out FileItemDragPackageResult singleDragResult))
                    {
                        e.Cancel = true;
                        return;
                    }

                    e.Data.RequestedOperation = FileItemDragPackage.ContainsAppExecutionAliasSource(singleDragResult.SourcePaths)
                        ? DataPackageOperation.Link
                        : DataPackageOperation.Copy;
                    break;
                }

                case ClipboardItemKind.Image:
                {
                    string? imagePath = ViewModel.ResolveOriginalImagePath(item.Model);
                    if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                    {
                        e.Cancel = true;
                        return;
                    }

                    if (!item.Model.IsSensitive)
                    {
                        string dragImagePath = imagePath;
                        if (AppDistributionService.Current.IsPackaged ||
                            AppDistributionService.Current.IsMicrosoftStore)
                        {
                            try
                            {
                                dragImagePath = StoreUserAssetMigrationFileOps
                                    .StageTemporaryDragExportCopy(imagePath, "ClipboardDragExports");
                            }
                            catch
                            {
                                dragImagePath = imagePath;
                            }
                        }

                        _ = FileItemDragPackage.TryPreparePaths(
                            e.Data,
                            [dragImagePath],
                            _fileService.GetStorageItems,
                            static paths => Path.GetFileName(paths[0]),
                            "clipboard-image",
                            out _);
                    }

                    e.Data.RequestedOperation = DataPackageOperation.Copy;

                    string sourceImagePath = imagePath;
                    e.Data.SetDataProvider(StandardDataFormats.Bitmap, async request =>
                    {
                        DataProviderDeferral deferral = request.GetDeferral();
                        try
                        {
                            request.SetData(await ClipboardStorageFileOps.CreateInMemoryBitmapStreamRefAsync(sourceImagePath));
                        }
                        catch (Exception ex)
                        {
                            App.Log($"[ClipboardWidgetContent] Drag image data provider failed: {ex.Message}");
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    break;
                }

                default:
                {
                    string inlineSnippet = item.Model.PlainText ?? item.Model.SummaryText;
                    if (string.IsNullOrEmpty(inlineSnippet) && !item.Model.HasExternalTextPayload)
                    {
                        e.Cancel = true;
                        return;
                    }

                    e.Data.RequestedOperation = DataPackageOperation.Copy;
                    if (item.Model.HasExternalTextPayload)
                    {
                        ClipboardItemViewModel capturedItem = item;
                        e.Data.SetDataProvider(StandardDataFormats.Text, async request =>
                        {
                            DataProviderDeferral deferral = request.GetDeferral();
                            try
                            {
                                string full = await ViewModel.GetFullTextAsync(capturedItem);
                                request.SetData(full);
                            }
                            catch (Exception ex)
                            {
                                App.Log($"[ClipboardWidgetContent] Drag text data provider failed: {ex.Message}");
                            }
                            finally
                            {
                                deferral.Complete();
                            }
                        });
                    }
                    else
                    {
                        e.Data.SetText(inlineSnippet);
                    }

                    if (item.TextSubKind == ClipboardTextSubKind.Url &&
                        Uri.TryCreate(inlineSnippet.Trim(), UriKind.Absolute, out Uri? uri))
                    {
                        e.Data.SetWebLink(uri);
                    }
                    break;
                }
            }

            if (!e.Cancel)
            {
                _isInternalClipboardDragActive = true;
            }
        }
        catch (Exception ex)
        {
            _isInternalClipboardDragActive = false;
            FileDragSourceGuardDataObject.ClearActiveManagedRoot();
            App.Log($"[ClipboardWidgetContent] ItemsList_DragItemsStarting failed: {ex.Message}");
            e.Cancel = true;
        }
    }

    private void ItemsList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        ClearStaleClipboardOutboundDrag(raiseCompleted: true);
    }

    private void EnsureDetachedClipboardOutboundDragWatchdog()
    {
        if (!_isInternalClipboardDragActive || _isDisposed)
        {
            return;
        }

        if (!Win32Helper.IsAnyMouseButtonDown())
        {
            ClearStaleClipboardOutboundDrag(raiseCompleted: true);
            return;
        }

        _ = DetachedOutboundDragWatchdog.Start(
            DispatcherQueue,
            () => !_isDisposed && _isInternalClipboardDragActive,
            () => ClearStaleClipboardOutboundDrag(raiseCompleted: true));
    }

    private void ClearStaleClipboardOutboundDrag(bool raiseCompleted)
    {
        bool wasActive = _isInternalClipboardDragActive;
        _isInternalClipboardDragActive = false;
        FileDragSourceGuardDataObject.ClearActiveManagedRoot();
        if (wasActive && raiseCompleted)
        {
            OutboundDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool IsSameClipboardWidgetDrag(DataPackageView view)
    {
        if (_isInternalClipboardDragActive && !Win32Helper.IsAnyMouseButtonDown())
        {
            ClearStaleClipboardOutboundDrag(raiseCompleted: true);
        }

        if (_isInternalClipboardDragActive)
        {
            return true;
        }

        if (view.Properties.ContainsKey("DeskBoxClipboardInternalDrag"))
        {
            return true;
        }

        string? sourceWidgetId = DeskBoxDragData.TryGetSourceWidgetId(view);
        return !string.IsNullOrWhiteSpace(sourceWidgetId) &&
               !string.IsNullOrWhiteSpace(OwnerWidgetId) &&
               string.Equals(sourceWidgetId, OwnerWidgetId, StringComparison.OrdinalIgnoreCase);
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        DataPackageView view = e.DataView;
        if (IsSameClipboardWidgetDrag(view))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        if (DeskBoxDragData.HasDroppedFiles(view))
        {
            DataPackageOperation negotiated = DeskBoxDragData.GetFileAssociationOperation(
                view,
                e.AllowedOperations);
            e.AcceptedOperation = negotiated;
            if (negotiated != DataPackageOperation.None)
            {
                if (DeskBoxDragData.IsInternalFileDrag(view) ||
                    !NativeDropTarget.HasAnyActiveShellDragWindow)
                {
                    e.DragUIOverride.IsContentVisible = true;
                    e.DragUIOverride.IsGlyphVisible = true;
                    e.DragUIOverride.IsCaptionVisible = true;
                    e.DragUIOverride.Caption = _localizationService.T("Clipboard.Drop.AddToHistory");
                }
                else
                {
                    e.DragUIOverride.IsContentVisible = false;
                    e.DragUIOverride.IsGlyphVisible = false;
                    e.DragUIOverride.IsCaptionVisible = false;
                }
            }

            e.Handled = true;
            return;
        }

        if (view.Contains(StandardDataFormats.Text) ||
            view.Contains(StandardDataFormats.WebLink))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = _localizationService.T("Clipboard.Drop.AddToHistory");
            e.Handled = true;
        }
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            DataPackageView view = e.DataView;
            if (IsSameClipboardWidgetDrag(view))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }

            if (DeskBoxDragData.HasDroppedFiles(view))
            {
                using DroppedFileBatch batch = await DeskBoxDragData.TryGetDroppedFilesAsync(view);
                if (batch.Files.Count > 0)
                {
                    int imported = await HandleNativeDroppedFilesAsync(batch.Files);
                    e.AcceptedOperation = imported > 0
                        ? DeskBoxDragData.GetFileAssociationDropCompletionOperation(view, allowedOperations, ViewModel.Config.Id)
                        : DataPackageOperation.None;
                    return;
                }
            }

            if (view.Contains(StandardDataFormats.WebLink))
            {
                Uri? uri = await view.GetWebLinkAsync();
                if (uri is not null && await ViewModel.ImportDroppedTextAsync(uri.AbsoluteUri))
                {
                    e.AcceptedOperation = DataPackageOperation.Copy;
                    RaiseFeedback(_localizationService.T("Clipboard.Feedback.ImportedText"), WidgetFeedbackSeverity.Info, "clipboard-imported");
                    return;
                }
            }

            if (view.Contains(StandardDataFormats.Text))
            {
                string text = await view.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text) && await ViewModel.ImportDroppedTextAsync(text))
                {
                    e.AcceptedOperation = DataPackageOperation.Copy;
                    RaiseFeedback(_localizationService.T("Clipboard.Feedback.ImportedText"), WidgetFeedbackSeverity.Info, "clipboard-imported");
                    return;
                }
            }

            e.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            App.Log($"[ClipboardWidgetContent] Drop import failed: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }
}
