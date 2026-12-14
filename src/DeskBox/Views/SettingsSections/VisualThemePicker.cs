using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeskBox.Views.SettingsSections;

/// <summary>WinUI theme chooser. Windows wallpaper samples stay local to the preview.</summary>
internal sealed class VisualThemePicker
{
    private const double PreviewWidth = 250;
    private const double TileWidth = 112;
    private const double TileHeight = 90;
    private const double RingWidth = 2;
    private const double Gap = 4;
    private const double GalleryWidth = 3 * (TileWidth + 2 * RingWidth) + 2 * Gap;
    private const double LayoutGap = 46;
    private const double MaxWidth = PreviewWidth + LayoutGap + GalleryWidth;

    private readonly LocalizationService _strings;
    private readonly Grid _gallery = new() { ColumnSpacing = Gap, RowSpacing = Gap };
    private readonly TextBlock _heading = new()
    {
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _current = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _monitor = PreviewButton();
    private readonly StackPanel _previewPanel = new() { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _options = new() { Spacing = 4, MaxWidth = GalleryWidth };
    private readonly Grid _layout = new() { ColumnSpacing = LayoutGap, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly HyperlinkButton _undo = new() { Padding = new Thickness(4, 3, 4, 3) };
    private readonly HyperlinkButton _save = new() { Padding = new Thickness(4, 3, 4, 3) };
    private readonly HyperlinkButton _mine = new() { MaxWidth = 138, Padding = new Thickness(4, 3, 4, 3) };
    private readonly List<(VisualThemeOption Theme, Button Button, Border Ring)> _tiles = [];
    private readonly Dictionary<string, BitmapImage> _images = new();
    private VisualThemeOption? _sample;
    private VisualTheme? _last;
    private Color _accent;
    private bool _stacked;

    public Grid Root { get; } = new();
    public string CurrentName => _current.Text;
    public event Action<VisualThemeOption>? Selected;
    public event Action? UndoRequested;
    public event Action? SaveRequested;
    public event Action? SavedThemeRequested;
    public event Action? PreviewRequested;

    public VisualThemePicker(LocalizationService strings)
    {
        _strings = strings;
        Root.Children.Add(_layout);
        _layout.ColumnDefinitions.Add(new() { Width = new GridLength(PreviewWidth, GridUnitType.Star) });
        _layout.ColumnDefinitions.Add(new() { Width = new GridLength(GalleryWidth, GridUnitType.Star) });
        _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _previewPanel.Children.Add(_monitor);
        _previewPanel.Margin = new Thickness(0, 32, 0, 0);
        _previewPanel.MaxWidth = PreviewWidth;
        var actions = new Grid { ColumnSpacing = 6 };
        actions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        actions.Children.Add(_current);
        var links = new WrapFlowPanel { HorizontalSpacing = 4, MaxWidth = 170 };
        links.Children.Add(_undo);
        links.Children.Add(_save);
        Grid.SetColumn(links, 1);
        actions.Children.Add(links);
        _previewPanel.Children.Add(actions);

        // Reserve the link's height so selecting the saved theme never moves the tiles.
        var header = new Grid { ColumnSpacing = 8, MinHeight = 28 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(_heading);
        Grid.SetColumn(_mine, 1);
        header.Children.Add(_mine);
        _options.Children.Add(header);
        _options.Children.Add(_gallery);
        Grid.SetColumn(_options, 1);
        _layout.Children.Add(_previewPanel);
        _layout.Children.Add(_options);

        for (int i = 0; i < 3; i++) _gallery.ColumnDefinitions.Add(new());
        for (int i = 0; i < 2; i++) _gallery.RowDefinitions.Add(new() { Height = GridLength.Auto });
        foreach (var theme in VisualTheme.BuiltIn) AddTile(theme);
        _monitor.Click += (_, _) => PreviewRequested?.Invoke();
        _undo.Click += (_, _) => UndoRequested?.Invoke();
        _save.Click += (_, _) => SaveRequested?.Invoke();
        _mine.Click += (_, _) => SavedThemeRequested?.Invoke();
        _layout.MaxWidth = MaxWidth;
        Root.SizeChanged += (_, args) => ArrangeGallery(Math.Min(args.NewSize.Width, MaxWidth));
        Root.ActualThemeChanged += (_, _) => RefreshPreview();
        RefreshLanguage();
    }

    private void ArrangeGallery(double available)
    {
        if (available < 1) return;
        _layout.Width = available;
        bool stack = available < 505;
        if (_stacked != stack)
        {
            _stacked = stack;
            _layout.RowSpacing = stack ? 12 : 0;
            Grid.SetColumnSpan(_previewPanel, stack ? 2 : 1);
            Grid.SetColumn(_options, stack ? 0 : 1);
            Grid.SetRow(_options, stack ? 1 : 0);
            Grid.SetColumnSpan(_options, stack ? 2 : 1);
            _previewPanel.Margin = new Thickness(0, stack ? 0 : 32, 0, 0);
        }

        double galleryWidth = stack ? Math.Min(available, GalleryWidth)
            : (available - LayoutGap) * GalleryWidth / (PreviewWidth + GalleryWidth);
        double tileWidth = (galleryWidth - 2 * Gap) / 3 - 2 * RingWidth;
        foreach (var tile in _tiles)
            tile.Button.Height = Math.Max(44, Math.Round(tileWidth * TileHeight / TileWidth));
    }

    private static Button PreviewButton() => new()
    {
        Padding = new Thickness(0), BorderThickness = new Thickness(0), MinWidth = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch, Background = new SolidColorBrush(Colors.Transparent)
    };

    private void AddTile(VisualThemeOption theme)
    {
        var source = new BitmapImage { DecodePixelWidth = 640 };
        _images.Add(theme.Id, source);
        _ = LoadWallpaperAsync(source, theme.Wallpaper);
        var button = PreviewButton();
        button.Height = TileHeight;
        button.Content = CreateSurface(theme, theme.Style, AccentColorHelper.FromHex(theme.Style.Accent), thumbnail: true);
        button.Click += (_, _) => Selected?.Invoke(theme);
        var ring = new Border { Child = button, BorderThickness = new Thickness(RingWidth), CornerRadius = new CornerRadius(6) };
        Localized.SetHeaderKey(ring, theme.NameKey);
        Grid.SetRow(ring, _tiles.Count / 3);
        Grid.SetColumn(ring, _tiles.Count % 3);
        _gallery.Children.Add(ring);
        _tiles.Add((theme, button, ring));
    }

    private static async Task LoadWallpaperAsync(BitmapImage image, string relativePath)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Web", "Wallpaper", relativePath);
            if (!File.Exists(path)) return;
            using var file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            await image.SetSourceAsync(stream);
        }
        catch (Exception ex)
        {
            // The preview also works with the gradient on systems missing wallpaper packs.
            App.LogVerbose($"[Settings] Theme sample unavailable: {ex.Message}");
        }
    }

    public void RefreshLanguage()
    {
        _heading.Text = _strings.T("Settings.Personalize.Choose");
        _undo.Content = _strings.T("Common.Undo");
        _save.Content = _strings.T("Settings.Personalize.Save");
        ToolTipService.SetToolTip(_monitor, _strings.T("Settings.Personalize.Preview"));
        foreach (var tile in _tiles)
        {
            string title = _strings.T(tile.Theme.NameKey);
            string description = Describe(tile.Theme.Style);
            ToolTipService.SetToolTip(tile.Button, title + " · " + description);
            AutomationProperties.SetName(tile.Button, title);
            AutomationProperties.SetHelpText(tile.Button, description);
        }
    }

    private string Describe(VisualTheme style)
    {
        string material = WindowsCompatibilityService.ResolveWidgetMaterialType(style.Material);
        bool opacity = WidgetMaterialKinds.SupportsOpacity(material);
        string label = _strings.T(opacity ? "Settings.Opacity.Title" : "Settings.MaterialIntensity.Title");
        double percent = opacity ? 1 - style.Opacity : style.Intensity;
        return $"{_strings.T("Settings.Material." + material)} · {label} {Math.Round(percent * 100)}%";
    }

    public void Display(VisualTheme value, string name, SettingsWindowPreferences prefs, bool canUndo, Color accent)
    {
        _current.Text = name;
        ToolTipService.SetToolTip(_current, name + " · " + Describe(value));
        _undo.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        _mine.Visibility = prefs.SavedTheme is null || prefs.SavedTheme == value ? Visibility.Collapsed : Visibility.Visible;
        _mine.Content = prefs.ThemeName ?? "";
        AutomationProperties.SetName(_monitor, _strings.T("Settings.Personalize.Preview") + " · " + name);
        AutomationProperties.SetHelpText(_monitor, Describe(value));
        if (value == _last && _accent.Equals(accent)) return;
        _last = value;
        _accent = accent;
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (_last is not { } value) return;
        // Use the system selection indicator, independent of the color being previewed.
        var selection = NeutralInteractionBrush.ResolveThemedResource("AccentFillColorDefaultBrush", Root.ActualTheme)
            ?? new SolidColorBrush(_accent);
        foreach (var tile in _tiles)
        {
            bool selected = tile.Theme.Style == value;
            tile.Ring.BorderBrush = selected ? selection : null;
            AutomationProperties.SetItemStatus(tile.Button, selected ? _current.Text : "");
            if (selected) _sample = tile.Theme;
        }
        _monitor.Content = CreatePreview();
    }

    public Viewbox CreatePreview()
    {
        var value = _last ?? VisualTheme.BuiltIn[0].Style;
        var sample = _sample ?? VisualTheme.BuiltIn.First(option => option.Id ==
            (value.Mode == "Light" || value.Mode == "System" && Root.ActualTheme == ElementTheme.Light
                ? "Light" : "Dark"));
        return CreateSurface(sample, value, _accent, thumbnail: false);
    }

    private Viewbox CreateSurface(VisualThemeOption sample, VisualTheme style, Color accent, bool thumbnail)
    {
        bool dark = style.Mode == "Dark" || (style.Mode == "System" && Root.ActualTheme == ElementTheme.Dark);
        var wallpaper = new Grid
        {
            CornerRadius = new CornerRadius(4),
            Background = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = accent },
                    new GradientStop { Offset = 1, Color = dark ? Colors.Black : Colors.White }
                }
            },
            Children = { new Image { Source = _images[sample.Id], Stretch = Stretch.UniformToFill } }
        };
        wallpaper.Children.Add(CreateSwatch(style, dark, accent, thumbnail));
        var frame = new Border
        {
            FlowDirection = FlowDirection.LeftToRight,
            Width = thumbnail ? TileWidth : PreviewWidth, Height = thumbnail ? TileHeight : 141,
            Background = thumbnail ? null : new SolidColorBrush(Colors.Black),
            Padding = new Thickness(thumbnail ? 0 : 8),
            CornerRadius = new CornerRadius(thumbnail ? 4 : 12),
            Child = wallpaper
        };
        return new Viewbox { Stretch = thumbnail ? Stretch.Fill : Stretch.Uniform, Child = frame };
    }

    private static Border CreateSwatch(VisualTheme style, bool dark, Color accent, bool thumbnail)
    {
        // The chip is a color reference, separate from the background. With
        // zero opacity the wallpaper is fully visible behind it, without a rim.
        var chip = new Border
        {
            Width = thumbnail ? 22 : 24, Height = 8, CornerRadius = new CornerRadius(2),
            HorizontalAlignment = thumbnail ? HorizontalAlignment.Center : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = thumbnail ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 12, 14),
            Background = new SolidColorBrush(accent)
        };
        var surface = new Border
        {
            Width = thumbnail ? 42 : 96, Height = thumbnail ? 42 : 95,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = thumbnail ? VerticalAlignment.Bottom : VerticalAlignment.Top,
            Margin = new Thickness(thumbnail ? 4 : 8),
            CornerRadius = new CornerRadius(style.Corner switch
            {
                WidgetCornerKinds.Square => 0, WidgetCornerKinds.Small => 2,
                WidgetCornerKinds.Large => 8, _ => 4
            }),
            Background = WidgetMaterialPreviewBrush.Create(style.Material, dark, accent, style.Opacity, style.Intensity),
            Child = chip
        };
        if (!thumbnail && style.Border != WidgetBorderKinds.ColorNone &&
            !(style.Material == WidgetMaterialKinds.Solid && style.Opacity == 0))
        {
            surface.BorderBrush = new SolidColorBrush(style.Border == WidgetBorderKinds.ColorAccent
                ? accent : Color.FromArgb(38, 128, 128, 128));
            surface.BorderThickness = new Thickness(style.Weight switch
            {
                WidgetBorderKinds.StyleThick => 3, WidgetBorderKinds.StyleMedium => 2, _ => 1
            });
        }
        return surface;
    }
}
