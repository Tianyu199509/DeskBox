using System.Runtime.InteropServices;
using DeskBox.Platform;
using static DeskBox.Platform.MonitorAndBackdropInterop;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT;

namespace DeskBox.Services;

/// <summary>
/// Appearance inputs shared by transient widget-owned material surfaces.
/// The material type is expected to have already passed through the Windows
/// compatibility resolver used by the owning widget window.
/// </summary>
internal readonly record struct WidgetMaterialBackdropAppearance(
    string MaterialType,
    bool IsDark,
    Windows.UI.Color AccentColor,
    double SurfaceOpacity,
    double MaterialIntensity);

/// <summary>
/// AOT-safe native solid/transparent tint <see cref="SystemBackdrop"/> backed by a
/// <see cref="Windows.UI.Composition.CompositionColorBrush"/> on the window target.
/// </summary>
internal sealed partial class SolidTintSystemBackdrop : SystemBackdrop, IDisposable
{
    private const int DqTypeThreadCurrent = 2;
    private const int DqtatComSta = 2;

    [ThreadStatic]
    private static IntPtr t_dispatcherQueueController;

    [ThreadStatic]
    private static Windows.UI.Composition.Compositor? t_compositor;

    private readonly WindowTintTarget _connection = new();
    private Windows.UI.Color _tintColor;
    private bool _isDisposed;

    internal SolidTintSystemBackdrop(Windows.UI.Color tintColor)
    {
        _tintColor = tintColor;
    }

    internal bool HasConnectedBrush => _connection.HasBrush;

    internal void VerifyConnectedBrush()
    {
        if (!_isDisposed && !_connection.HasBrush)
            _connection.Apply(_tintColor);
    }

    internal Windows.UI.Color TintColor
    {
        get => _tintColor;
        set
        {
            _tintColor = value;
            if (!_isDisposed) _connection.Apply(value);
        }
    }

    internal static Windows.UI.Composition.Compositor? TryEnsureThreadCompositor()
    {
        try
        {
            EnsureWindowsSystemDispatcherQueue();
            return t_compositor ??= new Windows.UI.Composition.Compositor();
        }
        catch
        {
            return null;
        }
    }

    protected override void OnTargetConnected(
        ICompositionSupportsSystemBackdrop connectedTarget,
        XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (_isDisposed) return;
        IntPtr hwnd = IntPtr.Zero;
        try
        {
            if (xamlRoot?.ContentIslandEnvironment is { } islandEnvironment)
                hwnd = Win32Interop.GetWindowFromWindowId(islandEnvironment.AppWindowId);
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[SolidTintBackdrop] Window lookup failed: {ex.Message}");
        }
        _connection.Connect(connectedTarget, hwnd, _tintColor);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        try { base.OnTargetDisconnected(disconnectedTarget); }
        finally { _connection.Disconnect(disconnectedTarget); }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _connection.Dispose();
    }

    // Connection callbacks are not ordered pairs. Replacing A with B can
    // deliver Connect(B) before Disconnect(A). The old callback must never
    // dispose B's color brush or turn off alpha for B's HWND.
    internal sealed class WindowTintTarget : IDisposable
    {
        private readonly object _hostOwner = new();
        private ICompositionSupportsSystemBackdrop? _target;
        private Windows.UI.Composition.CompositionColorBrush? _brush;
        private IntPtr _hwnd;

        internal bool HasBrush => _target is { } target && _brush is { } brush &&
            BackdropCallback.HasBrush(target, brush);

        internal void Connect(ICompositionSupportsSystemBackdrop target, IntPtr hwnd, Windows.UI.Color tint)
        {
            if (!ReferenceEquals(target, _target) || _hwnd != hwnd)
            {
                Release(hwnd);
                _target = target;
                _hwnd = hwnd;
            }
            if (_hwnd != IntPtr.Zero) Win32Helper.EnableTransparentWindowHost(_hwnd, _hostOwner);
            Apply(tint);
        }

