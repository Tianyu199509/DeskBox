using DeskBox.Services;
using DeskBox.Services.Distribution;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

/// <summary>
/// Save-failure notice surface (deep review R13, R12 debt ①) and dual-channel
/// coexistence banner (Direct vs. Microsoft Store): both render in the top
/// banner flow row above navigation content.
/// </summary>
public sealed partial class SettingsWindow
{
    private bool _channelCoexistenceBannerDismissed;
    private bool _channelCoexistenceProbeStarted;

    internal void ShowSaveFailedBanner()
    {
        SaveFailedInfoBar.Title = Services.Localized.T("Settings.Persistence.SaveFailedTitle");
        SaveFailedInfoBar.Message = Services.Localized.T("Settings.Persistence.SaveFailedBody");
        SaveFailedInfoBar.Visibility = Visibility.Visible;
        SaveFailedInfoBar.IsOpen = true;
    }

    internal void DismissSaveFailedBanner()
    {
        SaveFailedInfoBar.IsOpen = false;
        SaveFailedInfoBar.Visibility = Visibility.Collapsed;
    }

    private void SaveFailedInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        SaveFailedInfoBar.Visibility = Visibility.Collapsed;
    }

    private void StartChannelCoexistenceBannerProbe()
    {
        if (_channelCoexistenceProbeStarted ||
            _channelCoexistenceBannerDismissed ||
            DeskBoxDataPathService.Current.IsDevelopmentRoot)
        {
            return;
        }

        _channelCoexistenceProbeStarted = true;
        bool isStoreChannel = AppDistributionService.Current.IsMicrosoftStore;
        _ = Task.Run(() => ChannelCoexistenceService.DetectOtherChannelInstalled(isStoreChannel))
            .ContinueWith(task =>
            {
                if (!task.IsCompletedSuccessfully || !task.Result.OtherChannelInstalled)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed || _channelCoexistenceBannerDismissed)
                    {
                        return;
                    }

                    ApplyChannelCoexistenceBannerText();
                    ChannelCoexistenceInfoBar.Visibility = Visibility.Visible;
                    ChannelCoexistenceInfoBar.IsOpen = true;
                });
            }, TaskScheduler.Default);
    }

    private void ApplyChannelCoexistenceBannerText()
    {
        ChannelCoexistenceInfoBar.Title = _localizationService.T("ChannelCoexistence.SettingsBanner.Title");
        ChannelCoexistenceInfoBar.Message = _localizationService.T("Channel.PreferenceHint");
        ChannelCoexistenceActionButton.Content = _localizationService.T("Common.Manage");
    }

    private void ChannelCoexistenceInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _channelCoexistenceBannerDismissed = true;
        ChannelCoexistenceInfoBar.Visibility = Visibility.Collapsed;
    }

    private void PreferredChannel_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement card && DeskBoxDataPathService.Current.IsDevelopmentRoot)
            card.Visibility = Visibility.Collapsed;
    }

    private async void ChannelCoexistenceActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || SettingsRoot.XamlRoot == null || DeskBoxDataPathService.Current.IsDevelopmentRoot) return;
        try
        {
            var registry = ChannelRegistry.Current;
            var current = AppDistributionService.Current.CurrentChannel;
            var (state, release) = await Task.Run(() => (registry.Read(), ReleaseChannels.Choices(current)));
            if (_isClosed || SettingsRoot.XamlRoot == null) return;
            var choices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            choices.Items.Add(_localizationService.T("Channel.FollowActive"));
            choices.SelectedIndex = 0;
            foreach (var entry in release)
            {
                string label = ReleaseChannels.Label(entry.Id, _localizationService.CurrentCultureName);
                choices.Items.Add(entry.Build == null ? label : $"{label}   {entry.Build}");
                if (entry.Name == state.Preferred) choices.SelectedIndex = choices.Items.Count - 1;
            }
            string? backup = ProfileDocuments.Stamp(DeskBoxDataPathService.Current.RootPath)?.CommittedTransfer;
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = _localizationService.T("Channel.PreferenceHint"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(choices);
            var open = new CheckBox { Content = _localizationService.T("Channel.OpenAfterSave") };
            open.IsEnabled = choices.SelectedIndex > 0 && release[choices.SelectedIndex - 1].Id != current;
            choices.SelectionChanged += (_, _) =>
            {
                open.IsEnabled = choices.SelectedIndex > 0 && release[choices.SelectedIndex - 1].Id != current;
                if (!open.IsEnabled) open.IsChecked = false;
            };
            panel.Children.Add(open);
            var compare = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = _localizationService.T("Channel.ReviewOnLaunch"), TextWrapping = TextWrapping.Wrap
                },
                IsChecked = state.ReviewOnLaunch == ReleaseChannels.Get(current).Name
            };
            panel.Children.Add(compare);
            var installedApps = new HyperlinkButton { Content = _localizationService.T("ChannelCoexistence.Action.OpenInstalledApps") };
            installedApps.Click += (_, _) => ChannelCoexistenceService.TryOpenWindowsInstalledAppsSettings(App.Log);
            panel.Children.Add(installedApps);
            if (Guid.TryParseExact(backup, "N", out _))
            {
                string location = Path.Combine(DeskBoxDataPathService.Current.RootPath, ".channel-previous-" + backup);
                if (Directory.Exists(location))
                {
                    var prior = new HyperlinkButton { Content = _localizationService.T("Channel.OpenPrevious") };
                    prior.Click += (_, _) => ShellLaunchService.FireAndForgetOpenPath(location);
                    panel.Children.Add(prior);
                }
            }
            string archive = Path.Combine(DeskBoxDataPathService.Current.RootPath, "backups", "channel-archive");
            if (Directory.Exists(archive))
            {
                var folder = new HyperlinkButton { Content = _localizationService.T("Channel.OpenArchive") };
                folder.Click += (_, _) => ShellLaunchService.FireAndForgetOpenPath(archive);
                panel.Children.Add(folder);
            }
            var result = await ShowDialogWhenFreeAsync(() => new ContentDialog
            {
                Title = _localizationService.T("Channel.Preferred"),
                PrimaryButtonText = _localizationService.T("Common.Save"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                XamlRoot = SettingsRoot.XamlRoot,
                Content = panel
            });
            if (_isClosed || result != ContentDialogResult.Primary) return;
            var chosen = choices.SelectedIndex > 0 ? release[choices.SelectedIndex - 1] : null;
            registry.Select(chosen?.Id, compare.IsChecked == true ? current : null);
            if (chosen != null && chosen.Id != current && open.IsChecked == true &&
                !await Task.Run(() => ReleaseChannels.Open(chosen.Id)))
                await ShowInfoDialogAsync(_localizationService.T("Channel.Preferred"),
                    _localizationService.T("Channel.OpenFailed"));
        }
        catch (Exception ex)
        {
            App.Log($"[Channel] Could not change preferred edition: {ex.Message}");
            if (!_isClosed) await ShowInfoDialogAsync(_localizationService.T("Channel.Preferred"),
                _localizationService.T("Channel.OpenFailed"));
        }
    }
}
