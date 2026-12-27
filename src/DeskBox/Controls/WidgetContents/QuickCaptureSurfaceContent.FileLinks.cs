using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.Windows.Storage.Pickers;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private void OfferAttachmentRepair(TodoAttachmentViewModel attachment)
    {
        if (_detailItem is not { } note) return;
        var expected = attachment.Attachment.Clone();
        NoteResult.Show(T("Todo.Detail.FileMissing"), T("Content.RepairLink"), () => _ = RunAsync(async () =>
        {
            if (_isDisposed || _detailItem?.Id != note.Id) return;
            var path = await FileOpenPickerService.PickSingleFileAsync(
                ResolveHostOwnerWindowHandle(), [], PickerLocationId.Desktop);
            if (path is null || _isDisposed || _detailItem?.Id != note.Id) return;
            bool changed = await ViewModel.CaptureService.RepairAttachmentAsync(note.Id, expected, path);
            if (_isDisposed) return;
            await ViewModel.RefreshItemsAsync();
            if (_isDisposed) return;
            RefreshDetailAttachments();
            NoteResult.Show(T(changed ? "QuickCapture.Saved" : "Content.Conflict"));
        }));
    }

    private async void DetailAttachmentStrip_OpenRequested(
        object? sender,
        AttachmentTileEventArgs e)
    {
        try
        {
            TodoAttachmentViewModel attachment = e.Attachment;
            if (!File.Exists(attachment.FilePath) && !Directory.Exists(attachment.FilePath))
            {
                if (ReferenceEquals(sender, DetailAttachmentStrip)) OfferAttachmentRepair(attachment);
                else NoteResult.Show(T("Todo.Detail.FileMissing"));
                return;
            }

            _ = await ShellLaunchService.OpenPathAsync(attachment.FilePath);
        }
        catch (Exception ex)
        {
            // Deep review R17 (G3 audit): async void without a catch kills
            // the process on launcher failures — match the sibling handlers.
            App.Log($"[QuickCapture] Attachment open failed: {ex.Message}");
        }
    }

    private async void DetailMarkdownView_AttachmentOpenRequested(
        object? sender,
        MarkdownAttachmentRequestedEventArgs e)
    {
        try
        {
            string? path = ResolveDetailAttachmentPath(e.AttachmentId);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                _ = await ShellLaunchService.OpenPathAsync(path);
            }
            else if (_detailItem?.Attachments.FirstOrDefault(a => a.Id == e.AttachmentId) is { } missing)
                OfferAttachmentRepair(missing);
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapture] Markdown attachment open failed hr=0x{ex.HResult:X8}");
        }
    }
}
