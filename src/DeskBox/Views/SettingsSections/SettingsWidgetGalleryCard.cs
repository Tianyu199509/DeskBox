using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views.SettingsSections;

/// <summary>One native button for navigation. Icon, commands and switch are independent hit targets.</summary>
internal sealed class SettingsWidgetGalleryCard
{
    // Keep both tabs on the same grid. Three columns fit the default settings content width (668 DIP).
    internal static CustomWidgetUniformGridPanel CreatePanel() => new()
    {
        MinItemWidth = 212, Spacing = 12, MaxColumns = 3
    };

    internal Grid Root { get; } = new();
    internal Button Open { get; } = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(8)
    };
    internal Border Preview { get; } = new()
    {
        IsHitTestVisible = false,
        BorderThickness = new Thickness(0, 0, 0, 1),
        CornerRadius = new CornerRadius(7, 7, 0, 0),
        Margin = new Thickness(1, 1, 1, 0)
    };
    private readonly TextBlock _title = new()
    {
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
        MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
    };
    private readonly TextBlock _description = new()
    {
        FontSize = 12, MaxLines = 2, MinHeight = 34, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
    };
    internal SettingsWidgetGalleryCard(FrameworkElement icon, ToggleSwitch? toggle, FrameworkElement? commands = null)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(152) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRowSpan(Open, 3);
        Root.Children.Add(Open);
        AutomationProperties.SetAccessibilityView(Preview, AccessibilityView.Raw);
        Root.Children.Add(Preview);

        var meta = new Grid
        {
            Margin = new Thickness(12, 7, 12, commands is null ? 12 : 6),
            ColumnSpacing = 6, RowSpacing = 2
        };
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meta.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 32 });
        meta.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        meta.Children.Add(icon);
        Grid.SetColumn(_title, 1);
        meta.Children.Add(_title);
        if (toggle is not null)
        {
            toggle.MinWidth = 44;
            toggle.MinHeight = 32;
            toggle.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(toggle, 2);
            meta.Children.Add(toggle);
        }
        Grid.SetRow(_description, 1);
        Grid.SetColumnSpan(_description, 3);
        meta.Children.Add(_description);
        Grid.SetRow(meta, 1);
        Root.Children.Add(meta);

        if (commands is not null)
        {
            commands.Margin = new Thickness(10, 0, 10, 10);
            Grid.SetRow(commands, 2);
            Root.Children.Add(commands);
        }
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Root.Loaded += (_, _) => ApplyTheme();
    }

    internal void SetText(string title, string description, bool navigable = true)
    {
        _title.Text = title;
        _description.Text = description;
        Open.IsEnabled = navigable;
        AutomationProperties.SetName(Open, title);
        AutomationProperties.SetHelpText(Open, description);
        ToolTipService.SetToolTip(Open, string.IsNullOrWhiteSpace(description) ? title : title + "\n" + description);
    }

    private void ApplyTheme()
    {
        Brush? Brush(string key) => NeutralInteractionBrush.ResolveThemedResource(key, Root);
        Open.Background = Brush("CardBackgroundFillColorDefaultBrush");
        Open.BorderBrush = Brush("CardStrokeColorDefaultBrush");
        Preview.Background = Brush("SubtleFillColorSecondaryBrush");
        Preview.BorderBrush = Brush("DividerStrokeColorDefaultBrush");
        _description.Foreground = Brush("TextFillColorSecondaryBrush");
    }
}
