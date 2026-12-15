using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views.SettingsSections;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private MaterialPreviewGallery? _materialGallery;
    private CancellationTokenSource? _wallpaperRequest;
    private WallpaperSample.Stamp? _wallpaperSource;
    private Win32Helper.RECT? _wallpaperMonitor;

    private static bool IsWallpaperChange(uint message, nuint wParam)
    {
        const uint wmSettingChange = 0x001A, wmSysColorChange = 0x0015, wmThemeChanged = 0x031A;
        const uint spiSetDesktopWallpaper = 0x0014;
        return message is wmThemeChanged or wmSysColorChange ||
               (message == wmSettingChange && wParam is 0 or spiSetDesktopWallpaper);
    }

    private void MaterialGroup_ExpansionChanged(object? sender, EventArgs args) => SyncMaterialPreviews();

    private void SyncMaterialPreviews(bool moved = false, bool invalidate = false)
    {
        if (_isClosed || _currentSettingsSection != "Appearance" || !_appWindow.IsVisible ||
            !_settingsSectionElements.TryGetValue("Appearance", out var element) ||
            element is not AppearanceSettingsSection section || !section.MaterialGroup.IsExpanded)
        {
            ReleaseMaterialPreviews();
            return;
        }

        _materialGallery ??= new MaterialPreviewGallery(
            section.MaterialSamples, _appearanceSettingsViewModel, _localizationService);
        Win32Helper.TryGetWindowMonitorRect(_hWnd, out var monitor);
        if (moved && _wallpaperMonitor is { } previous && previous.Equals(monitor)) return;
        if (invalidate) _wallpaperSource = null;
        _wallpaperMonitor = monitor;
        _wallpaperRequest?.Cancel();
        var request = new CancellationTokenSource();
        _wallpaperRequest = request;
        _ = RefreshWallpaperAsync(monitor, request);
    }

    private async Task RefreshWallpaperAsync(Win32Helper.RECT monitor, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            // Coalesce window moves and shell notifications. One decode serves all tiles.
            await Task.Delay(140, token);
            var cached = _wallpaperSource;
            var result = await Task.Run(() => WallpaperSample.LoadAsync(monitor, cached, token), token);
            using var bitmap = result.Bitmap;
            if (token.IsCancellationRequested || _materialGallery is null ||
                (result.Source is not null && result.Source == cached)) return;

            WriteableBitmap? source = null;
            WriteableBitmap? acrylic = null;
            if (bitmap is not null)
            {
                source = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
                bitmap.CopyToBuffer(source.PixelBuffer);
                source.Invalidate();
                if (result.AcrylicPixels is { } pixels)
                {
                    acrylic = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
                    pixels.AsBuffer().CopyTo(acrylic.PixelBuffer);
                    acrylic.Invalidate();
                }
            }
            _materialGallery.SetWallpaper(source, result.Color, acrylic);
            _wallpaperSource = result.Source;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _isClosed) return;
            _wallpaperSource = null;
            _materialGallery?.SetWallpaper(null, null);
            App.LogVerbose($"[Settings] Wallpaper sample unavailable (0x{ex.HResult:X8}).");
        }
        finally
        {
            if (ReferenceEquals(_wallpaperRequest, request)) _wallpaperRequest = null;
            request.Dispose();
        }
    }

    private void ReleaseMaterialPreviews()
    {
        _wallpaperRequest?.Cancel();
        _wallpaperRequest = null;
        _wallpaperMonitor = null;
        _wallpaperSource = null;
        _materialGallery?.Dispose();
        _materialGallery = null;
    }
}
