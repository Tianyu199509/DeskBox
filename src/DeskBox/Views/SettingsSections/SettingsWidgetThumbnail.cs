using DeskBox.Controls.Studio;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Views.SettingsSections;

/// <summary>Reuse the workshop PNG when possible. Only one transient renderer per page on a cache miss.</summary>
internal sealed class SettingsWidgetThumbnail(Func<bool> isVisible)
{
    private readonly Func<bool> _isVisible = isVisible;
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    // Only the workshop writes rich PNGs. Subscribe once per page for the visible
    // cards that still need one, including atomic moves from a temporary file.
    private readonly Dictionary<string, Action> _pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;

    private void Watch(string path, Action refresh, Microsoft.UI.Dispatching.DispatcherQueue queue)
    {
        _pending[path] = refresh;
        if (_watcher is not null) return;
        try
        {
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            _watcher = new FileSystemWatcher(directory, "*.png")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
            };
            void Notify(object sender, FileSystemEventArgs e)
            {
                string changed = e.FullPath;
                queue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(sender, _watcher) && _pending.TryGetValue(changed, out var callback))
                        callback();
                });
            }
            _watcher.Created += Notify;
            _watcher.Renamed += Notify;
            _watcher.Changed += Notify;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            _watcher?.Dispose();
            _watcher = null;
            App.Log($"[SettingsGallery] Cannot observe the thumbnail directory ({ex.GetType().Name}).");
        }
    }

    private void Unwatch(string path, Action refresh)
    {
        if (!_pending.TryGetValue(path, out var active) || active != refresh) return;
        _pending.Remove(path);
        if (_pending.Count == 0)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    // Hold decoded sources, not UIElements. Different cards may never share an Image control.
    internal sealed record Target(string Id, string Path, StudioShellVisualSettings Visual, Windows.UI.Color Accent);
    private sealed record Key(Target Target, int Width, int Height, double Scale);
    private sealed record Cached(ImageSource Source, bool FromWorkshop, long Cost, long Tick);
    private readonly Dictionary<Key, Cached> _memory = [];
    private long _tick;
    private long _cost;
    private const long MaxBytes = 24L * 1024 * 1024;
    private const int Capacity = 40;

    private void Remove(Key key)
    {
        if (_memory.Remove(key, out var entry)) _cost -= entry.Cost;
    }

    internal void Forget(string id)
    {
        foreach (var key in _memory.Keys.Where(k => k.Target.Id == id).ToArray()) Remove(key);
    }

    private void Remember(Key key, ImageSource image, bool workshop)
    {
        long cost = image switch
        {
            BitmapImage bitmap => (long)bitmap.PixelWidth * bitmap.PixelHeight * 4,
            RenderTargetBitmap snapshot => (long)snapshot.PixelWidth * snapshot.PixelHeight * 4,
            _ => 0
        };
        Remove(key);
        if (cost is <= 0 or > MaxBytes) return;
        while (_memory.Count >= Capacity || _cost + cost > MaxBytes)
            Remove(_memory.MinBy(pair => pair.Value.Tick).Key);
        _memory.Add(key, new Cached(image, workshop, cost, ++_tick));
        _cost += cost;
    }

    internal sealed class Binding : IDisposable
    {
        private readonly SettingsWidgetThumbnail _owner;
        private readonly SettingsWidgetGalleryCard _card;
        private readonly Canvas _stage;
        private readonly LocalizationService _localization;
        private readonly SettingsService? _settings;
        private Key? _requested;
        private int _generation;
        private bool _disposed;
        private bool _loading;
        private bool _retry;
        internal Target Target { get; }

        internal Binding(SettingsWidgetThumbnail owner, SettingsWidgetGalleryCard card, Canvas stage,
            Target target, LocalizationService localization, SettingsService? settings)
        {
            _owner = owner;
            _card = card;
            _stage = stage;
            Target = target;
            _localization = localization;
            _settings = settings;
            // A column change can move a widget to a new row. Paint a matching
            // cached frame immediately, then obtain the exact size once measured.
            if (card.Picture.Source is null)
            {
                var warm = owner._memory.Where(pair => pair.Key.Target == target)
                    .Select(pair => pair.Value).MaxBy(item => item.Tick);
                if (warm is not null) Present(warm.Source);
            }
            card.Preview.Loaded += OnLoaded;
            card.Preview.Unloaded += OnUnloaded;
            card.Preview.SizeChanged += OnSizeChanged;
            card.Preview.EffectiveViewportChanged += OnViewportChanged;
            Refresh();
        }

        private void OnLoaded(object sender, RoutedEventArgs args) => Refresh();
        private void OnSizeChanged(object sender, SizeChangedEventArgs args) => Refresh();
        private void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args) => Refresh();
        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            _generation++;
            _loading = _retry = false;
            _requested = null;
            _owner.Unwatch(Target.Path, CachePublished);
        }

        public void Dispose()
        {
            _disposed = true;
            _generation++;
            _owner.Unwatch(Target.Path, CachePublished);
            var well = _card.Preview;
            well.Loaded -= OnLoaded;
            well.Unloaded -= OnUnloaded;
            well.SizeChanged -= OnSizeChanged;
            well.EffectiveViewportChanged -= OnViewportChanged;
        }

        private void CachePublished()
        {
            if (_loading) _retry = true;
            else
            {
                _requested = null; // Check on re-entry too if the file arrived outside the viewport.
                Refresh(recheckDisk: true);
            }
        }

        internal void Refresh(bool recheckDisk = false)
        {
            var well = _card.Preview;
            if (_disposed || !_owner._isVisible() || well.XamlRoot is not { } root ||
                well.ActualWidth < 20 || well.ActualHeight < 20) return;
            try
            {
                var point = well.TransformToVisual(null).TransformPoint(default);
                if (point.Y >= root.Size.Height || point.Y + well.ActualHeight <= 0) return;
            }
            catch (System.Runtime.InteropServices.COMException) { return; }

            var margin = StudioGalleryThumbnailCache.ThumbnailMargin;
            double scale = root.RasterizationScale;
            var key = new Key(Target,
                (int)Math.Round((well.ActualWidth - margin.Left - margin.Right) * scale),
                (int)Math.Round((well.ActualHeight - well.BorderThickness.Bottom - margin.Top - margin.Bottom) * scale),
                scale);
            if (key == _requested && !recheckDisk) return;
            _loading = false;
            _requested = key;
            int run = ++_generation;
            if (_owner._memory.TryGetValue(key, out var cached))
            {
                _owner._memory[key] = cached with { Tick = ++_owner._tick };
                Present(cached.Source);
                if (cached.FromWorkshop) return;
            }
            _ = LoadAsync(key, run, cached is not null || recheckDisk);
        }

        private void Present(ImageSource source)
        {
            if (!ReferenceEquals(_card.Picture.Source, source))
                _card.Picture.Source = source;
            if (!ReferenceEquals(_card.Preview.Child, _card.Picture)) _card.Preview.Child = _card.Picture;
        }

        private async Task LoadAsync(Key key, int run, bool diskOnly)
        {
            bool Current() => !_disposed && run == _generation && _owner._isVisible() &&
                _card.Preview.XamlRoot is not null;
            _loading = true;
            try
            {
                _owner.Watch(Target.Path, CachePublished, _card.Preview.DispatcherQueue);
                if (await UseDiskAsync()) return;
                if (!Current() || diskOnly) return;
                if (_card.Picture.Source is not null)
                {
                    await Task.Delay(80);
                    if (!Current()) return;
                }
                await _owner._captureGate.WaitAsync();
                try
                {
                    if (!Current() || await UseDiskAsync() || !Current()) return;
                    var definition = await Task.Run(() => WidgetGalleryEntry.ReadPreview(Target.Id));
                    if (!Current()) return;
                    if (definition is null) { _card.ShowUnavailablePreview(); return; }
                    var source = await CaptureLayoutAsync(_stage, _card.Preview, Target.Id, _card.Name,
                        definition.Value.Manifest, definition.Value.Locales, _localization, _settings,
                        Target.Accent, key, Current);
                    if (!Current()) return;
                    if (source is null) { _card.ShowUnavailablePreview(); return; }
                    _owner.Remember(key, source, false);
                    Present(source);
                }
                finally { _owner._captureGate.Release(); }
            }
            catch (Exception ex)
            {
                if (!Current()) return;
                _requested = null;
                _card.ShowUnavailablePreview();
                App.Log($"[SettingsGallery] Preview failed for {Target.Id} ({ex.GetType().Name}).");
            }
            finally
            {
                if (run == _generation)
                {
                    _loading = false;
                    if (!Current()) _requested = null;
                    else if (_retry) { _retry = false; CachePublished(); }
                }
            }

            async Task<bool> UseDiskAsync()
            {
                try
                {
                    if (!File.Exists(Target.Path)) return false;
                    var png = await File.ReadAllBytesAsync(Target.Path);
                    if (png.Length == 0 || !Current()) return false;
                    var image = await StudioGalleryThumbnailCache.CreateStaticThumbnailImageAsync(png, decodeHeight: key.Height);
                    if (image?.Source is not { } source || !Current()) return false;
                    _owner.Remember(key, source, true);
                    Present(source);
                    _owner.Unwatch(Target.Path, CachePublished);
                    _retry = false;
                    return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    App.Log($"[SettingsGallery] Thumbnail unavailable ({ex.GetType().Name}).");
                    return false;
                }
            }
        }
    }

    private static async Task<RenderTargetBitmap?> CaptureLayoutAsync(Canvas stage, Border well, string id,
        string name, string raw, CustomWidgetLocaleCatalog? locales, LocalizationService localization,
        SettingsService? settings, Windows.UI.Color accent, Key key, Func<bool> current)
    {
        var config = new WidgetConfig { Id = "__studio_mywidget_" + id, Name = name, WidgetKind = WidgetKind.Custom };
        using var vm = new CustomWidgetViewModel(config, localization, isPreviewOnly: true)
        {
            PreviewRuntime = new WidgetPreviewRuntime(),
            IsUntrustedStagePreview = true,
            AllowPreviewHostStandIns = false
        };
        // The settings browser needs the layout only. Never load a live store or run the widget's logic.
        vm.ApplyPreviewBundle(raw, logicJs: null, locales: locales, preserveRuntimeData: false);
        var size = StudioGalleryThumbnailCache.FrameSize(vm.ManifestInternal.DefaultSize);
        config.Width = size.Width;
        config.Height = size.Height;
        var renderer = new CustomWidgetNativeRenderer(vm, well);
        try
        {
            bool dark = well.ActualTheme == ElementTheme.Dark;
            var visual = settings is null ? NullStudioHostBridge.DefaultShellVisualSettings
                : StudioShellVisualSettings.From(settings.Settings.WidgetShell);
            var chrome = settings is null ? WidgetChromeMode.Standard :
                StudioPreviewAppearance.ResolveChrome(settings, vm.ManifestInternal, id, localization);
            var border = settings is null ? WidgetBorderVisualCalculator.Resolve(
                visual.WidgetBorderStyle, visual.WidgetBorderColorMode, dark, accent)
                : StudioPreviewAppearance.ResolveBorder(settings, dark, accent, id);
            var radius = new CornerRadius(WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
                WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(visual.WidgetCornerPreference)));
            var grid = new Grid { CornerRadius = radius };
            if (chrome is WidgetChromeMode.Standard or WidgetChromeMode.Compact)
            {
                var metrics = StudioPreviewFrameThemeRenderer.GetTitleMetrics(visual, chrome);
                var header = StudioPreviewFrameThemeRenderer.BuildTitleRow(name, out var icon, out var title);
                header.Padding = WidgetTitleBarMetricsCalculator.CreateOuterPadding(chrome);
                title.FontSize = metrics.TitleTextSize;
                StudioPreviewFrameThemeRenderer.SyncTitleIconVisuals(icon, vm.ManifestInternal.Icon, name,
                    metrics.TitleIconSize, accent, dark, visual.WidgetTitleIconMode);
                grid.RowDefinitions.Add(new RowDefinition { Height = metrics.RowHeight });
                grid.Children.Add(header);
                if (border.DividerColor.A>0)
                {
                    var divider = new Border { Background = new SolidColorBrush(border.DividerColor) };
                    grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
                    Grid.SetRow(divider, 1);
                    grid.Children.Add(divider);
                }
            }
            var body = new Grid { Padding = new Thickness(10), CornerRadius = radius };
            body.Children.Add(renderer.BuildRootElement());
            Grid.SetRow(body, grid.RowDefinitions.Count);
            grid.RowDefinitions.Add(new RowDefinition());
            grid.Children.Add(body);
            var frame = new Border
            {
                Width = size.Width, Height = size.Height, CornerRadius = radius, RequestedTheme = well.ActualTheme,
                IsHitTestVisible = false, BorderBrush = new SolidColorBrush(border.BorderColor),
                BorderThickness = new Thickness(border.Thickness),
                Background = new SolidColorBrush(StudioPreviewFrameThemeRenderer.ResolveStaticThumbnailSurfaceColor(
                    visual, dark, accent)), Child = grid
            };
            // Render on a noninteractive, transparent staging layer, never in the visible well.
            var box = new Viewbox
            {
                Width = key.Width / key.Scale, Height = key.Height / key.Scale,
                Stretch = Stretch.Uniform, Child = frame
            };
            // Keep the staging element in the viewport even for partially visible rows.
            var stageTop = stage.TransformToVisual(null).TransformPoint(default).Y;
            Canvas.SetTop(box, Math.Max(0, (well.XamlRoot.Size.Height - box.Height) / 2 - stageTop));
            stage.Children.Add(box);
            await StudioGalleryThumbnailCache.WaitForThumbFrameLoadedAsync(frame, timeoutMs: 320);
            if (!current() || !frame.IsLoaded) return null;
            box.UpdateLayout();
            if (box.ActualWidth <= 0 || box.ActualHeight <= 0) return null;
            // A flyout, a resize or navigation can interrupt the compositor between
            // Loaded and the first capture. Let layout finish, retry just once.
            for (int attempt = 0; ; attempt++)
            {
                var snapshot = new RenderTargetBitmap();
                try
                {
                    await snapshot.RenderAsync(box);
                    if (snapshot.PixelWidth > 0 && snapshot.PixelHeight > 0) return snapshot;
                    if (attempt != 0) return null;
                }
                catch (ArgumentException) when (attempt == 0) { }
                await Task.Delay(60);
                if (!current() || !frame.IsLoaded) return null;
                box.UpdateLayout();
            }
        }
        finally
        {
            stage.Children.Clear();
            renderer.ReleaseResources();
        }
    }
}
