using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private const uint WmSettingChange = 0x001A;
    private const uint WmThemeChanged = 0x031A;
    private const uint WmSysColorChange = 0x0015;
    private const uint SpiSetDesktopWallpaper = 0x0014;
    private CancellationTokenSource? _wallpaperRequest;
    private WallpaperSample.Stamp? _wallpaperSource;
    private Win32Helper.RECT? _wallpaperMonitor;

    private void QueueWallpaperRefresh(bool moved = false, bool invalidate = false)
    {
        if (_isClosed || _themePicker is null || _currentSettingsSection != "Appearance" ||
            _hWnd == IntPtr.Zero || !_appWindow.IsVisible) return;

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
            // Coalesce display moves and shell notifications. Decoding runs off
            // the UI thread, and a late result cannot replace a newer monitor.
            await Task.Delay(140, token);
            var cached = _wallpaperSource;
            var result = await Task.Run(() => WallpaperSample.LoadAsync(monitor, cached, token), token);
            using var bitmap = result.Bitmap;
            if (token.IsCancellationRequested || _isClosed || _themePicker is null ||
                (result.Source is not null && result.Source == cached)) return;

            WriteableBitmap? source = null;
            if (bitmap is not null)
            {
                // Own the pixels in XAML. SoftwareBitmapSource can read its input
                // again on a later render pass, after the decoder has been disposed.
                source = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
                bitmap.CopyToBuffer(source.PixelBuffer);
                source.Invalidate();
            }
            _themePicker.SetWallpaper(source, result.Color);
            _wallpaperSource = result.Source;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _isClosed) return;
            _wallpaperSource = null;
            _themePicker?.SetWallpaper(null, null);
            App.LogVerbose($"[Settings] Wallpaper sample unavailable (0x{ex.HResult:X8}).");
        }
        finally
        {
            if (ReferenceEquals(_wallpaperRequest, request)) _wallpaperRequest = null;
            request.Dispose();
        }
    }

    private void ReleaseWallpaper()
    {
        _wallpaperRequest?.Cancel();
        _wallpaperRequest = null;
        _wallpaperMonitor = null;
        _wallpaperSource = null;
        _themePicker?.SetWallpaper(null, null);
    }
}
