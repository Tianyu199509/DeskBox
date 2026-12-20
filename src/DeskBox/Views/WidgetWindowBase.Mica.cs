using DeskBox.Contracts;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private Win32Helper.RECT? _micaMonitor;
    private Task? _pendingMica;
    private WriteableBitmap? _micaTexture;
    protected bool HasBuiltInMica => _micaTexture is not null;

    // Keep native Mica while the first sample is being read. Completions only
    // request a re-evaluation, never paint a stale theme, display or preference.
    private WriteableBitmap? ResolveMicaTexture(string material, bool dark)
    {
        _micaMonitor = null;
        var shell = SettingsService.Settings.WidgetShell;
        if (!SettingsService.IsMicaMaterial(material) ||
            WidgetBackgroundModeKinds.Normalize(shell.WidgetBackgroundMode) != WidgetBackgroundModeKinds.Material ||
            shell.WidgetMicaSource == MicaSourceKinds.System ||
            WidgetBackgroundCustomization.GetImageFileNameOverride(Config) is not null ||
            WidgetBackgroundCustomization.GetColorOverride(Config) is not null ||
            !MicaWallpaper.EffectsAllowed(WindowsCompatibilityService.IsHighContrast,
                WindowsCompatibilityService.AreAdvancedEffectsEnabled, MaterialCapabilityAdvisor.ReadEnergySaverActive()))
            return null;

        var shared = MicaWallpaper.Current;
        if (MicaSourceKinds.Normalize(shell.WidgetMicaSource) == MicaSourceKinds.Auto)
        {
            if (!Win32Helper.TryGetWindowMonitorRect(HWnd, out var monitor)) return null;
            _micaMonitor = monitor;
            var probe = shared.Probe(monitor);
            if (!IsMicaReady(probe) || !probe.Result.NeedsFallback) return null;
        }
        var texture = shared.Texture(dark);
        return IsMicaReady(texture) ? texture.Result : null;
    }

    private bool IsMicaReady(Task task)
    {
        if (task.IsCompleted) return task.IsCompletedSuccessfully;
        if (!ReferenceEquals(_pendingMica, task))
        {
            _pendingMica = task;
            _ = RefreshMicaAsync(task);
        }
        return false;
    }

    private async Task RefreshMicaAsync(Task task)
    {
        try
        {
            await task;
            if (!ReferenceEquals(_pendingMica, task)) return;
            _pendingMica = null;
            if (!IsClosing && IsWindowVisibleForBackdrop && !IsHideAnimationRunning)
                ApplyBackdropPreference();
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Mica] Wallpaper refresh unavailable (0x{ex.HResult:X8}).");
        }
    }

    private void SetMicaTexture(WriteableBitmap? texture, bool dark, bool alt, double strength)
    {
        if (texture is null && _micaTexture is null) return;
        _micaTexture = texture;
        WidgetShellControl.SetMicaPanorama(texture, MicaWallpaper.ImageOpacity(dark, alt, strength));
        if (texture is not null) UpdateCustomPanoramaViewport();
    }
}
