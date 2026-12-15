using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private void QueueBorderScopeRefresh()
    {
        if (!_isClosed) DispatcherQueue.TryEnqueue(RefreshBorderScope);
    }

    private void RefreshBorderScope()
    {
        if (_isClosed || AppearanceSection is not { } section) return;
        var settings = _settingsService.Settings;
        var widgets = settings.WidgetLayout.Widgets;
        int overrides = widgets.Count(w => WidgetBorderCustomization.GetModeOverride(w) is not null);
        bool customBackground = WidgetBackgroundCustomization.IsGlobalImageBackgroundActive(settings) ||
            widgets.Any(WidgetBackgroundCustomization.HasCustomBackground);
        section.ShowBorderScope(_localizationService, overrides, customBackground);
    }

    private async void ManageBorderOverrides_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || SettingsRoot.XamlRoot is null) return;
        var entries = new List<(CheckBox Check, string Id, string Mode)>();
        var list = new StackPanel { Spacing = 4 };
        string T(string key) => _localizationService.T(key);

        // Freeze the IDs and values shown, not references into the live layout:
        // a push from the resident process can replace that layout during the dialog.
        foreach (var widget in _settingsService.Settings.WidgetLayout.Widgets)
        {
            if (WidgetBorderCustomization.GetModeOverride(widget) is not { } mode) continue;
            string title = CustomWidgetTemplates.ResolveAutoDisplayTitle(widget, _localizationService);
            string label = title + " · " + T("Widget.Border." + mode);
            var check = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, label);
            entries.Add((check, widget.Id, mode));
            list.Children.Add(check);
        }
        if (entries.Count == 0)
        {
            RefreshBorderScope();
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            RequestedTheme = _themeService.EffectiveTheme,
            Title = T("Settings.BorderColor.Select"),
            Content = new ScrollViewer { Content = list, MaxHeight = 300 },
            PrimaryButtonText = T("Widget.Border.UseGlobal"),
            CloseButtonText = T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = entries.Count == 1
        };
        if (entries.Count == 1) entries[0].Check.IsChecked = true;
        foreach (var entry in entries)
            entry.Check.Click += (_, _) => dialog.IsPrimaryButtonEnabled = entries.Any(item => item.Check.IsChecked == true);

        if (await ShowDialogWhenFreeAsync(() => dialog) != ContentDialogResult.Primary || _isClosed) return;
        var selected = entries.Where(item => item.Check.IsChecked == true)
            .ToDictionary(item => item.Id, item => item.Mode, StringComparer.Ordinal);
        if (selected.Count > 0) await _widgetActions.ResetWidgetBorderOverrides(selected);
        if (!_isClosed) RefreshBorderScope();
    }
}
