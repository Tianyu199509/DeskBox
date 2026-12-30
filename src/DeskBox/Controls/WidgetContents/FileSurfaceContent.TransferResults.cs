using DeskBox.Services;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private async Task<int> AppendTransferResultsAsync(
        List<FileService.FileTransferResult> destination,
        string targetFolder,
        Task<IReadOnlyList<FileService.FileTransferResult>> transfer)
    {
        var batch = await ViewModel.TrackFolderTransferAsync(
            targetFolder, transfer, static completed => completed.Count);
        destination.AddRange(batch);
        return (batch as FileService.FileTransferBatchResult)?.SkippedSourcePaths.Count ?? 0;
    }

    internal static string FormatSkippedTransferFeedback(
        LocalizationService localization, int skippedCount, int completedCount, bool? moved)
    {
        string skipped = localization.Format("Widget.Import.UserSkipped", skippedCount);
        if (completedCount <= 0) return skipped;

        // Do not describe a mixture of moves and forced copies as all moved.
        string completedKey = moved switch
        {
            true => "Widget.MovedCount",
            false => "Widget.CopyCount",
            null => "Widget.FilesImported"
        };
        return localization.Format(completedKey, completedCount) + " · " + skipped;
    }

    private bool ShowSkippedTransferFeedback(int skippedCount, int completedCount, bool? moved)
    {
        if (skippedCount == 0)
        {
            return false;
        }

        _lastImportShowedDedicatedWarning = true;
        ShowFeedback(new(
            FormatSkippedTransferFeedback(_localizationService, skippedCount, completedCount, moved),
            DeskBox.Models.WidgetFeedbackSeverity.Info,
            "file-transfer-user-skipped"));
        return true;
    }
}
