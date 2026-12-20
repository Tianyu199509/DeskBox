using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeskBox.Services;

/// <summary>Shared by widget windows on one dispatcher. No user image is cached here.</summary>
internal sealed class MicaWallpaper
{
    [ThreadStatic] private static MicaWallpaper? s_current;
    internal static MicaWallpaper Current => s_current ??= new();

    internal readonly record struct Classification(bool NeedsFallback, Color? UniformColor);

    private readonly Dictionary<Win32Helper.RECT, Task<Classification>> _probes = new();
    private readonly Dictionary<bool, Task<WriteableBitmap?>> _textures = new();
    private CancellationTokenSource? _pending;

    internal void Invalidate()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = null;
        _probes.Clear();
    }

    internal Task<Classification> Probe(Win32Helper.RECT monitor)
    {
        if (_probes.TryGetValue(monitor, out var task)) return task;
        var token = (_pending ??= new CancellationTokenSource()).Token;
        return _probes[monitor] = Task.Run(async () =>
        {
            try
            {
                // Explorer may briefly expose a missing file during slideshow transitions.
                await Task.Delay(140, token).ConfigureAwait(false);
                var wallpaper = DesktopWallpaperReadOps.ForMonitor(monitor);
                var result = await WallpaperSample.ReadAsync(wallpaper, monitor, null, token,
                    classifyOnly: true).ConfigureAwait(false);
                using var bitmap = result.Bitmap;
                // Only a solid desktop or a successfully decoded uniform black
                // image gives a reliable backdrop color. A missing wallpaper
                // file, camera image or live wallpaper is not evidence of black.
                Color? background = wallpaper.FileName == string.Empty ? wallpaper.Background :
                    bitmap is not null && result.NeedsFallback ? Color.FromArgb(255, 0, 0, 0) : null;
                return new Classification(result.NeedsFallback, background);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return default(Classification); }
            catch (Exception ex)
            {
                App.LogVerbose($"[Mica] Wallpaper probe failed (0x{ex.HResult:X8}).");
                return new Classification(true, null);
            }
        });
    }

    internal static bool EffectsAllowed(bool highContrast, bool transparent, bool? energySaver) =>
        !highContrast && transparent && energySaver != true;

    internal static Color BaseColor(bool dark, bool alt, Color accent) =>
        AccentColorHelper.BlendOpaqueRgb(
            WidgetMaterialVisualCalculator.BuildMicaFallbackColor(dark, alt),
            WidgetMaterialVisualCalculator.BuildContentTintColor(dark, accent), 0.55);

    internal static double ImageOpacity(bool dark, bool alt, double strength)
    {
        var profile = WidgetMaterialVisualCalculator.CalculateMica(dark, alt, strength);
        return (1 - profile.TintOpacity) * (1 - profile.LuminosityOpacity);
    }

    internal Task<WriteableBitmap?> Texture(bool dark)
    {
        if (_textures.TryGetValue(dark, out var task)) return task;
        return _textures[dark] = LoadTextureAsync(dark);
    }

    private static async Task<WriteableBitmap?> LoadTextureAsync(bool dark)
    {
        try
        {
            var result = await Task.Run(() => WallpaperSample.ReadAsync(
                new(WallpaperSample.BuiltInPath(dark), null), default, null, CancellationToken.None,
                micaTexture: true));
            using var bitmap = result.Bitmap;
            if (bitmap is null || result.AcrylicPixels is not { } pixels) return null;
            var texture = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
            pixels.AsBuffer().CopyTo(texture.PixelBuffer);
            texture.Invalidate();
            return texture;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Mica] Built-in texture unavailable (0x{ex.HResult:X8}).");
            return null;
        }
    }
}
