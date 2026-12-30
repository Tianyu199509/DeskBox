using DeskBox.Controls;
using Microsoft.UI.Xaml;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private void CreateWidgetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || !CreateWidgetButton.IsEnabled) return;
        WidgetCreationMenu.Create(_localizationService, CreateFromSettings).ShowAt(CreateWidgetButton);
    }

    private async void CreateFromSettings(WidgetCreationChoice choice)
    {
        if (!IsVisibleToUser || !CreateWidgetButton.IsEnabled) return;
        if (choice == WidgetCreationChoice.Feature)
        {
            NavigateToSettingsSection("FeatureWidgets");
            return;
        }

        CreateWidgetButton.IsEnabled = false;
        bool accepted = false;
        try
        {
            accepted = await _appActions.RequestWidgetCreationAsync(choice == WidgetCreationChoice.MappedFolder);
        }
        catch (Exception ex)
        {
            App.Log($"[Settings] Widget creation request failed hr=0x{ex.HResult:X8}");
        }
        finally
        {
            if (!_isClosed) CreateWidgetButton.IsEnabled = true;
        }
        if (!accepted && IsVisibleToUser)
            await ShowInfoDialogAsync(_localizationService.T("Common.NewWidget"),
                _localizationService.T("Settings.CreateWidget.Unconfirmed"));
    }
}
