using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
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
    private readonly AppearanceSettingsSection _section;
    private sealed record Sample(WriteableBitmap? Image, Color? Solid, WriteableBitmap? Acrylic)
    {
        internal static Sample From(WallpaperSample.Result result)
        {
            if (result.Bitmap is not { } bitmap) return new(null, result.Color, null);
            var source = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
            bitmap.CopyToBuffer(source.PixelBuffer);
            source.Invalidate();
            WriteableBitmap? acrylic = null;
            if (result.AcrylicPixels is { } pixels)
            {
                acrylic = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
                pixels.AsBuffer().CopyTo(acrylic.PixelBuffer);
                acrylic.Invalidate();
            }
            return new(source, null, acrylic);
        }
    }

    private Sample? _system;
    private Sample? _example;
    private bool _exampleDark;
    private bool _needsFallback;
    private bool? _previewOverride;
    private bool _showingExample;
    private CancellationTokenSource? _loading;
    private readonly AppearanceSettingsViewModel _editor;
    private readonly LocalizationService _strings;
    private readonly List<Tile> _tiles = [];
    private Brush? _background;
    private WriteableBitmap? _acrylicWallpaper;
    private WriteableBitmap? _glassWallpaper;
    private WriteableBitmap? _glassSoftWallpaper;
    private WriteableBitmap? _micaWallpaper;
    private int _columns;

    internal MaterialPreviewGallery(AppearanceSettingsSection section, AppearanceSettingsViewModel editor, LocalizationService strings)
    {
        _section = section;
        _host = section.MaterialSamples;
        section.PreviewSwitch.Click += SwitchPreview;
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
        _loading?.Cancel();
        _section.PreviewSwitch.Click -= SwitchPreview;
        _section.ShowPreviewSource(null, null);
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
                UpdatePreview();
                break;
            case nameof(_editor.MicaSource):
                _previewOverride = null;
                UpdatePreview();
                break;
            case nameof(_editor.ShowMicaSource):
                UpdatePreview();
                break;
            case nameof(_editor.SelectedMaterial):
            case nameof(_editor.WidgetTransparency):
            case nameof(_editor.MaterialIntensity):
            case nameof(_editor.GlassBlur):
            case nameof(_editor.WidgetBackgroundMode):
            case nameof(_editor.ShowSystemTransparencyWarning):
            case nameof(_editor.ShowEnergySaverWarning):
            case nameof(_editor.SelectedAccentColorHex):
            case nameof(_editor.CornerPreference):
                RefreshSurfaces();
                break;
        }
    }

    private void ThemeChanged(FrameworkElement sender, object args)
    {
        RefreshSurfaces();
        UpdatePreview();
    }

    internal void SetSystemWallpaper(WallpaperSample.Result result)
    {
        _system = Sample.From(result);
        _needsFallback = result.NeedsFallback;
        _previewOverride = null;
        UpdatePreview();
    }

    private void SwitchPreview(object sender, RoutedEventArgs args)
    {
        _previewOverride = !_showingExample;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        _loading?.Cancel();
        if (_system is null) return;
        bool dark = _host.ActualTheme == ElementTheme.Dark;
        bool useExample = (_system.Image is null && _system.Solid is null) ||
            (_previewOverride ?? WallpaperSample.UseBuiltIn(
                _editor.ShowMicaSource ? _editor.MicaSource : null, _needsFallback));
        if (useExample && (_example is null || dark != _exampleDark))
        {
            _loading = new CancellationTokenSource();
            _ = LoadExampleAsync(dark, _loading);
            return;
        }
        Display(useExample ? _example! : _system, useExample);
    }

    private async Task LoadExampleAsync(bool dark, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            var result = await Task.Run(() => WallpaperSample.ReadAsync(
                new(WallpaperSample.BuiltInPath(dark), null), default, null, token), token);
            using var bitmap = result.Bitmap;
            if (token.IsCancellationRequested) return;
            if (bitmap is null)
            {
                Display(_system!, false, failed: true);
                return;
            }
            var texture = await MicaWallpaper.Current.Texture(dark);
            if (token.IsCancellationRequested) return;
            _micaWallpaper = texture;
            _example = Sample.From(result);
            _exampleDark = dark;
            Display(_example, true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            App.LogVerbose($"[Settings] Built-in preview unavailable (0x{ex.HResult:X8}).");
            Display(_system!, false, failed: true);
        }
        finally
        {
            if (ReferenceEquals(_loading, request)) _loading = null;
            request.Dispose();
        }
    }

    private void Display(Sample sample, bool example, bool failed = false)
    {
        _showingExample = example;
        SetWallpaper(sample.Image, sample.Solid, sample.Acrylic);
        RefreshSurfaces();
        bool canSwitch = !failed && (!example || _system is { Image: not null } or { Solid: not null });
        _section.ShowPreviewSource(
            _strings.T(example ? "Settings.MicaSource.PreviewBuiltIn" : "Settings.MicaSource.PreviewSystem"),
            canSwitch ? _strings.T(example ? "Settings.MicaSource.ShowSystem" : "Settings.MicaSource.ShowBuiltIn") : null);
    }

    private void SizeChanged(object sender, SizeChangedEventArgs args) => Arrange(args.NewSize.Width);

    internal static int ColumnsFor(double width, int count)
    {
        // Prefer a single row, then balanced groups (4 + 3 on Windows 11).
        int capacity = (int)((width + TileSpacing) / (MinimumTileWidth + TileSpacing));
        if (capacity >= count) return count;
        if (count == 7 && capacity >= 4) return 4;
        if (capacity >= 3 && count >= 6) return 3;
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
        if (WidgetMaterialKinds.SupportsMaterialIntensity(choice))
        {
            var detail = new Border { IsHitTestVisible = false };
            if (choice == WidgetMaterialKinds.LiquidGlass)
            {
                detail.Child = new Border();
                detail.BorderThickness = new Thickness(1);
                detail.BorderBrush = new LinearGradientBrush
                {
                    StartPoint = new(0, 0), EndPoint = new(1, 1),
                    GradientStops =
                    {
                        new GradientStop { Offset = 0, Color = Color.FromArgb(240, 255, 255, 255) },
                        new GradientStop { Offset = 0.52, Color = Color.FromArgb(45, 255, 255, 255) },
                        new GradientStop { Offset = 1, Color = Color.FromArgb(200, 255, 255, 255) }
                    }
                };
            }
            else detail.SizeChanged += static (sender, _) => AlignDetail((Border)sender);
            surface.Child = detail;
            SetDetail(detail, choice);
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
        _glassWallpaper = null;
        _glassSoftWallpaper = null;
        if (source is WriteableBitmap sample && acrylic is not null &&
            _tiles.Any(tile => tile.Choice == WidgetMaterialKinds.LiquidGlass))
        {
            // Bake both endpoints once. The slider crossfades these small images
            // without decoding the wallpaper or rebuilding a brush per tick.
            byte[] raw = sample.PixelBuffer.ToArray();
            _glassWallpaper = Swatch(raw);
            _glassSoftWallpaper = Swatch(acrylic.PixelBuffer.ToArray());

            WriteableBitmap Swatch(byte[] softened)
            {
                var pixels = LiquidGlassPreview.Create(raw, softened, sample.PixelWidth, sample.PixelHeight);
                var bitmap = new WriteableBitmap(LiquidGlassPreview.Width, LiquidGlassPreview.Height);
                pixels.AsBuffer().CopyTo(bitmap.PixelBuffer);
                bitmap.Invalidate();
                return bitmap;
            }
        }
        _background = source is not null
            ? new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill }
            : color is { } fill ? new SolidColorBrush(fill) : null;
        foreach (var tile in _tiles)
        {
            tile.Wallpaper.Background = _background;
            if (tile.Surface.Child is Border detail) SetDetail(detail, tile.Choice);
        }
    }

    private void SetDetail(Border detail, string choice)
    {
        if (choice == WidgetMaterialKinds.LiquidGlass)
        {
            detail.Background = _glassWallpaper is null ? null :
                new ImageBrush { ImageSource = _glassWallpaper, Stretch = Stretch.Fill };
            if (detail.Child is Border soft)
                soft.Background = _glassSoftWallpaper is null ? null :
                    new ImageBrush { ImageSource = _glassSoftWallpaper, Stretch = Stretch.Fill };
            return;
        }
        var image = choice is WidgetMaterialKinds.Mica or WidgetMaterialKinds.MicaAlt
            ? (_showingExample ? _micaWallpaper : null) : _acrylicWallpaper;
        detail.Background = image is null ? null : new ImageBrush
        {
            ImageSource = image,
            Stretch = Stretch.UniformToFill,
            RelativeTransform = new ScaleTransform { CenterX = 0.5, CenterY = 0.5 }
        };
        AlignDetail(detail);
    }

    private static void AlignDetail(Border detail)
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
        bool effects = !_editor.ShowSystemTransparencyWarning && !_editor.ShowEnergySaverWarning &&
            !WindowsCompatibilityService.IsHighContrast;
        foreach (var tile in _tiles)
        {
            string kind = tile.Choice == AppearanceSettingsViewModel.TransparentChoice
                ? WidgetMaterialKinds.Solid : tile.Choice;
            tile.Surface.CornerRadius = new CornerRadius(radius);
            if (kind == WidgetMaterialKinds.LiquidGlass && tile.Surface.Child is Border lens)
            {
                var tint = tile.Surface.Background as SolidColorBrush ?? new SolidColorBrush();
                tint.Color = WidgetMaterialVisualCalculator.BuildContentTintColor(dark, accent);
                tile.Surface.Background = tint;
                tile.Surface.Opacity = effects ? _editor.PreviewOpacity(kind) : 1;
                lens.CornerRadius = tile.Surface.CornerRadius;
                lens.Opacity = effects ? 0.92 - 0.34 * _editor.MaterialIntensity : 0;
                if (lens.Child is Border soft)
                {
                    soft.CornerRadius = tile.Surface.CornerRadius;
                    soft.Opacity = Math.Sqrt(_editor.GlassBlur);
                }
            }
            else if (effects && _showingExample && _micaWallpaper is not null &&
                kind is WidgetMaterialKinds.Mica or WidgetMaterialKinds.MicaAlt &&
                tile.Surface.Child is Border mica)
            {
                bool alt = kind == WidgetMaterialKinds.MicaAlt;
                var solid = tile.Surface.Background as SolidColorBrush ?? new SolidColorBrush();
                solid.Color = MicaWallpaper.BaseColor(dark, alt, accent);
                tile.Surface.Background = solid;
                mica.CornerRadius = tile.Surface.CornerRadius;
                mica.Opacity = MicaWallpaper.ImageOpacity(dark, alt, _editor.MaterialIntensity);
            }
            else
            {
                tile.Surface.Background = WidgetMaterialPreviewBrush.Create(kind, dark, accent,
                    _editor.PreviewOpacity(tile.Choice), _editor.MaterialIntensity, tile.Surface.Background);
                if (tile.Surface.Child is Border detail && tile.Surface.Background is AcrylicBrush glass)
                {
                    detail.CornerRadius = tile.Surface.CornerRadius;
                    detail.Opacity = effects ? (1 - glass.TintOpacity) * (1 - (glass.TintLuminosityOpacity ?? 0)) : 0;
                }
            }
            bool selected = !_editor.ShowImageBackgroundOptions && tile.Choice == _editor.SelectedMaterial;
            tile.Ring.BorderBrush = selected ? selection : null;
            AutomationProperties.SetItemStatus(tile.Button, selected ? _strings.T("Settings.Displays.Selected") : "");
        }
    }
}
