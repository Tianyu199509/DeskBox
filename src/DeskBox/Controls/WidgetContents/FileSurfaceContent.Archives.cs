using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private async Task RunArchiveCommandAsync(ArchiveMenuPlan plan, ArchiveAction action,
        IReadOnlyList<WidgetItem> selection)
    {
        if (_isDisposed || !plan.StillMatches(selection) || TryBlockTransferMutation(selection) ||
            TryBlockStoreVirtualizedDestination(plan.Parent)) return;

        try
        {
            string? destination = null;
            if (action == ArchiveAction.ExtractTo)
            {
                destination = await RunWithDialogOwnerAsync(selection[0],
                    hwnd => FolderPickerService.PickFolderAsync(hwnd, "Widget.Archive.ExtractTo"));
                if (_isDisposed || string.IsNullOrWhiteSpace(destination) ||
                    TryBlockStoreVirtualizedDestination(destination)) return;
            }
            if (!plan.StillMatches(selection) || TryBlockTransferMutation(selection) ||
                TryBlockTransferMutation(destination ?? plan.Parent)) return;

            if (!File.Exists(plan.Tool.Executable))
            {
                // Uninstalled between opening and clicking. Only fall back when
                // the built-in action would do exactly what was requested.
                ArchiveToolCatalog.Invalidate();
                if (action == ArchiveAction.Zip)
                {
                    await CompressSelectionAsync(selection, ArchiveCompressionFormat.Zip);
                    return;
                }
                if (action == ArchiveAction.ExtractNamed && selection.Count == 1 && CanExtractArchiveItem(selection[0]))
                {
                    await ExtractArchiveItemAsync(selection[0]);
                    return;
                }
                throw new FileNotFoundException("Preferred archiver is no longer available.");
            }

            var token = _lifetimeCancellation.Token;
            await Task.Run(() => ArchiveToolRunner.RunAsync(plan, action, destination, token), token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"[Archive] {plan.Tool.Id} {action} failed: {ex.Message}");
            if (!_isDisposed)
                ShowFeedback(new WidgetFeedbackRequest(
                    plan.Extract ? T("Widget.Zip.ExtractFailed") :
                        $"{plan.Tool.Id} · {T("Widget.Error.OperationIncomplete")}",
                    WidgetFeedbackSeverity.Warning, "archive-tool"));
        }
        finally
        {
            // A multi-item action may have produced some output before cancellation.
            if (!_isDisposed && string.Equals(ViewModel.CurrentFolderPath, plan.Parent, StringComparison.OrdinalIgnoreCase))
                await RunAsync(() => ViewModel.RefreshFolderContentsAsync());
        }
    }
}
