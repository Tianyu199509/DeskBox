using System.Diagnostics;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.Windows.Storage.Pickers;

namespace DeskBox.Controls.Todo;

internal static class TodoExportWorkflow
{
    public static async Task<string?> PickAndExportAsync(
        IntPtr ownerHwnd,
        IReadOnlyList<TodoItem> items,
        TodoExportOptions options,
        LocalizationService localizationService,
        DateTimeOffset? nowOverride = null,
        bool isSelectionSubset = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(localizationService);

        if (items.Count == 0 || ownerHwnd == IntPtr.Zero || !Win32Helper.IsWindow(ownerHwnd))
        {
            return null;
        }

        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        string suggestedFileName = TodoExportService.BuildSuggestedFileName(
            options,
            localizationService,
            now,
            isSelectionSubset);

        string excelLabel = localizationService.T("Todo.Export.FileType.Excel");
        string csvLabel = localizationService.T("Todo.Export.FileType.Csv");

        string defaultExtension;
        (string Label, IReadOnlyList<string> Extensions)[] choices;
        if (options.Format == TodoExportFormat.Markdown)
        {
            defaultExtension = ".md";
            choices = [("Markdown", [".md"]), (excelLabel, [".xlsx"]), (csvLabel, [".csv"])];
        }
        else if (options.Format == TodoExportFormat.Csv)
        {
            defaultExtension = ".csv";
            choices =
            [
                (csvLabel, [".csv"]),
                (excelLabel, [".xlsx"]),
                ("Markdown", [".md"])
            ];
        }
        else
        {
            defaultExtension = ".xlsx";
            choices =
            [
                (excelLabel, [".xlsx"]),
                (csvLabel, [".csv"]),
                ("Markdown", [".md"])
            ];
        }

        string? destinationPath = await FileOpenPickerService.PickSaveFileAsync(
            ownerHwnd,
            PickerLocationId.Desktop,
            suggestedFileName,
            defaultExtension,
            choices);
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return null;
        }

        if (Services.DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(destinationPath))
        {
            throw new InvalidOperationException(
                localizationService.T("Widget.DropBlocked.StoreVirtualizedAppData"));
        }

        await TodoExportService.ExportToFileAsync(
            destinationPath,
            items,
            options,
            localizationService,
            now,
            cancellationToken);

        return destinationPath;
    }

    public static void OpenExportedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        Services.ShellLaunchService.FireAndForgetOpenPath(filePath);
    }

    public static void RevealExportedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        Services.ShellLaunchService.FireAndForgetRevealInExplorer(filePath);
    }
}
