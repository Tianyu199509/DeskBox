using DeskBox.Contracts;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private LiquidGlassScene.Pane? _glassPane;
    private SpriteVisual? _appliedGlass;
    protected bool HasLiquidGlass => _appliedGlass is not null;
    private BackdropSignature _glassStyle;
    protected virtual bool IsBackdropOccluded => false;

    private void UpdateLiquidGlass(BackdropSignature style)
    {
        var shell = SettingsService.Settings.WidgetShell;
        if (style.MaterialType != WidgetMaterialKinds.LiquidGlass || IsBackdropOccluded ||
            style.SurfaceOpacity <= 0 ||
            WidgetBackgroundModeKinds.Normalize(shell.WidgetBackgroundMode) != WidgetBackgroundModeKinds.Material ||
            WidgetBackgroundCustomization.HasCustomBackground(Config) ||
            !MicaWallpaper.EffectsAllowed(WindowsCompatibilityService.IsHighContrast,
                WindowsCompatibilityService.AreAdvancedEffectsEnabled, MaterialCapabilityAdvisor.ReadEnergySaverActive()))
        {
            ReleaseLiquidGlass();
            return;
        }

        _glassPane ??= LiquidGlassScene.Attach(DispatcherQueue,
            ElementCompositionPreview.GetElementVisual(WidgetShellControl.BackgroundSurface).Compositor, QueueGlassRebind);
        _glassStyle = style;
        UpdateLiquidGlassBounds();
        if (_glassPane.Brush is null) DetachGlassBrush();
    }

    private void QueueGlassRebind()
    {
        // The shared scene may still be iterating the other panes.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_glassPane is not null && !IsClosing && IsWindowVisibleForBackdrop && !IsHideAnimationRunning)
                ApplyBackdropPreference();
        });
    }

    private void UpdateLiquidGlassBounds()
    {
        if (_glassPane is null || IsClosing || !Win32Helper.GetWindowRect(HWnd, out var rect)) return;
        float dpi = (float)Win32Helper.GetDpiScaleForWindow(HWnd, null);
        _glassPane.Update(rect, dpi, (float)WidgetShellControl.BackgroundSurface.CornerRadius.TopLeft,
            _glassStyle.IsDark, _glassStyle.TintColor, (float)_glassStyle.MaterialIntensity,
            (float)_glassStyle.SurfaceOpacity,
            (float)WidgetMaterialKinds.GlassBlur(SettingsService.Settings.WidgetShell.WidgetLiquidGlassBlur));
    }

    private void AttachGlassBrush()
    {
        // Each plate owns its own WinUI visual. A shared system backdrop controller
        // can clear a sibling target while the remaining windows are detaching.
        var brush = _glassPane!.Brush!;
        if (_appliedGlass is null)
        {
            _appliedGlass = brush.Compositor.CreateSpriteVisual();
            _appliedGlass.RelativeSizeAdjustment = System.Numerics.Vector2.One;
            _appliedGlass.IsHitTestVisible = false;
            ElementCompositionPreview.SetElementChildVisual(WidgetShellControl.BackgroundSurface, _appliedGlass);
        }
        _appliedGlass.Brush = brush;
    }

    private void DetachGlassBrush()
    {
        if (_appliedGlass is null) return;
        try { ElementCompositionPreview.SetElementChildVisual(WidgetShellControl.BackgroundSurface, null); } catch { }
        try { _appliedGlass.Dispose(); } catch { }
        _appliedGlass = null;
    }

    private void ReleaseLiquidGlass()
    {
        DetachGlassBrush();
        _glassPane?.Dispose();
        _glassPane = null;
    }
}
