using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private StackPanel BuildTitleStylePage(LocalizationService localization, WidgetQuickSettings owner)
    {
        string T(string key) => localization.T(key);
        string follow = T("Widget.ChromeMode.System");
        var panel = new StackPanel { Spacing = 10, Width = 312 };
        panel.Children.Add(new TextBlock
        {
            Text = T("Settings.Caption.Title"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });

        bool CanEdit() => owner.IsActive && panel.IsLoaded;

        void Commit()
        {
            if (_isInMultiMemberWidgetGroup) RefreshWidgetGroupPresentation();
            ApplyTitleBarLayout();
            SettingsService.UpdateWidget(Config, notifySubscribers: false);
        }

        void Choice(string key, string[] labels, int selection, Action<int> change)
        {
            if (labels.Length < 5 && key != "Settings.Caption.Alignment")
            {
                var radio = new RadioButtons
                {
                    Header = T(key), MaxColumns = 2, ItemsSource = labels, SelectedIndex = selection
                };
                AutomationProperties.SetName(radio, T(key));
                radio.SelectionChanged += (_, _) =>
                {
                    if (!CanEdit() || radio.SelectedIndex < 0 || radio.SelectedIndex == selection) return;
                    selection = radio.SelectedIndex;
                    change(selection);
                    Commit();
                };
                panel.Children.Add(radio);
                return;
            }
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, Header = T(key),
                ItemsSource = labels, SelectedIndex = selection
            };
            AutomationProperties.SetName(combo, T(key));
            combo.SelectionChanged += (_, _) =>
            {
                if (!CanEdit() || combo.SelectedIndex < 0 || combo.SelectedIndex == selection) return;
                selection = combo.SelectedIndex;
                change(selection);
                Commit();
            };
            panel.Children.Add(combo);
        }

        Choice("Settings.WidgetTitleIcon.Title",
            [follow, T("Settings.Caption.Show"), T("Settings.WidgetTitleIcon.Hidden")],
            Config.TitleIconVisibleOverride switch { true => 1, false => 2, _ => 0 },
            i => Config.TitleIconVisibleOverride = i switch { 1 => true, 2 => false, _ => null });
        string?[] alignments = [null, WidgetLayoutOptions.Left, WidgetLayoutOptions.Center, WidgetLayoutOptions.Right];
        Choice("Settings.Caption.Alignment",
            [follow, T("Settings.Caption.Left"), T("Settings.Caption.Center"), T("Settings.Caption.Right")],
            Math.Max(0, Array.IndexOf(alignments, Config.TitleAlignmentOverride)),
            i => Config.TitleAlignmentOverride = alignments[i]);
        const int start = WidgetLayoutOptions.MinimumFontSize;
        Choice("Settings.Caption.Font",
            [follow, .. Enumerable.Range(start, WidgetLayoutOptions.MaximumFontSize - start + 1).Select(n => $"{n} px")],
            Config.TitleFontSizeOverride is double size ? (int)size - start + 1 : 0,
            i => Config.TitleFontSizeOverride = i == 0 ? null : i + start - 1);

        var inherit = new CheckBox { Content = T("Widget.Caption.FollowOpacity"), IsChecked = !Config.TitleOpacityOverride.HasValue };
        var caption = new TextBlock();
        var alpha = new Slider
        {
            Minimum = 0, Maximum = 100, StepFrequency = 1,
            Value = Math.Round(WidgetTitleStyle.Resolve(SettingsService.Settings.WidgetShell, Config).Text.Opacity * 100),
            IsEnabled = Config.TitleOpacityOverride.HasValue
        };
        string label = T("Settings.Caption.Opacity");
        AutomationProperties.SetName(alpha, label);
        void ShowOpacity() => caption.Text = $"{label}  {alpha.Value:0}%";
        ShowOpacity();
        alpha.ValueChanged += (_, _) =>
        {
            ShowOpacity();
            if (!CanEdit() || inherit.IsChecked == true) return;
            Config.TitleOpacityOverride = alpha.Value / 100;
            Commit();
        };
        inherit.Click += (_, _) =>
        {
            if (!CanEdit()) return;
            alpha.IsEnabled = inherit.IsChecked != true;
            Config.TitleOpacityOverride = alpha.IsEnabled ? alpha.Value / 100 : null;
            if (!alpha.IsEnabled) alpha.Value = Math.Round(SettingsService.Settings.WidgetShell.WidgetTitleOpacity * 100);
            Commit();
        };
        panel.Children.Add(caption);
        panel.Children.Add(inherit);
        panel.Children.Add(alpha);
        var reset = new Button { Content = T("Widget.Caption.Reset"), HorizontalAlignment = HorizontalAlignment.Stretch };
        reset.Click += (_, _) =>
        {
            if (!CanEdit()) return;
            Config.TitleIconVisibleOverride = null;
            Config.TitleAlignmentOverride = null;
            Config.TitleFontSizeOverride = null;
            Config.TitleOpacityOverride = null;
            Commit();
            owner.GoBack();
        };
        panel.Children.Add(reset);
        return panel;
    }
}
