using DeskBox.Controls.Studio;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views.SettingsSections;

/// <summary>One large navigation target and two independent native controls.</summary>
internal sealed class SettingsWidgetGalleryCard
{
    internal Grid Root { get; } = new();
    internal Button Open { get; } = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        Padding = new Thickness(0), CornerRadius = new CornerRadius(8)
    };
    internal Border Preview { get; } = new()
    {
        IsHitTestVisible = false, BorderThickness = new Thickness(0, 0, 0, 1),
        CornerRadius = new CornerRadius(7, 7, 0, 0), Margin = new Thickness(1, 1, 1, 0)
    };
    internal Image Picture { get; } = new()
    {
        Margin = StudioGalleryThumbnailCache.ThumbnailMargin, Stretch = Stretch.Uniform
    };
    internal ToggleSwitch Toggle { get; } = WidgetVisibilitySwitch.Create(false);
    internal Button More { get; } = new()
    {
        Width = 32, Height = 32, Padding = new Thickness(0),
        Content = new FontIcon { Glyph = "\uE712", FontSize = 15 }
    };
    internal string Name => _title.Text;
    internal bool Saving { get; set; }
    internal bool Updating { get; private set; }
    internal SettingsWidgetThumbnail.Binding? Thumbnail { get; set; }

    private readonly TextBlock _title = new()
    {
        FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
        MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
    };

    internal SettingsWidgetGalleryCard(Style iconStyle)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(152) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRowSpan(Open, 2);
        Root.Children.Add(Open);
        Preview.Child = Picture;
        AutomationProperties.SetAccessibilityView(Preview, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_title, AccessibilityView.Raw);
        Root.Children.Add(Preview);
        var footer = new Grid { Margin = new Thickness(12, 0, 6, 0), ColumnSpacing = 6 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(_title);
        Toggle.Width = 44;
        Grid.SetColumn(Toggle, 1);
        footer.Children.Add(Toggle);
        More.Style = iconStyle;
        Grid.SetColumn(More, 2);
        footer.Children.Add(More);
        Grid.SetRow(footer, 1);
        Root.Children.Add(footer);
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Root.Loaded += (_, _) => ApplyTheme();
    }

    internal void SetState(string title, bool visible, string toggle, string more)
    {
        if (Name != title || _toggleText != toggle || _moreText != more)
        {
            _title.Text = title;
            _toggleText = toggle;
            _moreText = more;
            AutomationProperties.SetName(Open, title);
            ToolTipService.SetToolTip(Open, title);
            WidgetVisibilitySwitch.SetLabel(Toggle, title, toggle);
            AutomationProperties.SetName(More, $"{title} - {more}");
            ToolTipService.SetToolTip(More, more);
        }
        if (Saving || Toggle.IsOn == visible) return;
        Updating = true;
        try { Toggle.IsOn = visible; }
        finally { Updating = false; }
    }

    internal void ShowUnavailablePreview()
    {
        if (Picture.Source is null && ReferenceEquals(Preview.Child, Picture))
            Preview.Child = new FontIcon { Glyph = "\uE8A9", FontSize = 26, Opacity = 0.6 };
    }

    private string? _toggleText, _moreText;

    private void ApplyTheme()
    {
        Brush? Brush(string key) => NeutralInteractionBrush.ResolveThemedResource(key, Root);
        Open.Background = Brush("CardBackgroundFillColorDefaultBrush");
        Open.BorderBrush = Brush("CardStrokeColorDefaultBrush");
        Preview.Background = WindowsCompatibilityService.IsHighContrast
            ? Brush("CardBackgroundFillColorDefaultBrush")
            : new SolidColorBrush(Root.ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(255, 55, 55, 57)
                : Windows.UI.Color.FromArgb(255, 242, 243, 245));
        Preview.BorderBrush = Brush("DividerStrokeColorDefaultBrush");
    }
}