        internal void Apply(Windows.UI.Color tint)
        {
            if (_target is not { } target) return;
            if (_hwnd != IntPtr.Zero && Win32Helper.IsTransparentWindowHostActive(_hwnd) &&
                !Win32Helper.IsTransparentWindowHostActive(_hwnd, _hostOwner)) return;
            try
            {
                if (_brush is null)
                {
                    _brush = TryEnsureThreadCompositor()?.CreateColorBrush(tint);
                    if (_brush is null) return;
                    target.SystemBackdrop = _brush;
                }
                else
                {
                    _brush.Color = tint;
                    if (!BackdropCallback.HasBrush(target, _brush)) target.SystemBackdrop = _brush;
                }
            }
            catch (Exception ex)
            {
                // A closed compositor is never a usable factory for retries.
                // Other windows keep their live brush until their own rebind.
                if (ex.HResult is unchecked((int)0x80000013) or unchecked((int)0x80010108))
                    t_compositor = null;
                if (ReferenceEquals(_target, target)) ReleaseBrush(target);
                App.LogVerbose($"[SolidTintBackdrop] Brush unavailable HR=0x{ex.HResult:X8}");
            }
        }

        internal void Disconnect(ICompositionSupportsSystemBackdrop target)
        {
            if (ReferenceEquals(_target, target)) Release(IntPtr.Zero);
        }

        public void Dispose() => Release(IntPtr.Zero);

        private void Release(IntPtr nextHwnd)
        {
            var previous = _target;
            _target = null;
            if (previous is not null) ReleaseBrush(previous);
            if (_hwnd != IntPtr.Zero && _hwnd != nextHwnd)
                Win32Helper.DisableTransparentWindowHost(_hwnd, _hostOwner);
            _hwnd = IntPtr.Zero;
        }

        private void ReleaseBrush(ICompositionSupportsSystemBackdrop target)
        {
            var owned = _brush;
            _brush = null;
            if (owned is null) return;
            try
            {
                if (ReferenceEquals(target.SystemBackdrop, owned)) target.SystemBackdrop = null;
            }
            catch { }
            try { owned.Dispose(); } catch { }
        }
    }

    private static void EnsureWindowsSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null ||
            t_dispatcherQueueController != IntPtr.Zero)
        {
            return;
        }

        var options = new DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            threadType = DqTypeThreadCurrent,
            apartmentType = DqtatComSta
        };
        _ = CreateDispatcherQueueController(options, out t_dispatcherQueueController);
    }
}

/// <summary>
/// Bridges a <see cref="Microsoft.UI.Xaml.Controls.SystemBackdropElement"/>'s
/// <see cref="ICompositionSupportsSystemBackdrop"/> target to external shared
/// or window-owned backdrop controllers via a smooth 256-level anti-aliased
/// <see cref="MaskedBackdropTargetProxy"/>, and disposes the thread-affine native
/// target link on the UI thread when XAML disconnects the element.
/// </summary>
internal sealed partial class ElementBackdropTargetBridge : SystemBackdrop, IDisposable
{
    private readonly Action? _onTargetChanged;
    private readonly Action? _requestBrushRefresh;
    private readonly Action<ICompositionSupportsSystemBackdrop>? _onTargetDisconnecting;
    private ICompositionSupportsSystemBackdrop? _rawTarget;
    private MaskedBackdropTargetProxy? _maskedProxy;
    private XamlRoot? _xamlRoot;
    private SystemBackdropConfiguration? _configuration;
    private double _cornerRadiusDip;
    private double _rasterizationScale = 1.0;
    private bool _isDisposed;

    internal ElementBackdropTargetBridge(
        Action? onTargetChanged = null,
        Action<ICompositionSupportsSystemBackdrop>? onTargetDisconnecting = null,
        Action? requestBrushRefresh = null)
    {
        _onTargetChanged = onTargetChanged;
        _requestBrushRefresh = requestBrushRefresh;
        _onTargetDisconnecting = onTargetDisconnecting;
    }

    internal ICompositionSupportsSystemBackdrop? Target => _isDisposed ? null : _maskedProxy;

    internal SystemBackdropConfiguration? Configuration => _isDisposed ? null : _configuration;

    internal void SetCornerRadius(double cornerRadiusDip)
    {
        _cornerRadiusDip = Math.Max(0.0, cornerRadiusDip);
        _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
    }

    internal void Suspend()
    {
        if (_isDisposed)
        {
            return;
        }

        _maskedProxy?.ReleaseSuspendedResources();
    }

