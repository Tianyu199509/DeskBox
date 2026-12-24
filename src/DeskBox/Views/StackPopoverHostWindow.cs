using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using static DeskBox.Platform.MonitorAndBackdropInterop;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// Persistent borderless host for the stack popover. Replaces the previous
/// unconstrained XAML Popup, whose top-level hwnd island leaked native memory
/// on every open/close cycle (verified: constrained popups return to baseline,
/// unconstrained ones never do). The window is created once per surface,
/// hidden with its SystemBackdrop released between shows, and its content tree
/// stays realized — no container churn, no island churn, and no offscreen
/// TopMost swapchain compositing while closed.
/// </summary>
internal sealed partial class StackPopoverHostWindow : Window
{
    private const int DwmwaCloak = 13;
    private const int SwShowNoActivate = 4;
    private const uint GwChild = 5;

    private readonly AppWindow _appWindow;
    private readonly IntPtr _ownerWindowHandle;
    private Grid? _hostRoot;
    private SystemBackdropElement? _backdropElement;
    private WidgetMaterialSystemBackdrop? _materialBackdrop;
    private SolidTintSystemBackdrop? _fallbackTransparentBackdrop;
    private WidgetMaterialBackdropAppearance? _savedAppearance;
    private bool _savedFollowMaterialStyle;
    private FrameworkElement? _content;
    private KeyEventHandler? _previewKeyDownHandler;
    private KeyEventHandler? _keyDownHandler;
    private INativeDropHostBridge? _nativeDropBridge;
    private bool _closed;
    private bool _isShown;
    private bool _isPreparing;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _parkTimer;
    private bool _layoutDirty = true;

    private bool _externalDragPassthroughApplied;
    private long _showSessionId;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _unactivatedOutsideClickTimer;
    private bool _wasMouseButtonDownDuringWatch;
    private IntPtr _initialForegroundOnWatchStart;
    private long _suppressForegroundSwitchDismissUntilTick;

    private readonly Win32Helper.SubclassProc _inputSubclassProc;
    private readonly WindowWheelAndFocusGuard? _wheelAndFocusGuard;
    private bool _inputSubclassInstalled;

    private static readonly UIntPtr InputSubclassId = new(0xDDB2);

    public StackPopoverHostWindow(IntPtr ownerWindowHandle)
    {
        Title = "DeskBox Stack Popover";
        _ownerWindowHandle = ownerWindowHandle;

        _inputSubclassProc = CallbackDepth.WrapSubclassProc(InputSubclassProc);
        WindowHandle = WindowNative.GetWindowHandle(this);
        // A transient panel should follow its anchor without the shell's
        // independent window-open/close animation.
        int disabled = 1;
        Win32Helper.TrySetDwmWindowAttribute(WindowHandle, Win32Helper.DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled);
        _wheelAndFocusGuard = WindowWheelAndFocusGuard.Attach(this, WindowHandle, () => _hostRoot);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(WindowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        WindowShellState.TryHideFromSwitchers(_appWindow);
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);

        int extendedStyle = Win32Helper.GetWindowLong(
            WindowHandle,
            Win32Helper.GWL_EXSTYLE);
        extendedStyle |= Win32Helper.WS_EX_TOOLWINDOW;
        extendedStyle |= Win32Helper.WS_EX_TOPMOST;
        extendedStyle &= ~Win32Helper.WS_EX_NOACTIVATE;
        _ = Win32Helper.SetWindowLong(
            WindowHandle,
            Win32Helper.GWL_EXSTYLE,
            extendedStyle);

        int style = Win32Helper.GetWindowLong(
            WindowHandle,
            Win32Helper.GWL_STYLE);
        style &= ~(Win32Helper.WS_CAPTION |
            Win32Helper.WS_BORDER |
            Win32Helper.WS_DLGFRAME |
            Win32Helper.WS_THICKFRAME);
        _ = Win32Helper.SetWindowLong(
            WindowHandle,
            Win32Helper.GWL_STYLE,
            style);
        _ = Win32Helper.SetWindowPos(
            WindowHandle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            Win32Helper.SWP_NOMOVE |
                Win32Helper.SWP_NOSIZE |
                Win32Helper.SWP_NOZORDER |
                Win32Helper.SWP_NOACTIVATE |
                Win32Helper.SWP_FRAMECHANGED);
        _ = Win32Helper.SetWindowPos(
            WindowHandle,
            Win32Helper.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            Win32Helper.SWP_NOMOVE |
                Win32Helper.SWP_NOSIZE |
                Win32Helper.SWP_NOACTIVATE);
        Win32Helper.DisableWindowFrameShadow(WindowHandle);
        SetCloaked(true);

        // The popover is TOPMOST and can swallow clicks that should dismiss a
        // native Shell menu opened from inside it (the menu lives in the
        // context-menu proxy process), so close the menu explicitly on press.
        _inputSubclassInstalled = Win32Helper.SetWindowSubclass(
            WindowHandle,
            _inputSubclassProc,
            InputSubclassId,
            UIntPtr.Zero);

        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                StopOutsideClickWatch();
                return;
            }

