using System.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Features.Appearance;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeskBox.Views.SettingsSections;

/// <summary>One wallpaper, one layout, and a separate live material for each choice.</summary>
internal sealed class MaterialPreviewGallery : IDisposable
{
    private const double TileSpacing = 6;
    private const double MinimumTileWidth = 76;
    private const double MaximumTileWidth = 100;
    private const double SurfaceInset = 6;
    private sealed record Tile(string Choice, Button Button, Border Ring, Grid Wallpaper,
        Border Surface, TextBlock Label);

    private readonly Grid _host;
    private readonly AppearanceSettingsViewModel _editor;
    private readonly LocalizationService _strings;
    private readonly List<Tile> _tiles = [];
    private Brush? _background;
    private WriteableBitmap? _acrylicWallpaper;
    private int _columns;

    internal MaterialPreviewGallery(Grid host, AppearanceSettingsViewModel editor, LocalizationService strings)
    {
        _host = host;
        _editor = editor;
        _strings = strings;
        _host.ColumnSpacing = TileSpacing;
        _host.RowSpacing = TileSpacing;
        _host.SizeChanged += SizeChanged;
        _host.ActualThemeChanged += ThemeChanged;
        _editor.PropertyChanged += EditorChanged;
        RefreshOptions();
    }

    public void Dispose()
    {
        _editor.PropertyChanged -= EditorChanged;
        _host.ActualThemeChanged -= ThemeChanged;
        _host.SizeChanged -= SizeChanged;
        ClearTiles();
    }

    private void ClearTiles()
    {
        foreach (var tile in _tiles) tile.Button.Click -= Choose;
        _tiles.Clear();
        _host.Children.Clear();
        _host.RowDefinitions.Clear();
        _host.ColumnDefinitions.Clear();
        _columns = 0;
    }

    private void RefreshOptions()
    {
        var options = _editor.AvailableMaterialTypeOptions;
        if (!options.Select(o => o.Value).SequenceEqual(_tiles.Select(t => (object)t.Choice)))
        {
            ClearTiles();
            foreach (var option in options) AddTile((string)option.Value);
            Arrange(_host.ActualWidth);
        }
        for (int index = 0; index < options.Count; index++)
        {
            var tile = _tiles[index];
            tile.Label.Text = options[index].DisplayName;
            AutomationProperties.SetName(tile.Button, tile.Label.Text);
        }
        RefreshSurfaces();
    }

