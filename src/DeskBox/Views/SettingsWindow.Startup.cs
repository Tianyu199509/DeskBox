using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Windows.System;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private void SettingsWindow_Activated(
        object sender,
        WindowActivatedEventArgs args)
    {
        bool isActive = args.WindowActivationState != WindowActivationState.Deactivated;
        global::DeskBox.Views.Dialogs.HotkeyRecorderDialog.NotifyHostWindowActivationChanged(isActive);
        if (!isActive)
        {
            return;
        }

        ViewModel.RefreshAutoStartState();
        RefreshSystemAppearanceStates();
        QueueWallpaperRefresh();
        CustomWidgetAiCredentialStore.Shared.CheckForExternalChangesAndNotify();
        RefreshAiSettingsEntrySummary();
    }

    private void RefreshStartupStatus_Click(object sender, RoutedEventArgs e) =>
        ViewModel.RefreshAutoStartState();

    private async void RepairStartup_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.StartupRepairVisibility == Visibility.Visible)
            await ViewModel.SetAutoStartEnabledAsync(true);
    }

    private async void SwitchStartupInstallation_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.StartupSwitchTarget is not { } target || SettingsRoot.XamlRoot is null) return;
        try
        {
            var result = await ShowDialogWhenFreeAsync(() => new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                Title = _localizationService.T("Settings.AutoStart.Switch"),
                Content = new TextBlock
                {
                    Text = _localizationService.T("Settings.AutoStart.Conflict") + "\n" + target +
                        "\n\n→ " + AppExecutablePath.ResolveMainExecutablePath(),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                },
                PrimaryButtonText = _localizationService.T("Settings.AutoStart.Switch"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close
            });
            if (!_isClosed && result == ContentDialogResult.Primary && ViewModel.StartupSwitchTarget == target)
                await ViewModel.SetAutoStartEnabledAsync(true, target);
        }
        catch (Exception ex)
        {
            App.Log($"[Startup] Could not switch startup installation: {ex.Message}");
        }
    }

    private async void OpenStartupAppsSettingsButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await OpenStartupAppsSettingsAsync();
    }

    private async Task<bool> OpenStartupAppsSettingsAsync()
    {
        try
        {
            bool launched = await Launcher.LaunchUriAsync(
                new Uri("ms-settings:startupapps"));
            if (!launched)
            {
                App.Log("[Startup] Windows Startup apps settings could not be opened.");
            }

            return launched;
        }
        catch (Exception ex)
        {
            App.Log($"[Startup] Failed to open Windows Startup apps settings: {ex}");
            return false;
        }
    }
}