            if (_closed || !_isShown)
            {
                return;
            }

            if (_content?.XamlRoot is { } xamlRoot &&
                VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0)
            {
                return;
            }

            long sessionId = _showSessionId;
            Win32Helper.POINT? deactivationCursor =
                Win32Helper.GetCursorPos(out Win32Helper.POINT cursorPoint)
                    ? cursorPoint
                    : null;
            // Defer _appWindow.Hide() out of the WM_ACTIVATE callback frame:
            // calling ShowWindow(SW_HIDE) synchronously while Win32 is mid-way
            // through activating the clicked DeskBox widget triggers fallback
            // activation that skips WS_EX_TOOLWINDOW widgets and hands the
            // foreground to Explorer/foreign apps, collapsing raised groups.
            UiDispatch.PostAfterCallback(() =>
            {
                if (_closed || !_isShown || sessionId != _showSessionId)
                {
                    return;
                }

                if (_content?.XamlRoot is { } currentXamlRoot &&
                    VisualTreeHelper.GetOpenPopupsForXamlRoot(currentXamlRoot).Count > 0)
                {
                    return;
                }

                IntPtr fg = Win32Helper.GetForegroundWindow();
                if (fg == WindowHandle)
                {
                    return;
                }

                if (DeskBox.Helpers.TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(fg) ||
                    DeskBox.Helpers.TransientInputFocusGuard.IsCurrentProcessPopupBridge(fg))
                {
                    DeskBox.Helpers.TransientInputFocusGuard.WatchPopupWindowInputExperienceFocus(
                        DispatcherQueue,
                        WindowHandle,
                        () => !_closed && _isShown && sessionId == _showSessionId,
                        () =>
                        {
                            if (!_closed && _isShown && sessionId == _showSessionId)
                            {
                                LastDeactivationCursorPoint = deactivationCursor;
                                DeactivatedByOutsideClick?.Invoke();
                            }
                        });
                    return;
                }

                LastDeactivationCursorPoint = deactivationCursor;
                DeactivatedByOutsideClick?.Invoke();
            });
        };
    }

    /// <summary>
    /// Raised when another window takes activation while this host is shown —
    /// the equivalent of popup light dismiss.
    /// </summary>
    internal event Action? DeactivatedByOutsideClick;

    /// <summary>
    /// Raised from the host root's key route so Escape works regardless of
    /// whether the list, title, or close button currently owns focus, while
    /// allowing an active text editor (such as stack rename) to handle Escape first.
    /// </summary>
    internal event Action? EscapeRequested;

    internal event Action? UndoRequested;

    internal IntPtr WindowHandle { get; }

    internal Win32Helper.POINT? LastDeactivationCursorPoint { get; private set; }

    internal bool IsVisible => !_closed && _isShown;
    internal bool HasPresented { get; private set; }

    internal void SetContent(FrameworkElement content)
    {
        if (_content is not null)
        {
            if (_previewKeyDownHandler is not null)
            {
                _content.RemoveHandler(
                    UIElement.PreviewKeyDownEvent,
                    _previewKeyDownHandler);
            }

            if (_keyDownHandler is not null)
            {
                _content.RemoveHandler(
                    UIElement.KeyDownEvent,
                    _keyDownHandler);
            }

            _hostRoot?.Children.Remove(_content);
        }

        _content = content;
        _layoutDirty = true;
        _previewKeyDownHandler = new KeyEventHandler(Content_PreviewKeyDown);
        _keyDownHandler = new KeyEventHandler(Content_KeyDown);
        content.AddHandler(
            UIElement.PreviewKeyDownEvent,
            _previewKeyDownHandler,
            handledEventsToo: true);
        content.AddHandler(
            UIElement.KeyDownEvent,
            _keyDownHandler,
            handledEventsToo: false);

        if (_hostRoot is null || _backdropElement is null)
        {
            _backdropElement = new SystemBackdropElement
            {
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            _hostRoot = new Grid();
            Win10ExternalDragVisualController.Attach(_hostRoot);
            WidgetTextShadow.SetScope(_hostRoot, true);
            _hostRoot.Children.Add(_backdropElement);
            _hostRoot.Children.Add(content);
            if (_savedAppearance is { } initialAppearance)
            {
                WidgetTextShadow.SetPlateOpaque(
                    _hostRoot,
                    ResolvePopoverPlateOpaque(initialAppearance, _savedFollowMaterialStyle));
            }
            SyncBackdropElementCornerRadius();
            Content = _hostRoot;
            _wheelAndFocusGuard?.NotifyContentRootChanged();
            return;
        }

        if (_savedAppearance is { } savedAppearance)
        {
            WidgetTextShadow.SetPlateOpaque(
                _hostRoot,
                ResolvePopoverPlateOpaque(savedAppearance, _savedFollowMaterialStyle));
        }
        if (!_hostRoot.Children.Contains(content))
        {
            _hostRoot.Children.Add(content);
        }
        SyncBackdropElementCornerRadius();
    }

    internal void ShowAt(RectInt32 bounds)
    {
        if (_closed)
        {
            return;
        }

        PrepareForShow(bounds);
        RevealPrepared(bounds);
    }

    internal void BeginSnapshotChange()
    {
        _layoutDirty = true;
        // A parked swap chain is valid only for the same member snapshot.
        // Discard it before rebinding, otherwise DWM can expose its old
        // title/tiles for a frame even after XAML has arranged new cells.
        _parkTimer?.Stop();
        if (!_closed && !_isShown && !_isPreparing && _appWindow.IsVisible)
            _appWindow.Hide();
    }

    internal void PrepareForShow(RectInt32 bounds)
    {
        if (_closed)
        {
            return;
        }

        _parkTimer?.Stop();
        ++_showSessionId;
        LastDeactivationCursorPoint = null;
        _isPreparing = true;
        if (!_isShown)
        {
            SetCloaked(true);
        }

        EnsureBackdropAttached();
        MoveIfNeeded(bounds);
        if (!_appWindow.IsVisible)
        {
            _ = ShowWindow(WindowHandle, SwShowNoActivate);
        }

        if (_content is { } content && (content.ActualWidth <= 0 ||
            content.ActualHeight <= 0 || _layoutDirty))
            _content?.UpdateLayout();
        _layoutDirty = false;
    }

    internal void RevealPrepared(RectInt32 bounds) => Reveal(bounds, activate: true);

    internal void RevealPreparedWithoutActivation(RectInt32 bounds) => Reveal(bounds, activate: false);

    private void MoveIfNeeded(RectInt32 bounds)
    {
        var position = _appWindow.Position;
        var size = _appWindow.Size;
        if (position.X != bounds.X || position.Y != bounds.Y ||
            size.Width != bounds.Width || size.Height != bounds.Height)
        {
            _appWindow.MoveAndResize(bounds);
            _layoutDirty = true;
        }
    }

    private void Reveal(RectInt32 bounds, bool activate)
    {
        if (_closed) return;
        _ = Win32Helper.SetWindowPos(WindowHandle, Win32Helper.HWND_TOPMOST, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE |
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER);
        // Only correct geometry that actually changed during DPI negotiation.
        MoveIfNeeded(bounds);
        if (!_appWindow.IsVisible)
        {
            if (activate) _appWindow.Show();
            else _ = ShowWindow(WindowHandle, SwShowNoActivate);
        }

        SetCloaked(false);
        _isPreparing = false;
        _isShown = true;
        HasPresented = true;
        _nativeDropBridge?.EnsureRegistered();
        if (activate) ActivateInput();
        EnsureOutsideClickWatchArmed();
    }

    /// <summary>
    /// Ensures the popover window owns Win32 foreground/island keyboard focus so
    /// hosted text controls (such as stack title rename) receive keyboard and IME input.
    /// </summary>
    internal void ActivateInput(UIElement? focusTarget = null)
    {
        if (_closed)
        {
            return;
        }

        TransientInputFocusGuard.ActivateWindowAndFocusIsland(
            this,
            WindowHandle,
            clearNoActivate: true);

        if (focusTarget is Control control)
        {
            _ = control.Focus(FocusState.Programmatic);
        }
        else
        {
            focusTarget?.Focus(FocusState.Programmatic);
        }
    }

    internal void UpdateBounds(RectInt32 bounds)
    {
        if (!_closed)
        {
            MoveIfNeeded(bounds);
        }
    }

    private const uint WmNcHitTest = 0x0084;
    private static readonly IntPtr HtTransparent = new(-1);

    internal void SetExternalDragPassthrough(bool enabled)
    {
        if (_closed || WindowHandle == IntPtr.Zero)
        {
            return;
        }

        double targetOpacity = enabled ? 0.18 : 1.0;
        if (_hostRoot is not null && Math.Abs(_hostRoot.Opacity - targetOpacity) > 0.01)
        {
            _hostRoot.Opacity = targetOpacity;
        }

        if (_externalDragPassthroughApplied == enabled)
        {
            return;
        }

        // Apply WS_EX_TRANSPARENT across both the top-level popover HWND and
        // its child DesktopChildSiteBridge HWNDs (without adding WS_EX_LAYERED,
        // which would interfere with DWM Acrylic SystemBackdrop).
        DesktopToastHudInterop.SetWindowTreeMousePassthrough(WindowHandle, enabled);
        _externalDragPassthroughApplied = enabled;
    }

    internal void AttachNativeDropBridge(INativeDropHostBridge? bridge)
    {
        if (ReferenceEquals(_nativeDropBridge, bridge))
        {
            _nativeDropBridge?.EnsureRegistered();
            return;
        }

        _nativeDropBridge?.Dispose();
        _nativeDropBridge = _closed ? null : bridge;
        if (_closed)
        {
            bridge?.Dispose();
            return;
        }

        _nativeDropBridge?.EnsureRegistered();
    }

    internal void HidePopover(bool restoreOwnerForeground = false)
    {
        if (_closed)
        {
            return;
        }

        SetExternalDragPassthrough(false);

        ++_showSessionId;
        _isShown = false;
        _isPreparing = false;
        StopOutsideClickWatch();
        bool cloaked = SetCloaked(true);

        IntPtr foregroundBeforeHide = Win32Helper.GetForegroundWindow();
        if (restoreOwnerForeground &&
            foregroundBeforeHide == WindowHandle &&
            !WidgetLayerService.UsesDesktopPinnedMode() &&
            _ownerWindowHandle != IntPtr.Zero &&
            Win32Helper.IsWindow(_ownerWindowHandle) &&
            Win32Helper.IsWindowVisible(_ownerWindowHandle))
        {
            _ = SetForegroundWindow(_ownerWindowHandle);
            _ = SetActiveWindow(_ownerWindowHandle);
            foregroundBeforeHide = _ownerWindowHandle;
        }

        // DWM can keep the last submitted surface for a quick re-open.
        // Never park a foreground HWND or one without a confirmed cloak.
        // Drop materials immediately, regardless of the parking decision.
        _parkTimer?.Stop();
        if (cloaked && _appWindow.IsVisible && Win32Helper.IsWindowCloaked(WindowHandle) &&
            Win32Helper.GetForegroundWindow() != WindowHandle)
        {
            if (_parkTimer is null)
            {
                _parkTimer = DispatcherQueue.CreateTimer();
                _parkTimer.IsRepeating = false;
                _parkTimer.Interval = TimeSpan.FromMilliseconds(2500);
                _parkTimer.Tick += EndParking;
            }
            _parkTimer.Start();
        }
        else if (_appWindow.IsVisible)
        {
            _appWindow.Hide();
        }

        if (foregroundBeforeHide != IntPtr.Zero &&
            foregroundBeforeHide != WindowHandle &&
            !WidgetLayerService.UsesDesktopPinnedMode() &&
            App.Current?.IsDeskBoxWindow(foregroundBeforeHide) == true &&
            Win32Helper.IsWindow(foregroundBeforeHide) &&
            Win32Helper.IsWindowVisible(foregroundBeforeHide) &&
            Win32Helper.GetForegroundWindow() != foregroundBeforeHide)
        {
            _ = SetForegroundWindow(foregroundBeforeHide);
            _ = SetActiveWindow(foregroundBeforeHide);
        }

        ReleaseActiveBackdrop();
    }

    private void EndParking(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_closed && !_isPreparing && !_isShown && _appWindow.IsVisible)
            _appWindow.Hide();
    }

    internal void UpdateAppearance(
        WidgetMaterialBackdropAppearance materialAppearance,
        bool followMaterialStyle)
    {
        if (_closed)
        {
            return;
        }

        _savedAppearance = materialAppearance;
        _savedFollowMaterialStyle = followMaterialStyle;
        if (_hostRoot is not null)
        {
            WidgetTextShadow.SetPlateOpaque(
                _hostRoot,
                ResolvePopoverPlateOpaque(materialAppearance, followMaterialStyle));
        }
        Win32Helper.SetWindowTheme(WindowHandle, materialAppearance.IsDark);
        Win32Helper.DisableWindowFrameShadow(WindowHandle);
        SyncBackdropElementCornerRadius();

        if (_isShown || _isPreparing)
        {
            ApplyBackdropCore(materialAppearance, followMaterialStyle);
        }
    }

    private static bool ResolvePopoverPlateOpaque(
        WidgetMaterialBackdropAppearance materialAppearance,
        bool followMaterialStyle) =>
        !followMaterialStyle ||
        WidgetTextShadow.ShouldSuppressForOpaquePlate(
            materialAppearance.SurfaceOpacity,
            materialAppearance.MaterialType,
            hasImageBackground: false);

    private void SyncBackdropElementCornerRadius()
    {
        if (_backdropElement is null)
        {
            return;
        }

        if (_backdropElement.CornerRadius != default)
        {
            _backdropElement.CornerRadius = default;
        }

        double radius = (_content as Border)?.CornerRadius.TopLeft ?? 0;
        _materialBackdrop?.SetCornerRadius(Math.Max(0, radius));
    }

    internal static bool HasReadyBackdropAttachment(
        bool hasWindowBackdrop,
        bool expectsMaterialBackdrop,
        bool isBackdropElementVisible,
        bool backdropMatchesMaterialInstance,
        bool isBackdropElementConnectedToTree,
        bool hasActiveMaterialController) =>
        hasWindowBackdrop &&
        (!expectsMaterialBackdrop ||
         (isBackdropElementVisible &&
          backdropMatchesMaterialInstance &&
          (!isBackdropElementConnectedToTree || hasActiveMaterialController)));

    private void EnsureBackdropAttached()
    {
        if (_closed || _savedAppearance is not { } appearance)
        {
            return;
        }

        SyncBackdropElementCornerRadius();
        bool expectsMaterialBackdrop = _savedFollowMaterialStyle
            ? WidgetMaterialSystemBackdrop.IsSupported(appearance.MaterialType)
            : WindowsCompatibilityService.SupportsDesktopAcrylic;
        if (HasReadyBackdropAttachment(
                hasWindowBackdrop: SystemBackdrop is not null,
                expectsMaterialBackdrop,
                isBackdropElementVisible: _backdropElement is { Visibility: Visibility.Visible },
                backdropMatchesMaterialInstance: _backdropElement is not null &&
                    ReferenceEquals(_backdropElement.SystemBackdrop, _materialBackdrop),
                isBackdropElementConnectedToTree: _backdropElement?.XamlRoot is not null,
                hasActiveMaterialController: _materialBackdrop?.HasActiveController == true))
        {
            return;
        }

        ApplyBackdropCore(appearance, _savedFollowMaterialStyle);
    }

    private void ApplyBackdropCore(
        WidgetMaterialBackdropAppearance materialAppearance,
        bool followMaterialStyle)
    {
        Win32Helper.DisableWindowFrameShadow(WindowHandle);
        ApplyTransparentFallbackBackdrop();

        WidgetMaterialBackdropAppearance? targetAppearance = null;
        if (followMaterialStyle &&
            WidgetMaterialSystemBackdrop.IsSupported(
                materialAppearance.MaterialType))
        {
            targetAppearance = materialAppearance;
        }
        else if (!followMaterialStyle && WindowsCompatibilityService.SupportsDesktopAcrylic)
        {
            targetAppearance = new WidgetMaterialBackdropAppearance(
                SettingsService.WidgetMaterialTypeAcrylic,
                materialAppearance.IsDark,
                AccentColorHelper.DefaultAccentColor,
                SurfaceOpacity: 0.85,
                MaterialIntensity: 0.5);
        }

        if (targetAppearance is { } activeAppearance)
        {
            _materialBackdrop ??= new WidgetMaterialSystemBackdrop(
                activeAppearance,
                closeElementTargetOnDisconnect: true);
            SyncBackdropElementCornerRadius();
            _materialBackdrop.UpdateAppearance(activeAppearance);
            if (_backdropElement is not null)
            {
                _backdropElement.Visibility = Visibility.Visible;
                if (!ReferenceEquals(_backdropElement.SystemBackdrop, _materialBackdrop))
                {
                    _backdropElement.SystemBackdrop = _materialBackdrop;
                }
            }
        }
        else
        {
            SyncBackdropElementCornerRadius();
            _materialBackdrop?.Suspend();
            if (_backdropElement is not null)
            {
                _backdropElement.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyTransparentFallbackBackdrop()
    {
        try
        {
            Win32Helper.EnableTransparentWindowHost(WindowHandle);
            _fallbackTransparentBackdrop ??= new SolidTintSystemBackdrop(
                Windows.UI.Color.FromArgb(0, 0, 0, 0));
            if (!ReferenceEquals(SystemBackdrop, _fallbackTransparentBackdrop))
            {
                SystemBackdrop = _fallbackTransparentBackdrop;
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[FileStack] Popover transparent tint fallback unavailable: {ex.Message}");
            DisposeFallbackBackdrop();
            SystemBackdrop = null;
        }
    }

    private void ReleaseActiveBackdrop()
    {
        SystemBackdrop = null;
        _materialBackdrop?.Suspend();
        if (_backdropElement is not null)
        {
            _backdropElement.Visibility = Visibility.Collapsed;
        }
        DisposeFallbackBackdrop();
    }

    private void DisposeMaterialBackdrop()
    {
        if (_materialBackdrop is null)
        {
            return;
        }

        _materialBackdrop.Dispose();
        _materialBackdrop = null;
    }

    private void DisposeFallbackBackdrop()
    {
        if (_fallbackTransparentBackdrop is not null)
        {
            _fallbackTransparentBackdrop.Dispose();
            _fallbackTransparentBackdrop = null;
        }

        Win32Helper.DisableTransparentWindowHost(WindowHandle);
    }

    private bool SetCloaked(bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        return Win32Helper.TrySetDwmWindowAttribute(WindowHandle, DwmwaCloak, ref value) == 0;
    }

    internal void Destroy()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        if (_parkTimer is { } parking)
        {
            parking.Stop();
            parking.Tick -= EndParking;
            _parkTimer = null;
        }
        _isShown = false;
        _isPreparing = false;
        StopOutsideClickWatch();
        _nativeDropBridge?.Dispose();
        _nativeDropBridge = null;
        if (_inputSubclassInstalled)
        {
            _ = Win32Helper.RemoveWindowSubclass(
                WindowHandle,
                _inputSubclassProc,
                InputSubclassId);
            _inputSubclassInstalled = false;
        }

        if (_content is not null)
        {
            if (_previewKeyDownHandler is not null)
            {
                _content.RemoveHandler(
                    UIElement.PreviewKeyDownEvent,
                    _previewKeyDownHandler);
            }

            if (_keyDownHandler is not null)
            {
                _content.RemoveHandler(
                    UIElement.KeyDownEvent,
                    _keyDownHandler);
            }
        }

        ReleaseActiveBackdrop();
        DisposeMaterialBackdrop();
        _wheelAndFocusGuard?.Dispose();
        Win10ExternalDragVisualController.Detach(_hostRoot);
        _backdropElement = null;
        _hostRoot = null;
        _content = null;
        _previewKeyDownHandler = null;
        _keyDownHandler = null;
        Content = null;
        Close();
    }

    private void Content_PreviewKeyDown(
        object sender,
        KeyRoutedEventArgs args)
    {
        if (_closed || !_isShown ||
            DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(args))
        {
            return;
        }

        if (args.Key == Windows.System.VirtualKey.Z &&
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Control) &&
            !Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Shift) &&
            !Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Menu) &&
            !IsInsideTextInputControl(args.OriginalSource as DependencyObject))
        {
            args.Handled = true;
            UndoRequested?.Invoke();
            return;
        }

        if (args.Key != Windows.System.VirtualKey.Escape)
        {
            return;
        }

        // Let focused text editors (such as stack rename TextBox or active IME)
        // process Escape first; unhandled Escape still reaches Content_KeyDown.
        if (IsInsideTextInputControl(args.OriginalSource as DependencyObject))
        {
            return;
        }

        args.Handled = true;
        EscapeRequested?.Invoke();
    }

    private void Content_KeyDown(
        object sender,
        KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape ||
            args.Handled ||
            _closed || !_isShown ||
            DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(args))
        {
            return;
        }

        args.Handled = true;
        EscapeRequested?.Invoke();
    }

    private static bool IsInsideTextInputControl(DependencyObject? source)
    {
        DependencyObject? current = source;
        for (int depth = 0; depth < 8 && current is not null; depth++)
        {
            if (current is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private IntPtr InputSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr uIdSubclass,
        UIntPtr dwRefData)
    {
        if (message == WmNcHitTest && _externalDragPassthroughApplied)
        {
            return HtTransparent;
        }

        // Every press inside the popover closes an open native context menu:
        // the menu is hosted by another process, and this window's permanent
        // TOPMOST placement means the click would otherwise never reach it.
        if (message is Win32Helper.WM_LBUTTONDOWN
            or Win32Helper.WM_RBUTTONDOWN
            or Win32Helper.WM_MBUTTONDOWN
            or Win32Helper.WM_XBUTTONDOWN)
        {
            ShellContextMenuProxy.CancelOpenMenu();
        }

        return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void EnsureOutsideClickWatchArmed()
    {
        if (_closed || !_isShown)
        {
            StopOutsideClickWatch();
            return;
        }

        IntPtr currentForeground = Win32Helper.GetForegroundWindow();
        if (currentForeground == WindowHandle)
        {
            StopOutsideClickWatch();
            return;
        }

        _initialForegroundOnWatchStart = currentForeground;
        _suppressForegroundSwitchDismissUntilTick = 0;
        _wasMouseButtonDownDuringWatch = IsAnyPrimaryOrContextMouseButtonDown();
        if (_unactivatedOutsideClickTimer is null)
        {
            _unactivatedOutsideClickTimer = DispatcherQueue.CreateTimer();
            _unactivatedOutsideClickTimer.Interval = TimeSpan.FromMilliseconds(32);
            _unactivatedOutsideClickTimer.IsRepeating = true;
            _unactivatedOutsideClickTimer.Tick += UnactivatedOutsideClickTimer_Tick;
        }

        if (!_unactivatedOutsideClickTimer.IsRunning)
        {
            _unactivatedOutsideClickTimer.Start();
        }
    }

    private void StopOutsideClickWatch()
    {
        _unactivatedOutsideClickTimer?.Stop();
        _wasMouseButtonDownDuringWatch = false;
        _initialForegroundOnWatchStart = IntPtr.Zero;
        _suppressForegroundSwitchDismissUntilTick = 0;
    }

    private static bool IsAnyPrimaryOrContextMouseButtonDown() =>
        Win32Helper.IsKeyPressed(Windows.System.VirtualKey.LeftButton) ||
        Win32Helper.IsKeyPressed(Windows.System.VirtualKey.RightButton) ||
        Win32Helper.IsKeyPressed(Windows.System.VirtualKey.MiddleButton);

    private void UnactivatedOutsideClickTimer_Tick(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        if (_closed || !_isShown)
        {
            StopOutsideClickWatch();
            return;
        }

        IntPtr fg = Win32Helper.GetForegroundWindow();
        if (fg == WindowHandle)
        {
            // Native WM_ACTIVATE(WA_INACTIVE) now owns light-dismiss.
            StopOutsideClickWatch();
            return;
        }

        if ((_content?.XamlRoot is { } xamlRoot &&
             VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0) ||
            ShellContextMenuProxy.IsMenuRoundInFlight ||
            DeskBox.Helpers.TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(fg) ||
            DeskBox.Helpers.TransientInputFocusGuard.IsCurrentProcessPopupBridge(fg))
        {
            _wasMouseButtonDownDuringWatch = IsAnyPrimaryOrContextMouseButtonDown();
            _initialForegroundOnWatchStart = IntPtr.Zero;
            _suppressForegroundSwitchDismissUntilTick = Environment.TickCount64 + 250;
            return;
        }

        bool isMouseDown = IsAnyPrimaryOrContextMouseButtonDown();
        bool mousePressedEdge = isMouseDown && !_wasMouseButtonDownDuringWatch;
        _wasMouseButtonDownDuringWatch = isMouseDown;

        Win32Helper.POINT? observedCursor = Win32Helper.GetCursorPos(out Win32Helper.POINT cursor)
            ? cursor
            : null;
        bool cursorOutsidePopover = observedCursor is { } pt &&
            Win32Helper.GetWindowRect(WindowHandle, out Win32Helper.RECT bounds) &&
            (pt.X < bounds.Left || pt.X >= bounds.Right || pt.Y < bounds.Top || pt.Y >= bounds.Bottom);

        bool switchedToAnotherWindow = false;
        if (_initialForegroundOnWatchStart == IntPtr.Zero ||
            Environment.TickCount64 < _suppressForegroundSwitchDismissUntilTick)
        {
            _initialForegroundOnWatchStart = fg;
        }
        else if (fg != IntPtr.Zero &&
                 fg != _initialForegroundOnWatchStart &&
                 fg != _ownerWindowHandle)
        {
            switchedToAnotherWindow = true;
        }

        if ((mousePressedEdge && cursorOutsidePopover) ||
            (switchedToAnotherWindow && (!observedCursor.HasValue || cursorOutsidePopover)))
        {
            long sessionId = _showSessionId;
            StopOutsideClickWatch();
            UiDispatch.PostAfterCallback(() =>
            {
                if (!_closed && _isShown && sessionId == _showSessionId)
                {
                    LastDeactivationCursorPoint = observedCursor;
                    DeactivatedByOutsideClick?.Invoke();
                }
            });
        }
    }

}
