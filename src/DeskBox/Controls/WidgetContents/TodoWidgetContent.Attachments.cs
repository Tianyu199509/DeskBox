using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Windows.Storage;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private async void DetailAddFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || vm.SelectedDetailItem is not { } item)
        {
            return;
        }

        try
        {
            IntPtr owner = ResolveExportOwnerWindowHandle();
            IReadOnlyList<string> files =
                await FileOpenPickerService.PickMultipleFilesAsync(
                    owner,
                    [],
                    PickerLocationId.Desktop);
            foreach (string file in files)
            {
                await vm.AddAttachmentPathAsync(item.Id, file);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Add attachment failed: {ex}");
        }
    }

    private async void DetailAttachmentStrip_OpenRequested(
        object? sender,
        AttachmentTileEventArgs e)
    {
        await OpenTodoAttachmentAsync(e.Attachment);
    }

    private async Task OpenTodoAttachmentAsync(TodoAttachmentViewModel attachment)
    {

        try
        {
            if (File.Exists(attachment.FilePath) || Directory.Exists(attachment.FilePath))
            {
                _ = await ShellLaunchService.OpenPathAsync(attachment.FilePath);
                return;
            }

            if (ViewModel is not { SelectedDetailItem: { } task } vm) return;
            var expected = attachment.Attachment.Clone();
            TaskResult.Show(vm.DetailFileMissingText, TaskLabel("Content.RepairLink"), async () =>
            {
                if (_isDisposed || vm != ViewModel || vm.SelectedDetailItem != task) return;
                try
                {
                    var path = await FileOpenPickerService.PickSingleFileAsync(
                        ResolveExportOwnerWindowHandle(), [], PickerLocationId.Desktop);
                    if (path is null || _isDisposed || vm.SelectedDetailItem != task) return;
                    bool saved = await vm.RepairAttachmentAsync(task.Id, expected, path);
                    if (!_isDisposed) TaskResult.Show(TaskLabel(saved ? "Todo.Status.Saved" : "Content.Conflict"));
                }
                catch (Exception ex) { TaskError(ex); }
            });
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Open attachment failed: {ex}");
        }
    }

    private async void DetailAttachmentStrip_RemoveRequested(
        object? sender,
        AttachmentTileEventArgs e)
    {
        await DeleteDetailAttachmentAsync(e.Attachment);
    }

    private async Task<bool> DeleteDetailAttachmentAsync(
        TodoAttachmentViewModel attachment)
    {
        if (ViewModel?.SelectedDetailItem is not { } item)
        {
            return false;
        }

        // The view layer owns the App scope: hand the view model the
        // file-safety recycle kernel for the managed copy's deletion.
        FileService? fileService = (App.Current as App)?.FileService;
        return await ViewModel.DeleteAttachmentAsync(
            item.Id,
            attachment.Id,
            fileService is null ? null : path => fileService.DeleteEntryAsync(path, recycle: true));
    }
}
