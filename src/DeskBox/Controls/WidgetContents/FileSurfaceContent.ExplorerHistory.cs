using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private void AddHistoryCommands(MenuFlyout menu)
    {
        foreach (bool redo in new[] { false, true })
        {
            if (ViewModel.NextFolderEdit(redo) is not { } token) continue;
            string key = redo ? "ExplorerMenu.Redo" : "ExplorerMenu.Undo";
            var item = CreateMenuItem(key, redo ? "\uE7A6" : "\uE7A7");
            item.Text = _localizationService.Format(key, T($"ExplorerMenu.Edit.{token.Kind}"));
            item.KeyboardAcceleratorTextOverride = redo ? "Ctrl+Y" : "Ctrl+Z";
            item.Click += (_, _) => _ = RunAsync(() => ExecuteFolderEditAsync(token, redo));
            menu.Items.Add(item);
        }
    }

    private async Task ExecuteFolderEditAsync(FolderEditToken? token, bool redo)
    {
        if (_isDisposed || _isImportBusy || _isFolderNavigationOperationActive || HasActiveOutboundDrag) return;
        if (token is null || token != ViewModel.NextFolderEdit(redo))
        {
            ShowFeedback(new(T(redo ? "ExplorerMenu.NoRedo" : "Widget.Undo.NothingToUndo"),
                WidgetFeedbackSeverity.Info, "file-undo-empty"));
            return;
        }
        if (!redo && token.Kind == FolderEditKind.Move)
        {
            await ExecuteUndoByHistoryIdAsync(token.Id);
            return;
        }
        bool done = await ViewModel.ReplayFolderEditAsync(token, redo, _hostWindowHandle);
        if (_isDisposed) return;
        UpdateEmptyState();
        ReconcileStackPopover();
        if (!done) ShowFeedback(new(T("ExplorerMenu.HistoryChanged"), WidgetFeedbackSeverity.Warning, "file-undo-changed"));
    }
}
