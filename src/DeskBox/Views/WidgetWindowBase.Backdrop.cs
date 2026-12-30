// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private readonly record struct BackdropSignature(
        bool IsDark,
        string MaterialType,
        double SurfaceOpacity,
        Windows.UI.Color TintColor,
        double MaterialIntensity,
        double EffectiveCornerRadius,
        bool BuiltInMica,
        bool LiveGlass = false);

    private readonly record struct SharedMicaKey(
        bool IsDark,
        bool UseAlt,
        Windows.UI.Color TintColor,
        int RoundedTintOpacity,
        int RoundedLuminosityOpacity);

    private readonly record struct SharedAcrylicKey(
        bool IsDark,
        bool UseBase,
        Windows.UI.Color TintColor,
        int RoundedTintOpacity,
        int RoundedLuminosityOpacity);

    private sealed class SharedMicaSlot(MicaController controller, SystemBackdropConfiguration configuration)
    {
        public MicaController Controller { get; } = controller;
        public SystemBackdropConfiguration Configuration { get; } = configuration;
        public SharedMicaKey Key { get; set; }
        public HashSet<ICompositionSupportsSystemBackdrop> Targets { get; } = [];
    }

    private sealed class SharedAcrylicSlot(DesktopAcrylicController controller, SystemBackdropConfiguration configuration)
    {
        public DesktopAcrylicController Controller { get; } = controller;
        public SystemBackdropConfiguration Configuration { get; } = configuration;
        public SharedAcrylicKey Key { get; set; }
        public HashSet<ICompositionSupportsSystemBackdrop> Targets { get; } = [];
    }

    private const int MaxSharedBackdropSlotsPerFamily = 2;

    [ThreadStatic]
    private static List<SharedMicaSlot>? s_sharedMicaSlots;

    [ThreadStatic]
    private static List<SharedAcrylicSlot>? s_sharedAcrylicSlots;

    private SharedMicaSlot? _attachedMicaSlot;
    private SharedAcrylicSlot? _attachedAcrylicSlot;

    protected void ApplyBackdropPreference()
    {
        if (HWnd == IntPtr.Zero || IsClosing)
        {
            return;
        }

        if (!IsWindowVisibleForBackdrop)
        {
            SuspendBackdropTargetsForHiddenWindow();
            ApplySurfaceStyle();
            return;
        }

        bool isDark = RootElement.ActualTheme == ElementTheme.Dark;
        double surfaceOpacity = Math.Clamp(WidgetOpacity, 0.0, 1.0);
        string requestedMaterialType = SettingsService.Settings.WidgetMaterialType;
        string materialType = WindowsCompatibilityService.ResolveWidgetMaterialType(
            requestedMaterialType);
        if (materialType == SettingsService.WidgetMaterialTypeLiquidGlass && surfaceOpacity <= 0)
            materialType = SettingsService.WidgetMaterialTypeSolid;
        double effectiveCornerRadius = GetCornerRadiusFromPreference();
        var tintColor = materialType == SettingsService.WidgetMaterialTypeSolid
            ? BuildSolidColorBackdropTintColor(isDark, surfaceOpacity)
            : BuildNativeBackdropTintColor(isDark);
        var texture = ResolveMicaTexture(materialType, isDark);
        var signature = new BackdropSignature(
            isDark,
            materialType,
            Math.Round(surfaceOpacity, 3),
            tintColor,
            Math.Round(SettingsService.Settings.WidgetMaterialIntensity, 3),
            Math.Round(effectiveCornerRadius, 1),
            texture is not null);

        try
        {
            UpdateLiquidGlass(signature);
            if (_glassPane?.Brush is not null) signature = signature with { LiveGlass = true };
            if (CanReuseAppliedBackdrop(signature))
            {
                (_materialBackdropBridge?.Target as MaskedBackdropTargetProxy)?.RetryPendingBrush();
                ApplySurfaceStyle();
                return;
            }

            _isInteractionBackdropDowngraded = false;
            SetMicaTexture(texture, isDark, materialType == SettingsService.WidgetMaterialTypeMicaAlt,
                signature.MaterialIntensity);

            // The immersive-dark-mode attribute, shadowless frame and DWM
            // border depend only on the theme, not the material. Re-issuing
            // them on every material change churns DWM state natively, so they
            // only run when the theme flipped or when no signature was applied
            // yet (first apply / post-dispose / after a failed apply).
            bool dwmThemeChanged = _lastAppliedBackdropSignature is not { } lastSignature ||
                lastSignature.IsDark != isDark;
            if (dwmThemeChanged)
            {
                Win32Helper.SetWindowTheme(HWnd, isDark);
                Win32Helper.DisableWindowFrameShadow(HWnd);
                ApplyDwmBorderStyle(isDark);
            }

            int backdropType;
            bool controllerApplied = false;
            bool awaitingElementTarget = false;

            if (signature.LiveGlass || signature.BuiltInMica || materialType == SettingsService.WidgetMaterialTypeSolid)
            {
                WidgetShellControl.MaterialSurface.Visibility = Visibility.Collapsed;
                DetachAcrylicControllerTarget();
                DetachMicaControllerTarget();
                if (signature.LiveGlass)
                {
                    controllerApplied = ApplyTransparentHostBackdrop();
                    AttachGlassBrush();
                }
                else if (!signature.BuiltInMica && effectiveCornerRadius <= 0)
                {
                    Windows.UI.Color solidBackdropColor = tintColor.A == 0
                        ? Windows.UI.Color.FromArgb(1, tintColor.R, tintColor.G, tintColor.B)
                        : tintColor;
                    controllerApplied = ApplySolidColorBackdrop(solidBackdropColor);
                }
                else
                {
                    controllerApplied = ApplyTransparentHostBackdrop();
                }
            }
            else
            {
                _ = ApplyTransparentHostBackdrop();
                WidgetShellControl.MaterialSurface.Visibility = Visibility.Visible;
                ElementBackdropTargetBridge bridge = EnsureMaterialBackdropBridge();
                if (bridge.Target is null)
                {
                    awaitingElementTarget = true;
                }
                else
                {
                    if (SettingsService.IsMicaMaterial(materialType))
                    {
                        controllerApplied = ApplyMicaController(
                            isDark,
                            tintColor,
                            materialType == SettingsService.WidgetMaterialTypeMicaAlt);
                    }

                    if (!controllerApplied && SettingsService.IsAcrylicMaterial(materialType))
                    {
                        controllerApplied = ApplyAcrylicController(
                            isDark,
                            tintColor,
                            surfaceOpacity,
                            materialType == SettingsService.WidgetMaterialTypeAcrylicBase);
                    }
                }
            }

            if (awaitingElementTarget)
            {
                LegacyAccentBackdropActive = false;
                backdropType = Win32Helper.DWMSBT_NONE;
                Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType);
                Win32Helper.DisableAccentPolicy(HWnd);
                _lastAppliedBackdropSignature = null;
                ApplySurfaceStyle();
                return;
            }

            if (controllerApplied)
            {
                LegacyAccentBackdropActive = false;
                backdropType = Win32Helper.DWMSBT_NONE;
                Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType);
                Win32Helper.DisableAccentPolicy(HWnd);
            }
            else
            {
                WidgetShellControl.MaterialSurface.Visibility = Visibility.Collapsed;
                DetachAcrylicControllerTarget();
                DetachMicaControllerTarget();
                double accentOpacity = WindowsCompatibilityService.UsesLegacyWindowAcrylic &&
                    SettingsService.IsAcrylicMaterial(materialType)
                        ? WidgetMaterialVisualCalculator.CalculateLegacyAcrylicOpacity(
                            materialType == SettingsService.WidgetMaterialTypeAcrylicBase,
                            surfaceOpacity,
                            SettingsService.Settings.WidgetMaterialIntensity)
                        : Math.Min(surfaceOpacity, 0.52);
                if (effectiveCornerRadius <= 0)
                {
                    backdropType = Win32Helper.DWMSBT_TRANSIENTWINDOW;
                    Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType);
                    if (WindowsCompatibilityService.UsesLegacyWindowAcrylic)
                    {
                        DisposeAcrylicController();
                        DisposeMicaController();
                        ClearSolidColorBackdrop();
                        SystemBackdrop = null;
                    }

                    LegacyAccentBackdropActive = ApplyLegacyAccentBackdrop(
                        tintColor,
                        accentOpacity);
                    if (!LegacyAccentBackdropActive)
                    {
                        App.Log(
                            $"[Backdrop] Legacy accent application failed hwnd=0x{HWnd.ToInt64():X} " +
                            $"material={materialType} opacity={accentOpacity:F3}");
                    }
                }
                else
                {
                    backdropType = Win32Helper.DWMSBT_NONE;
                    Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType);
                    Win32Helper.DisableAccentPolicy(HWnd);
                    _ = ApplyTransparentHostBackdrop();
                    LegacyAccentBackdropActive = false;
                }
            }

            App.LogVerbose(
                $"[Backdrop] hwnd=0x{HWnd.ToInt64():X} requested={requestedMaterialType} " +
                $"material={materialType} isDark={isDark} " +
                $"opacity={surfaceOpacity:F3} tint=#{tintColor.A:X2}{tintColor.R:X2}{tintColor.G:X2}{tintColor.B:X2} " +
                $"dwmBackdropType={backdropType} " +
                $"acrylicController={AcrylicController is { IsClosed: false } && AcrylicControllerAttached} " +
                $"micaController={MicaController is not null && MicaControllerAttached} " +
                $"builtInMica={signature.BuiltInMica} " +
                $"liquidGlass={_appliedGlass is not null} " +
                $"solidColorBackdrop={IsSolidColorBackdropActive} " +
                $"legacyAccent={LegacyAccentBackdropActive}");
            if (WindowsCompatibilityService.UsesLegacyWindowAcrylic)
            {
                App.Log(
                    $"[Backdrop.Win10] hwnd=0x{HWnd.ToInt64():X} requested={requestedMaterialType} " +
                    $"resolved={materialType} desktopAcrylicSupported={WindowsCompatibilityService.SupportsDesktopAcrylic} " +
                    $"controllerApplied={controllerApplied} legacyAccent={LegacyAccentBackdropActive} " +
                    $"opacity={surfaceOpacity:F3} intensity={SettingsService.Settings.WidgetMaterialIntensity:F3}");
            }

            _lastAppliedBackdropSignature = signature;
        }
        catch (Exception ex)
        {
            App.Log($"ApplyBackdropPreference fallback: {ex}");
            ReleaseLiquidGlass();
            SetMicaTexture(null, isDark, false, 0);
            _lastAppliedBackdropSignature = null;
            WidgetShellControl.MaterialSurface.Visibility = Visibility.Collapsed;
            ClearSolidColorBackdrop();
            DisposeAcrylicController();
            DisposeMicaController();
            if (materialType == SettingsService.WidgetMaterialTypeSolid || effectiveCornerRadius > 0)
            {
                int backdropType = Win32Helper.DWMSBT_NONE;
                Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType);
                Win32Helper.DisableAccentPolicy(HWnd);
                _ = ApplyTransparentHostBackdrop();
                LegacyAccentBackdropActive = false;
            }
            else
            {
                double fallbackOpacity = WindowsCompatibilityService.UsesLegacyWindowAcrylic
                    ? WidgetMaterialVisualCalculator.CalculateLegacyAcrylicOpacity(
                        materialType == SettingsService.WidgetMaterialTypeAcrylicBase,
                        surfaceOpacity,
                        SettingsService.Settings.WidgetMaterialIntensity)
                    : Math.Min(surfaceOpacity, 0.52);
                LegacyAccentBackdropActive = ApplyLegacyAccentBackdrop(
                    tintColor,
                    fallbackOpacity);
            }
        }

        ApplySurfaceStyle();
    }

    private bool ApplyLegacyAccentBackdrop(Windows.UI.Color tintColor, double opacity)
    {
        _lastLegacyAccentTintColor = tintColor;
        _lastLegacyAccentOpacity = opacity;
        // A full preference application always restores the blurred accent
        // policy, so any interaction-time simplification ends here.
        _isInteractionBackdropDowngraded = false;
        return Win32Helper.ApplyAccentBlur(HWnd, tintColor, opacity, enabled: true);
    }

    /// <summary>
    /// Win10-only: temporarily switches the legacy acrylic accent policy to a
    /// tint without DWM blur while the window is being moved/resized/animated,
    /// so DWM stops re-sampling the blur on every frame. Keeps the frosted
    /// glass by default — the simplification only runs after recent frame
    /// ticks kept missing their budget (or in ResourceSaver mode).
    /// </summary>
    public void SimplifyBackdropForInteraction()
    {
        // Only Win32's legacy SWCA_ACCENT_POLICY (ACCENT_ENABLE_ACRYLICBLURBEHIND)
        // suffers from the Win10 SetWindowPos blur-resample stall. Detaching DComp's
        // DesktopAcrylicController mid-interaction strips the frosted/fallback layer
        // at frame 0 (causing a visible semi-transparent pop before slide animations)
        // and churns the controller's internal Compositor unnecessarily.
        if (_isInteractionBackdropDowngraded ||
            !LegacyAccentBackdropActive ||
            !WindowsCompatibilityService.UsesLegacyWindowAcrylic ||
            HWnd == IntPtr.Zero)
        {
            return;
        }

        if (!InteractionBackdropSimplificationPolicy.ShouldSimplify(
                WidgetCompactAnimationCoordinator.RecentFrameOverrunMask,
                SettingsService.Settings.Performance.PerformanceMode))
        {
            return;
        }

        bool applied = Win32Helper.ApplyAccentBlur(
            HWnd,
            _lastLegacyAccentTintColor,
            _lastLegacyAccentOpacity,
            enabled: true,
            blurEnabled: false);
        if (!applied)
        {
            return;
        }

        _isInteractionBackdropDowngraded = true;
        App.LogVerbose(
            $"[Backdrop.Win10] hwnd=0x{HWnd.ToInt64():X} interaction tint-only accent applied " +
            $"(recent overrun bits={System.Numerics.BitOperations.PopCount((ulong)WidgetCompactAnimationCoordinator.RecentFrameOverrunMask)})");
    }

    /// <summary>
    /// Restores the full blurred legacy acrylic after an interaction ends.
    /// Deliberately does not go through the signature reuse check — the
    /// signature never changed, so ApplyBackdropPreference would short-circuit
    /// and leave the tint-only policy in place.
    /// </summary>
    public void RestoreBackdropAfterInteraction()
    {
        if (!_isInteractionBackdropDowngraded)
        {
            return;
        }

        _isInteractionBackdropDowngraded = false;
        if (!LegacyAccentBackdropActive || HWnd == IntPtr.Zero)
        {
            return;
        }

        Win32Helper.ApplyAccentBlur(
            HWnd,
            _lastLegacyAccentTintColor,
            _lastLegacyAccentOpacity,
            enabled: true,
            blurEnabled: true);
    }

    private bool CanReuseAppliedBackdrop(BackdropSignature signature)
    {
        if (_lastAppliedBackdropSignature != signature)
        {
            return false;
        }

        bool transparentHostReady =
            _solidColorBackdrop is not null &&
            ReferenceEquals(SystemBackdrop, _solidColorBackdrop) &&
            Win32Helper.IsTransparentWindowHostReady(HWnd);

        if (signature.BuiltInMica)
            return transparentHostReady && _micaTexture is not null && !MicaControllerAttached;
        if (signature.LiveGlass)
            return transparentHostReady && _appliedGlass is not null &&
                ReferenceEquals(_appliedGlass.Brush, _glassPane?.Brush);

        return SettingsService.IsMicaMaterial(signature.MaterialType)
            ? (transparentHostReady && MicaController is not null && MicaControllerAttached) ||
              (signature.EffectiveCornerRadius > 0 && transparentHostReady && !WindowsCompatibilityService.SupportsMica)
            : SettingsService.IsAcrylicMaterial(signature.MaterialType)
                ? (transparentHostReady && AcrylicController is { IsClosed: false } && AcrylicControllerAttached) ||
                  (signature.EffectiveCornerRadius <= 0 && LegacyAccentBackdropActive) ||
                  (signature.EffectiveCornerRadius > 0 && transparentHostReady && !WindowsCompatibilityService.SupportsDesktopAcrylic)
                : signature.MaterialType == SettingsService.WidgetMaterialTypeSolid &&
                  transparentHostReady &&
                  IsSolidColorBackdropActive == (signature.EffectiveCornerRadius <= 0);
    }

    // A controller may be attached while its effective state is Fallback, or
    // while the target has rejected its brush. Check after the initial frame,
    // not in every hot appearance/resize path.
    internal bool NeedsBackdropRepair()
    {
        if (IsClosing || IsHideAnimationRunning || IsDragging || IsResizing ||
            _isInteractionBackdropDowngraded || !IsWindowVisibleForBackdrop)
            return false;

        try
        {
            if (LegacyAccentBackdropActive) return false;
            bool hostReady = Win32Helper.IsTransparentWindowHostReady(HWnd) &&
                _solidColorBackdrop is { HasConnectedBrush: true } &&
                ReferenceEquals(SystemBackdrop, _solidColorBackdrop);
            var material = WindowsCompatibilityService.ResolveWidgetMaterialType(
                SettingsService.Settings.WidgetMaterialType);
            if (material == SettingsService.WidgetMaterialTypeLiquidGlass && WidgetOpacity <= 0) return !hostReady;
            if (_appliedGlass is not null) return !hostReady || _appliedGlass.Brush is null;
            bool needsController = !HasBuiltInMica &&
                (SettingsService.IsAcrylicMaterial(material) && WindowsCompatibilityService.SupportsDesktopAcrylic ||
                 SettingsService.IsMicaMaterial(material) && WindowsCompatibilityService.SupportsMica);
            SystemBackdropState? state = AcrylicControllerAttached && AcrylicController is { IsClosed: false }
                ? AcrylicController.State
                : MicaControllerAttached ? MicaController?.State : null;
            bool hasBrush = _materialBackdropBridge?.Target is MaskedBackdropTargetProxy { HasAppliedBrush: true };
            bool needsRepair = ShouldRepairGlass(hostReady, needsController, hasBrush, state);
            if (needsRepair)
                App.Log($"[Backdrop] Verify hwnd=0x{HWnd:X} host={hostReady} brush={hasBrush} state={state} material={material}");
            return needsRepair;
        }
        catch (Exception ex)
        {
            App.Log($"[Backdrop] Verify hwnd=0x{HWnd:X} failed HR=0x{ex.HResult:X8}");
            return true;
        }
    }

    internal static bool ShouldRepairGlass(bool hostReady, bool needsController, bool hasBrush,
        SystemBackdropState? state) =>
        !hostReady || (needsController && (!hasBrush || state is null or SystemBackdropState.Fallback));

    internal void ReleaseBackdropForDisplayRecovery()
    {
        try
        {
            // Keep a healthy transparent HWND host connected throughout the
            // visible rebind. The hidden-window cleanup disables alpha and
            // exposes the black redirection bitmap in the intervening frame.
            _lastAppliedBackdropSignature = null;
            ReleaseLiquidGlass();
            DetachAcrylicControllerTarget();
            DetachMicaControllerTarget();
            _materialBackdropBridge?.Suspend();
            if (_solidColorBackdrop is not { HasConnectedBrush: true } ||
                !ReferenceEquals(SystemBackdrop, _solidColorBackdrop))
                ClearSolidColorBackdrop();
        }
        catch (Exception ex)
        {
            _lastAppliedBackdropSignature = null;
            App.Log($"[Backdrop] Display recovery release failed hwnd=0x{HWnd:X}: {ex.Message}");
        }
    }

    internal void RestoreBackdropAfterDisplayRecovery()
    {
        if (IsClosing || !Visible || IsHideAnimationRunning)
        {
            return;
        }

        try
        {
            ApplyBackdropPreference();
            QueueBackdropRefresh();
        }
        catch (Exception ex)
        {
            App.Log($"[Backdrop] Display recovery failed hwnd=0x{HWnd:X}: {ex.Message}");
        }
    }

    private bool _materialCornerHooked;

    private ElementBackdropTargetBridge EnsureMaterialBackdropBridge()
    {
        if (_materialBackdropBridge is null)
        {
            _materialBackdropBridge = new ElementBackdropTargetBridge(
                onTargetChanged: OnMaterialBackdropTargetChanged,
                onTargetDisconnecting: OnMaterialBackdropTargetDisconnecting,
                requestBrushRefresh: QueueBackdropRefresh);
        }

        if (!_materialCornerHooked)
        {
            WidgetShellControl.EffectiveMaterialCornerRadiusChanged += OnEffectiveMaterialCornerRadiusChanged;
            _materialCornerHooked = true;
        }

        WidgetShellControl.SetOuterSurfaceCornerRadius(GetCurrentSurfaceCornerRadius());
        _materialBackdropBridge.SetCornerRadius(WidgetShellControl.EffectiveMaterialCornerRadius);

        var materialSurface = WidgetShellControl.MaterialSurface;
        if (!ReferenceEquals(materialSurface.SystemBackdrop, _materialBackdropBridge))
        {
            materialSurface.SystemBackdrop = _materialBackdropBridge;
        }

        BackdropTarget = _materialBackdropBridge.Target;
        return _materialBackdropBridge;
    }

    private void OnEffectiveMaterialCornerRadiusChanged(double effectiveRadius)
    {
        _materialBackdropBridge?.SetCornerRadius(effectiveRadius);
        UpdateLiquidGlassBounds();
    }

    private void OnMaterialBackdropTargetChanged()
    {
        if (IsClosing)
        {
            return;
        }

        ICompositionSupportsSystemBackdrop? nextTarget = _materialBackdropBridge?.Target;
        if (ReferenceEquals(BackdropTarget, nextTarget) &&
            _lastAppliedBackdropSignature is not null)
        {
            return;
        }

        BackdropTarget = nextTarget;
        if (BackdropTarget is not null && HWnd != IntPtr.Zero && IsWindowVisibleForBackdrop)
        {
            _lastAppliedBackdropSignature = null;
            ApplyBackdropPreference();
        }
    }

    private void OnMaterialBackdropTargetDisconnecting(ICompositionSupportsSystemBackdrop target)
    {
        if (ReferenceEquals(BackdropTarget, target))
        {
            DetachAcrylicControllerTarget();
            DetachMicaControllerTarget();
            BackdropTarget = null;
            _lastAppliedBackdropSignature = null;
        }
    }

    private void DisposeMaterialBackdropBridge()
    {
        ReleaseLiquidGlass();
        if (_materialCornerHooked)
        {
            WidgetShellControl.EffectiveMaterialCornerRadiusChanged -= OnEffectiveMaterialCornerRadiusChanged;
            _materialCornerHooked = false;
        }

        ElementBackdropTargetBridge? bridge = _materialBackdropBridge;
        if (bridge is null)
        {
            return;
        }

        _materialBackdropBridge = null;
        BackdropTarget = null;

        // SystemBackdropElement targets wrap thread-affine native links. Keep
        // MaterialSurface.SystemBackdrop rooted until XAML disconnects the element
        // during visual-tree teardown so OnTargetDisconnected closes the native link
        // on the UI thread instead of leaving it to the GC finalizer thread.
        bridge.Dispose();
    }

    private bool ApplyTransparentHostBackdrop()
    {
        Win32Helper.EnableTransparentWindowHost(HWnd);
        if (_solidColorBackdrop is null)
        {
            _solidColorBackdrop = new SolidTintSystemBackdrop(Colors.Transparent);
            SystemBackdrop = _solidColorBackdrop;
        }
        else
        {
            _solidColorBackdrop.TintColor = Colors.Transparent;
            if (!ReferenceEquals(SystemBackdrop, _solidColorBackdrop))
            {
                SystemBackdrop = _solidColorBackdrop;
            }
        }

        IsSolidColorBackdropActive = false;
        return true;
    }

    protected virtual Windows.UI.Color BuildSolidColorBackdropTintColor(
        bool isDark,
        double surfaceOpacity)
    {
        Windows.UI.Color tintColor = BuildNativeBackdropTintColor(isDark);
        return Windows.UI.Color.FromArgb(
            (byte)Math.Clamp(Math.Round(surfaceOpacity * 255), 0, 255),
            tintColor.R,
            tintColor.G,
            tintColor.B);
    }

    private bool ApplySolidColorBackdrop(Windows.UI.Color tintColor)
    {
        DetachAcrylicControllerTarget();
        DetachMicaControllerTarget();
        Win32Helper.EnableTransparentWindowHost(HWnd);

        if (_solidColorBackdrop is null)
        {
            _solidColorBackdrop = new SolidTintSystemBackdrop(tintColor);
            SystemBackdrop = _solidColorBackdrop;
        }
        else
        {
            _solidColorBackdrop.TintColor = tintColor;
            if (!ReferenceEquals(SystemBackdrop, _solidColorBackdrop))
            {
                SystemBackdrop = _solidColorBackdrop;
            }
        }

        IsSolidColorBackdropActive = true;
        return true;
    }

    protected void ClearSolidColorBackdrop()
    {
        IsSolidColorBackdropActive = false;
        if (_solidColorBackdrop is not null)
        {
            if (ReferenceEquals(SystemBackdrop, _solidColorBackdrop))
            {
                SystemBackdrop = null;
            }

            _solidColorBackdrop.Dispose();
            _solidColorBackdrop = null;
        }

        Win32Helper.DisableTransparentWindowHost(HWnd);
    }

    protected static SolidColorBrush GetOrUpdateSolidColorBrush(Brush? current, Windows.UI.Color color)
    {
        if (current is SolidColorBrush brush && MutableBrushes.TryGetValue(brush, out _))
        {
            try
            {
                if (!brush.Color.Equals(color))
                {
                    brush.Color = color;
                }

                return brush;
            }
            catch (Exception)
            {
                MutableBrushes.Remove(brush);
            }
        }

        var replacement = new SolidColorBrush(color);
        MutableBrushes.Add(replacement, MutableBrushMarker);
        return replacement;
    }

    protected (double Thickness, Windows.UI.Color BorderColor, Windows.UI.Color DividerColor)
        GetWidgetBorderVisuals(bool isDark, Windows.UI.Color accentColor)
    {
        // The per-widget border override resolves before the calculator:
        // FollowGlobal drops the border for widgets with any image background
        // (their own or the global unified/panorama one), and an explicit
        // accent/neutral/none choice always wins.
        (string style, string colorMode) = WidgetBorderCustomization.ApplyOverride(
            WidgetBorderCustomization.GetModeOverride(Config),
            SettingsService.Settings.WidgetBorderStyle,
            SettingsService.Settings.WidgetBorderColorMode,
            WidgetBackgroundCustomization.HasCustomBackground(Config) ||
            WidgetBackgroundCustomization.IsGlobalImageBackgroundActive(
                SettingsService.Settings));
        WidgetBorderVisuals visuals = WidgetBorderVisualCalculator.Resolve(
            style,
            colorMode,
            isDark,
            accentColor);
        return (
            visuals.Thickness,
            visuals.BorderColor,
            visuals.DividerColor);
    }

    private void ApplyCompactBorderVisuals(bool? isDarkOverride = null)
    {
        bool isDark = isDarkOverride ?? RootElement.ActualTheme == ElementTheme.Dark;
        var accentColor = App.Current.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        var (borderThickness, borderColor, _) = GetWidgetBorderVisuals(isDark, accentColor);

        try
        {
            if (WindowsCompatibilityService.IsHighContrast)
            {
                borderThickness = Math.Max(1, borderThickness);
                if (WindowsCompatibilityService.TryGetUiColor(
                        Windows.UI.ViewManagement.UIColorType.Foreground) is
                    { } highContrastForeground)
                {
                    borderColor = highContrastForeground;
                }
            }
        }
        catch
        {
            // Keep the configured border when accessibility APIs are unavailable.
        }

        WidgetShellControl.BackgroundSurface.BorderThickness = new Thickness(0);
        var surface = WidgetShellControl.OutlineSurface;
        surface.BorderBrush = GetOrUpdateSolidColorBrush(surface.BorderBrush, borderColor);
        surface.BorderThickness = new Thickness(borderThickness);
        WidgetShellControl.NotifyOutlineBorderChanged();
    }

    protected bool ApplyMicaController(
        bool isDark,
        Windows.UI.Color tintColor,
        bool useAlt)
    {
        if (!MicaController.IsSupported())
        {
            DisposeMicaController();
            return false;
        }

        BackdropTarget = EnsureMaterialBackdropBridge().Target;
        if (BackdropTarget is null)
        {
            return false;
        }

        DetachAcrylicControllerTarget();

        WidgetMaterialOpacityProfile profile = WidgetMaterialVisualCalculator.CalculateMica(
            isDark,
            useAlt,
            SettingsService.Settings.WidgetMaterialIntensity);
        var desiredKey = new SharedMicaKey(
            isDark,
            useAlt,
            tintColor,
            (int)Math.Round(profile.TintOpacity * 1000.0),
            (int)Math.Round(profile.LuminosityOpacity * 1000.0));

        if (MicaControllerAttached &&
            _attachedMicaSlot is { } existingSlot &&
            existingSlot.Key == desiredKey &&
            existingSlot.Targets.Contains(BackdropTarget) &&
            ReferenceEquals(MicaController, existingSlot.Controller))
        {
            return true;
        }

        DetachMicaControllerTarget();
        SharedMicaSlot slot = AcquireOrConfigureSharedMicaSlot(
            desiredKey,
            isDark,
            tintColor,
            useAlt,
            profile);
        if (!slot.Targets.Contains(BackdropTarget))
        {
            if (!slot.Controller.AddSystemBackdropTarget(BackdropTarget))
            {
                return false;
            }

            slot.Targets.Add(BackdropTarget);
        }

        _attachedMicaSlot = slot;
        MicaController = slot.Controller;
        BackdropConfiguration = slot.Configuration;
        MicaControllerAttached = true;
        return true;
    }

    private static SharedMicaSlot AcquireOrConfigureSharedMicaSlot(
        SharedMicaKey desiredKey,
        bool isDark,
        Windows.UI.Color tintColor,
        bool useAlt,
        WidgetMaterialOpacityProfile profile)
    {
        List<SharedMicaSlot> slots = s_sharedMicaSlots ??= [];
        SharedMicaSlot? matching = null;
        SharedMicaSlot? reusableIdle = null;
        foreach (SharedMicaSlot candidate in slots)
        {
            if (candidate.Key == desiredKey)
            {
                matching = candidate;
                break;
            }

            if (reusableIdle is null && candidate.Targets.Count == 0)
            {
                reusableIdle = candidate;
            }
        }

        SharedMicaSlot slot = matching ?? reusableIdle ?? CreateSharedMicaSlot(slots, useAlt);
        ConfigureSharedMicaSlot(slot, desiredKey, isDark, tintColor, useAlt, profile);
        TrimIdleSharedMicaSlots(slots, preserve: slot);
        return slot;
    }

    private static SharedMicaSlot CreateSharedMicaSlot(List<SharedMicaSlot> slots, bool useAlt)
    {
        var configuration = new SystemBackdropConfiguration { IsInputActive = true };
        var controller = new MicaController
        {
            Kind = useAlt ? MicaKind.BaseAlt : MicaKind.Base
        };
        controller.SetSystemBackdropConfiguration(configuration);
        var created = new SharedMicaSlot(controller, configuration);
        slots.Add(created);
        return created;
    }

    private static void ConfigureSharedMicaSlot(
        SharedMicaSlot slot,
        SharedMicaKey key,
        bool isDark,
        Windows.UI.Color tintColor,
        bool useAlt,
        WidgetMaterialOpacityProfile profile)
    {
        slot.Configuration.IsInputActive = true;
        slot.Configuration.Theme = isDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        slot.Controller.Kind = useAlt ? MicaKind.BaseAlt : MicaKind.Base;
        slot.Controller.TintColor = tintColor;
        slot.Controller.FallbackColor = WidgetMaterialVisualCalculator.BuildMicaFallbackColor(
            isDark,
            useAlt);
        slot.Controller.TintOpacity = (float)profile.TintOpacity;
        slot.Controller.LuminosityOpacity = (float)profile.LuminosityOpacity;
        slot.Key = key;
    }

    private static void TrimIdleSharedMicaSlots(List<SharedMicaSlot> slots, SharedMicaSlot preserve)
    {
        for (int i = slots.Count - 1; i >= 0 && slots.Count > MaxSharedBackdropSlotsPerFamily; i--)
        {
            SharedMicaSlot candidate = slots[i];
            if (ReferenceEquals(candidate, preserve) || candidate.Targets.Count > 0)
            {
                continue;
            }

            slots.RemoveAt(i);
            try
            {
                candidate.Controller.RemoveAllSystemBackdropTargets();
                candidate.Controller.Dispose();
            }
            catch
            {
            }
        }
    }

    protected void DisposeMicaController()
    {
        _lastAppliedBackdropSignature = null;
        DetachMicaControllerTarget();
        MicaController = null;
    }

    internal static void TrimAllIdleSharedBackdropControllers()
    {
        if (s_sharedMicaSlots is { Count: > 0 } micaSlots)
        {
            for (int i = micaSlots.Count - 1; i >= 0; i--)
            {
                SharedMicaSlot candidate = micaSlots[i];
                if (candidate.Targets.Count > 0)
                {
                    continue;
                }

                micaSlots.RemoveAt(i);
                try
                {
                    candidate.Controller.RemoveAllSystemBackdropTargets();
                    candidate.Controller.Dispose();
                }
                catch
                {
                }
            }
        }

        if (s_sharedAcrylicSlots is { Count: > 0 } acrylicSlots)
        {
            for (int i = acrylicSlots.Count - 1; i >= 0; i--)
            {
                SharedAcrylicSlot candidate = acrylicSlots[i];
                if (candidate.Targets.Count > 0)
                {
                    continue;
                }

                acrylicSlots.RemoveAt(i);
                try
                {
                    candidate.Controller.RemoveAllSystemBackdropTargets();
                    candidate.Controller.Dispose();
                }
                catch
                {
                }
            }
        }

        RoundedBackdropMaskService.TrimIdle();
    }

    protected void PauseBackdropControllersForHiddenWindow()
    {
        if (IsClosing)
        {
            return;
        }

        _isInteractionBackdropDowngraded = false;
        _lastAppliedBackdropSignature = null;
        ReleaseLiquidGlass();
        DetachAcrylicControllerTarget();
        DetachMicaControllerTarget();
        RoundedBackdropMaskService.TrimIdle();
    }

    protected void SuspendBackdropTargetsForHiddenWindow()
    {
        if (IsClosing)
        {
            return;
        }

        _isInteractionBackdropDowngraded = false;
        if (SettingsService.Settings.WidgetMaterialType == SettingsService.WidgetMaterialTypeLiquidGlass)
            UpdateGlassPresentation();
        else
            ReleaseLiquidGlass();
        _pendingMica = null;
        _micaMonitor = null;
        SetMicaTexture(null, false, false, 0);
        DetachAcrylicControllerTarget();
        DetachMicaControllerTarget();
        _materialBackdropBridge?.Suspend();
        ClearSolidColorBackdrop();
        _lastAppliedBackdropSignature = null;
        RoundedBackdropMaskService.TrimIdle();
    }

    protected void DetachMicaControllerTarget()
    {
        if (!MicaControllerAttached)
        {
            _attachedMicaSlot = null;
            return;
        }

        try
        {
            if (BackdropTarget is not null && _attachedMicaSlot is { } slot)
            {
                slot.Targets.Remove(BackdropTarget);
                slot.Controller.RemoveSystemBackdropTarget(BackdropTarget);
            }
            else if (BackdropTarget is not null && MicaController is not null)
            {
                MicaController.RemoveSystemBackdropTarget(BackdropTarget);
            }
        }
        catch
        {
        }
        finally
        {
            _attachedMicaSlot = null;
            MicaControllerAttached = false;
        }
    }

    protected bool ApplyAcrylicController(
        bool isDark,
        Windows.UI.Color tintColor,
        double surfaceOpacity,
        bool useBase)
    {
        if (!WindowsCompatibilityService.SupportsDesktopAcrylic)
        {
            DisposeAcrylicController();
            return false;
        }

        BackdropTarget = EnsureMaterialBackdropBridge().Target;
        if (BackdropTarget is null)
        {
            return false;
        }

        DetachMicaControllerTarget();

        WidgetMaterialOpacityProfile profile = WidgetMaterialVisualCalculator.CalculateAcrylic(
            isDark,
            useBase,
            surfaceOpacity,
            SettingsService.Settings.WidgetMaterialIntensity);
        var desiredKey = new SharedAcrylicKey(
            isDark,
            useBase,
            tintColor,
            (int)Math.Round(profile.TintOpacity * 1000.0),
            (int)Math.Round(profile.LuminosityOpacity * 1000.0));

        if (AcrylicControllerAttached &&
            _attachedAcrylicSlot is { Controller.IsClosed: false } existingSlot &&
            existingSlot.Key == desiredKey &&
            existingSlot.Targets.Contains(BackdropTarget) &&
            ReferenceEquals(AcrylicController, existingSlot.Controller))
        {
            return true;
        }

        DetachAcrylicControllerTarget();
        SharedAcrylicSlot slot = AcquireOrConfigureSharedAcrylicSlot(
            desiredKey,
            isDark,
            tintColor,
            useBase,
            profile);
        if (!slot.Targets.Contains(BackdropTarget))
        {
            if (!slot.Controller.AddSystemBackdropTarget(BackdropTarget))
            {
                return false;
            }

            slot.Targets.Add(BackdropTarget);
        }

        _attachedAcrylicSlot = slot;
        AcrylicController = slot.Controller;
        BackdropConfiguration = slot.Configuration;
        AcrylicControllerAttached = true;
        return true;
    }

    private static SharedAcrylicSlot AcquireOrConfigureSharedAcrylicSlot(
        SharedAcrylicKey desiredKey,
        bool isDark,
        Windows.UI.Color tintColor,
        bool useBase,
        WidgetMaterialOpacityProfile profile)
    {
        List<SharedAcrylicSlot> slots = s_sharedAcrylicSlots ??= [];
        slots.RemoveAll(static s => s.Controller.IsClosed);

        SharedAcrylicSlot? matching = null;
        SharedAcrylicSlot? reusableIdle = null;
        foreach (SharedAcrylicSlot candidate in slots)
        {
            if (candidate.Key == desiredKey)
            {
                matching = candidate;
                break;
            }

            if (reusableIdle is null && candidate.Targets.Count == 0)
            {
                reusableIdle = candidate;
            }
        }

        SharedAcrylicSlot slot = matching ?? reusableIdle ?? CreateSharedAcrylicSlot(slots, useBase);
        ConfigureSharedAcrylicSlot(slot, desiredKey, isDark, tintColor, useBase, profile);
        TrimIdleSharedAcrylicSlots(slots, preserve: slot);
        return slot;
    }

    private static SharedAcrylicSlot CreateSharedAcrylicSlot(List<SharedAcrylicSlot> slots, bool useBase)
    {
        var configuration = new SystemBackdropConfiguration { IsInputActive = true };
        var controller = new DesktopAcrylicController
        {
            Kind = useBase ? DesktopAcrylicKind.Base : DesktopAcrylicKind.Thin
        };
        controller.SetSystemBackdropConfiguration(configuration);
        var created = new SharedAcrylicSlot(controller, configuration);
        slots.Add(created);
        return created;
    }

    private static void ConfigureSharedAcrylicSlot(
        SharedAcrylicSlot slot,
        SharedAcrylicKey key,
        bool isDark,
        Windows.UI.Color tintColor,
        bool useBase,
        WidgetMaterialOpacityProfile profile)
    {
        slot.Configuration.IsInputActive = true;
        slot.Configuration.Theme = isDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        slot.Configuration.HighContrastBackgroundColor =
            WindowsCompatibilityService.ResolveHighContrastBackgroundColor(isDark);
        slot.Controller.Kind = useBase ? DesktopAcrylicKind.Base : DesktopAcrylicKind.Thin;
        slot.Controller.TintColor = tintColor;
        slot.Controller.FallbackColor = tintColor;
        slot.Controller.TintOpacity = (float)profile.TintOpacity;
        slot.Controller.LuminosityOpacity = (float)profile.LuminosityOpacity;
        slot.Key = key;
    }

    private static void TrimIdleSharedAcrylicSlots(List<SharedAcrylicSlot> slots, SharedAcrylicSlot preserve)
    {
        for (int i = slots.Count - 1; i >= 0 && slots.Count > MaxSharedBackdropSlotsPerFamily; i--)
        {
            SharedAcrylicSlot candidate = slots[i];
            if (ReferenceEquals(candidate, preserve) || candidate.Targets.Count > 0)
            {
                continue;
            }

            slots.RemoveAt(i);
            try
            {
                candidate.Controller.RemoveAllSystemBackdropTargets();
                candidate.Controller.Dispose();
            }
            catch
            {
            }
        }
    }

    protected void DisposeAcrylicController()
    {
        _lastAppliedBackdropSignature = null;
        DetachAcrylicControllerTarget();
        AcrylicController = null;
    }

    protected void DetachAcrylicControllerTarget()
    {
        if (!AcrylicControllerAttached)
        {
            _attachedAcrylicSlot = null;
            return;
        }

        try
        {
            if (BackdropTarget is not null && _attachedAcrylicSlot is { } slot)
            {
                slot.Targets.Remove(BackdropTarget);
                if (!slot.Controller.IsClosed)
                {
                    slot.Controller.RemoveSystemBackdropTarget(BackdropTarget);
                }
            }
            else if (BackdropTarget is not null && AcrylicController is { IsClosed: false })
            {
                AcrylicController.RemoveSystemBackdropTarget(BackdropTarget);
            }
        }
        catch
        {
        }
        finally
        {
            _attachedAcrylicSlot = null;
            AcrylicControllerAttached = false;
        }
    }

    // ── Backdrop refresh timer ─────────────────────────────────

    protected void QueueBackdropRefresh()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(QueueBackdropRefresh);
            return;
        }

        ++BackdropRefreshGeneration;
        _backdropRefreshStage = 0;

        if (_backdropRefreshTimer is null)
        {
            _backdropRefreshTimer = DispatcherQueue.CreateTimer();
            _backdropRefreshTimer.Tick += BackdropRefreshTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }
        else
        {
            _backdropRefreshTimer.Stop();
        }

        _backdropRefreshTimer.Interval = TimeSpan.FromMilliseconds(BackdropRefreshDelays[0]);
        _backdropRefreshTimer.Start();
    }

    private void BackdropRefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        OnBackdropRefreshTick(BackdropRefreshGeneration);
    }

    private void OnBackdropRefreshTick(long generation)
    {
        if (generation != BackdropRefreshGeneration)
        {
            _backdropRefreshTimer?.Stop();
            return;
        }

        RefreshBackdropIfCurrent(generation);

        int nextStage = _backdropRefreshStage + 1;
        _backdropRefreshStage = nextStage;

        if (nextStage < BackdropRefreshDelays.Length)
        {
            _backdropRefreshTimer!.Interval = TimeSpan.FromMilliseconds(BackdropRefreshDelays[nextStage]);
        }
        else
        {
            _backdropRefreshTimer!.Stop();
        }
    }

    private void RefreshBackdropIfCurrent(long generation)
    {
        if (generation != BackdropRefreshGeneration)
        {
            return;
        }

        if (!Visible || IsHideAnimationRunning)
        {
            return;
        }

        // Skip backdrop refresh during drag/resize or active interaction
        // simplification — the backdrop restores once the operation ends.
        if (IsDragging || IsResizing || _isInteractionBackdropDowngraded)
        {
            return;
        }

        ApplyBackdropPreference();
    }

    protected void StopBackdropRefreshTimer()
    {
        DispatcherQueueTimer? timer = _backdropRefreshTimer;
        if (timer is null)
        {
            return;
        }

        _backdropRefreshTimer = null;
        timer.Stop();
        timer.Tick -= BackdropRefreshTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    // ── Layer / Z-order management ─────────────────────────────
}