    protected override void OnTargetConnected(
        ICompositionSupportsSystemBackdrop connectedTarget,
        XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (_isDisposed)
        {
            TryDisposeElementTargetLink(connectedTarget, "[ElementBackdropBridge]");
            return;
        }

        DetachXamlRoot();
        // XAML can connect the replacement before delivering the old link's
        // disconnect. Unregister the old controller target while it is still known.
        NotifyAndDisposeMaskedProxySafely(ref _maskedProxy, _onTargetDisconnecting, "[ElementBackdropBridge]");

        _rawTarget = connectedTarget;
        AttachXamlRoot(xamlRoot);
        _maskedProxy = new MaskedBackdropTargetProxy(
            connectedTarget,
            _cornerRadiusDip,
            _rasterizationScale,
            _requestBrushRefresh);
        _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        _onTargetChanged?.Invoke();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        if (!BackdropCallback.IsCurrent(_isDisposed, _rawTarget, target, _xamlRoot, xamlRoot)) return;
        try { base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot); }
        catch (Exception ex) when (BackdropCallback.IsDisconnected(ex))
        {
            if (!_isDisposed && ReferenceEquals(target, _rawTarget)) _requestBrushRefresh?.Invoke();
            return;
        }
        if (!BackdropCallback.IsCurrent(_isDisposed, _rawTarget, target, _xamlRoot, xamlRoot)) return;

        if (xamlRoot is { RasterizationScale: > 0 } validRoot)
        {
            _rasterizationScale = validRoot.RasterizationScale;
            _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
        }

        // Window focus transitions flip IsInputActive on the default
        // configuration without replacing the composition target proxy;
        // shared controllers keep their own always-active configuration, so
        // only target connect/disconnect should notify _onTargetChanged.
        _configuration = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
    }

    protected override void OnTargetDisconnected(
        ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        try
        {
            base.OnTargetDisconnected(disconnectedTarget);
        }
        finally
        {
            bool wasCurrent = ReferenceEquals(_rawTarget, disconnectedTarget);
            if (wasCurrent)
            {
                DetachXamlRoot();
                _rawTarget = null;
                _configuration = null;
                NotifyAndDisposeMaskedProxySafely(
                    ref _maskedProxy,
                    _onTargetDisconnecting,
                    "[ElementBackdropBridge]");
            }

            // Always close the thread-affine SystemBackdropElement native link on
            // the UI thread even if proxy cleanup above faulted; leaving it to the
            // GC finalizer thread crashes WinUI natively during background collection.
            TryDisposeElementTargetLink(disconnectedTarget, "[ElementBackdropBridge]");

            if (wasCurrent && !_isDisposed)
            {
                try
                {
                    _onTargetChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    App.Log($"[ElementBackdropBridge] Target changed callback failed: {ex}");
                }
            }
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        DetachXamlRoot();
        _rawTarget = null;
        _configuration = null;
        NotifyAndDisposeMaskedProxySafely(
            ref _maskedProxy,
            _onTargetDisconnecting,
            "[ElementBackdropBridge]");
    }

    internal static void NotifyAndDisposeMaskedProxySafely<TProxy>(
        ref TProxy? proxyField,
        Action<TProxy>? onDisconnecting,
        string logTag)
        where TProxy : class, IDisposable
    {
        TProxy? activeProxy = proxyField;
        if (activeProxy is null)
        {
            return;
        }

        proxyField = null;
        if (onDisconnecting is not null)
        {
            try
            {
                onDisconnecting(activeProxy);
            }
            catch (Exception ex)
            {
                App.Log($"{logTag} Target disconnecting callback failed: {ex}");
            }
        }

        DisposeProxyInstanceSafely(activeProxy, logTag);
    }

    internal static void DisposeMaskedProxySafely<TProxy>(
        ref TProxy? proxyField,
        string logTag)
        where TProxy : class, IDisposable
    {
        TProxy? activeProxy = proxyField;
        if (activeProxy is null)
        {
            return;
        }

        proxyField = null;
        DisposeProxyInstanceSafely(activeProxy, logTag);
    }

    private static void DisposeProxyInstanceSafely(IDisposable proxy, string logTag)
    {
        try
        {
            proxy.Dispose();
        }
        catch (Exception ex)
        {
            App.Log($"{logTag} Masked proxy dispose failed: {ex}");
        }
    }

    internal static bool TryDisposeElementTargetLink(object? target, string logTag)
    {
        if (target is null)
        {
            return false;
        }

        try
        {
            if (target is IDisposable managedDisposable)
            {
                managedDisposable.Dispose();
                return true;
            }

            target.As<IDisposable>().Dispose();
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"{logTag} Element target close failed: {ex}");
            return false;
        }
    }

    private void AttachXamlRoot(XamlRoot? xamlRoot)
    {
        _xamlRoot = xamlRoot;
        if (xamlRoot is not null)
        {
            if (xamlRoot.RasterizationScale > 0)
            {
                _rasterizationScale = xamlRoot.RasterizationScale;
            }

            xamlRoot.Changed += XamlRoot_Changed;
        }
    }

    private void DetachXamlRoot()
    {
        if (_xamlRoot is not null)
        {
            _xamlRoot.Changed -= XamlRoot_Changed;
            _xamlRoot = null;
        }
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_isDisposed || !ReferenceEquals(_xamlRoot, sender) || sender.RasterizationScale <= 0)
        {
            return;
        }

        _rasterizationScale = sender.RasterizationScale;
        _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
    }
}

