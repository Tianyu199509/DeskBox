using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private NoteSaveFeedback? _saveFeedback;
    private NoteSaveFeedback NoteResult =>
        _saveFeedback ??= new NoteSaveFeedback(NoteDetailReceiptHost, T("Common.Close"));

    private string? _editBaseBody;
    private bool _blockAutoRetry;

    private void NotifySaveFailure()
    {
        _blockAutoRetry = true;
        var id = _detailItem?.Id;
        NoteResult.Show(T("Content.WriteFailed"), T("Content.Retry"), () =>
        {
            if (!_isDisposed && _isDetailEditing && id == _detailItem?.Id)
                _ = RunAsync(() => SaveDetailAsync(completeEditing: false));
        });
    }

    private void ShowNoteConflict()
    {
        _blockAutoRetry = true;
        var originalId = _detailItem?.Id;
        NoteResult.Show(T("Content.NoteConflict"), T("Content.SaveCopy"),
            () => _ = RunAsync(() => SaveConflictCopyAsync(originalId)));
    }

    private async Task SaveConflictCopyAsync(string? originalId)
    {
        if (_isDisposed || !_isDetailEditing || originalId is null || originalId != _detailItem?.Id) return;
        string body = DetailMarkdownEditor.ReadForSave(_editBaseBody);
        if (body.Length > QuickCaptureService.MaxItemBodyCharacters)
        {
            ShowLongNoteWarning(body);
            return;
        }
        long revision = _detailEditRevision;
        QuickCaptureWriteResult result;
        try
        {
            result = await ViewModel.AddDetailedItemWithResultAsync(
                _detailItem.Title, body, _detailAppearance, _detailContentFormat);
        }
        catch (Exception error)
        {
            App.Log($"[QuickCapture] Could not save a copy hr=0x{error.HResult:X8}");
            if (!_isDisposed) ShowNoteConflict();
            return;
        }
        if (_isDisposed || originalId != _detailItem?.Id) return;
        if (!result.Saved || result.Item is null || revision != _detailEditRevision ||
            body != DetailMarkdownEditor.ReadForSave(_editBaseBody))
        {
            ShowNoteConflict();
            return;
        }
        _detailSavedRevision = revision;
        _detailHasUnsavedChanges = false;
        _isDetailEditing = false;
        _blockAutoRetry = false;
        await RevealItemAsync(result.Item.Id);
        if (!_isDisposed) NoteResult.Show(T("Content.ConflictCopy"));
    }

    private void ShowLongNoteWarning(string body)
    {
        _blockAutoRetry = true;
        RaiseFeedback(T("QuickCapture.BodyTooLong"), WidgetFeedbackSeverity.Warning, "quick-body-too-long",
            T("Common.Copy"), async () =>
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(body);
                if (await Platform.ClipboardAccess.TryWriteAsync(package)) DeskBoxClipboardWriteScope.MarkText(body);
                else NoteResult.Show(T("QuickCapture.CopyFailed"));
            });
    }
}
