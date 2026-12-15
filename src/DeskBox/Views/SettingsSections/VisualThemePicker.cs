using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Views.SettingsSections;

/// <summary>All four material samples use the same artwork, scale and lighting.</summary>
internal sealed class VisualThemePicker
{
    private sealed record Tile(VisualThemeOption Option, Button Button, Border Ring, Grid Background, Border Swatch, TextBlock Label);
    private readonly LocalizationService _strings;
    private readonly Grid _gallery = new() { ColumnSpacing = 10 };
    private readonly TextBlock _heading = new()
    {
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly HyperlinkButton _undo = Link();
    private readonly HyperlinkButton _save = Link();
    private readonly HyperlinkButton _mine = Link();
    private readonly TextBlock _description = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _imageHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly List<Tile> _tiles = [];
    private bool? _compact;
    private (bool Dark, Color Accent)? _palette;

    public StackPanel Root { get; } = new() { Spacing = 9 };
    public event Action<VisualThemeOption>? Selected;
    public event Action? UndoRequested;
    public event Action? SaveRequested;
    public event Action? SavedThemeRequested;

    private static HyperlinkButton Link() => new() { Padding = new Thickness(5, 3, 5, 3) };

    public VisualThemePicker(LocalizationService strings)
    {
        _strings = strings;
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var actions = new WrapFlowPanel { HorizontalSpacing = 6, MaxWidth = 270 };
        _mine.MaxWidth = 130;
        actions.Children.Add(_mine);
        actions.Children.Add(_undo);
        actions.Children.Add(_save);
        Grid.SetColumn(actions, 1);
        header.Children.Add(_heading);
        header.Children.Add(actions);
        Root.Children.Add(header);
        Root.Children.Add(_description);
        Root.Children.Add(_gallery);
        Root.Children.Add(_imageHint);
        for (int i = 0; i < 4; i++) _gallery.ColumnDefinitions.Add(new());
        for (int i = 0; i < 2; i++) _gallery.RowDefinitions.Add(new() { Height = GridLength.Auto });
        foreach (var option in VisualTheme.BuiltIn) AddTile(option);
        _gallery.SizeChanged += (_, args) => Arrange(args.NewSize.Width < 456);
        Arrange(false);
        _undo.Click += (_, _) => UndoRequested?.Invoke();
        _save.Click += (_, _) => SaveRequested?.Invoke();
        _mine.Click += (_, _) => SavedThemeRequested?.Invoke();
        RefreshLanguage();
    }

    private void Arrange(bool compact)
    {
        if (_compact == compact) return;
        _compact = compact;
        _gallery.RowSpacing = compact ? 8 : 0;
        int columns = compact ? 2 : 4;
        for (int i = 0; i < _tiles.Count; i++)
        {
            Button button = _tiles[i].Button;
            int span = 4 / columns;
            Grid.SetColumn(button, (i % columns) * span);
            Grid.SetColumnSpan(button, span);
            Grid.SetRow(button, i / columns);
        }
    }

    private void AddTile(VisualThemeOption option)
    {
        var swatch = new Border
        {
            Width = 104, Height = 68,
            CornerRadius = new CornerRadius(option.Style.Corner == WidgetCornerKinds.Square ? 0 : 8),
            BorderBrush = Fill("#3FFFFFFF"),
            BorderThickness = new Thickness(option.Style.Border == WidgetBorderKinds.ColorNone ? 0 : 1)
        };
        var background = new Grid
        {
            FlowDirection = FlowDirection.LeftToRight, Width = 148, Height = 96,
            CornerRadius = new CornerRadius(5), Background = SampleFallback(),
            Children = { swatch }
        };
        var ring = new Border
        {
            BorderThickness = new Thickness(2), Padding = new Thickness(2), CornerRadius = new CornerRadius(9),
            Child = new Viewbox { Stretch = Stretch.Uniform, Child = background }
        };
        var label = new TextBlock
        {
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 13
        };
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, BorderThickness = new Thickness(0),
            Background = Fill("#00000000"), MinWidth = 0, Padding = new Thickness(0, 0, 0, 2),
            Content = new StackPanel { Spacing = 4, Children = { ring, label } }
        };
        Localized.SetHeaderKey(ring, option.NameKey);
        button.Click += (_, _) => Selected?.Invoke(option);
        _gallery.Children.Add(button);
        _tiles.Add(new(option, button, ring, background, swatch, label));
    }