/// <summary>
/// A configurable system backdrop for transient widget surfaces. The built-in
/// MicaBackdrop and DesktopAcrylicBackdrop types do not expose their material
/// strength, so this controller-backed implementation uses the same visual
/// calculator as the owning widget window.
/// </summary>
internal sealed partial class WidgetMaterialSystemBackdrop : SystemBackdrop, IDisposable
{
    private WidgetMaterialBackdropAppearance _appearance;
    private ICompositionSupportsSystemBackdrop? _rawTarget;
    private MaskedBackdropTargetProxy? _maskedProxy;
    private XamlRoot? _xamlRoot;
    private SystemBackdropConfiguration? _configuration;
    private MicaController? _micaController;
    private DesktopAcrylicController? _acrylicController;
    private double _cornerRadiusDip;
    private double _rasterizationScale = 1.0;
    private bool _isSuspended;
    private bool _isDisposed;
    private readonly bool _closeElementTargetOnDisconnect;

    internal WidgetMaterialSystemBackdrop(
        WidgetMaterialBackdropAppearance appearance,
        bool closeElementTargetOnDisconnect = false)
    {
        _appearance = appearance;
        _closeElementTargetOnDisconnect = closeElementTargetOnDisconnect;
    }

    internal static bool IsSupported(string materialType) =>
        SettingsService.IsMicaMaterial(materialType)
            ? WindowsCompatibilityService.SupportsMica
            : SettingsService.IsAcrylicMaterial(materialType) &&
              WindowsCompatibilityService.SupportsDesktopAcrylic;

    internal bool HasActiveController =>
        _micaController is not null ||
        _acrylicController is { IsClosed: false };

    internal static bool ShouldReleaseStateOnTargetDisconnected(
        object? currentRawTarget,
        object? disconnectedTarget) =>
        currentRawTarget is not null &&
        ReferenceEquals(currentRawTarget, disconnectedTarget);

    internal static bool ShouldSkipAppearanceUpdate(
        WidgetMaterialBackdropAppearance currentAppearance,
        WidgetMaterialBackdropAppearance requestedAppearance,
        bool isDisposed,
        bool isSuspended,
        bool hasActiveController) =>
        isDisposed ||
        (currentAppearance == requestedAppearance && !isSuspended && hasActiveController);

    internal void SetCornerRadius(double cornerRadiusDip)
    {
        _cornerRadiusDip = Math.Max(0.0, cornerRadiusDip);
        _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
    }

    internal void UpdateAppearance(
        WidgetMaterialBackdropAppearance appearance)
    {
        if (ShouldSkipAppearanceUpdate(
                _appearance,
                appearance,
                _isDisposed,
                _isSuspended,
                HasActiveController))
        {
            return;
        }

        _appearance = appearance;
        _isSuspended = false;
        if (_maskedProxy is not null && _configuration is not null)
        {
            ApplyController();
        }
    }

