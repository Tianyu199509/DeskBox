using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views.SettingsSections;

public sealed partial class CustomWidgetSettingsSection
{
    public event EventHandler<bool>? NavigateToAiSettingsRequested;

    public void OpenStudio() =>
        _ = OpenWidgetStudioWindowAsync(null, null);

    public void TriggerImportPackage() =>
        _ = ImportPackageFromDiskAsync();

    private void OpenStudioButton_Click(object sender, RoutedEventArgs e) =>
        OpenStudio();

    /// <summary>
    /// AI creation lives in the main-process Widget Workshop window; Settings
    /// only asks the host to open it (for a new widget or for one widget).
    /// </summary>
    private async Task OpenWidgetStudioWindowAsync(string? widgetId, string? initialIdea)
    {
        if (_widgetActions is null || !_widgetActions.IsHostAvailable)
        {
            return;
        }

        try
        {
            await _widgetActions.OpenCustomWidgetStudioAsync(widgetId, initialIdea);
        }
        catch (Exception ex)
        {
            App.Log($"[CustomWidgetSettings] Open widget workshop failed: {ex.Message}");
            StudioStatusInfoBar.Severity = InfoBarSeverity.Error;
            StudioStatusInfoBar.Title = string.Empty;
            StudioStatusInfoBar.ActionButton = null;
            StudioStatusInfoBar.Message = ex.Message;
            StudioStatusInfoBar.IsOpen = true;
        }
    }

    private async Task OpenWidgetInExternalEditorAsync(string widgetId)
    {
        try
        {
            CustomWidgetDataStore store = CustomWidgetDataStore.ForWidget(widgetId);
            await CustomWidgetTemplates.EnsureAgentWorkspacePreparedAsync(store.WidgetDirectory, widgetId);
            if (CustomWidgetAgentConnectorService.TryOpenWorkspaceInEditor(store.WidgetDirectory))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[CustomWidgetSettings] Open in external editor failed: {ex.Message}");
        }

        StudioStatusInfoBar.Severity = InfoBarSeverity.Error;
        StudioStatusInfoBar.Title = Localization.T("CustomWidget.Studio.Menu.OpenInEditor");
        StudioStatusInfoBar.ActionButton = null;
        StudioStatusInfoBar.Message = Localization.T("CustomWidget.Connect.OpenFailed");
        StudioStatusInfoBar.IsOpen = true;
    }

    private void ShowPostCommitSuccessBanner(string widgetId, string widgetName, bool wasEdit)
    {
        var openOptionsBtn = new Button
        {
            CornerRadius = new CornerRadius(6),
            Content = Localization.T("CustomWidget.Native.OptionsButton")
        };
        openOptionsBtn.Click += async (_, _) =>
        {
            StudioStatusInfoBar.IsOpen = false;
            await OpenWidgetDetailAsync(widgetId);
        };

        StudioStatusInfoBar.Severity = InfoBarSeverity.Success;
        StudioStatusInfoBar.Title = string.Empty;
        StudioStatusInfoBar.Message = Localization.Format(
            wasEdit ? "CustomWidget.Studio.Status.Updated" : "CustomWidget.Studio.Status.Created",
            widgetName);
        StudioStatusInfoBar.ActionButton = openOptionsBtn;
        StudioStatusInfoBar.IsOpen = true;
    }
}
