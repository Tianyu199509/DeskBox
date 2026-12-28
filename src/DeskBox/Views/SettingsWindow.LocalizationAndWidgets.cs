using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using DeskBox.Views.SettingsSections;
using CommunityToolkit.WinUI.Controls;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices;
using Windows.System;
using WinRT.Interop;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.UpdateSummaryText))
        {
            ResetStaleUpdateNotes();
            return;
        }

        if (e.PropertyName == nameof(SettingsViewModel.FeatureWidgetEntries))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(RefreshFeatureWidgetList);
                return;
            }

            RefreshFeatureWidgetList();
            return;
        }

        if (e.PropertyName == nameof(SettingsViewModel.ManagedStorageRootPath))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(RefreshManagedStoragePathWarning);
                return;
            }

            RefreshManagedStoragePathWarning();
            return;
        }

        if (e.PropertyName == nameof(SettingsViewModel.UpdateActivityCardVisibility))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(() => UpdateResponsiveLayout(GetWindowWidth()));
                return;
            }

            UpdateResponsiveLayout(GetWindowWidth());
        }

    }

    private void OnLanguageChanged()
    {
        RefreshLocalizedContent();
    }

    public void RefreshLocalizedContent()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshLocalizedContent);
            return;
        }

        if (_isClosed)
        {
            return;
        }

        ApplyLocalizedText();

    }

    private void ApplyLocalizedText()
    {
        if (SettingsRoot is not null)
        {
            SettingsRoot.FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(_localizationService.CurrentCultureName)
                ? FlowDirection.RightToLeft
                : FlowDirection.LeftToRight;
        }
        Title = _localizationService.T("Settings.WindowTitle");
        Localized.RefreshAll(_localizationService);
        ResetStaleUpdateNotes();
        RefreshBorderScope();
        UpdateTitleBarInsets();
        if (SaveFailedInfoBar.IsOpen)
        {
            SaveFailedInfoBar.Title = Localized.T("Settings.Persistence.SaveFailedTitle");
            SaveFailedInfoBar.Message = Localized.T("Settings.Persistence.SaveFailedBody");
        }
        if (ChannelCoexistenceInfoBar.IsOpen)
        {
            ApplyChannelCoexistenceBannerText();
        }
        RefreshSettingsSearchResults();
        ApplyToggleSwitchContentVisibility();
        RefreshFeatureWidgetList();
        ViewModel.RefreshGlobalHotkeyState();
        RefreshGlobalHotkeyControls();
        if (_settingsSectionElements.TryGetValue("CustomWidgetSettings", out FrameworkElement? customWidget) &&
            customWidget is DeskBox.Views.SettingsSections.CustomWidgetSettingsSection customWidgetSection)
        {
            customWidgetSection.RefreshInstances();
        }
        if (_settingsSectionElements.TryGetValue("AiSettings", out FrameworkElement? aiSettings) &&
            aiSettings is DeskBox.Views.SettingsSections.AiSettingsSection aiSettingsSection)
        {
            aiSettingsSection.RefreshState();
        }
        if (_settingsSectionElements.TryGetValue("SearchSettings", out FrameworkElement? search) &&
            search is DeskBox.Views.SettingsSections.SearchSettingsSection searchSection)
        {
            searchSection.RefreshFromSettings();
        }
        if (_settingsSectionElements.TryGetValue("ClipboardSettings", out FrameworkElement? clipboard) &&
            clipboard is DeskBox.Views.SettingsSections.ClipboardSettingsSection clipboardSection)
        {
            clipboardSection.RefreshFromSettings();
        }
        SyncCapsuleModeEntryCard(reloadOptions: true);
        SyncMaintenanceEntryCards();
        RefreshDisplaysEntrySummary();
        RefreshManagedStoragePathWarning();
        RefreshManagedStorageDesktopShortcutState();
        SyncManagedStorageQuickAccessToggleState();
        if (TryGetSectionRoute(_currentSettingsSection, out SettingsSectionRoute? route))
        {
            UpdateBreadcrumb(route);
        }
        if (string.Equals(_currentSettingsSection, "AppearanceDetail", StringComparison.Ordinal))
        {
            _ = RefreshOrphanFoldersSummaryAsync();
        }
        if (string.Equals(_currentSettingsSection, "Maintenance", StringComparison.Ordinal))
        {
            RefreshStorageOverviewCards();
            _ = RefreshBackupSnapshotInventoryAsync();
        }
    }

    private void ApplyToggleSwitchContentVisibility()
    {
        foreach (var toggle in FindDescendants<ToggleSwitch>(SettingsRoot))
        {
            ClearToggleSwitchContent(toggle);
        }
    }

    private static void ClearToggleSwitchContent(ToggleSwitch toggle)
    {
        toggle.OnContent = string.Empty;
        toggle.OffContent = string.Empty;
    }

    private void RefreshFeatureWidgetList()
    {
        if (FeatureWidgetList is null)
        {
            return;
        }

        _isRefreshingFeatureWidgetList = true;
        try
        {
            var entries = ViewModel.FeatureWidgetEntries.ToArray();
            bool requiresRebuild = entries.Length != _featureWidgetRows.Count ||
                entries.Any(entry =>
                    !_featureWidgetRows.TryGetValue(entry.Kind, out var row) ||
                    row.HasSettingsPage != entry.HasSettingsPage ||
                    row.HasToggle != entry.ShowToggle);

            if (requiresRebuild)
            {
                ClearFeatureWidgetRows();
                foreach (var entry in entries)
                {
                    var row = CreateFeatureWidgetRow(entry);
                    _featureWidgetRows[entry.Kind] = row;
                    FeatureWidgetList.Children.Add(row.Card);
                }
            }
            else
            {
                foreach (var entry in entries)
                {
                    UpdateFeatureWidgetRow(_featureWidgetRows[entry.Kind], entry);
                }
            }
        }
        finally
        {
            _isRefreshingFeatureWidgetList = false;
        }

        ApplyToggleSwitchContentVisibility();
    }

    private FeatureWidgetRowElements CreateFeatureWidgetRow(FeatureWidgetEntry entry)
    {
        var card = new SettingsCard
        {
            IsClickEnabled = entry.HasSettingsPage && !string.IsNullOrWhiteSpace(entry.SettingsSectionTag),
            HorizontalContentAlignment = HorizontalAlignment.Right
        };
        card.Click += FeatureWidgetSettingsButton_Click;
        var icon = new WidgetTitleIcon
        {
            IconKind = WidgetTitleIconKindNames.FromWidgetKind(entry.Kind),
            Mode = WidgetTitleIconModeNames.Color,
            IconSize = 16, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center
        };
        var title = new TextBlock { Style = (Style)SettingsRoot.Resources["SettingTitleTextStyle"] };
        var description = new TextBlock { Style = (Style)SettingsRoot.Resources["SettingDescriptionTextStyle"] };
        var textPanel = new StackPanel();
        textPanel.Children.Add(title);
        textPanel.Children.Add(description);
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(icon);
        Grid.SetColumn(textPanel, 1);
        header.Children.Add(textPanel);
        card.Header = header;

        var toggle = entry.ShowToggle ? WidgetVisibilitySwitch.Create(entry.IsEnabled) : null;
        var row = new FeatureWidgetRowElements(card, icon, title, description, toggle,
            entry.HasSettingsPage, entry.ShowToggle);
        UpdateFeatureWidgetRow(row, entry);
        if (toggle is not null)
        {
            card.Content = toggle;
            toggle.Toggled += FeatureWidgetToggle_Toggled;
        }
        return row;
    }

    private void UpdateFeatureWidgetRow(FeatureWidgetRowElements row, FeatureWidgetEntry entry)
    {
        row.TitleText.Text = entry.Title;
        row.DescriptionText.Text = entry.DisplayDescription;
        row.Card.Tag = entry.SettingsSectionTag;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row.Card, entry.Title);
        row.TitleIcon.Glyph = entry.Glyph;
        row.TitleIcon.LabelText = entry.Title;
        if (row.Toggle is { } toggle)
        {
            toggle.Tag = entry.Kind;
            toggle.IsOn = entry.IsEnabled;
            toggle.IsEnabled = entry.CanToggle;
            WidgetVisibilitySwitch.SetLabel(toggle, entry.Title,
                _localizationService.T("CustomWidget.Studio.Card.ShowOnDesktop"));
        }
    }

    private void ClearFeatureWidgetRows()
    {
        foreach (var row in _featureWidgetRows.Values)
        {
            row.Card.Click -= FeatureWidgetSettingsButton_Click;

            if (row.Toggle is not null)
            {
                row.Toggle.Toggled -= FeatureWidgetToggle_Toggled;
            }
        }

        _featureWidgetRows.Clear();
        FeatureWidgetList?.Children.Clear();
    }

    private void FeatureWidgetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is SettingsCard { Tag: string sectionTag } && !string.IsNullOrWhiteSpace(sectionTag))
        {
            NavigateToSettingsSection(sectionTag);
        }
    }

    private async Task<bool> ConfirmFeatureWidgetResetAsync(WidgetKind kind)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return false;
        }

        string titleKey = kind switch
        {
            WidgetKind.QuickCapture => "QuickCapture.Name",
            WidgetKind.Custom => "CustomWidget.Title",
            _ => $"{kind}.Title"
        };
        string widgetName = _localizationService.T(titleKey);
        string bodyKey = SettingsViewModel.GetFeatureResetPlan(kind).DescriptionKey;
        return await ShowDialogWhenFreeAsync(() => SettingsRoot.XamlRoot is null
            ? null
            : new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                Title = kind switch
                {
                    WidgetKind.Todo => _localizationService.T("Settings.Todo.ResetWidget.Title"),
                    WidgetKind.QuickCapture => _localizationService.T("Settings.QuickCapture.ResetWidget.Title"),
                    _ => _localizationService.Format("Settings.FeatureWidgets.ResetDialogTitle", widgetName)
                },
                PrimaryButtonText = _localizationService.T("Settings.FeatureWidgets.ResetConfirm"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock
                {
                    Text = _localizationService.T(bodyKey),
                    TextWrapping = TextWrapping.Wrap
                }
            }) == ContentDialogResult.Primary;
    }

    private async void FeatureWidgetSubPageResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kindName } button ||
            !Enum.TryParse(kindName, out WidgetKind kind))
        {
            return;
        }

        if (!await ConfirmFeatureWidgetResetAsync(kind))
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            await ViewModel.ResetFeatureWidgetAsync(kind);
            RefreshFeatureWidgetList();
            if (kind is WidgetKind.Music or WidgetKind.Weather)
            {
                SyncMusicWeatherFeatureEnableState(
                    kind == WidgetKind.Music ? "MusicSettings" : "WeatherSettings");
            }
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void OnFeatureSubPageWidgetReset(object? sender, EventArgs e)
    {
        RefreshFeatureWidgetList();
    }

    private void FeatureWidgetToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isRefreshingFeatureWidgetList)
        {
            return;
        }

        if (sender is ToggleSwitch { Tag: WidgetKind kind } toggle)
        {
            ViewModel.SetWidgetEnabled(kind, toggle.IsOn);
            DispatcherQueue.TryEnqueue(RefreshFeatureWidgetList);
        }
    }
}