    protected override void OnTargetConnected(
        ICompositionSupportsSystemBackdrop connectedTarget,
        XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (_isDisposed)
        {
            if (_closeElementTargetOnDisconnect)
            {
                ElementBackdropTargetBridge.TryDisposeElementTargetLink(
                    connectedTarget,
                    "[WidgetMaterialBackdrop]");
            }

            return;
        }

        DisposeControllers();
        DetachXamlRoot();
        ElementBackdropTargetBridge.DisposeMaskedProxySafely(
            ref _maskedProxy,
            "[WidgetMaterialBackdrop]");

        _rawTarget = connectedTarget;
        AttachXamlRoot(xamlRoot);
        _maskedProxy = new MaskedBackdropTargetProxy(
            connectedTarget,
            _cornerRadiusDip,
            _rasterizationScale);
        _configuration = GetDefaultSystemBackdropConfiguration(
            connectedTarget,
            xamlRoot);
        ApplyController();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        if (!BackdropCallback.IsCurrent(_isDisposed, _rawTarget, target, _xamlRoot, xamlRoot)) return;
        try { base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot); }
        catch (Exception ex) when (BackdropCallback.IsDisconnected(ex)) { return; }
        if (!BackdropCallback.IsCurrent(_isDisposed, _rawTarget, target, _xamlRoot, xamlRoot)) return;
        if (xamlRoot is { RasterizationScale: > 0 } validRoot)
        {
            _rasterizationScale = validRoot.RasterizationScale;
            _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
        }

