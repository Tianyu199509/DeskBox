using System.ComponentModel;
using DeskBox.Services;
using DeskBox.Views.SettingsSections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private readonly SettingsWindowPreferencesStore _preferencesStore = new();
    private SettingsWindowPreferences _preferences = new();
    private VisualThemePicker? _themePicker;
    private VisualTheme? _undoTheme;
    private bool _themeRefreshQueued;

    private void InitializeSettingsPersonalization()
    {
        _preferences = _preferencesStore.Read();
        GeneralCollapseCard.DataContext = _capsuleSettingsViewModel;
        AdvancedSettingsToggle.IsOn = _preferences.Advanced;
        AdvancedSettingsToggle.Toggled += AdvancedSettingsToggle_Toggled;
        RegisterSettingsDetails("General", GeneralSection);
        UpdateSettingsDetails("General");
        _appearanceSettingsViewModel.PropertyChanged += AppearanceEditorChanged;
        _settingsService.SettingsChanged += QueueThemeRefresh;
        _themeService.AppearanceChanged += QueueThemeRefresh;
        RefreshThemePicker();
    }

    private void ReleaseSettingsPersonalization()
    {
        AdvancedSettingsToggle.Toggled -= AdvancedSettingsToggle_Toggled;
        _appearanceSettingsViewModel.PropertyChanged -= AppearanceEditorChanged;
        _settingsService.SettingsChanged -= QueueThemeRefresh;
        _themeService.AppearanceChanged -= QueueThemeRefresh;
        if (_themePicker is { } picker)
        {
            picker.Selected -= SelectVisualTheme;
            picker.UndoRequested -= UndoVisualTheme;
            picker.SaveRequested -= SavePersonalTheme;
            picker.SavedThemeRequested -= ApplyPersonalTheme;
            picker.PreviewRequested -= PreviewVisualTheme;
        }
        _pageDetails.Clear();
    }

    private void RefreshPersonalizationLanguage()
    {
        _themePicker?.RefreshLanguage();
        UpdateSettingsDetails(_currentSettingsSection);
        RefreshThemePicker();
    }

    private void InitializeThemePicker(AppearanceSettingsSection section)
    {
        _themePicker = new VisualThemePicker(_localizationService);
        _themePicker.Selected += SelectVisualTheme;
        _themePicker.UndoRequested += UndoVisualTheme;
        _themePicker.SaveRequested += SavePersonalTheme;
        _themePicker.SavedThemeRequested += ApplyPersonalTheme;
        _themePicker.PreviewRequested += PreviewVisualTheme;
        section.AttachThemePicker(_themePicker.Root);
        RefreshThemePicker();
    }

    private void AppearanceEditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        // A drag already streams live previews to the actual desktop. Rebuild
        // the small sample just once, when the final values are committed.
        if (!_isAppearanceSliderDragging) QueueThemeRefresh();
    }

    private void QueueThemeRefresh()
    {
        if (_isClosed || _themeRefreshQueued) return;
        _themeRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _themeRefreshQueued = false;
            if (!_isClosed) RefreshThemePicker();
        })) _themeRefreshQueued = false;
    }

    private void RefreshThemePicker()
    {
        var value = VisualTheme.Capture(_settingsService.Settings);
        var builtIn = VisualTheme.BuiltIn.FirstOrDefault(item => item.Style == value);
        string name = value == _preferences.SavedTheme && _preferences.ThemeName is { } saved
            ? saved : _localizationService.T(builtIn?.NameKey ?? "Settings.Density.Custom");
        GeneralThemeName.Text = name;
        _themePicker?.Display(value, name, _preferences, _undoTheme is not null, _themeService.GetEffectiveAccentColor());
    }

    private void SelectVisualTheme(VisualThemeOption theme) => ApplyVisualTheme(theme.Style);

    private void ApplyPersonalTheme()
    {
        if (_preferences.SavedTheme is { } saved) ApplyVisualTheme(saved);
    }

    private void UndoVisualTheme()
    {
        if (_undoTheme is { } previous) ApplyVisualTheme(previous, undo: true);
    }

    private void ApplyVisualTheme(VisualTheme target, bool undo = false)
    {
        CommitAppearanceSliderDrag();
        var settings = _settingsService.Settings;
        var current = VisualTheme.Capture(settings);
        if (!undo && current == target) return;
        _undoTheme = undo ? null : current;
        target.Apply(settings);
        _themeService.RefreshAppearance();
        _settingsService.NotifyAppearancePreviewNow();
        _settingsService.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        RefreshThemePicker();
    }

    private bool SavePreferences(SettingsWindowPreferences value)
    {
        if (!_preferencesStore.TryWrite(value))
        {
            _ = ShowInfoDialogAsync(_localizationService.T("Settings.Persistence.SaveFailedTitle"),
                _localizationService.T("Settings.Personalize.SaveFailed"));
            return false;
        }
        _preferences = value;
        return true;
    }

    private async void SavePersonalTheme()
    {
        var name = new TextBox
        {
            Header = _localizationService.T("Settings.Personalize.Name"),
            Text = _preferences.ThemeName ?? _localizationService.T("Settings.Personalize.Mine"),
            MaxLength = 40
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(name);
        if (_preferences.SavedTheme is not null)
            panel.Children.Add(new TextBlock { Text = _localizationService.T("Settings.Personalize.Replace"),
                TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T("Settings.Personalize.Save"),
            Content = panel,
            PrimaryButtonText = _localizationService.T("Common.Save"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await ShowDialogWhenFreeAsync(() => dialog) != ContentDialogResult.Primary || _isClosed) return;
        if (SavePreferences(_preferences with
            { ThemeName = name.Text.Trim(), SavedTheme = VisualTheme.Capture(_settingsService.Settings) }))
            RefreshThemePicker();
    }

    private async void PreviewVisualTheme()
    {
        if (_themePicker is null) return;
        await ShowDialogWhenFreeAsync(() => new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = GeneralThemeName.Text,
            Content = _themePicker.CreatePreview(),
            CloseButtonText = _localizationService.T("Common.Close")
        });
    }
}
