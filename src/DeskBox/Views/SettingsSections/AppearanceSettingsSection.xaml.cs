using System.ComponentModel;
using DeskBox.Features.Appearance;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Views.SettingsSections;

public sealed partial class AppearanceSettingsSection : UserControl
{
    public AppearanceSettingsSection()
    {
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; set; } = null!;

    internal HyperlinkButton BorderManagementLink => ManageBorderOverrides;
    internal CommunityToolkit.WinUI.Controls.SettingsExpander MaterialGroup => MaterialExpander;
    internal Grid MaterialSamples => MaterialPreviewHost;
    internal HyperlinkButton PreviewSwitch => MaterialPreviewToggle;

    internal void ShowPreviewSource(string? label, string? action)
    {
        MaterialPreviewNote.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        MaterialPreviewLabel.Text = label ?? string.Empty;
        MaterialPreviewToggle.Content = action;
        MaterialPreviewToggle.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowBorderScope(LocalizationService strings, int overrides, bool customBackground)
    {
        ManageBorderOverrides.Visibility = overrides > 0 ? Visibility.Visible : Visibility.Collapsed;
        string message = overrides > 0 ? strings.Format("Settings.BorderColor.Overrides", overrides)
            : customBackground ? "" : strings.T("Settings.BorderColor.Description");
        if (customBackground)
            message = (message + " " + strings.T("Settings.BorderColor.Background")).TrimStart();
        BorderColorCard.Description = message;
    }

    public event EventHandler<SettingsSectionNavigationRequestedEventArgs>? NavigationRequested;
    public event EventHandler<RoutedEventArgs>? ChooseBackgroundImageRequested;
    public event EventHandler<RoutedEventArgs>? ClearPerWidgetBackgroundsRequested;
    public event EventHandler<RoutedEventArgs>? OpenSystemTransparencyRequested;
    public event EventHandler? SliderDragStarted;
    public event EventHandler? SliderDragCompleted;

    private void MetricPair_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid grid || grid.Children.Count != 2) return;
        bool compact = args.NewSize.Width < 510;
        Grid.SetColumnSpan((FrameworkElement)grid.Children[0], compact ? 2 : 1);
        var second = (FrameworkElement)grid.Children[1];
        Grid.SetColumn(second, compact ? 0 : 1);
        Grid.SetColumnSpan(second, compact ? 2 : 1);
        Grid.SetRow(second, compact ? 1 : 0);
        grid.RowSpacing = compact && second.Visibility == Visibility.Visible ? 8 : 0;
    }

    private void UndoFileIcons_Click(object sender, RoutedEventArgs e) =>
        (DataContext as AppearanceSettingsViewModel)?.UndoFileIcons();

    private void UndoDensity_Click(object sender, RoutedEventArgs e) =>
        (DataContext as AppearanceSettingsViewModel)?.UndoDensity();

    public void ExpandDensitySection()
    {
        DensityExpander.IsExpanded = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (DensityExpander.IsLoaded)
                DensityExpander.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.05 });
        });
    }

    public void ExpandMaterialSection()
    {
        MaterialExpander.IsExpanded = true;
    }

    private void NestedSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sectionTag })
        {
            NavigationRequested?.Invoke(this, new SettingsSectionNavigationRequestedEventArgs(sectionTag));
        }
    }

    private void AccentPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AppearanceSettingsViewModel editor ||
            sender is not Button { Tag: string hex } ||
            !AccentColorHelper.TryParseHex(hex, out var color))
        {
            return;
        }

        editor.NotifyAccentPresetPicked(AccentColorHelper.ToHex(color));
    }

    private void ChooseWidgetBackgroundImage_Click(object sender, RoutedEventArgs e) =>
        ChooseBackgroundImageRequested?.Invoke(sender, e);

    private void ClearWidgetBackgroundImage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is AppearanceSettingsViewModel editor)
        {
            editor.ClearCurrentBackgroundImage();
        }
    }

    private void ClearPerWidgetBackgroundsButton_Click(object sender, RoutedEventArgs e) =>
        ClearPerWidgetBackgroundsRequested?.Invoke(sender, e);

    private void OpenSystemTransparencySettingsButton_Click(object sender, RoutedEventArgs e) =>
        OpenSystemTransparencyRequested?.Invoke(sender, e);

    private async void OpenPowerSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!WindowsCompatibilityService.IsWindows11OrLater &&
                await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:batterysaver")))
            {
                return;
            }
            if (!await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:powersleep")))
            {
                App.Log("[Settings] Windows power settings could not be opened.");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Settings] Failed to open Windows power settings: {ex.Message}");
        }
    }

    private void AppearanceSlider_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e) =>
        SliderDragStarted?.Invoke(this, EventArgs.Empty);

    private void AppearanceSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) =>
        SliderDragCompleted?.Invoke(this, EventArgs.Empty);

    private void AppearanceSlider_PointerPressed(object sender, PointerRoutedEventArgs e) =>
        SliderDragStarted?.Invoke(this, EventArgs.Empty);

    private void AppearanceSlider_PointerReleased(object sender, PointerRoutedEventArgs e) =>
        SliderDragCompleted?.Invoke(this, EventArgs.Empty);

    private void AppearanceSlider_LostFocus(object sender, RoutedEventArgs e) =>
        SliderDragCompleted?.Invoke(this, EventArgs.Empty);

    private void AppearanceSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
    }
}