        _configuration = GetDefaultSystemBackdropConfiguration(
            target,
            xamlRoot);
        ApplyConfiguration();
    }

    protected override void OnTargetDisconnected(
        ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        try
        {
            base.OnTargetDisconnected(disconnectedTarget);
        }
        finally
        {
            if (ShouldReleaseStateOnTargetDisconnected(_rawTarget, disconnectedTarget))
            {
                DisposeControllers();
                DetachXamlRoot();
                _rawTarget = null;
                _configuration = null;
                ElementBackdropTargetBridge.DisposeMaskedProxySafely(
                    ref _maskedProxy,
                    "[WidgetMaterialBackdrop]");
            }

            // SystemBackdropElement drops its native backdrop link after this
            // callback. Close it on its owning UI thread before C#/WinRT releases
            // the remaining projection references from the finalizer thread.
            // Window targets are owned by their windows and must not be closed here.
            if (_closeElementTargetOnDisconnect)
            {
                ElementBackdropTargetBridge.TryDisposeElementTargetLink(
                    disconnectedTarget,
                    "[WidgetMaterialBackdrop]");
            }
        }
    }

    // SystemBackdropElement targets wrap thread-affine native links. Keep the
    // projection rooted until XAML disconnects the element itself; clearing the
    // element's SystemBackdrop during teardown can leave that link to finalization.
    internal void Suspend()
    {
        _isSuspended = true;
        DisposeControllers();
        _maskedProxy?.ReleaseSuspendedResources();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Suspend();
        DetachXamlRoot();
        _rawTarget = null;
        ElementBackdropTargetBridge.DisposeMaskedProxySafely(
            ref _maskedProxy,
            "[WidgetMaterialBackdrop]");
    }

    private void AttachXamlRoot(XamlRoot? xamlRoot)
    {
        _xamlRoot = xamlRoot;
        if (xamlRoot is not null)
        {
            if (xamlRoot.RasterizationScale > 0)
            {
                _rasterizationScale = xamlRoot.RasterizationScale;
            }

            xamlRoot.Changed += XamlRoot_Changed;
        }
    }

    private void DetachXamlRoot()
    {
        if (_xamlRoot is not null)
        {
            _xamlRoot.Changed -= XamlRoot_Changed;
            _xamlRoot = null;
        }
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_isDisposed || !ReferenceEquals(_xamlRoot, sender) || sender.RasterizationScale <= 0)
        {
            return;
        }

        _rasterizationScale = sender.RasterizationScale;
        _maskedProxy?.UpdateParameters(_cornerRadiusDip, _rasterizationScale);
    }

    private void ApplyController()
    {
        if (_isDisposed || _isSuspended) return;
        try
        {
            if (SettingsService.IsMicaMaterial(_appearance.MaterialType))
            {
                ApplyMicaController();
                return;
            }

            if (SettingsService.IsAcrylicMaterial(_appearance.MaterialType))
            {
                ApplyAcrylicController();
                return;
            }

            DisposeControllers();
        }
        catch (Exception ex)
        {
            App.LogVerbose(
                $"[WidgetMaterialBackdrop] Could not apply " +
                $"{_appearance.MaterialType}: {ex.Message}");
            DisposeControllers();
        }
    }

    private void ApplyMicaController()
    {
        if (_maskedProxy is null ||
            _configuration is null ||
            !WindowsCompatibilityService.SupportsMica)
        {
            DisposeControllers();
            return;
        }

        DisposeAcrylicController();
        bool useAlt = _appearance.MaterialType ==
            SettingsService.WidgetMaterialTypeMicaAlt;
        if (_micaController is null)
        {
            _micaController = new MicaController();
            _micaController.SetSystemBackdropConfiguration(_configuration);
            if (!_micaController.AddSystemBackdropTarget(_maskedProxy))
            {
                throw new InvalidOperationException(
                    "Mica backdrop target registration failed.");
            }
        }

        _micaController.Kind = useAlt ? MicaKind.BaseAlt : MicaKind.Base;
        _micaController.TintColor =
            WidgetMaterialVisualCalculator.BuildContentTintColor(
                _appearance.IsDark,
                _appearance.AccentColor);
        _micaController.FallbackColor =
            WidgetMaterialVisualCalculator.BuildMicaFallbackColor(
                _appearance.IsDark,
                useAlt);
        WidgetMaterialOpacityProfile profile =
            WidgetMaterialVisualCalculator.CalculateMica(
                _appearance.IsDark,
                useAlt,
                _appearance.MaterialIntensity);
        _micaController.TintOpacity = (float)profile.TintOpacity;
        _micaController.LuminosityOpacity =
            (float)profile.LuminosityOpacity;
    }

    private void ApplyAcrylicController()
    {
        if (_maskedProxy is null ||
            _configuration is null ||
            !WindowsCompatibilityService.SupportsDesktopAcrylic)
        {
            DisposeControllers();
            return;
        }

        DisposeMicaController();
        bool useBase = _appearance.MaterialType ==
            SettingsService.WidgetMaterialTypeAcrylicBase;
        if (_acrylicController is null || _acrylicController.IsClosed)
        {
            _acrylicController = new DesktopAcrylicController();
            _acrylicController.SetSystemBackdropConfiguration(_configuration);
            if (!_acrylicController.AddSystemBackdropTarget(_maskedProxy))
            {
                throw new InvalidOperationException(
                    "Acrylic backdrop target registration failed.");
            }
        }

        _acrylicController.Kind = useBase
            ? DesktopAcrylicKind.Base
            : DesktopAcrylicKind.Thin;
        Windows.UI.Color tintColor =
            WidgetMaterialVisualCalculator.BuildContentTintColor(
                _appearance.IsDark,
                _appearance.AccentColor);
        _acrylicController.TintColor = tintColor;
        _acrylicController.FallbackColor = tintColor;
        WidgetMaterialOpacityProfile profile =
            WidgetMaterialVisualCalculator.CalculateAcrylic(
                _appearance.IsDark,
                useBase,
                _appearance.SurfaceOpacity,
                _appearance.MaterialIntensity);
        _acrylicController.TintOpacity = (float)profile.TintOpacity;
        _acrylicController.LuminosityOpacity =
            (float)profile.LuminosityOpacity;
    }

    private void ApplyConfiguration()
    {
        if (_configuration is null || _isDisposed || _isSuspended)
        {
            return;
        }

        _micaController?.SetSystemBackdropConfiguration(_configuration);
        if (_acrylicController is { IsClosed: false })
        {
            _acrylicController.SetSystemBackdropConfiguration(_configuration);
        }
    }

    private void DisposeControllers()
    {
        DisposeMicaController();
        DisposeAcrylicController();
    }

    private void DisposeMicaController()
    {
        if (_micaController is null)
        {
            return;
        }

        try
        {
            _micaController.RemoveAllSystemBackdropTargets();
            _micaController.Dispose();
        }
        catch
        {
        }
        finally
        {
            _micaController = null;
        }
    }

    private void DisposeAcrylicController()
    {
        if (_acrylicController is null)
        {
            return;
        }

        try
        {
            _acrylicController.RemoveAllSystemBackdropTargets();
            _acrylicController.Dispose();
        }
        catch
        {
        }
        finally
        {
            _acrylicController = null;
        }
    }
}
