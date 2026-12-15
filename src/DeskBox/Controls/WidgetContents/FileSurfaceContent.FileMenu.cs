using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private void ShowFileMenuFailure() => ShowFeedback(new WidgetFeedbackRequest(
        T("Widget.SystemMenu.Unsupported"), WidgetFeedbackSeverity.Warning, "file-menu"));

    private bool CanPasteFilesIntoFolder() =>
        !_isDisposed && !_isImportBusy && (ShellClipboardHelper.HasFileDropList() ||
            TryGetClipboardContent() is { } package &&
            ClipboardAccess.Inspect(() => GetPackagePaths(package).Length != 0 ||
                package.Contains(StandardDataFormats.StorageItems), false));

    private async Task PasteIntoFolderAsync(WidgetItem folder, string[] paths, bool requestedMove,
        DataPackageView? clipboard)
    {
        if (_isDisposed || _isImportBusy || paths.Length == 0 || !folder.IsFolder || folder.IsShortcut ||
            TryBlockTransferMutation(folder) || TryBlockStoreVirtualizedDestination(folder.Path)) return;
        uint sequence = ClipboardPlatformInterop.GetClipboardSequenceNumber();
        string? sourceId = clipboard is null ? null : TryGetString(clipboard.Properties, "DeskBoxSourceWidgetId");
        bool owned = !string.IsNullOrWhiteSpace(sourceId);
        string destination = folder.Path;
        if (await AreAllSourcesAlreadyInDestinationResolvedAsync(paths, destination))
        {
            ShowSameDirectoryDropFeedback();
            return;
        }
        var origin = await Task.Run(() => PathOriginClassifier.ClassifySources(paths));
        bool move = ResolveSafePasteMoveFlag(requestedMove, owned, origin);
        if (_isDisposed || _isImportBusy || folder.Path != destination) return;
        var files = paths.Select(path => new DroppedFilePath(path, Path.GetFileName(path), false)).ToArray();
        var result = await ImportNativeDroppedFilesIntoFolderAsync(files, folder, move, sourceWidgetIdOverride: sourceId);
        if (result.CompletedCount == 0) return;
        if (move && result.CompletedCount == paths.Length && sequence != 0 &&
            ClipboardPlatformInterop.GetClipboardSequenceNumber() == sequence)
            _ = ShellClipboardHelper.TryClearClipboard(sequence);
        if (!result.ShowedDedicatedWarning)
            TryShowSubfolderDropHudReceipt(move ? FileDropIntent.Move : FileDropIntent.Copy, paths, owned, move,
                result.CompletedCount, result.UndoHistoryId, sourceId, destination,
                origin.HasTransientTempOrMsixCacheSource, requestedMove, requestedMove && !move,
                _localizationService.Format(move ? "Widget.MovedToFolder" : "Widget.CopiedToFolder",
                    folder.Name, result.CompletedCount));
    }

    private async Task ShareFilesAsync(IReadOnlyList<WidgetItem> items)
    {
        if (_isDisposed || items.Any(TryBlockTransferOpen)) return;
        try
        {
            var files = new List<IStorageItem>();
            foreach (var item in items)
                files.Add(await StorageFile.GetFileFromPathAsync(StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(item.Path)));
            if (!_isDisposed) await FileShareInterop.ShowAsync(_hostWindowHandle, files);
        }
        catch (Exception ex)
        {
            App.Log($"[FileMenu] Share failed: {ex.Message}");
            ShowFileMenuFailure();
        }
    }
}