    private void EditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(_editor.AvailableMaterialTypeOptions):
                RefreshOptions();
                break;
            case nameof(_editor.SelectedMaterial):
            case nameof(_editor.WidgetTransparency):
            case nameof(_editor.MaterialIntensity):
            case nameof(_editor.WidgetBackgroundMode):
            case nameof(_editor.ShowSystemTransparencyWarning):
            case nameof(_editor.SelectedAccentColorHex):
            case nameof(_editor.CornerPreference):
                RefreshSurfaces();
                break;
        }
    }

    private void ThemeChanged(FrameworkElement sender, object args) => RefreshSurfaces();

    private void SizeChanged(object sender, SizeChangedEventArgs args) => Arrange(args.NewSize.Width);

    internal static int ColumnsFor(double width, int count)
    {
        // Keep the six (or four) samples together, then wrap into equal rows.
        int capacity = (int)((width + TileSpacing) / (MinimumTileWidth + TileSpacing));
        if (capacity >= count) return count;
        if (capacity >= 3 && count == 6) return 3;
        return capacity >= 2 ? 2 : 1;
    }

    private void Arrange(double width)
    {
        if (_tiles.Count == 0) return;
        int columns = ColumnsFor(width, _tiles.Count);
        if (_columns == columns) return;
        _columns = columns;
        _host.RowDefinitions.Clear();
        _host.ColumnDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            _host.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = MaximumTileWidth });
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (i % columns == 0) _host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_tiles[i].Button, i / columns);
            Grid.SetColumn(_tiles[i].Button, i % columns);
        }
    }

    private void AddTile(string choice)
    {
        var surface = new Border { Margin = new Thickness(SurfaceInset) };
        if (choice is WidgetMaterialKinds.Acrylic or WidgetMaterialKinds.AcrylicBase)
        {
            var detail = new Border { IsHitTestVisible = false };
            detail.SizeChanged += static (sender, _) => AlignAcrylicWallpaper((Border)sender);
            surface.Child = detail;
            SetAcrylicWallpaper(detail);
        }
        var wallpaper = new Grid
        {
            Height = 56, CornerRadius = new CornerRadius(4), Background = _background,
            Children = { surface }
        };
        var ring = new Border
        {
            BorderThickness = new Thickness(2), Padding = new Thickness(1),
            CornerRadius = new CornerRadius(7), Child = wallpaper
        };
        var label = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var button = new Button
        {
            Tag = choice, Padding = new Thickness(0, 0, 0, 4), MinWidth = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
            Content = new StackPanel { Spacing = 3, Children = { ring, label } }
        };
        AutomationProperties.SetAutomationId(button, "MaterialPreview" + choice);
        button.Click += Choose;
        _tiles.Add(new Tile(choice, button, ring, wallpaper, surface, label));
        _host.Children.Add(button);
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string choice }) _editor.SelectMaterial(choice);
    }

    internal void SetWallpaper(ImageSource? source, Color? color, WriteableBitmap? acrylic = null)
    {
        _acrylicWallpaper = acrylic;
        _background = source is not null
            ? new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill }
            : color is { } fill ? new SolidColorBrush(fill) : null;
        foreach (var tile in _tiles)
        {
            tile.Wallpaper.Background = _background;
            if (tile.Surface.Child is Border detail) SetAcrylicWallpaper(detail);
        }
    }

    private void SetAcrylicWallpaper(Border detail)
    {
        detail.Background = _acrylicWallpaper is null ? null : new ImageBrush
        {
            ImageSource = _acrylicWallpaper,
            Stretch = Stretch.UniformToFill,
            RelativeTransform = new ScaleTransform { CenterX = 0.5, CenterY = 0.5 }
        };
        AlignAcrylicWallpaper(detail);
    }

    private static void AlignAcrylicWallpaper(Border detail)
    {
        if (detail.Background is not ImageBrush
            { ImageSource: WriteableBitmap image, RelativeTransform: ScaleTransform transform }) return;
        double zoom = AcrylicPreview.InsetZoom(detail.ActualWidth, detail.ActualHeight, SurfaceInset,
            image.PixelWidth, image.PixelHeight);
        transform.ScaleX = transform.ScaleY = zoom;
    }

    private void RefreshSurfaces()
    {
        bool dark = _host.ActualTheme == ElementTheme.Dark;
        Color accent = AccentColorHelper.FromHex(_editor.SelectedAccentColorHex);
        Brush selection = NeutralInteractionBrush.ResolveThemedResource("AccentFillColorDefaultBrush", _host)
            ?? new SolidColorBrush(accent);
        double radius = _editor.CornerPreference switch
        {
            WidgetCornerKinds.Square => 0,
            WidgetCornerKinds.Small => 3,
            WidgetCornerKinds.Large => 10,
            _ => 6
        };
        foreach (var tile in _tiles)
        {
            string kind = tile.Choice == AppearanceSettingsViewModel.TransparentChoice
                ? WidgetMaterialKinds.Solid : tile.Choice;
            tile.Surface.Background = WidgetMaterialPreviewBrush.Create(kind, dark, accent,
                _editor.PreviewOpacity(tile.Choice), _editor.MaterialIntensity, tile.Surface.Background);
            tile.Surface.CornerRadius = new CornerRadius(radius);
            if (tile.Surface.Child is Border detail && tile.Surface.Background is AcrylicBrush glass)
            {
                // Retain the native brush's tint and grain. Restore wallpaper detail
                // in proportion to the light transmitted by its two tint layers.
                detail.CornerRadius = tile.Surface.CornerRadius;
                detail.Opacity = _editor.ShowSystemTransparencyWarning || WindowsCompatibilityService.IsHighContrast
                    ? 0 : (1 - glass.TintOpacity) * (1 - (glass.TintLuminosityOpacity ?? 0));
            }
            bool selected = !_editor.ShowImageBackgroundOptions && tile.Choice == _editor.SelectedMaterial;
            tile.Ring.BorderBrush = selected ? selection : null;
            AutomationProperties.SetItemStatus(tile.Button, selected ? _strings.T("Settings.Displays.Selected") : "");
        }
    }
}
