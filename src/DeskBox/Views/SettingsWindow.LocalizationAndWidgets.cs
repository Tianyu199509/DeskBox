using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using DeskBox.Views.SettingsSections;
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
        RefreshAiSettingsEntrySummary();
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
                    row.Culture != _localizationService.CurrentCultureName ||
                    row.HasSettingsPage != entry.HasSettingsPage ||
                    row.HasToggle != entry.ShowToggle);

            if (requiresRebuild)
            {
                ClearFeatureWidgetRows();
                var gallery = SettingsWidgetGalleryCard.CreatePanel();
                FeatureWidgetList.Children.Add(gallery);
                foreach (var entry in entries)
                {
                    var row = CreateFeatureWidgetRow(entry);
                    _featureWidgetRows[entry.Kind] = row;
                    gallery.Children.Add(row.Gallery.Root);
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
        var icon = new WidgetTitleIcon
        {
            IconKind = WidgetTitleIconKindNames.FromWidgetKind(entry.Kind),
            Mode = WidgetTitleIconModeNames.Color,
            IconSize = 16, Glyph = entry.Glyph, LabelText = entry.Title,
            IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center
        };
        var toggle = entry.ShowToggle
            ? new ToggleSwitch()
            : null;
        var label = new TextBlock
        {
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = toggle is not null ? Visibility.Visible : Visibility.Collapsed
        };
        var card = new SettingsWidgetGalleryCard(icon, label, toggle);
        card.Preview.Child = BuiltInWidgetPreview.Create(entry, key => _localizationService.T(key));
        var row = new FeatureWidgetRowElements(card, icon, label, _localizationService.CurrentCultureName,
            toggle, entry.HasSettingsPage, entry.ShowToggle);
        UpdateFeatureWidgetRow(row, entry);
        card.Open.Click += FeatureWidgetSettingsButton_Click;
        if (toggle is not null)
        {
            toggle.Toggled += FeatureWidgetToggle_Toggled;
            label.Tapped += (_, e) =>
            {
                e.Handled = true;
                if (toggle.IsEnabled) toggle.IsOn = !toggle.IsOn;
            };
        }
        return row;
    }

    private void UpdateFeatureWidgetRow(FeatureWidgetRowElements row, FeatureWidgetEntry entry)
    {
        row.Gallery.SetText(entry.Title, entry.DisplayDescription,
            entry.HasSettingsPage && !string.IsNullOrWhiteSpace(entry.SettingsSectionTag));
        row.Gallery.Open.Tag = entry.SettingsSectionTag;
        row.TitleIcon.Glyph = entry.Glyph;
        row.TitleIcon.LabelText = entry.Title;
        if (row.Toggle is { } toggle)
        {
            toggle.Tag = entry.Kind;
            toggle.IsOn = entry.IsEnabled;
            toggle.IsEnabled = entry.CanToggle;
            row.ToggleLabel.Text = _localizationService.T("CustomWidget.Studio.Card.ShowOnDesktop");
            row.ToggleLabel.Opacity = entry.CanToggle ? 1 : 0.5;
            ClearToggleSwitchContent(toggle);
            ToolTipService.SetToolTip(toggle, row.ToggleLabel.Text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, $"{entry.Title} - {row.ToggleLabel.Text}");
        }
    }

    private void ClearFeatureWidgetRows()
    {
        foreach (var row in _featureWidgetRows.Values)
        {
            row.Gallery.Open.Click -= FeatureWidgetSettingsButton_Click;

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
        if (sender is Button { Tag: string sectionTag } && !string.IsNullOrWhiteSpace(sectionTag))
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
        string bodyKey = kind == WidgetKind.Custom
            ? "Settings.FeatureWidgets.ResetCustomDialogBody"
            : "Settings.FeatureWidgets.ResetDialogBody";
        return await ShowDialogWhenFreeAsync(() => SettingsRoot.XamlRoot is null
            ? null
            : new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                Title = _localizationService.Format("Settings.FeatureWidgets.ResetDialogTitle", widgetName),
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
