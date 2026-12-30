using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using DeskBox.Models;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    // Compact widgets and group tabs can receive a drop without a live
    // file surface. Keep the original destination across tab activation.
    private bool TryQueueLocalWidgetDrop(DragEventArgs e, string id, bool switchTab)
    {
        if (NativeFileOleSession.Current is not { } local) return NativeFileOleSession.IsRetired(e);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        if (IsClosing || id == local.WidgetId) return true;
        var config = SettingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(w => w.Id == id);
        if (config == null) return true;
        var owner = HWnd;
        var original = CurrentContent;
        var generation = WindowInteractionGeneration;
        if (!switchTab && original is CustomWidgetContentAdapter receiver &&
            (!receiver.ViewModel.AcceptsFileDrops ||
             !receiver.TryNegotiateExternalDrop(e.DataView, e.AllowedOperations, out var operation) ||
             operation == DataPackageOperation.None)) return true;
        var kind = config.WidgetKind;
        var mapping = config.MappedFolderPath;
        var intent = local.LocalIntent(e);
        string? directory = null;
        if (config.WidgetKind == WidgetKind.File)
        {
            directory = _cachedGroupContents.TryGetValue(id, out var existing) &&
                        existing is FileWidgetContentAdapter cached
                ? cached.LocalDropFolder
                : TransferIntentEngine.ResolveProspectiveManagedDestination(null, mapping,
                    SettingsService.Settings.FileWidget.DefaultManagedStorageRootPath);
            if (string.IsNullOrWhiteSpace(directory)) return true;
        }

        bool CurrentMember() => !IsClosing && HWnd == owner &&
            SettingsService.Settings.WidgetLayout.Widgets.Any(w => w.Id == id && w.WidgetKind == kind &&
                string.Equals(mapping, w.MappedFolderPath, StringComparison.OrdinalIgnoreCase));
        bool Unchanged() => CurrentMember() && IsCurrentWindowInteraction(generation) &&
            ReferenceEquals(original, CurrentContent);

        MarkXamlDropClaimed(e.DataView);
        return NativeFileOleSession.TryReceive(e, id, owner, Unchanged, async batch =>
        {
            if (switchTab && !await ActivateDropMemberAsync(id))
                return false;
            if (!CurrentMember() || CurrentContent?.WidgetId != id) return false;

            switch (CurrentContent)
            {
                case FileWidgetContentAdapter file when directory != null:
                    if (!ManagedPath.Same(file.LocalDropFolder, directory) || file.IsImportBusy) return false;
                    var current = file.CaptureHostDropTarget();
                    long active = WindowInteractionGeneration;
                    bool CanCommit() => CurrentMember() && IsCurrentWindowInteraction(active) &&
                        ReferenceEquals(CurrentContent, file) && current();
                    PrepareGroupFileReceiver(file);
                    return await file.ImportNativeDroppedFilesAsync(local.Paths, false,
                        forcedIntent: intent, allowedEffects: local.Allowed,
                        itemOrigins: batch.Files.Select(f => f.OriginKind).ToArray(),
                        sourceWidgetIdOverride: local.WidgetId, handoff: new HostFileDrop(batch, CanCommit));
                case TodoWidgetContentAdapter todo:
                    return await todo.ImportNativeDroppedFilesAsync(batch.Files, null);
                case QuickCaptureWidgetContentAdapter quick:
                    return await quick.ImportNativeDroppedFilesAsync(batch.Files, null);
                case ClipboardWidgetContentAdapter clipboard:
                    return await clipboard.ImportNativeDroppedFilesAsync(batch.Files);
                case CustomWidgetContentAdapter custom when custom.ViewModel.AcceptsFileDrops:
                    return await custom.ImportNativeDroppedFilesAsync(local.Paths, hostHwnd: owner);
                default:
                    return false;
            }
        }, directory);
    }
}
