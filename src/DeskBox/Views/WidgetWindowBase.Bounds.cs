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
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    // A hidden widget keeps its HWND. Handle liveness alone cannot distinguish
    // work queued for the previous presentation, even after a rapid hide/show.
    protected long WindowInteractionGeneration { get; private set; }
    protected Flyout? ActiveQuickSettings { get; set; }

    protected bool CanProcessWindowInput =>
        IsWidgetVisible && !IsClosing && !IsHideAnimationRunning && !IsTrayHideInputSuppressed;

    protected bool IsCurrentWindowInteraction(long generation) =>
        generation == WindowInteractionGeneration && CanProcessWindowInput;

    protected void InvalidateWindowInteractions()
    {
        WindowInteractionGeneration++;
        // A group switch can reuse this HWND for a different member. Retire
        // the old editor before the host replaces its Config and content.
        if (ActiveQuickSettings is { } settings)
        {
            ActiveQuickSettings = null;
            try { settings.Hide(); }
            catch (Exception ex) { App.Log($"[WidgetQuickSettings] Dismiss failed: {ex}"); }
        }
        _desktopPinnedActivationSequence++;
        _desktopPinnedActivationQueued = false;
        _desktopPinnedQueuedIsKeyboard = false;
        _desktopPinnedQueuedExpectTextInput = false;
        _dynamicKeyboardActivationQueued = false;
        _pendingExplicitKeyboardInput = false;
        _pendingExplicitExpectTextInput = false;
        _hasDeferredDesktopPinnedRestoreForTextInput = false;
        _desktopPinnedNativeSuppressionTimestamp = 0;
    }

    protected bool IsFileCloseButtonSource(object? source) =>
        Config.WidgetKind == WidgetKind.File &&
        source is DependencyObject element &&
        IsVisualDescendantOf(element, WidgetShellControl.CloseActionButton);

    private bool _desktopPinnedInputActivationInProgress;
    private bool _hasDeferredDesktopPinnedRestoreForTextInput;
    private bool _desktopPinnedActivationQueued;
    private long _desktopPinnedActivationSequence;
    private string _desktopPinnedQueuedReason = string.Empty;
    private bool _desktopPinnedQueuedIsKeyboard;
    private bool _desktopPinnedQueuedExpectTextInput;
    private IntPtr _desktopPinnedQueuedForegroundAtEnqueue;
    private bool _pendingExplicitKeyboardInput;
    private bool _pendingExplicitExpectTextInput;
    private bool _activeDesktopPinnedRequestIsKeyboard;
    private bool _activeDesktopPinnedRequestExpectTextInput;
    private bool _dynamicKeyboardActivationQueued;
    private string _dynamicKeyboardQueuedReason = string.Empty;
    private IntPtr _dynamicKeyboardQueuedForegroundAtEnqueue;
    private IntPtr _lastCornerPreferenceHwnd;
    private int _lastAppliedWindowCornerPreference = -1;

    // WM_MOUSEACTIVATE suppression runs before the same click is routed to
    // XAML, so without this stamp one suppressed click would run the bottom
    // reassert twice (native subclass + routed handler). The guard window
    // only needs to cover the native-message → XAML-dispatch hop of a single
    // click; anything older is a genuinely new click.
    private long _desktopPinnedNativeSuppressionTimestamp;
    private long _lastDirectMouseActivateTick;
    private static readonly long DesktopPinnedNativeSuppressionWindowTicks =
        TimeSpan.FromMilliseconds(150).Ticks;

    protected void ApplyLocalizedFlowDirection()
    {
        string effectiveCulture = LocalizationService.ResolveEffectiveCultureName(SettingsService.Settings.Core.Language);
        RootElement.FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(effectiveCulture)
            ? FlowDirection.RightToLeft
            : FlowDirection.LeftToRight;
    }

    protected void ConfigureWindowCore()
    {
        if (!_isTrackedForDiagnostics)
        {
            PerformanceLogger.TrackWindowOpen(LogPrefix);
            _isTrackedForDiagnostics = true;
        }

        WindowShellState.TryApplyBorderlessOverlappedPresenter(AppWindow);

        int exStyle = Win32Helper.GetWindowLong(HWnd, Win32Helper.GWL_EXSTYLE);
        exStyle |= Win32Helper.WS_EX_TOOLWINDOW;
        Win32Helper.SetWindowLong(HWnd, Win32Helper.GWL_EXSTYLE, exStyle);

        InstallDesktopPinnedActivationGuard();
        InstallDesktopPinnedPointerRouting();
        ApplyLocalizedFlowDirection();
        ConfigureWindowExtra();

        int style = Win32Helper.GetWindowLong(HWnd, Win32Helper.GWL_STYLE);
        style &= ~(Win32Helper.WS_CAPTION | Win32Helper.WS_BORDER | Win32Helper.WS_DLGFRAME | Win32Helper.WS_THICKFRAME);
        Win32Helper.SetWindowLong(HWnd, Win32Helper.GWL_STYLE, style);
        Win32Helper.SetWindowPos(
            HWnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_FRAMECHANGED);

        WindowShellState.TryHideFromSwitchers(AppWindow);
        ExtendsContentIntoTitleBar = false;

        var config = Config;
        // Use center point for consistent monitor determination.
        var initBounds = new RectInt32(
            (int)Math.Round(config.X),
            (int)Math.Round(config.Y),
            (int)Math.Round(config.Width),
            (int)Math.Round(config.Height));



        // The display-area lookup can come back empty while the topology is in
        // flux; falling back to the configured bounds keeps the widget instead
        // of failing its construction.



        bool placementFellBack = false;
        RectInt32 bounds;
        try
        {
            bounds = WidgetPositioningService.ResolveBoundsForCurrentTopology(config, out placementFellBack);
        }
        catch
        {
            bounds = initBounds;
            placementFellBack = true;
        }





        bounds = ExpandContentBoundsToHost(bounds);
        ApplyWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, persist: false, updateConfig: !placementFellBack);

        ApplyDwmBorderStyle(RootElement.ActualTheme == ElementTheme.Dark);
        ApplyWindowCornerPreference();
        ApplyWidgetForegroundAppearance();
        Win32Helper.EnsureSystemDispatcherQueue();
        Win32Helper.DisableWindowFrameShadow(HWnd);
        ApplyBackdropPreference();
        InitializeWidgetCollapse();
        _wheelAndFocusGuard ??= WindowWheelAndFocusGuard.Attach(
            this,
            HWnd,
            () => RootElement,
            shouldSuppressActivateFocus: () =>
                DesktopPinnedActivationPolicy.ShouldSuppressWheelAndFocusGuardActivateFocus(
                    IsClosing,
                    IsHideAnimationRunning,
                    IsTrayHideInputSuppressed,
                    IsDragging && HasMovedTitleBarDrag,
                    WidgetLayerService.UsesDesktopPinnedMode(),
                    isForegroundWindow: HWnd != IntPtr.Zero && Win32Helper.GetForegroundWindow() == HWnd,
                    isWindowNoActivate: WidgetLayerService.IsWindowNoActivate(HWnd),
                    activationInProgress: _desktopPinnedInputActivationInProgress));
        InitializeWidgetGrouping();
        WidgetShellControl.HostedContentChanged -= WidgetShellControl_HostedContentChanged;
        WidgetShellControl.HostedContentChanged += WidgetShellControl_HostedContentChanged;

        RootElement.Loaded -= WidgetRootElement_Loaded;
        RootElement.Loaded += WidgetRootElement_Loaded;
        RootElement.ActualThemeChanged -= WidgetRootElement_ActualThemeChanged;
        RootElement.ActualThemeChanged += WidgetRootElement_ActualThemeChanged;
    }

    private void WidgetRootElement_Loaded(object sender, RoutedEventArgs e)
    {
        AttachXamlRootScaleWatcher();
        _ = TryRestoreBoundsForCurrentTopology(allowHidden: true, updateConfig: false);
        OnRootElementLoaded();
        QueueStackHostRefresh();
        SettleCompactBoundsAfterHostShown();
        ApplyWidgetForegroundAppearance();
        ApplyBackdropPreference();
        Win32Helper.DisableWindowFrameShadow(HWnd);
        if (SupportsBackdropRefresh)
        {
            QueueBackdropRefresh();
        }
    }

    private void WidgetRootElement_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyWidgetForegroundAppearance();
        ApplyBackdropPreference();
        OnRootElementThemeChanged();
    }

    private void InstallDesktopPinnedActivationGuard()
    {
        _desktopPinnedActivationSubclassProc ??= CallbackDepth.WrapSubclassProc(DesktopPinnedActivationSubclassProc);
        if (_isDesktopPinnedActivationSubclassInstalled)
        {
            return;
        }

        _isDesktopPinnedActivationSubclassInstalled = Win32Helper.SetWindowSubclass(
            HWnd,
            _desktopPinnedActivationSubclassProc,
            DesktopPinnedActivationSubclassId,
            UIntPtr.Zero);
        App.LogVerbose(
            $"[ZOrder] {LogPrefix} desktop-pinned activation guard installed=" +
            $"{_isDesktopPinnedActivationSubclassInstalled} hwnd=0x{HWnd.ToInt64():X}");
    }

    private void RemoveDesktopPinnedActivationGuard()
    {
        if (!_isDesktopPinnedActivationSubclassInstalled ||
            _desktopPinnedActivationSubclassProc is null)
        {
            return;
        }

        _ = Win32Helper.RemoveWindowSubclass(
            HWnd,
            _desktopPinnedActivationSubclassProc,
            DesktopPinnedActivationSubclassId);
        _isDesktopPinnedActivationSubclassInstalled = false;
    }

    private void InstallDesktopPinnedPointerRouting()
    {
        _desktopPinnedPointerPressedHandler ??=
            RootElement_PointerPressedForDesktopPinnedLayer;
        RootElement.AddHandler(
            UIElement.PointerPressedEvent,
            _desktopPinnedPointerPressedHandler,
            handledEventsToo: true);
        RootElement.GotFocus -= RootElement_GotFocusForDesktopPinnedLayer;
        RootElement.GotFocus += RootElement_GotFocusForDesktopPinnedLayer;
        RootElement.LostFocus -= RootElement_LostFocusForDesktopPinnedLayer;
        RootElement.LostFocus += RootElement_LostFocusForDesktopPinnedLayer;
        Microsoft.UI.Xaml.Input.FocusManager.GotFocus -= FocusManager_GotFocusForDesktopPinnedLayer;
        Microsoft.UI.Xaml.Input.FocusManager.GotFocus += FocusManager_GotFocusForDesktopPinnedLayer;
        Activated -= WidgetWindowBase_ActivatedForDesktopPinnedLayer;
        Activated += WidgetWindowBase_ActivatedForDesktopPinnedLayer;
        Activated -= WidgetWindowBase_ActivatedForCompactFocusSync;
        Activated += WidgetWindowBase_ActivatedForCompactFocusSync;
    }

    private void RemoveDesktopPinnedPointerRouting()
    {
        if (_desktopPinnedPointerPressedHandler is not null)
        {
            RootElement.RemoveHandler(
                UIElement.PointerPressedEvent,
                _desktopPinnedPointerPressedHandler);
            _desktopPinnedPointerPressedHandler = null;
        }

        _hasDeferredDesktopPinnedRestoreForTextInput = false;
        RootElement.GotFocus -= RootElement_GotFocusForDesktopPinnedLayer;
        RootElement.LostFocus -= RootElement_LostFocusForDesktopPinnedLayer;
        Microsoft.UI.Xaml.Input.FocusManager.GotFocus -= FocusManager_GotFocusForDesktopPinnedLayer;
        Activated -= WidgetWindowBase_ActivatedForDesktopPinnedLayer;
        Activated -= WidgetWindowBase_ActivatedForCompactFocusSync;
    }

    private void RootElement_PointerPressedForDesktopPinnedLayer(
        object sender,
        PointerRoutedEventArgs args)
    {
        App.NotifyMemoryCleanupActivity();
        if (!CanProcessWindowInput || !WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        DeskBox.Controls.WidgetContents.FileSurfaceContent
            .DismissActiveStackPopoverFromDesktopPinnedClick(HWnd, args.OriginalSource);
        WidgetEditorPopoverWindow.DismissActiveFromDesktopPinnedClick(HWnd, args.OriginalSource);

        // The root listens to handled presses too. A file close never needs
        // foreground, a NOACTIVATE style change, or a sibling re-bed (#734).
        if (IsFileCloseButtonSource(args.OriginalSource))
        {
            _desktopPinnedActivationSequence++;
            return;
        }

        bool isKeyboardInput = IsKeyboardInputTarget(args.OriginalSource);
        bool allowActivation;
        string reason;
        if (isKeyboardInput)
        {
            _lastDesktopPinnedKeyboardRequestTick = Environment.TickCount64;
            allowActivation = true;
            reason = "routed-keyboard-input";
        }
        else
        {
            allowActivation =
                WidgetLayerService.TryAllowDesktopPinnedPointerActivation(HWnd);
            reason = allowActivation
                ? "routed-pointer"
                : "routed-pointer-suppressed";
        }

        if (allowActivation)
        {
            DeferDesktopPinnedActivation(reason);
        }
        else if (WasRecentlyNativeSuppressed() ||
                 (_desktopPinnedActivationQueued && _desktopPinnedQueuedIsKeyboard))
        {
            // Either WM_MOUSEACTIVATE already scheduled the desktop bottom
            // reassert for this exact click, or a child control on the same
            // press already queued an explicit keyboard activation.
        }
        else
        {
            DeferDesktopPinnedRestore(reason);
        }
        App.Current.WidgetManager?.SelectPinnedPeer(this);
    }

    private bool WasRecentlyNativeSuppressed()
    {
        long timestamp = _desktopPinnedNativeSuppressionTimestamp;
        return timestamp != 0 &&
            DateTime.UtcNow.Ticks - timestamp < DesktopPinnedNativeSuppressionWindowTicks;
    }

    private void RootElement_GotFocusForDesktopPinnedLayer(
        object sender,
        RoutedEventArgs args)
    {
        if (!CanProcessWindowInput || !WidgetLayerService.UsesDesktopPinnedMode() ||
            _desktopPinnedInputActivationInProgress ||
            !IsKeyboardInputTarget(args.OriginalSource))
        {
            return;
        }

        _lastDesktopPinnedKeyboardRequestTick = Environment.TickCount64;
        if (IsAlreadyDesktopPinnedKeyboardActive())
        {
            _hasDeferredDesktopPinnedRestoreForTextInput = true;
            return;
        }

        // Buttons that open an editor focus it programmatically after their
        // click event. That focus request is also an explicit text-entry action.
        if (CallbackDepth.Depth == 0)
        {
            WidgetLayerService.PrepareForDesktopPinnedKeyboardInput(HWnd);
        }

        DeferDesktopPinnedActivation("keyboard-focus");
    }

    private static bool IsKeyboardInputTarget(object? source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is TextBox or
                RichEditBox or
                PasswordBox or
                AutoSuggestBox or
                NumberBox or
                ComboBox or
                CalendarDatePicker or
                TimePicker)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private bool IsAlreadyDesktopPinnedKeyboardActive() =>
        HWnd != IntPtr.Zero &&
        Win32Helper.GetForegroundWindow() == HWnd &&
        TransientInputFocusGuard.IsFocusInsideContentIsland(HWnd) &&
        (Win32Helper.GetWindowLong(HWnd, Win32Helper.GWL_EXSTYLE) & Win32Helper.WS_EX_NOACTIVATE) == 0;

    protected virtual bool HasBlockingInlineOverlayOpen() => false;

    internal bool IsHoldingDesktopPinnedInputOrPopupFocus() =>
        _hasDeferredDesktopPinnedRestoreForTextInput &&
        ShouldDeferDesktopPinnedRestoreForFocusedTextInput();

    private bool ShouldDeferDesktopPinnedRestoreForFocusedTextInput()
    {
        if (HWnd == IntPtr.Zero || RootElement?.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        IntPtr fg = Win32Helper.GetForegroundWindow();
        bool ownsOrSharesTransientForeground =
            fg == HWnd ||
            TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(fg) ||
            TransientInputFocusGuard.IsCurrentProcessPopupBridge(fg);
        if (!ownsOrSharesTransientForeground)
        {
            return false;
        }

        if (TransientInputFocusGuard.HasOpenPopupsInXamlRoot(xamlRoot) ||
            HasBlockingInlineOverlayOpen())
        {
            return true;
        }

        DependencyObject? focused;
        try
        {
            focused = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
        }
        catch
        {
            return false;
        }

        return focused is not null && IsKeyboardInputTarget(focused);
    }

    private void RootElement_LostFocusForDesktopPinnedLayer(
        object sender,
        RoutedEventArgs args)
    {
        if (!WidgetLayerService.UsesDesktopPinnedMode() ||
            !_hasDeferredDesktopPinnedRestoreForTextInput)
        {
            return;
        }

        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (!IsCurrentWindowInteraction(generation))
            {
                return;
            }

            if (!_hasDeferredDesktopPinnedRestoreForTextInput ||
                !Win32Helper.IsWindowInCurrentProcess(HWnd) ||
                !WidgetLayerService.UsesDesktopPinnedMode() ||
                (IsDragging && HasMovedTitleBarDrag))
            {
                return;
            }

            if (ShouldDeferDesktopPinnedRestoreForFocusedTextInput())
            {
                return;
            }

            _hasDeferredDesktopPinnedRestoreForTextInput = false;
            RestoreDesktopPinnedBottomState("text-input-lost-focus");
        });
    }

    private void ActivateDesktopPinnedWindow(string reason)
    {
        long generation = WindowInteractionGeneration;
        if (!CanProcessWindowInput || _desktopPinnedInputActivationInProgress)
        {
            return;
        }

        bool isKeyboardReason =
            _activeDesktopPinnedRequestIsKeyboard ||
            IsDesktopPinnedKeyboardActivationReason(reason);
        bool deferRestoreForTextInput =
            _activeDesktopPinnedRequestExpectTextInput ||
            IsDesktopPinnedKeyboardActivationReason(reason);
        DesktopPinnedActivationIntent intent =
            DesktopPinnedActivationPolicy.ResolveIntent(isKeyboardReason, deferRestoreForTextInput);
        InteractionBreadcrumbRecorder.Record(
            "dp-activate",
            $"{reason}:kb={isKeyboardReason}:text={deferRestoreForTextInput}");
        _desktopPinnedInputActivationInProgress = true;
        try
        {
            IntPtr foreground = Win32Helper.GetForegroundWindow();
            if (foreground != HWnd)
            {
                // 454: after "show desktop" the shell owns the foreground, and
                // activating this DefView-owned HWND promotes the whole owner
                // band — the hand-off that can drag a minimized borderless
                // fullscreen application back to the front. A passive pointer
                // click does not need that promotion, whereas keyboard-command
                // surfaces and text-input activations still take the full path.
                bool pointerOriginOnDesktopForeground =
                    DesktopPinnedActivationPolicy.ShouldSkipActivationForDesktopForeground(
                        intent,
                        reason,
                        IsDesktopShellRootWindow(foreground));
                if (!pointerOriginOnDesktopForeground)
                {
                    if (isKeyboardReason)
                    {
                        WidgetLayerService.PrepareForDesktopPinnedKeyboardInput(HWnd);
                        _ = Win32Helper.AllowSetForegroundWindow((uint)Environment.ProcessId);
                    }

                    // Activation is retained for keyboard-oriented controls, but
                    // the HWND is returned to the desktop bottom before this input
                    // dispatch completes, so activation never creates a layer lease.
                    WidgetLayerService.RecordWidgetMouseActivate();
                    base.Activate();
                    if (!IsCurrentWindowInteraction(generation))
                    {
                        return;
                    }

                    bool fgSucceeded = Win32Helper.GetForegroundWindow() == HWnd;
                    if (!fgSucceeded)
                    {
                        _ = DeskBox.Services.UIAccessRelayService.TryTransferForegroundIfHigherIntegrity(HWnd);
                        fgSucceeded = Win32Helper.GetForegroundWindow() == HWnd || Win32Helper.SetForegroundWindow(HWnd);
                    }
                    if (isKeyboardReason)
                    {
                        TransientInputFocusGuard.SetActiveAndFocusIsland(HWnd);
                        IntPtr fgAfter = Win32Helper.GetForegroundWindow();
                        if (!fgSucceeded && fgAfter != HWnd)
                        {
                            InteractionBreadcrumbRecorder.Record(
                                "dp-fg-fail",
                                $"{reason}:before=0x{foreground.ToInt64():X}:after=0x{fgAfter.ToInt64():X}");
                            App.Log(
                                $"[ZOrder] {LogPrefix} SetForegroundWindow declined reason={reason} " +
                                $"fgBefore=0x{foreground.ToInt64():X} fgAfter=0x{fgAfter.ToInt64():X} " +
                                $"exStyle=0x{Win32Helper.GetWindowLong(HWnd, Win32Helper.GWL_EXSTYLE):X} " +
                                $"packaged={AppDistributionService.Current.IsPackaged} hwnd=0x{HWnd.ToInt64():X}");
                        }
                    }
                }
            }
            else if (isKeyboardReason &&
                     (deferRestoreForTextInput ||
                      !TransientInputFocusGuard.IsFocusInsideContentIsland(HWnd) ||
                      !WidgetLayerService.IsWindowNoActivate(HWnd)))
            {
                WidgetLayerService.PrepareForDesktopPinnedKeyboardInput(HWnd);
                TransientInputFocusGuard.FocusContentIsland(HWnd);
            }

            if (!IsCurrentWindowInteraction(generation))
            {
                return;
            }

            if (deferRestoreForTextInput || ShouldDeferDesktopPinnedRestoreForFocusedTextInput())
            {
                _hasDeferredDesktopPinnedRestoreForTextInput = true;
            }
            else
            {
                _hasDeferredDesktopPinnedRestoreForTextInput = false;
                RestoreDesktopPinnedBottomState(reason);
            }

            // The deliberate activation promoted the whole DefView owner band;
            // drop the siblings back under covering applications in this same
            // cycle so only the interacting window stays up (#574).
            App.Current.WidgetManager?.RebedPinnedSiblingsAfterActivation(
                HWnd,
                $"{reason}-siblings");
        }
        finally
        {
            _desktopPinnedInputActivationInProgress = false;
        }
    }

    private static bool IsDesktopShellRootWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }

        return DesktopBlankHitTest.IsVerifiedDesktopShellWindow(
            windowHandle,
            allowDefView: true);
    }

    private void WidgetWindowBase_ActivatedForDesktopPinnedLayer(
        object sender,
        WindowActivatedEventArgs args)
    {
        if (!CanProcessWindowInput || !WidgetLayerService.UsesDesktopPinnedMode())
        {
            return;
        }

        // Capture the in-flight flag at event time: when the deliberate
        // activation path raises this event synchronously the flag is true,
        // and that path's own restore/rebed already covers this activation.
        bool deliberateActivationInFlight = _desktopPinnedInputActivationInProgress;
        WindowActivationState state = args.WindowActivationState;
        // The bottom restore and the sibling re-bed must land in the same
        // dispatcher turn (#574: the group must never linger above covering
        // applications between the two), so they defer together as one unit.
        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (!IsCurrentWindowInteraction(generation))
            {
                return;
            }

            // IsDragging alone must NOT gate this unit: it is set
            // synchronously inside the same press dispatch (BeginWindowDragCore
            // runs right after the enqueue), so a bare check would kill every
            // deferred unit raised by this click. Gate on real movement
            // instead — owner surgery while the window is actually moving is
            // the hazard, not the press-and-hold.
            if (!Win32Helper.IsWindowInCurrentProcess(HWnd) ||
                deliberateActivationInFlight ||
                (IsDragging && HasMovedTitleBarDrag))
            {
                return;
            }

            bool isActivating = state is WindowActivationState.CodeActivated or WindowActivationState.PointerActivated;
            if (ShouldDeferDesktopPinnedRestoreOnActivation(
                    isActivating,
                    _hasDeferredDesktopPinnedRestoreForTextInput,
                    Environment.TickCount64 - _lastDesktopPinnedKeyboardRequestTick,
                    ShouldDeferDesktopPinnedRestoreForFocusedTextInput()))
            {
                _hasDeferredDesktopPinnedRestoreForTextInput = true;
            }
            else
            {
                _hasDeferredDesktopPinnedRestoreForTextInput = false;
                RestoreDesktopPinnedBottomState($"window-{state}");
            }
            // A native activation also promoted the whole owner band; re-bed
            // the siblings in this same landing turn so the group never
            // lingers above covering applications (#574).
            if (state == WindowActivationState.CodeActivated)
            {
                App.Current.WidgetManager?.RebedPinnedSiblingsAfterActivation(
                    HWnd,
                    "window-CodeActivated-siblings");
            }
        });
    }

    /// <summary>
    /// Defers the whole activation unit (busy flag, activation transaction,
    /// bedding restore, sibling re-bed) off the current callback frame —
    /// input-callback stacks must not run window surgery (drag-freeze
    /// family). The foreground snapshot guard drops the unit if focus moved
    /// to any other window between the callback and the landing turn: a late
    /// activation must never steal a foreground the user has since given
    /// away, and the in-method foreground check cannot see that on its own.
    /// </summary>
    private void DeferDesktopPinnedActivation(string reason)
    {
        bool isKeyboard =
            _pendingExplicitKeyboardInput ||
            IsDesktopPinnedKeyboardActivationReason(reason);
        bool expectTextInput =
            _pendingExplicitExpectTextInput ||
            IsDesktopPinnedKeyboardActivationReason(reason);
        _pendingExplicitKeyboardInput = false;
        _pendingExplicitExpectTextInput = false;

        if (isKeyboard)
        {
            _desktopPinnedActivationSequence++;
            _lastDesktopPinnedKeyboardRequestTick = Environment.TickCount64;
        }

        IntPtr foregroundAtEnqueue = Win32Helper.GetForegroundWindow();
        if (_desktopPinnedActivationQueued)
        {
            if (isKeyboard || !_desktopPinnedQueuedIsKeyboard)
            {
                _desktopPinnedQueuedReason = reason;
                _desktopPinnedQueuedForegroundAtEnqueue = foregroundAtEnqueue;
            }

            _desktopPinnedQueuedIsKeyboard |= isKeyboard;
            _desktopPinnedQueuedExpectTextInput |= expectTextInput;
            return;
        }

        _desktopPinnedActivationQueued = true;
        _desktopPinnedQueuedReason = reason;
        _desktopPinnedQueuedIsKeyboard = isKeyboard;
        _desktopPinnedQueuedExpectTextInput = expectTextInput;
        _desktopPinnedQueuedForegroundAtEnqueue = foregroundAtEnqueue;

        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (generation != WindowInteractionGeneration)
            {
                return;
            }

            string queuedReason = _desktopPinnedQueuedReason;
            bool queuedIsKeyboard = _desktopPinnedQueuedIsKeyboard;
            bool queuedExpectTextInput = _desktopPinnedQueuedExpectTextInput;
            IntPtr queuedForegroundAtEnqueue = _desktopPinnedQueuedForegroundAtEnqueue;

            _desktopPinnedActivationQueued = false;
            _desktopPinnedQueuedReason = string.Empty;
            _desktopPinnedQueuedIsKeyboard = false;
            _desktopPinnedQueuedExpectTextInput = false;
            _desktopPinnedQueuedForegroundAtEnqueue = IntPtr.Zero;

            if (!CanProcessWindowInput || !Win32Helper.IsWindowInCurrentProcess(HWnd) ||
                (IsDragging && HasMovedTitleBarDrag))
            {
                return;
            }

            IntPtr foregroundNow = Win32Helper.GetForegroundWindow();
            DesktopPinnedActivationIntent intent = DesktopPinnedActivationPolicy.ResolveIntent(
                queuedIsKeyboard,
                queuedExpectTextInput);
            if (foregroundNow != HWnd &&
                foregroundNow != queuedForegroundAtEnqueue &&
                !DesktopPinnedActivationPolicy.ShouldProceedWhenForegroundChangedBeforeLanding(
                    intent,
                    foregroundNowIsTarget: false,
                    foregroundNowIsDeskBoxOtherTopLevel: IsOtherDeskBoxTopLevelWindow(HWnd, foregroundNow),
                    foregroundNowIsDesktopShellOrNone: foregroundNow == IntPtr.Zero || IsDesktopShellRootWindow(foregroundNow),
                    transientMenuOrImeHandoffAllowed: CanProceedAfterTransientMenuForegroundChange(
                        HWnd,
                        queuedReason,
                        queuedIsKeyboard,
                        queuedForegroundAtEnqueue,
                        foregroundNow)))
            {
                InteractionBreadcrumbRecorder.Record("dp-drop-fg-moved", queuedReason);
                App.LogVerbose(
                    $"[ZOrder] {LogPrefix} deferred activation dropped " +
                    $"reason={queuedReason} foreground moved on " +
                    $"hwnd=0x{HWnd.ToInt64():X}");
                return;
            }

            reason = queuedReason;
            _activeDesktopPinnedRequestIsKeyboard = queuedIsKeyboard;
            _activeDesktopPinnedRequestExpectTextInput = queuedExpectTextInput;
            try
            {
                ActivateDesktopPinnedWindow(reason);
            }
            finally
            {
                _activeDesktopPinnedRequestIsKeyboard = false;
                _activeDesktopPinnedRequestExpectTextInput = false;
            }
        });
    }

    /// <summary>Defers the bedding repair off the current callback frame with
    /// window-liveness and drag guards; the decision that led here stays
    /// synchronous. The drag guard matters because WM_MOUSEACTIVATE arrives
    /// synchronously inside the same WM_LBUTTONDOWN dispatch that starts a
    /// title-bar drag — the deferred unit can otherwise land mid-drag and
    /// re-parent a window the user is moving.</summary>
    private void DeferDesktopPinnedRestore(string reason)
    {
        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (!IsCurrentWindowInteraction(generation))
            {
                return;
            }

            // Drag guard gates on real movement (see the Activated handler):
            // WM_MOUSEACTIVATE arrives inside the same WM_LBUTTONDOWN
            // dispatch that starts a title-bar drag, and IsDragging is true
            // before this unit can land.
            if (Win32Helper.IsWindowInCurrentProcess(HWnd) &&
                !(IsDragging && HasMovedTitleBarDrag))
            {
                RestoreDesktopPinnedBottomState(reason);
            }
        });
    }

    private void RestoreDesktopPinnedBottomState(string reason)
    {
        if (!WidgetTemporaryRaiseLeasePolicy.CanRestoreDesktopLayer(
                Visible,
                IsHideAnimationRunning,
                IsClosing))
        {
            CancelPendingDesktopLayerRestore();
            App.LogVerbose(
                $"[ZOrder] {LogPrefix} fixed-layer bottom reassert skipped " +
                $"reason={reason} visible={Visible} " +
                $"hideRunning={IsHideAnimationRunning} closing={IsClosing} " +
                $"hwnd=0x{HWnd.ToInt64():X}");
            return;
        }

        if (_expandedWidgetLayerLeaseGeneration != 0)
        {
            // The expanded capsule owns the top of the desktop band until its
            // collapse re-beds the window; a bottom reassert here would bury
            // it beneath sibling widgets mid-use. In DesktopPinned mode,
            // re-apply WS_EX_NOACTIVATE while keeping acquired keyboard focus
            // and re-anchor below any covering foreign window if needed.
            if (WidgetLayerService.UsesDesktopPinnedMode())
            {
                WidgetLayerService.ApplyDesktopPinnedRestingActivationStyle(HWnd);
                if (WidgetLayerService.FindForeignWindowBelow(HWnd) != IntPtr.Zero)
                {
                    _ = WidgetLayerService.TryBringAbovePeerWidgetsAtDesktopLayer(HWnd);
                }
            }

            return;
        }

        // This path only repairs owner/Z-order state for an already visible
        // widget. Never let that repair carry SWP_SHOWWINDOW: Explorer can
        // deliver activation changes while a desktop drag is in progress, and
        // a hidden desktop-owned widget must stay hidden.
        WidgetLayerService.MoveToDesktopBottom(HWnd, showWindow: false);
        IsAtDesktopLayer = true;
        IsRaisedFromManager = false;
        KeepRaisedUntilDeactivate = false;
        RestoreDesktopLayerWhenIdle = false;
        TopMostSafetyTimer?.Stop();
        InteractionBreadcrumbRecorder.Record("dp-restore", reason);
        App.LogVerbose(
            $"[ZOrder] {LogPrefix} fixed-layer bottom reasserted reason={reason} " +
            $"hwnd=0x{HWnd.ToInt64():X}");
    }

    private const uint WmSysCommand = 0x0112;
    private const long ScMinimizeMask = 0xFFF0;
    private const long ScMinimize = 0xF020;

    private IntPtr DesktopPinnedActivationSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr referenceData)
    {
        WidgetManager? manager = message is WmSysCommand or Win32Helper.WM_WINDOWPOSCHANGING
            ? App.Current?.WidgetManager : null;
        if (message == WmSysCommand &&
            (unchecked((long)wParam.ToUInt64()) & ScMinimizeMask) == ScMinimize &&
            RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(SettingsService.Settings.WidgetShell))
        {
            manager?.QueueShowDesktopLayerObservation();
            return IntPtr.Zero;
        }

        if (message == Win32Helper.WM_MOUSEACTIVATE &&
            (IsTrayHideInputSuppressed || IsHideAnimationRunning))
        {
            return new IntPtr(Win32Helper.MA_NOACTIVATEANDEAT);
        }

        if (message == Win32Helper.WM_MOUSEACTIVATE &&
            WidgetLayerService.ShouldSuppressPointerActivation(hWnd))
        {
            // MA_NOACTIVATE keeps the existing foreground application active
            // but still lets the widget receive the mouse message. The stamp
            // lets the XAML routed handler recognize this same click and skip
            // its own duplicate reassert; the stamp must be written in this
            // frame because the routed event is dispatched right after the
            // native message. The bedding surgery itself (owner rewrite +
            // HWND_BOTTOM) is window work and runs one dispatcher turn later,
            // off the win32k callback frame (drag-freeze family).
            _desktopPinnedNativeSuppressionTimestamp = DateTime.UtcNow.Ticks;
            long suppressSeq = _desktopPinnedActivationSequence;
            long generation = WindowInteractionGeneration;
            UiDispatch.PostAfterCallback(() =>
            {
                if (!IsCurrentWindowInteraction(generation))
                {
                    return;
                }

                NativeTrayIconHost.DismissActiveMenuIfOpen();
                TrayContextMenuWindow.DismissActiveIfOpen();
                if (DesktopPinnedActivationPolicy.ShouldRunDeferredNativeSuppressionRestore(
                        windowAlive: Win32Helper.IsWindowInCurrentProcess(hWnd),
                        isMovedTitleBarDrag: IsDragging && HasMovedTitleBarDrag,
                        activationQueued: _desktopPinnedActivationQueued,
                        activationInProgress: _desktopPinnedInputActivationInProgress,
                        sequenceAtSuppress: suppressSeq,
                        currentSequence: _desktopPinnedActivationSequence,
                        elapsedSinceKeyboardRequestMs: Environment.TickCount64 - _lastDesktopPinnedKeyboardRequestTick,
                        shouldDeferRestoreForFocusedTextInput: ShouldDeferDesktopPinnedRestoreForFocusedTextInput()))
                {
                    _hasDeferredDesktopPinnedRestoreForTextInput = false;
                    RestoreDesktopPinnedBottomState("native-pointer-suppressed");
                }
            });
            return new IntPtr(Win32Helper.MA_NOACTIVATE);
        }

        if (message == Win32Helper.WM_MOUSEACTIVATE)
        {
            _lastDirectMouseActivateTick = Environment.TickCount64;
            WidgetLayerService.RecordWidgetMouseActivate();
            if (WidgetLayerService.ShouldPreserveQuickRevealActivatingClick())
            {
                // Quick Reveal activates only the highest widget. Explicitly keep
                // the activating mouse message for every other revealed HWND so a
                // stack, button, or item responds to the first click.
                return new IntPtr(Win32Helper.MA_ACTIVATE);
            }
        }

        if (message == Win32Helper.WM_WINDOWPOSCHANGING &&
            Win32Helper.TryReadWindowPos(lParam, out Win32Helper.WINDOWPOS windowPos))
        {
            // Explorer is still committing the order. Never rewrite ownership
            // or place individual siblings from inside this callback.
            if (!Win32Helper.IsAuthorizedZOrderChangeInProgress &&
                ((windowPos.flags & Win32Helper.SWP_NOZORDER) == 0 ||
                 (windowPos.flags & (Win32Helper.SWP_SHOWWINDOW | Win32Helper.SWP_HIDEWINDOW)) != 0) &&
                RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(SettingsService.Settings.WidgetShell))
            {
                manager?.QueueShowDesktopLayerObservation();
            }

            if (WidgetLayerService.ShouldSuppressUnsolicitedZOrderChange(
                    hWnd,
                    windowPos.hwndInsertAfter,
                    windowPos.flags,
                    IsAtDesktopLayer,
                    _expandedWidgetLayerLeaseGeneration != 0,
                    IsDragging || IsResizing || IsBoundsTransitionActive,
                    manager?.WidgetsRaisedFromTray == true,
                    _lastDirectMouseActivateTick,
                    out bool mayBeDynamicDesktopClick))
            {
                Win32Helper.SuppressWindowPosZOrder(lParam, windowPos);
                if (mayBeDynamicDesktopClick && Win32Helper.GetCursorPos(out Win32Helper.POINT clickPt))
                {
                    manager?.NotifyPotentialDynamicDesktopClick(clickPt);
                }
            }
        }

        return Win32Helper.DefSubclassProc(hWnd, CreateObservedCompactSubclassMessage(hWnd, message), wParam, lParam);
    }

    // ── Bounds management ──────────────────────────────────────

    public void BeginDisplayTopologyTransition(long generation)
    {
        _displayTopologyTransitionGeneration = generation;
        _isDisplayTopologyTransitionActive = true;
    }

    public void EndDisplayTopologyTransition(long generation)
    {
        if (_displayTopologyTransitionGeneration != generation)
        {
            return;
        }

        _isDisplayTopologyTransitionActive = false;
    }

    protected bool CanPersistBoundsChange(bool requested) =>
        requested && !_isDisplayTopologyTransitionActive;

    private void AttachXamlRootScaleWatcher()
    {
        XamlRoot? xamlRoot = RootElement.XamlRoot;
        if (xamlRoot is null || ReferenceEquals(_observedXamlRoot, xamlRoot))
        {
            return;
        }

        DetachXamlRootScaleWatcher();
        _observedXamlRoot = xamlRoot;
        _observedRasterizationScale = xamlRoot.RasterizationScale;
        xamlRoot.Changed += ObservedXamlRoot_Changed;
    }

    private void DetachXamlRootScaleWatcher()
    {
        if (_observedXamlRoot is not null)
        {
            _observedXamlRoot.Changed -= ObservedXamlRoot_Changed;
            _observedXamlRoot = null;
        }

        _observedRasterizationScale = 0;
    }

    private void ObservedXamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double scale = sender.RasterizationScale;
        if (!double.IsFinite(scale) || scale <= 0 ||
            Math.Abs(scale - _observedRasterizationScale) < 0.001)
        {
            return;
        }

        double previous = _observedRasterizationScale;
        _observedRasterizationScale = scale;
        App.LogVerbose(
            $"[DisplayTopology] {LogPrefix} XamlRoot scale {previous:F3}->{scale:F3}");
        App.Current?.RequestDisplayTopologyRestore("xaml-root-scale");
    }

    protected void ApplyWindowBounds(int x, int y, int width, int height, bool persist, bool updateConfig = true)
    {
        if (_isDisplayTopologyTransitionActive)
        {
            persist = false;
            updateConfig = false;
        }

        if (!IsDragging &&
            !IsCompactBoundsStateActive &&
            !IsCompactTransitionActive)
        {
            SizeInt32 minSize = IsResizing && _interactiveResizeMinimumSize.Width > 0
                ? _interactiveResizeMinimumSize
                : GetPhysicalMinimumWindowSize(x, y, width, height);
            minSize = ApplyExpandedCapsuleFloor(minSize);
            width = Math.Max(minSize.Width, width);
            height = Math.Max(minSize.Height, height);
        }

        IsApplyingBounds = true;
        try
        {
            var bounds = new RectInt32(x, y, width, height);
            bool pureDragTranslationOnWin11 =
                IsDragging &&
                !IsResizing &&
                WindowsCompatibilityService.IsWindows11OrLater &&
                Win32Helper.GetWindowRect(HWnd, out Win32Helper.RECT currentRect) &&
                currentRect.Right - currentRect.Left == bounds.Width &&
                currentRect.Bottom - currentRect.Top == bounds.Height &&
                Math.Abs(
                    Win32Helper.GetDpiScaleForWindow(HWnd, Content?.XamlRoot) -
                    Win32Helper.GetDpiScaleForPoint(
                        bounds.X + (bounds.Width / 2),
                        bounds.Y + (bounds.Height / 2))) < 0.01;
            if (IsCompactBoundsStateActive ||
                !WindowsCompatibilityService.IsWindows11OrLater ||
                pureDragTranslationOnWin11)
            {
                uint flags = Win32Helper.SWP_NOZORDER | Win32Helper.SWP_NOACTIVATE;
                if (pureDragTranslationOnWin11)
                {
                    flags |= Win32Helper.SWP_NOSIZE;
                }
                else if (IsResizing && !WindowsCompatibilityService.IsWindows11OrLater)
                {
                    flags |= Win32Helper.SWP_NOCOPYBITS | Win32Helper.SWP_DEFERERASE;
                }

                bool moved = Win32Helper.SetWindowPos(
                    HWnd,
                    IntPtr.Zero,
                    bounds.X,
                    bounds.Y,
                    bounds.Width,
                    bounds.Height,
                    flags);
                if (!moved)
                {
                    AppWindow.MoveAndResize(bounds);
                }
            }
            else
            {
                AppWindow.MoveAndResize(bounds);
            }
        }
        finally
        {
            IsApplyingBounds = false;
        }

        if (persist)
        {
            CapturePositionAnchor(x, y, width, height);
            UpdateConfigBoundsFromPhysical(x, y, width, height, persist: true);
            return;
        }

        if (updateConfig)
        {
            // Restore paths may only refresh the physical X/Y cache (spec
            // 5.2): width/height are placement intent and must survive
            // topology repositioning untouched, so the write is physical-
            // position-only here.
            UpdateConfigPhysicalPositionOnly(x - Math.Min(0, _stackHost.Extension), y);
        }
    }

    private void UpdateConfigPhysicalPositionOnly(int x, int y)
    {
        Config.X = x;
        Config.Y = y;
    }

    protected virtual SizeInt32 GetPhysicalMinimumWindowSize(int x, int y, int width, int height)
    {
        return WidgetPositioningService.GetPhysicalMinimumSizeForBounds(
            new RectInt32(x, y, Math.Max(1, width), Math.Max(1, height)));
    }

    protected void CapturePositionAnchor(
        int x,
        int y,
        int width,
        int height,
        bool preserveCurrentEdge = false)
    {
        var bounds = CollapseHostBoundsToContent(
            new RectInt32(x, y, width, height));
        if (IsCompactBoundsStateActive)
        {
            CaptureCompactPlacement(new RectInt32(x, y, width, height), persist: false);
            return;
        }

        // Use the window center point to determine the owning display.
        // This prevents incorrect anchor capture when the window straddles
        // two monitors during a cross-screen drag.
        var center = new PointInt32(
            bounds.X + Math.Max(1, bounds.Width) / 2,
            bounds.Y + Math.Max(1, bounds.Height) / 2);
        var workArea = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
        Config.BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion;
        if (preserveCurrentEdge)
        {
            WidgetPositioningService.CaptureAnchorPreservingCurrentEdge(
                Config,
                bounds,
                workArea);
        }
        else
        {
            WidgetPositioningService.CaptureAnchor(Config, bounds, workArea);
        }
    }

    /// <summary>
    /// Unified user-placement commit (spec 5.4): captures the placement with
    /// max-intersection display ownership, updates the surface's home display
    /// ("放哪属于哪"), and marks the profile entry authoritative. Expanded
    /// state captures the main anchor; compact state keeps the capsule
    /// capture and only commits home/entry.
    /// </summary>
    protected void CommitUserPlacementFromWindow(WidgetPlacementSource source) =>
        CommitPlacementToManager(GetActualWindowBounds(), source, forceExpanded: false);

    protected void TryCommitManualExpandPlacement(
        bool collapsed,
        bool persistManualState,
        bool restoresPersistedExpandedPlacement,
        RectInt32 expandedHostBounds)
    {
        if (!WidgetCompactTransitionPolicy.ShouldCommitExpandedPlacementOnManualExpand(
                collapsed,
                persistManualState,
                restoresPersistedExpandedPlacement,
                Config.CompactPlacement is not null,
                EffectiveCollapseBehavior,
                SettingsService.Settings.WidgetShell.WidgetCapsuleArrangementMode,
                _compactArrangementSizeOverride is not null))
        {
            return;
        }

        CommitPlacementToManager(expandedHostBounds, WidgetPlacementSource.Drag, forceExpanded: true);
    }

    private bool TrySettleGesture(WidgetManager manager, bool compact, ref RectInt32 actual)
    {
        var minimum = compact ? new SizeInt32(actual.Width,actual.Height) :
            GetPhysicalMinimumWindowSize(actual.X,actual.Y,actual.Width,actual.Height);
        if (manager.ResolveGesture(Config, actual, compact, Config.IsSizeLocked, minimum, out var target))
        {
            if (BoundsEqual(target,actual)) return true;
            MoveWindowWithoutPersisting(target);
            actual = GetActualWindowBounds();
            if (BoundsEqual(target,actual))
            {
                if (compact) _stableCompactBounds = actual;
                return true;
            }
        }
        // Never turn a rejected or failed move into the new reference.
        var previous = GetTitleBarDragOriginBounds();
        if (previous.Width > 0 && previous.Height > 0)
        {
            MoveWindowWithoutPersisting(previous);
            if (compact) _stableCompactBounds = previous;
        }
        return false;
    }

    private void CommitPlacementToManager(
        RectInt32 actual,
        WidgetPlacementSource source,
        bool forceExpanded)
    {
        var app = App.Current;
        WidgetManager? manager = app?.WidgetManager;
        if (manager is null)
        {
            return;
        }

        var initial = actual;
        if (!forceExpanded && source == WidgetPlacementSource.Drag &&
            !TrySettleGesture(manager, IsCompactBoundsStateActive, ref actual)) return;
        if (!forceExpanded && IsCompactBoundsStateActive)
        {
            CaptureCompactPlacement(actual, persist: false);
            manager.CommitUserPlacement(Config, actual, actual, source, captureIntent: false);
            return;
        }

        manager.CommitUserPlacement(
            Config,
            CollapseHostBoundsToContent(actual),
            actual,
            source,
            snapEdges: source == WidgetPlacementSource.Drag ? app?.ResizeGuideOverlay.LastSpacingEdges : null,
            plannedSize: initial.Width != actual.Width || initial.Height != actual.Height);
    }

    // ── Display change restoration ─────────────────────────────

    protected bool TryRestoreBoundsForCurrentTopology(bool allowHidden, bool updateConfig = true)
    {
        if (IsClosing || IsHideAnimationRunning)
        {
            return true;
        }

        if (!allowHidden && !Visible)
        {
            return true;
        }

        if (IsDragging || IsResizing || TrayAnimation.IsPositionTransitionActive)
        {
            return false;
        }

        var bounds = ResolveWidgetBoundsForCurrentState(out bool placementFellBack);
        RectInt32 actual = GetActualWindowBounds();
        if (!updateConfig)
            DisplayLayoutTrace.Write($"stage=resolve widget={DisplayLayoutTrace.Id(Config.Id)} kind={Config.WidgetKind} compact={IsCompactBoundsStateActive} fallback={placementFellBack} requestedPx={DisplayLayoutTrace.Rect(bounds)} beforePx={DisplayLayoutTrace.Rect(actual)}");
        if (actual.X == bounds.X &&
            actual.Y == bounds.Y &&
            actual.Width == bounds.Width &&
            actual.Height == bounds.Height)
        {
            return true;
        }

        // A fallback resolve (shelter geometry from EnsureVisible) parks the
        // window somewhere visible but is NOT user intent — feeding it into
        // the config's physical cache would let the fallback masquerade as
        // a placement and win later arbitrations (2026-10-20 lineage).
        ApplyWindowBounds(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            persist: false,
            updateConfig: updateConfig && !placementFellBack);
        if (!updateConfig && SettingsService.Settings.WidgetLayout.AdaptiveDisplayLayout &&
            !IsClosing && !IsCompactBoundsStateActive && !IsBoundsTransitionActive)
        {
            var applied = GetActualWindowBounds();
            // DPI messages may still be settling. Let the coordinator retry,
            // never promote this transient window geometry to a manual edit.
            return Math.Abs((long)applied.X - bounds.X) <= 1 &&
                Math.Abs((long)applied.Y - bounds.Y) <= 1 &&
                Math.Abs((long)applied.Width - bounds.Width) <= 1 &&
                Math.Abs((long)applied.Height - bounds.Height) <= 1;
        }
        return true;
    }

    protected void RestoreBoundsAfterDisplayChange()
    {
        App.Current?.RequestDisplayTopologyRestore("widget-window-message");
    }

    public void RestoreBoundsForCurrentTopology()
    {
        // A programmatic re-resolve must not trust the memoized capsule
        // placement: screen-binding changes resolve a different monitor, and
        // the stale stable-bounds memo would silently pin the collapsed
        // capsule to its old screen (the pin-all batch missed collapsed
        // widgets through exactly this path).
        InvalidateStableCompactBounds();
        _ = TryRestoreBoundsForCurrentTopology(allowHidden: true);
    }

    public bool TryRestoreBoundsForDisplayTopology()
    {
        InvalidateStableCompactBounds();
        if (SettingsService.Settings.WidgetShell.WidgetCapsuleArrangementMode != SettingsService.WidgetCapsuleArrangementBar)
            _compactArrangementSizeOverride = null;
        bool restored = TryRestoreBoundsForCurrentTopology(
            allowHidden: true,
            updateConfig: false);
        return restored;
    }

    // ── AppWindow change handling ──────────────────────────────

    /// <summary>
    /// True while any bounds write or position transition is still in flight.
    /// Z-order normalization uses this to avoid sorting on transient bounds
    /// that would produce a second, different order once the window settles.
    /// </summary>
    public bool IsBoundsTransitionActive =>
        IsApplyingBounds ||
        TrayAnimation.IsApplyingBounds ||
        TrayAnimation.IsPositionTransitionActive;

    protected void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if ((args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange) &&
            !IsDragging && !IsResizing && !IsCompactTransitionActive && !IsClosing)
        {
            _stackManager?.NotifyStackPlacementChanged();
        }

        if (args.DidVisibilityChange)
        {
            if (!SuppressAppWindowCompactVisibilityNotification)
            {
                NotifyCompactHostVisibilityChanged(sender.IsVisible);
            }
            App.Current?.WidgetManager?
                .ReconcileBackgroundMemoryCleanupForWidgetVisibility(
                    sender.IsVisible
                        ? "native-window-shown"
                        : "native-window-hidden",
                    observedNativeVisibility: sender.IsVisible);
        }

        // Panorama backgrounds sample the slice under the window, so they
        // must follow drags and resizes in real time — this runs before the
        // drag/resize config guards below on purpose.
        if ((args.DidPositionChange || args.DidSizeChange) &&
            !_isCollapseAnimationRendering &&
            !TrayAnimation.IsPositionTransitionActive &&
            !IsHideAnimationRunning)
        {
            UpdateCustomPanoramaViewport();
        }
        else if ((args.DidPositionChange || args.DidSizeChange) &&
                 _glassPane is { IsActive: true } && !_isCollapseAnimationRendering && !IsClosing)
        {
            // The HWND moves during a tray slide. Share the pending scene draw
            // with frame arrivals, without refreshing the rest of the backdrop.
            if (args.DidSizeChange) UpdateLiquidGlassBounds();
            else _glassPane.MoveTo(sender.Position);
        }

        if (IsApplyingBounds ||
            TrayAnimation.IsApplyingBounds ||
            _deferTitleBarDragConfigUpdates ||
            _deferInteractiveResizeConfigUpdates ||
            (!IsDragging && !IsResizing))
        {
            return;
        }

        if (args.DidPositionChange || args.DidSizeChange)
        {
            var pos = AppWindow.Position;
            var size = AppWindow.Size;
            UpdateConfigBoundsFromPhysical(pos.X, pos.Y, size.Width, size.Height, persist: false);
        }
    }

    // ── Window corner & DWM border ─────────────────────────────

    protected void ApplyWindowCornerPreference()
    {
        if (HWnd == IntPtr.Zero)
        {
            return;
        }

        // Keep the effective corner policy resolved here for parity contracts;
        // visual rounding is rendered by XAML/SystemBackdropElement so the outer
        // HWND always disables DWM rounding and DWM frame shadow.
        _ = WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
            SettingsService.Settings.WidgetCornerPreference);
        int cornerPreference = Win32Helper.DWMWCP_DONOTROUND;

        Win32Helper.DisableWindowFrameShadow(HWnd);
        if (_lastCornerPreferenceHwnd == HWnd &&
            _lastAppliedWindowCornerPreference == cornerPreference)
        {
            return;
        }

        if (Win32Helper.TrySetDwmWindowAttribute(HWnd, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference) == 0)
        {
            _lastCornerPreferenceHwnd = HWnd;
            _lastAppliedWindowCornerPreference = cornerPreference;
        }
    }

    protected void ApplyDwmBorderStyle(bool isDark)
    {
        // Always set DWM border to transparent — the visual border is drawn by XAML
        // BackgroundPlate.BorderBrush which correctly follows the XAML CornerRadius.
        int borderNone = unchecked((int)0xFFFFFFFE);
        Win32Helper.SetWindowBorderColor(HWnd, borderNone);
    }

    protected double GetCornerRadiusFromPreference()
    {
        string effectivePreference = WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
            SettingsService.Settings.WidgetCornerPreference);
        return WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
            effectivePreference);
    }

    protected double GetCurrentSurfaceCornerRadius()
    {
        if (_isCollapseAnimationRendering)
        {
            return WidgetShellControl.BackgroundSurface.CornerRadius.TopLeft;
        }

        return IsWidgetCollapsedBoundsActive
            ? WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
                WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
                    SettingsService.Settings.WidgetCornerPreference))
            : GetCornerRadiusFromPreference();
    }

    private long _lastDesktopPinnedKeyboardRequestTick = -10_000;

    internal static void TryActivateOwnerForKeyboardInput(
        DependencyObject? element,
        string reason = "explicit-keyboard-input",
        bool expectTextInput = true)
    {
        if (element is FrameworkElement fe)
        {
            IntPtr ownerHwnd = WidgetEditorPopoverWindow.ResolveOwnerWindowHandle(fe);
            if (ownerHwnd != IntPtr.Zero &&
                App.Current?.WidgetManager?.FindWidgetWindowByHandle(ownerHwnd) is WidgetWindowBase widgetWindow)
            {
                widgetWindow.ActivateForKeyboardInput(reason, expectTextInput);
            }
        }
    }

    internal static void TryRequestOwnerDesktopPinnedRestoreIfIdle(
        DependencyObject? element,
        string reason)
    {
        if (element is FrameworkElement fe)
        {
            IntPtr ownerHwnd = WidgetEditorPopoverWindow.ResolveOwnerWindowHandle(fe);
            if (ownerHwnd != IntPtr.Zero &&
                App.Current?.WidgetManager?.FindWidgetWindowByHandle(ownerHwnd) is WidgetWindowBase widgetWindow)
            {
                widgetWindow.RequestDesktopPinnedRestoreIfIdle(reason);
            }
        }
    }

    internal void RequestDesktopPinnedRestoreIfIdle(string reason)
    {
        if (!WidgetLayerService.UsesDesktopPinnedMode() ||
            !_hasDeferredDesktopPinnedRestoreForTextInput)
        {
            return;
        }

        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (!IsCurrentWindowInteraction(generation))
            {
                return;
            }

            if (!_hasDeferredDesktopPinnedRestoreForTextInput ||
                !Win32Helper.IsWindowInCurrentProcess(HWnd) ||
                !WidgetLayerService.UsesDesktopPinnedMode() ||
                (IsDragging && HasMovedTitleBarDrag))
            {
                return;
            }

            if (ShouldDeferDesktopPinnedRestoreForFocusedTextInput())
            {
                return;
            }

            _hasDeferredDesktopPinnedRestoreForTextInput = false;
            RestoreDesktopPinnedBottomState(reason);
        });
    }

    internal static bool IsOwnerWindowKeyboardFocused(DependencyObject? element)
    {
        if (element is not FrameworkElement fe)
        {
            return true;
        }

        IntPtr ownerHwnd = WidgetEditorPopoverWindow.ResolveOwnerWindowHandle(fe);
        if (ownerHwnd == IntPtr.Zero || !Win32Helper.IsWindow(ownerHwnd))
        {
            return true;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        if (foreground == ownerHwnd ||
            TransientInputFocusGuard.IsCurrentProcessPopupBridge(foreground) ||
            TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(foreground))
        {
            return true;
        }

        return WidgetLayerService.IsWindowOrOwnedByWidget(foreground, ownerHwnd);
    }

    internal void ActivateForKeyboardInput(
        string reason = "explicit-keyboard-input",
        bool expectTextInput = true)
    {
        if (!CanProcessWindowInput || HWnd == IntPtr.Zero || !Win32Helper.IsWindow(HWnd))
        {
            return;
        }

        _lastDesktopPinnedKeyboardRequestTick = Environment.TickCount64;
        _ = Win32Helper.AllowSetForegroundWindow((uint)Environment.ProcessId);
        if (WidgetLayerService.UsesDesktopPinnedMode())
        {
            _desktopPinnedActivationSequence++;
            InteractionBreadcrumbRecorder.Record("dp-kb-req", $"{reason}:text={expectTextInput}");
            _pendingExplicitKeyboardInput = true;
            _pendingExplicitExpectTextInput = expectTextInput;
            DeferDesktopPinnedActivation(reason);
            return;
        }

        if (!IsAtDesktopLayer &&
            Win32Helper.GetForegroundWindow() == HWnd &&
            TransientInputFocusGuard.IsFocusInsideContentIsland(HWnd))
        {
            return;
        }

        InteractionBreadcrumbRecorder.Record("dyn-kb-req", $"{reason}:text={expectTextInput}");
        DeferDynamicKeyboardActivation(reason);
    }

    private void DeferDynamicKeyboardActivation(string reason)
    {
        IntPtr foregroundAtEnqueue = Win32Helper.GetForegroundWindow();
        if (_dynamicKeyboardActivationQueued)
        {
            _dynamicKeyboardQueuedReason = reason;
            _dynamicKeyboardQueuedForegroundAtEnqueue = foregroundAtEnqueue;
            return;
        }

        _dynamicKeyboardActivationQueued = true;
        _dynamicKeyboardQueuedReason = reason;
        _dynamicKeyboardQueuedForegroundAtEnqueue = foregroundAtEnqueue;

        long generation = WindowInteractionGeneration;
        UiDispatch.PostAfterCallback(() =>
        {
            if (generation != WindowInteractionGeneration)
            {
                return;
            }

            string queuedReason = _dynamicKeyboardQueuedReason;
            IntPtr queuedForegroundAtEnqueue = _dynamicKeyboardQueuedForegroundAtEnqueue;
            _dynamicKeyboardActivationQueued = false;
            _dynamicKeyboardQueuedReason = string.Empty;
            _dynamicKeyboardQueuedForegroundAtEnqueue = IntPtr.Zero;

            if (!CanProcessWindowInput || !Win32Helper.IsWindowInCurrentProcess(HWnd) ||
                WidgetLayerService.UsesDesktopPinnedMode() ||
                (IsDragging && HasMovedTitleBarDrag))
            {
                return;
            }

            IntPtr foregroundNow = Win32Helper.GetForegroundWindow();
            if (foregroundNow != HWnd &&
                foregroundNow != queuedForegroundAtEnqueue &&
                !DesktopPinnedActivationPolicy.ShouldProceedWhenForegroundChangedBeforeLanding(
                    DesktopPinnedActivationPolicy.ResolveIntent(isKeyboardInput: true, expectTextInput: true),
                    foregroundNowIsTarget: false,
                    foregroundNowIsDeskBoxOtherTopLevel: IsOtherDeskBoxTopLevelWindow(HWnd, foregroundNow),
                    foregroundNowIsDesktopShellOrNone: foregroundNow == IntPtr.Zero || IsDesktopShellRootWindow(foregroundNow),
                    transientMenuOrImeHandoffAllowed: CanProceedAfterTransientMenuForegroundChange(
                        HWnd,
                        queuedReason,
                        isKeyboardInput: true,
                        queuedForegroundAtEnqueue,
                        foregroundNow)))
            {
                return;
            }

            // Detach from explorer's SHELLDLL_DefView owner before running foreground/focus
            // activation so we never synchronously pump activation across a shared win32k input queue (#1253).
            if (IsAtDesktopLayer && !WidgetLayerService.UsesQuickRevealMode())
            {
                WidgetLayerService.DetachSingleDynamicWidgetForInteraction(HWnd);
                IsAtDesktopLayer = false;
            }

            TransientInputFocusGuard.ActivateWindowAndFocusIsland(this, HWnd, clearNoActivate: false);
        });
    }

    private void FocusManager_GotFocusForDesktopPinnedLayer(
        object? sender,
        Microsoft.UI.Xaml.Input.FocusManagerGotFocusEventArgs args)
    {
        if (!CanProcessWindowInput || !WidgetLayerService.UsesDesktopPinnedMode() ||
            _desktopPinnedInputActivationInProgress ||
            args.NewFocusedElement is not UIElement focusedElement ||
            focusedElement.XamlRoot is null ||
            RootElement.XamlRoot is null ||
            focusedElement.XamlRoot != RootElement.XamlRoot ||
            !IsKeyboardInputTarget(focusedElement))
        {
            return;
        }

        _lastDesktopPinnedKeyboardRequestTick = Environment.TickCount64;
        if (!IsVisualDescendantOf(focusedElement, RootElement))
        {
            // Unconstrained Flyout/Popup controls live in a separate PopupWindowSiteBridge
            // HWND while sharing RootElement.XamlRoot. Claim that popup bridge instead of
            // pulling foreground back to HWnd (which would light-dismiss the flyout).
            _hasDeferredDesktopPinnedRestoreForTextInput = true;
            long generation = WindowInteractionGeneration;
            UiDispatch.PostAfterCallback(() =>
            {
                if (!IsCurrentWindowInteraction(generation))
                {
                    return;
                }

                if (Win32Helper.IsWindowInCurrentProcess(HWnd))
                {
                    _ = FlyoutTextInputActivation.ActivateVisibleBridges(
                        "DesktopPinnedPopupFocus",
                        focusedElement);
                }
            });
            return;
        }

        if (IsAlreadyDesktopPinnedKeyboardActive())
        {
            _hasDeferredDesktopPinnedRestoreForTextInput = true;
            return;
        }

        DeferDesktopPinnedActivation("popup-keyboard-focus");
    }

    private static bool IsVisualDescendantOf(DependencyObject? element, DependencyObject? ancestor) =>
        TransientInputFocusGuard.IsVisualDescendantOf(element, ancestor);

    private static bool IsOtherDeskBoxTopLevelWindow(IntPtr targetWidgetHwnd, IntPtr candidateHwnd) =>
        candidateHwnd != IntPtr.Zero &&
        candidateHwnd != targetWidgetHwnd &&
        App.Current?.IsDeskBoxWindow(candidateHwnd) == true &&
        !TransientInputFocusGuard.IsCurrentProcessPopupBridge(candidateHwnd);

    private void WidgetWindowBase_ActivatedForCompactFocusSync(
        object sender,
        WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            long generation = WindowInteractionGeneration;
            UiDispatch.PostAfterCallback(() =>
            {
                if (!IsCurrentWindowInteraction(generation))
                {
                    return;
                }

                if (!IsClosing && Win32Helper.IsWindowInCurrentProcess(HWnd))
                {
                    UpdateCompactViewState();
                }
            });
        }
    }

    internal static bool ShouldDeferDesktopPinnedRestoreOnActivation(
        bool isActivating,
        bool hasDeferredRestoreForTextInput,
        long elapsedSinceKeyboardRequestMs,
        bool hasFocusedTextInputWithTransientForeground)
    {
        if (hasFocusedTextInputWithTransientForeground)
        {
            return true;
        }

        return isActivating &&
               hasDeferredRestoreForTextInput &&
               elapsedSinceKeyboardRequestMs >= 0 &&
               elapsedSinceKeyboardRequestMs < 150;
    }

    internal static bool IsDesktopPinnedKeyboardActivationReason(string reason) =>
        string.Equals(reason, "routed-keyboard-input", StringComparison.Ordinal) ||
        string.Equals(reason, "keyboard-focus", StringComparison.Ordinal) ||
        string.Equals(reason, "popup-keyboard-focus", StringComparison.Ordinal) ||
        string.Equals(reason, "explicit-keyboard-input", StringComparison.Ordinal) ||
        string.Equals(reason, "quick-capture-inline-composer", StringComparison.Ordinal) ||
        string.Equals(reason, "quick-capture-new-detail", StringComparison.Ordinal) ||
        string.Equals(reason, "quick-capture-detail-edit", StringComparison.Ordinal) ||
        string.Equals(reason, "quick-capture-search", StringComparison.Ordinal) ||
        string.Equals(reason, "search-widget-input", StringComparison.Ordinal) ||
        string.Equals(reason, "search-widget-focus", StringComparison.Ordinal) ||
        string.Equals(reason, "markdown-editor-proportional-focus", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-quick-add", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-detail-add", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-detail-draft", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-detail-editor", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-detail-notes", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-detail-title", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-inline-rename", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-custom-due", StringComparison.Ordinal) ||
        string.Equals(reason, "todo-search", StringComparison.Ordinal) ||
        string.Equals(reason, "widget-title-rename", StringComparison.Ordinal) ||
        string.Equals(reason, "file-inline-rename", StringComparison.Ordinal) ||
        string.Equals(reason, "custom-widget-input", StringComparison.Ordinal);

    private static bool CanProceedAfterTransientMenuForegroundChange(
        IntPtr targetWidgetHwnd,
        string reason,
        bool isKeyboardInput,
        IntPtr foregroundAtEnqueue,
        IntPtr foregroundNow)
    {
        if (!isKeyboardInput && !IsDesktopPinnedKeyboardActivationReason(reason))
        {
            return false;
        }

        // Never steal foreground away from another DeskBox top-level window
        // (SearchPopupWindow, ClipboardQuickPasteWindow, WidgetEditorPopoverWindow,
        // SettingsWindow, or a sibling widget that just claimed focus).
        if (foregroundNow != IntPtr.Zero &&
            foregroundNow != targetWidgetHwnd &&
            IsOtherDeskBoxTopLevelWindow(targetWidgetHwnd, foregroundNow))
        {
            return false;
        }

        bool enqueueWasTransientMenuOrIme =
            foregroundAtEnqueue == IntPtr.Zero ||
            !Win32Helper.IsWindow(foregroundAtEnqueue) ||
            !Win32Helper.IsWindowVisible(foregroundAtEnqueue) ||
            IsDesktopShellRootWindow(foregroundAtEnqueue) ||
            TransientInputFocusGuard.IsCurrentProcessPopupBridge(foregroundAtEnqueue) ||
            TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(foregroundAtEnqueue) ||
            ShellContextMenuProxy.IsMenuRoundInFlight ||
            ShellContextMenuProxy.WasMenuRoundRecentlyActive();
        if (!enqueueWasTransientMenuOrIme)
        {
            return false;
        }

        if (!Win32Helper.IsAnyMouseButtonDown())
        {
            return true;
        }

        return foregroundNow == IntPtr.Zero ||
               IsDesktopShellRootWindow(foregroundNow) ||
               TransientInputFocusGuard.IsCurrentProcessPopupBridge(foregroundNow) ||
               TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(foregroundNow);
    }

    // ── Backdrop preference ────────────────────────────────────
}
