using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;

namespace DeskBox.Views.SettingsSections;

/// <summary>Local samples only. Opening settings must not start a widget or reveal its private data.</summary>
internal static class BuiltInWidgetPreview
{
    internal static Viewbox Create(FeatureWidgetEntry entry, Func<string, string> text)
    {
        UIElement sample = entry.Kind switch
        {
            WidgetKind.Weather => Weather(text),
            WidgetKind.Music => Music(),
            WidgetKind.Glance => Clock(text),
            _ => List(entry, text)
        };
        return new Viewbox
        {
            Stretch = Stretch.Uniform, Margin = new Thickness(14, 12, 14, 12),
            IsHitTestVisible = false, Child = sample
        };
    }

    private static FrameworkElement List(FeatureWidgetEntry entry, Func<string, string> text)
    {
        var list = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(new FontIcon
        {
            Glyph = entry.Glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(Label(entry.Title, 16, bold: true));
        list.Children.Add(header);
        switch (entry.Kind)
        {
            case WidgetKind.QuickCapture:
                list.Children.Add(Line("\uE70F", text("QuickCapture.InputPlaceholder"), dim: true));
                list.Children.Add(Line("\uE70B", text("Settings.FeatureWidgets.Preview.Packing"), "09:41"));
                list.Children.Add(Line("\uE71B", "DeskBox", "08:30"));
                break;
            case WidgetKind.Clipboard:
                list.Children.Add(Line("\uE721", text("Clipboard.Search.Placeholder"), dim: true));
                list.Children.Add(Line("\uE8A5", text("Settings.FeatureWidgets.Preview.Meeting"), "Ctrl + 1"));
                list.Children.Add(Line("\uE8AB", "Photo.png", "Ctrl + 2"));
                break;
            case WidgetKind.Todo:
                list.Children.Add(Line("\uE710", text("Todo.AddPlaceholder"), dim: true));
                list.Children.Add(Line("\uEA3A", text("Settings.FeatureWidgets.Preview.Meeting"), "10:30"));
                list.Children.Add(Line("\uE73E", text("Settings.FeatureWidgets.Preview.Report"), "16:00", dim: true));
                break;
        }
        return Frame(list, null);
    }

    private static Grid Line(string glyph, string title, string? trailing = null, bool dim = false)
    {
        var row = new Grid
        {
            Padding = new Thickness(9, 0, 9, 0), Height = 32, ColumnSpacing = 8,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(24, 128, 128, 128))
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
        var caption = Label(title, 14);
        caption.Opacity = dim ? 0.68 : 1;
        Grid.SetColumn(caption, 1);
        row.Children.Add(caption);
        if (trailing is not null)
        {
            var time = Label(trailing, 12);
            time.Opacity = 0.72;
            Grid.SetColumn(time, 2);
            row.Children.Add(time);
        }
        return row;
    }

    private static Border Weather(Func<string, string> text)
    {
        var panel = new Grid();
        var summary = new StackPanel { Spacing = 2, MaxWidth = 148, HorizontalAlignment = HorizontalAlignment.Left };
        summary.Children.Add(Label("23°", 46, true));
        summary.Children.Add(Label(text("Weather.Condition.1"), 16));
        panel.Children.Add(summary);
        panel.Children.Add(new Image
        {
            Width = 88, Height = 88, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Source = new SvgImageSource(new Uri("ms-appx:///Assets/WeatherIcons/partly-cloudy-day.svg"))
        });
        var range = Line("\uE8BD", text("Weather.Tomorrow"), "18°    25°");
        range.VerticalAlignment = VerticalAlignment.Bottom;
        panel.Children.Add(range);
        return Frame(panel, Gradient(0x204875, 0x3678A1));
    }

    private static Border Music()
    {
        var grid = new Grid { FlowDirection = FlowDirection.LeftToRight };
        grid.Children.Add(new Border
        {
            Width = 72, Height = 72, CornerRadius = new CornerRadius(8), Background = Gradient(0xF4A17F, 0x7463BC),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
            Child = new FontIcon { Glyph = "\uEC4F", FontSize = 32, Foreground = new SolidColorBrush(Colors.White) }
        });
        var song = new StackPanel { Margin = new Thickness(86, 10, 0, 0), Spacing = 4 };
        song.Children.Add(Label("Morning Light", 19, true));
        song.Children.Add(Label("01:18    /    03:42", 13));
        grid.Children.Add(song);
        var track = new Grid { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 86, 0, 0), Background = new SolidColorBrush(Color.FromArgb(48,255,255,255)) };
        track.Children.Add(new Border { Width = 88, HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Colors.White) });
        grid.Children.Add(track);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 32,
            VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (string glyph in new[] { "\uE892", "\uE769", "\uE893" })
            controls.Children.Add(new FontIcon { Glyph = glyph, FontSize = 19 });
        grid.Children.Add(controls);
        return Frame(grid, Gradient(0x27203B, 0x764763));
    }

    private static Border Clock(Func<string, string> text)
    {
        var clock = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        clock.Children.Add(Label("10:24", 52, true, centered: true));
        clock.Children.Add(Label(text("Weather.Today") + "  ·  " + DateTime.Today.ToString("M"), 16, centered: true));
        return Frame(clock, Gradient(0x19465D, 0x596294));
    }

    private static TextBlock Label(string value, double size, bool bold = false, bool centered = false) => new()
    {
        Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left,
        MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, IsTextScaleFactorEnabled = false
    };

    private static Border Frame(UIElement content, Brush? backdrop)
    {
        var frame = new Border
        {
            Width = 288, Height = 172, Padding = new Thickness(15, 12, 15, 12),
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128))
        };
        if (backdrop is not null)
        {
            frame.Background = backdrop;
            frame.RequestedTheme = ElementTheme.Dark;
            frame.Child = new ContentPresenter
            {
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Content = content
            };
        }
        else
        {
            frame.Child = content;
            void ApplySurface() => frame.Background = new SolidColorBrush(frame.ActualTheme == ElementTheme.Light
                ? Colors.White : Color.FromArgb(255, 38, 38, 38));
            frame.ActualThemeChanged += (_, _) => ApplySurface();
            ApplySurface();
        }
        return frame;
    }

    private static LinearGradientBrush Gradient(int start, int end)
    {
        static Color Rgb(int value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
        var brush = new LinearGradientBrush { EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop { Color = Rgb(start), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Rgb(end), Offset = 1 });
        return brush;
    }
}
