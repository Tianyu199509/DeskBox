using DeskBox.Controls.Studio;
using DeskBox.Controls.WidgetContents;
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

    internal void Attach(Border well, string id, string name, string raw, CustomWidgetLocaleCatalog? locales,
        string cachePath, LocalizationService localization)
    {
        bool requested = false;
        well.Loaded += OnLoaded;
        well.EffectiveViewportChanged += OnViewportChanged;

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Some hosts send the first viewport notification before Loaded.
            if (requested || well.XamlRoot is not { } root) return;
            try
            {
                double top = well.TransformToVisual(null).TransformPoint(default).Y;
                if (top < root.Size.Height && top + well.ActualHeight > 0) Start();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // The page detached during navigation. Its next viewport notification will retry.
            }
        }

        void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
        {
            var viewport = args.EffectiveViewport;
            if (!viewport.IsEmpty && viewport.Bottom > 0 && viewport.Top < well.ActualHeight) Start();
        }

        async void Start()
        {
            if (requested || !well.IsLoaded) return;
            requested = true;
            try
            {
                // Leave the layout pass before installing a transient visual tree.
                await Task.Yield();
                if (!well.IsLoaded || await TryUseWorkshopThumbnailAsync(well, cachePath)) return;
                await _captureGate.WaitAsync();
                try
                {
                    if (well.IsLoaded && well.ActualWidth > 0)
                        await CaptureLayoutAsync(well, id, name, raw, locales, localization);
                }
                finally { _captureGate.Release(); }
            }
            catch (Exception ex)
            {
                App.Log($"[SettingsGallery] Preview unavailable for {id}: {ex.Message}");
            }
            finally
            {
                if (well.IsLoaded)
                {
                    well.Loaded -= OnLoaded;
                    well.EffectiveViewportChanged -= OnViewportChanged;
                }
                else requested = false;
            }
        }
    }

    private static async Task<bool> TryUseWorkshopThumbnailAsync(Border well, string path)
    {
        try
        {
            if (File.Exists(path))
            {
                byte[] png = await File.ReadAllBytesAsync(path);
                if (!well.IsLoaded || png.Length == 0) return false;
                var image = await StudioGalleryThumbnailCache.CreateStaticThumbnailImageAsync(png);
                if (well.IsLoaded && image is not null)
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
        CustomWidgetLocaleCatalog? locales, LocalizationService localization)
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
        var size = vm.ManifestInternal.DefaultSize;
        config.Width = Math.Clamp(size.Width, 280, 420);
        config.Height = Math.Clamp(size.Height, 200, 300);
        var renderer = new CustomWidgetNativeRenderer(vm, well);
        var fallback = well.Child;
        try
        {
            var frame = new Border
            {
                Width = config.Width, Height = config.Height, CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10), IsHitTestVisible = false,
                Background = DeskBox.Helpers.NeutralInteractionBrush.ResolveThemedResource("LayerFillColorDefaultBrush", well),
                Child = renderer.BuildRootElement()
            };
            var box = new Viewbox { Margin = new Thickness(14, 12, 14, 12), Stretch = Stretch.Uniform, Child = frame };
            well.Child = box;
            await StudioGalleryThumbnailCache.WaitForThumbFrameLoadedAsync(frame, timeoutMs: 320);
            if (!well.IsLoaded || !frame.IsLoaded) return;
            frame.UpdateLayout();
            var snapshot = new RenderTargetBitmap();
            await snapshot.RenderAsync(frame);
            if (well.IsLoaded && snapshot.PixelWidth > 0 && snapshot.PixelHeight > 0)
                well.Child = new Image { Source = snapshot, Margin = box.Margin, Stretch = Stretch.Uniform };
        }
        finally
        {
            if (well.Child is Viewbox) well.Child = fallback;
            renderer.ReleaseResources();
        }
    }
}
