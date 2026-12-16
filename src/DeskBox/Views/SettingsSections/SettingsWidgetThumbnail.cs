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
internal sealed class SettingsWidgetThumbnail
{
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    // Only the workshop writes rich PNGs. Subscribe once per page for the visible
    // cards that still need one, including atomic moves from a temporary file.
    private readonly Dictionary<string,Action> _pending = new(StringComparer.OrdinalIgnoreCase);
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
        if (!_pending.TryGetValue(path, out var active) || active!=refresh) return;
        _pending.Remove(path);
        if (_pending.Count==0)
        {
            _watcher?.Dispose();
            _watcher=null;
        }
    }

    internal void Attach(Border well, string id, string name, string raw, CustomWidgetLocaleCatalog? locales,
        string cachePath, LocalizationService localization, SettingsService? settings, Windows.UI.Color? accent = null)
    {
        int generation = 0;
        bool requested = false;
        bool loading = false;
        bool dirty = false;
        well.Loaded += OnLoaded;
        well.EffectiveViewportChanged += OnViewportChanged;
        well.Unloaded += (_, _) =>
        {
            generation++;
            requested = dirty = false;
            Unwatch(cachePath, RefreshCache);
        };

        void OnLoaded(object sender, RoutedEventArgs e) => StartIfVisible();

        void StartIfVisible()
        {
            if (requested || well.XamlRoot is not { } root) return;
            try
            {
                double top = well.TransformToVisual(null).TransformPoint(default).Y;
                if (top < root.Size.Height && top + well.ActualHeight > 0) Start();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Detached during navigation. A later viewport notification will retry.
            }
        }

        void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
        {
            var viewport = args.EffectiveViewport;
            if (!viewport.IsEmpty && viewport.Bottom > 0 && viewport.Top < well.ActualHeight) Start();
        }

        void RefreshCache()
        {
            if (!well.IsLoaded) return;
            if (loading) dirty = true;
            else Start(refreshOnly: true);
        }

        async void Start(bool refreshOnly = false)
        {
            if ((!refreshOnly && requested) || !well.IsLoaded || well.ActualWidth<=0) return;
            if (loading) { dirty=true; return; }
            requested = loading = true;
            int run = generation;
            bool Current() => run==generation && well.IsLoaded;
            try
            {
                await Task.Yield();
                if (!Current()) return;
                if (await TryUseWorkshopThumbnailAsync(well, cachePath, Current))
                {
                    dirty=false;
                    Unwatch(cachePath, RefreshCache);
                    return;
                }
                if (refreshOnly || !Current()) return;
                Watch(cachePath, RefreshCache, well.DispatcherQueue);
                await _captureGate.WaitAsync();
                try
                {
                    if (!Current()) return;
                    // Close the race between the first miss, watcher setup and queued rendering.
                    if (await TryUseWorkshopThumbnailAsync(well, cachePath, Current))
                        Unwatch(cachePath, RefreshCache);
                    else if (Current())
                        await CaptureLayoutAsync(well, id, name, raw, locales, localization, settings,
                            accent ?? AccentColorHelper.DefaultAccentColor, Current);
                }
                finally { _captureGate.Release(); }
            }
            catch (Exception ex)
            {
                App.Log($"[SettingsGallery] Preview unavailable for {id} ({ex.GetType().Name}): {ex.Message}");
            }
            finally
            {
                loading=false;
                if (run!=generation && well.IsLoaded) { requested=false; StartIfVisible(); }
                else if (dirty && Current()) { dirty=false; Start(refreshOnly:true); }
            }
        }
    }

    private static async Task<bool> TryUseWorkshopThumbnailAsync(Border well, string path, Func<bool> current)
    {
        try
        {
            if (File.Exists(path))
            {
                byte[] png = await File.ReadAllBytesAsync(path);
                if (!current() || png.Length == 0) return false;
                var margin = StudioGalleryThumbnailCache.ThumbnailMargin;
                double height = well.ActualHeight - well.BorderThickness.Top - well.BorderThickness.Bottom -
                    margin.Top - margin.Bottom;
                int pixels = (int)Math.Round(height * (well.XamlRoot?.RasterizationScale ?? 1));
                var image = await StudioGalleryThumbnailCache.CreateStaticThumbnailImageAsync(png, decodeHeight:pixels);
                if (current() && image is not null)
                {
                    well.Child = image;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsGallery] Thumbnail cache unavailable: {ex.Message}");
        }
        return false;
    }

    private static async Task CaptureLayoutAsync(Border well, string id, string name, string raw,
        CustomWidgetLocaleCatalog? locales, LocalizationService localization, SettingsService? settings, Windows.UI.Color accent, Func<bool> current)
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
        var fallback = well.Child;
        try
        {
            bool dark = well.ActualTheme==ElementTheme.Dark;
            var visual = settings is null ? NullStudioHostBridge.DefaultShellVisualSettings
                : StudioShellVisualSettings.From(settings.Settings.WidgetShell);
            var chrome = settings is null ? WidgetChromeMode.Standard :
                StudioPreviewAppearance.ResolveChrome(settings,vm.ManifestInternal,id,localization);
            var border = settings is null ? WidgetBorderVisualCalculator.Resolve(
                visual.WidgetBorderStyle,visual.WidgetBorderColorMode,dark,accent)
                : StudioPreviewAppearance.ResolveBorder(settings,dark,accent,id);
            var radius = new CornerRadius(WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
                WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(visual.WidgetCornerPreference)));
            var grid = new Grid { CornerRadius = radius };
            if (chrome is WidgetChromeMode.Standard or WidgetChromeMode.Compact)
            {
                var metrics = StudioPreviewFrameThemeRenderer.GetTitleMetrics(visual,chrome);
                var header = StudioPreviewFrameThemeRenderer.BuildTitleRow(name,out var icon,out var title);
                header.Padding = WidgetTitleBarMetricsCalculator.CreateOuterPadding(chrome);
                title.FontSize = metrics.TitleTextSize;
                StudioPreviewFrameThemeRenderer.SyncTitleIconVisuals(icon,vm.ManifestInternal.Icon,name,
                    metrics.TitleIconSize,accent,dark,visual.WidgetTitleIconMode);
                grid.RowDefinitions.Add(new RowDefinition { Height=metrics.RowHeight });
                grid.Children.Add(header);
                if (border.DividerColor.A>0)
                {
                    var divider = new Border { Background=new SolidColorBrush(border.DividerColor) };
                    grid.RowDefinitions.Add(new RowDefinition { Height=new GridLength(1) });
                    Grid.SetRow(divider,1);
                    grid.Children.Add(divider);
                }
            }
            var body = new Grid { Padding=new Thickness(10), CornerRadius=radius };
            body.Children.Add(renderer.BuildRootElement());
            Grid.SetRow(body,grid.RowDefinitions.Count);
            grid.RowDefinitions.Add(new RowDefinition());
            grid.Children.Add(body);
            var frame = new Border
            {
                Width = size.Width, Height = size.Height, CornerRadius = radius, RequestedTheme=well.ActualTheme,
                IsHitTestVisible = false, BorderBrush=new SolidColorBrush(border.BorderColor),
                BorderThickness = new Thickness(border.Thickness),
                Background = new SolidColorBrush(StudioPreviewFrameThemeRenderer.ResolveStaticThumbnailSurfaceColor(
                    visual,dark,accent)), Child=grid
            };
            var box = new Viewbox { Margin=StudioGalleryThumbnailCache.ThumbnailMargin, Stretch=Stretch.Uniform, Child=frame };
            well.Child = box;
            await StudioGalleryThumbnailCache.WaitForThumbFrameLoadedAsync(frame, timeoutMs:320);
            if (!current() || !frame.IsLoaded) return;
            // Rasterize the fitted vector tree at the final physical pixel size. Capturing
            // the unscaled child first subjects small text to a second interpolation.
            well.UpdateLayout();
            if (box.ActualWidth <= 0 || box.ActualHeight <= 0) return;
            var snapshot = new RenderTargetBitmap();
            await snapshot.RenderAsync(box);
            if (current() && ReferenceEquals(well.Child,box) && snapshot.PixelWidth>0 && snapshot.PixelHeight>0)
                well.Child = new Image { Source=snapshot, Margin=box.Margin, Stretch=Stretch.Uniform };
        }
        finally
        {
            if (well.Child is Viewbox) well.Child = fallback;
            renderer.ReleaseResources();
        }
    }
}