    private static SolidColorBrush Fill(string hex) => new(AccentColorHelper.FromHex(hex));

    private Brush SampleFallback() =>
        NeutralInteractionBrush.ResolveThemedResource("ControlFillColorSecondaryBrush", Root) ?? Fill("#667680");

    internal void SetWallpaper(ImageSource? source, Color? desktopColor)
    {
        Brush background = source is not null
            ? new ImageBrush
            {
                ImageSource = source, Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center
            }
            : desktopColor is { } color ? new SolidColorBrush(color) : SampleFallback();
        foreach (var tile in _tiles) tile.Background.Background = background;
    }

    public void RefreshLanguage()
    {
        _undo.Content = _strings.T("Common.Undo");
        _save.Content = _strings.T("Settings.Personalize.Save");
        _description.Text = _strings.T("Settings.Personalize.Description");
        _imageHint.Text = _strings.T("Settings.Personalize.ImageHint");
        foreach (var tile in _tiles)
        {
            VisualTheme style = tile.Option.Style;
            string material = WindowsCompatibilityService.ResolveWidgetMaterialType(style.Material);
            bool opacity = WidgetMaterialKinds.SupportsOpacity(material);
            string parameter = _strings.T(opacity ? "Settings.Material.TransparencyLabel" : "Settings.MaterialIntensity.Title");
            double percent = opacity ? 1 - style.Opacity : style.Intensity;
            string description = $"{_strings.T("Settings.Material." + material)} · {parameter} {Math.Round(percent * 100)}%";
            tile.Label.Text = _strings.T(tile.Option.NameKey);
            AutomationProperties.SetName(tile.Button, tile.Label.Text);
            AutomationProperties.SetHelpText(tile.Button, description);
            ToolTipService.SetToolTip(tile.Button, description);
        }
    }

    public void Display(VisualTheme value, SettingsWindowPreferences prefs, bool canUndo,
        Color accent, ElementTheme mode, bool usingImage)
    {
        _undo.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        bool mine = prefs.SavedTheme?.Matches(value) == true;
        _mine.Visibility = prefs.SavedTheme is null || mine ? Visibility.Collapsed : Visibility.Visible;
        _mine.Content = prefs.ThemeName ?? "";
        ToolTipService.SetToolTip(_mine, prefs.ThemeName);
        _imageHint.Visibility = usingImage ? Visibility.Visible : Visibility.Collapsed;

        bool dark = mode == ElementTheme.Dark;
        var selection = NeutralInteractionBrush.ResolveThemedResource("AccentFillColorDefaultBrush", mode)
            ?? new SolidColorBrush(accent);
        bool matched = false;
        foreach (var tile in _tiles)
        {
            var style = tile.Option.Style;
            if (_palette is not { } already || already.Dark != dark || !already.Accent.Equals(accent))
                tile.Swatch.Background = WidgetMaterialPreviewBrush.Create(
                    style.Material, dark, accent, style.Opacity, style.Intensity);
            bool selected = style.Matches(value);
            matched |= selected;
            tile.Ring.BorderBrush = selected ? selection : null;
            AutomationProperties.SetItemStatus(tile.Button, selected ? tile.Label.Text : "");
        }
        _palette = (dark, accent);
        _heading.Text = _strings.T("Settings.Personalize.Choose");
        if (mine || !matched)
            _heading.Text += " · " + (mine ? prefs.ThemeName : _strings.T("Settings.Density.Custom"));
    }
}
