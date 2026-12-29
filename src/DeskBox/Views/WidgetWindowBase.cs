// Copyright (c) DeskBox. All rights reserved.

using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using System.Diagnostics;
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

/// <summary>
/// Shared base class for all desktop widget windows (file, content, quick-capture).
/// Consolidates window setup, backdrop management, layer/Z-order control,
/// drag/resize logic, and display-change restoration that was previously
/// duplicated across per-widget window implementations.
/// </summary>
public abstract partial class WidgetWindowBase : Window
{
    private const int MinWidth = (int)SettingsService.MinWidgetWidth;
    private const int MinHeight = (int)SettingsService.MinWidgetHeight;
    private static readonly UIntPtr DesktopPinnedActivationSubclassId = new(0xDDB5);

    private static readonly int[] BackdropRefreshDelays = [80, 240, 580];
    private static readonly ConditionalWeakTable<SolidColorBrush, object> MutableBrushes = new();
    private static readonly object MutableBrushMarker = new();

    // ── Protected state: window identity & services ────────────
    // Set by derived classes in their constructors before calling ConfigureWindowCore().
    protected SettingsService SettingsService = null!;
    protected IntPtr HWnd;
    protected new AppWindow AppWindow = null!;
    protected WidgetWindowDiagnostics Diagnostics = null!;
    protected WidgetTrayAnimationController TrayAnimation = null!;
    
    internal WidgetDisplayChangeWatcher? DisplayChangeWatcher;

    // ── Protected state: backdrop controllers ──────────────────
    protected DesktopAcrylicController? AcrylicController;
    protected MicaController? MicaController;
    protected bool AcrylicControllerAttached;
    protected bool MicaControllerAttached;
    protected bool LegacyAccentBackdropActive;
    private bool _isInteractionBackdropDowngraded;
    private Windows.UI.Color _lastLegacyAccentTintColor;
    private double _lastLegacyAccentOpacity;
    private BackdropSignature? _lastAppliedBackdropSignature;
    private SolidTintSystemBackdrop? _solidColorBackdrop;
    private ElementBackdropTargetBridge? _materialBackdropBridge;
    private WindowWheelAndFocusGuard? _wheelAndFocusGuard;
    protected SystemBackdropConfiguration? BackdropConfiguration;
    protected ICompositionSupportsSystemBackdrop? BackdropTarget;
    protected bool IsSolidColorBackdropActive { get; private set; }

    // ── Protected state: backdrop refresh ──────────────────────
    protected long BackdropRefreshGeneration;
    private DispatcherQueueTimer? _backdropRefreshTimer;
    private int _backdropRefreshStage;
    private bool _isTrackedForDiagnostics;

    // ── Protected state: drag & resize ─────────────────────────
    protected bool IsDragging;
    protected bool HasMovedTitleBarDrag;
    private readonly WidgetResizeGesture _resizeGesture = new();
    protected bool IsResizing => _resizeGesture.IsActive;
    internal bool IsDesktopLayerRepairBlocked => IsClosing || IsDragging || IsResizing || IsCompactTransitionActive;
    protected bool IsApplyingBounds;
    protected string ResizeDirection = string.Empty;
    protected Win32Helper.POINT InitialPointerPt;
    protected PointInt32 InitialWindowPos;
    protected SizeInt32 InitialWindowSize;
    private double _initialDragDpiScale = 1.0;
    protected FrameworkElement? DragCaptureElement;
    private bool _isCoordinatedMoveDrag;
    private bool _deferTitleBarDragConfigUpdates;
    private bool _deferInteractiveResizeConfigUpdates;
    private PendingTitleBarDragFrame? _pendingTitleBarDragFrame;
    private IDisposable? _titleBarDragFrameRegistration;
    private BoundsInteractionFrameMetrics? _titleBarDragFrameMetrics;
    private PointInt32? _pendingInteractiveResizePointer;
    private IDisposable? _interactiveResizeFrameRegistration;
    private IDisposable? _interactiveResizeClockBoostLease;
    private BoundsInteractionFrameMetrics? _interactiveResizeFrameMetrics;
    private SizeInt32 _interactiveResizeMinimumSize;
    // A resize keeps the bounds math of the state it started in: an expansion
    // landing mid-gesture must not switch a capsule resize onto the expanded
    // commit path while the window still carries capsule bounds.
    private bool _resizeStartedInCompactBoundsState;
    private bool _isDisplayTopologyTransitionActive;
    private long _displayTopologyTransitionGeneration;
    private XamlRoot? _observedXamlRoot;
    private double _observedRasterizationScale;

    // ── Protected state: layer / Z-order ───────────────────────
    protected bool IsAtDesktopLayer;
    // Manager-initiated raises represent a shared presentation state (startup,
    // group topology changes), not an individual pointer interaction. Content
    // hosts must not independently undo that state on their own deactivation.
    protected bool IsRaisedFromManager;
    protected bool KeepRaisedUntilDeactivate;
    protected bool RestoreDesktopLayerWhenIdle;
    protected internal bool IsHideAnimationRunning;
    protected internal bool IsTrayShowAnimationInFlight;
    protected bool SuppressAppWindowCompactVisibilityNotification;
    protected DateTime LastElevateForInteractionUtc = DateTime.MinValue;
    protected DispatcherQueueTimer? TopMostSafetyTimer;
    private Win32Helper.SubclassProc? _desktopPinnedActivationSubclassProc;
    private bool _isDesktopPinnedActivationSubclassInstalled;
    private PointerEventHandler? _desktopPinnedPointerPressedHandler;

    // ── Protected state: closing ───────────────────────────────
    protected internal bool IsClosing;

    /// <summary>
    /// Parameterless constructor required by the WinUI 3 XAML compiler.
    /// Derived classes must set the protected fields (SettingsService, HWnd, etc.)
    /// in their own constructors before calling ConfigureWindowCore().
    /// </summary>
    protected WidgetWindowBase()
    {
    }

    // ── Abstract members: each subclass must provide ───────────

    /// <summary>The widget configuration for this window.</summary>
    public abstract WidgetConfig Config { get; }

    /// <summary>The public XAML root exposed through the host-neutral manager contract.</summary>
    public FrameworkElement? WindowContentRoot => Content as FrameworkElement;

    /// <summary>
    /// Whether the window currently sits above its resting desktop layer.
    /// This is intentionally logical state rather than the Win32 TOPMOST flag:
    /// DeskBox temporarily raises normal-band windows without leaving them
    /// permanently topmost.
    /// </summary>
    public bool IsRaisedAboveDesktopLayer =>
        !IsAtDesktopLayer || HasExpandedWidgetLayerLease;

    /// <summary>True while a title-bar drag has actually moved the window.</summary>
    public bool IsTitleBarDragTransitionActive => IsDragging && HasMovedTitleBarDrag;

    /// <summary>The opacity value (0–1) used for backdrop tinting.</summary>
    protected abstract double WidgetOpacity { get; }

    protected abstract bool IsWidgetVisible { get; }

    protected virtual bool IsWindowVisibleForBackdrop => true;

    /// <summary>The root XAML element (typically RootGrid).</summary>
    protected abstract FrameworkElement RootElement { get; }

    /// <summary>The shared chrome used to render expanded and compact widget states.</summary>
    protected abstract WidgetShell WidgetShellControl { get; }

    internal bool HasActiveVisualWork =>
        IsDragging ||
        IsResizing ||
        IsHideAnimationRunning ||
        TrayAnimation.IsPositionTransitionActive ||
        WidgetShellControl.HasActiveVisualWork;

    internal bool HasAmbientVisualWork =>
        WidgetShellControl.HasAmbientVisualWork;

    /// <summary>Log prefix used in Z-order and backdrop log messages.</summary>
    protected abstract string LogPrefix { get; }

    /// <summary>Whether the window size is locked by the user.</summary>
    protected abstract bool IsSizeLocked { get; }

    /// <summary>Whether the window position is locked by the user.</summary>
    protected abstract bool IsPositionLocked { get; }

    /// <summary>Build the native backdrop tint color for the current theme.</summary>
    protected abstract Windows.UI.Color BuildNativeBackdropTintColor(bool isDark);

    /// <summary>Update the config object from physical bounds.</summary>
    protected abstract void UpdateConfigBoundsFromPhysical(
        int x, int y, int width, int height, bool persist);

    public void ApplyPerformanceSettings()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(ApplyPerformanceSettings);
            return;
        }

        if (!IsClosing)
        {
            WidgetShellControl.ApplyPerformanceSettings();
            ReconcileCollapsedContentWarmthPreference();
        }
    }

    // ── Virtual hooks: subclasses can override for specific behavior ──

    /// <summary>Apply XAML-level surface styling (border brush, plate color, etc.).</summary>
    protected virtual void ApplySurfaceStyle() { }

    /// <summary>Extra guards that block RestoreDesktopLayer (e.g. open flyouts).</summary>
    protected virtual bool HasBlockingFlyoutOpen()
    {
        // The native Shell context menu lives in the proxy process, so no XAML
        // popup ever exists for it. Without this guard an expanded capsule
        // auto-collapses while the user browses a menu that extends past the
        // expanded bounds (the pointer reads as outside the window).
        if (ShellContextMenuProxy.IsMenuRoundInFlight)
        {
            return true;
        }

        if (HWnd != IntPtr.Zero &&
            (Services.FileOpenPickerService.IsPickInFlightForOwner(HWnd) ||
             Services.FolderPickerService.IsPickInFlightForOwner(HWnd)))
        {
            return true;
        }

        if (HWnd != IntPtr.Zero && WidgetEditorPopoverWindow.HasOpenPopoverForOwner(HWnd))
        {
            return true;
        }

        XamlRoot? xamlRoot = RootElement.XamlRoot;
        if (xamlRoot is null)
        {
            return false;
        }

        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0)
        {
            return true;
        }

        return HasActiveFocusedTextInput(xamlRoot);
    }

    private bool HasActiveFocusedTextInput(XamlRoot xamlRoot)
    {
        if (HWnd == IntPtr.Zero)
        {
            return false;
        }

        object? focused;
        try
        {
            focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(xamlRoot);
        }
        catch
        {
            return false;
        }

        if (focused is not DependencyObject focusedDep ||
            !DeskBox.Helpers.TransientInputFocusGuard.IsInsideTextInputControl(focusedDep))
        {
            return false;
        }

        IntPtr fg = Win32Helper.GetForegroundWindow();
        return fg == HWnd ||
               DeskBox.Helpers.TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(fg) ||
               DeskBox.Helpers.TransientInputFocusGuard.IsCurrentProcessPopupBridge(fg);
    }

    /// <summary>Allows hosts with custom title bars to update collapse actions.</summary>
    protected virtual void OnCollapseBehaviorChanged(WidgetCollapseBehavior behavior) { }

    /// <summary>Called after elevation for interaction (e.g. set focus).</summary>
    protected virtual void OnElevated() { }

    /// <summary>Called when a drag has moved beyond the threshold.</summary>
    protected virtual void OnDragMoved() { }

    /// <summary>Called when drag ends with whether it actually moved.</summary>
    protected virtual void OnDragEnd(bool hasMoved) { }

    /// <summary>Called when resize ends.</summary>
    protected virtual void OnResizeEnd() { }

    /// <summary>Called when resize starts (after elevate).</summary>
    protected virtual void OnResizeStart() { }

    /// <summary>Called whenever the compact/capsule visual state changes.</summary>
    protected virtual void OnCompactVisualStateChanged(bool collapsed) { }

    /// <summary>Whether to queue backdrop refresh after loading.</summary>
    protected virtual bool SupportsBackdropRefresh => true;

    /// <summary>
    /// Converts persisted content-card bounds into the physical host bounds.
    /// Group surfaces use this to reserve a same-HWND navigation region.
    /// </summary>
    protected virtual RectInt32 ExpandContentBoundsToHost(RectInt32 contentBounds) =>
        _stackHost.Expand(contentBounds);

    /// <summary>
    /// Converts physical host bounds back to persisted content-card bounds.
    /// </summary>
    protected virtual RectInt32 CollapseHostBoundsToContent(RectInt32 hostBounds) =>
        _stackHost.Card(hostBounds);

    /// <summary>
    /// Reports whether the window's expanded content has completed its initial
    /// data load and can be measured safely for compact expansion warm-up.
    /// </summary>
    protected virtual bool IsCompactExpansionWarmupContentReady => true;

    protected Windows.Foundation.Rect GetCurrentAnimationBounds()
    {
        RectInt32 bounds = GetActualWindowBounds();
        return new Windows.Foundation.Rect(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height);
    }

    protected RectInt32 GetActualWindowBounds()
    {
        if (HWnd != IntPtr.Zero && Win32Helper.GetWindowRect(HWnd, out var rect))
        {
            return new RectInt32(
                rect.Left,
                rect.Top,
                Math.Max(1, rect.Right - rect.Left),
                Math.Max(1, rect.Bottom - rect.Top));
        }

        PointInt32 position = AppWindow.Position;
        SizeInt32 size = AppWindow.Size;
        return new RectInt32(
            position.X,
            position.Y,
            Math.Max(1, size.Width),
            Math.Max(1, size.Height));
    }

    public Task WaitForFirstPresentedFrameAsync(
        CancellationToken cancellationToken,
        int requiredFrames = 2)
    {
        return TrayAnimation.WaitForContentReadyAsync(cancellationToken, requiredFrames);
    }

    /// <summary>Called during ConfigureWindow to install subclass-specific hooks (e.g. file drop subclass).</summary>
    protected virtual void ConfigureWindowExtra() { }

    /// <summary>Called during ConfigureWindow's RootGrid.Loaded handler.</summary>
    protected virtual void OnRootElementLoaded() { }

    /// <summary>Called during ConfigureWindow's RootGrid.ActualThemeChanged handler.</summary>
    protected virtual void OnRootElementThemeChanged() { }

    // ── Window configuration ───────────────────────────────────

    protected void CleanupBase()
    {
        if (HWnd != IntPtr.Zero)
        {
            WidgetEditorPopoverWindow.ClosePopoversForOwner(HWnd);
        }

        CancelPendingTitleBarDragFrame();
        CompleteBoundsInteractionFrameMetrics(ref _titleBarDragFrameMetrics, "drag", "closed");
        CancelPendingInteractiveResizeFrame();
        EndInteractiveResizePerformanceSession("closed");
        // A window closed mid-gesture must terminate the overlay session —
        // otherwise the service stays active and highlights freeze on the
        // remaining widgets.  Both calls are no-ops when no session runs.
        App.Current?.ResizeGuideOverlay?.EndDrag();
        App.Current?.ResizeGuideOverlay?.EndResize();
        RemoveDesktopPinnedPointerRouting();
        RemoveDesktopPinnedActivationGuard();
        RootElement.Loaded -= WidgetRootElement_Loaded;
        RootElement.ActualThemeChanged -= WidgetRootElement_ActualThemeChanged;
        WidgetShellControl.HostedContentChanged -= WidgetShellControl_HostedContentChanged;
        CleanupWidgetGrouping();
        _wheelAndFocusGuard?.Dispose();
        _wheelAndFocusGuard = null;
        CleanupWidgetCollapse();
        try { TrayAnimation?.Dispose(); }
        catch (Exception ex) { App.LogVerbose($"[Composition] Tray cleanup failed: {ex.Message}"); }
        try { WidgetShellControl.ReleaseOwnedCompositionResources(); }
        catch (Exception ex) { App.LogVerbose($"[Composition] Shell cleanup failed: {ex.Message}"); }
        StopBackdropRefreshTimer();
        ReleaseTopMostSafetyTimer();
        DetachXamlRootScaleWatcher();
        CleanupWidgetForegroundAppearance();
        DisplayChangeWatcher?.Dispose();
        DisplayChangeWatcher = null;
        try { ClearSolidColorBackdrop(); }
        catch (Exception ex) { App.LogVerbose($"[Backdrop] Solid backdrop cleanup failed: {ex.Message}"); }
        try { DisposeAcrylicController(); }
        catch (Exception ex) { App.LogVerbose($"[Backdrop] Acrylic cleanup failed: {ex.Message}"); }
        try { DisposeMicaController(); }
        catch (Exception ex) { App.LogVerbose($"[Backdrop] Mica cleanup failed: {ex.Message}"); }
        try { DisposeMaterialBackdropBridge(); }
        catch (Exception ex) { App.LogVerbose($"[Backdrop] Material bridge cleanup failed: {ex.Message}"); }
        WidgetLayerService.ReleaseWindow(HWnd);
        TrackWindowClosedForDiagnostics();
    }

    private void QueueInteractiveResizePointer(PointInt32 pointer)
    {
        _pendingInteractiveResizePointer = pointer;
        _interactiveResizeFrameMetrics?.RecordPointerSample();
        // Coalesce input before calculating size, snapping or updating guides.
        // The owning display sets the cadence for this direct manipulation;
        // intermediate mouse reports never trigger extra layout or snap work.
        _interactiveResizeFrameRegistration ??=
            WidgetCompactAnimationCoordinator.Register(ApplyPendingInteractiveResizeBounds, HWnd, paceToDisplay: true, onFault: CancelPendingInteractiveResizeFrame);
    }

    private void ApplyPendingInteractiveResizeBounds()
    {
        if (!IsResizing)
        {
            CancelPendingInteractiveResizeFrame();
            return;
        }

        if (_pendingInteractiveResizePointer is not { } pointer)
        {
            return;
        }

        _pendingInteractiveResizePointer = null;
        long started = Stopwatch.GetTimestamp();
        try
        {
            RectInt32 bounds = ResolveInteractiveResizeBounds(pointer);
            ApplyWindowBounds(
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                persist: false,
                updateConfig: false);
        }
        finally
        {
            _interactiveResizeFrameMetrics?.RecordUpdate(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                WidgetCompactAnimationCoordinator.GetFrameBudgetMilliseconds(HWnd));
        }
    }

    private void FlushPendingInteractiveResizeBounds()
    {
        try
        {
            ApplyPendingInteractiveResizeBounds();
        }
        finally
        {
            CancelPendingInteractiveResizeFrame();
        }
    }

    private void CancelPendingInteractiveResizeFrame()
    {
        _pendingInteractiveResizePointer = null;
        _interactiveResizeFrameRegistration?.Dispose();
        _interactiveResizeFrameRegistration = null;
    }

    private void BeginInteractiveResizePerformanceSession()
    {
        CancelPendingInteractiveResizeFrame();
        _interactiveResizeFrameMetrics = new BoundsInteractionFrameMetrics();
        _interactiveResizeClockBoostLease ??= CompositorClockBoostCoordinator.Acquire();
    }

    private void EndInteractiveResizePerformanceSession(string outcome = "completed")
    {
        CompleteBoundsInteractionFrameMetrics(ref _interactiveResizeFrameMetrics, "resize", outcome);
        _interactiveResizeClockBoostLease?.Dispose();
        _interactiveResizeClockBoostLease = null;
        _interactiveResizeMinimumSize = default;
    }

    private void CompleteBoundsInteractionFrameMetrics(
        ref BoundsInteractionFrameMetrics? session,
        string interaction,
        string outcome = "completed")
    {
        BoundsInteractionFrameMetrics? metrics = session;
        session = null;
        if (metrics is null || metrics.PointerSamples == 0)
        {
            return;
        }

        string details = $"interaction={interaction} outcome={outcome} " +
            $"hwnd=0x{HWnd.ToInt64():X} pointerSamples={metrics.PointerSamples} " +
            $"frameUpdates={metrics.Updates} coalescedSamples={Math.Max(0, metrics.PointerSamples - metrics.Updates)} " +
            $"maxInputToUpdateMs={metrics.MaximumInputToUpdateMilliseconds:F2} " +
            $"maxUpdateWorkMs={metrics.MaximumUpdateMilliseconds:F2} " +
            $"overBudgetUpdates={metrics.OverBudgetUpdates} latestBudgetMs={metrics.LatestFrameBudgetMilliseconds:F2}";
        // These measure UI callbacks, not actual presentation. Capsule-bar
        // batches can finish their native commit after the callback returns.
        PerformanceLogger.Mark("WidgetBoundsInteraction", details);
        App.LogVerbose($"[WidgetBoundsInteraction] {details}");
    }

    private sealed class BoundsInteractionFrameMetrics
    {
        private long _lastPointerTimestamp;

        public int PointerSamples { get; private set; }
        public int Updates { get; private set; }
        public int OverBudgetUpdates { get; private set; }
        public double MaximumInputToUpdateMilliseconds { get; private set; }
        public double MaximumUpdateMilliseconds { get; private set; }
        public double LatestFrameBudgetMilliseconds { get; private set; }

        public void RecordPointerSample()
        {
            PointerSamples++;
            _lastPointerTimestamp = Stopwatch.GetTimestamp();
        }

        public void RecordUpdate(double updateMilliseconds, double frameBudgetMilliseconds)
        {
            Updates++;
            LatestFrameBudgetMilliseconds = frameBudgetMilliseconds;
            MaximumUpdateMilliseconds = Math.Max(MaximumUpdateMilliseconds, updateMilliseconds);
            if (_lastPointerTimestamp != 0)
            {
                MaximumInputToUpdateMilliseconds = Math.Max(
                    MaximumInputToUpdateMilliseconds,
                    Stopwatch.GetElapsedTime(_lastPointerTimestamp).TotalMilliseconds);
            }
            if (updateMilliseconds > frameBudgetMilliseconds)
            {
                OverBudgetUpdates++;
            }
        }
    }

    private readonly record struct PendingTitleBarDragFrame(
        RectInt32 ProposedBounds,
        int DeltaX,
        int DeltaY);

    protected void TrackWindowClosedForDiagnostics()
    {
        if (!_isTrackedForDiagnostics)
        {
            return;
        }

        PerformanceLogger.TrackWindowClose(LogPrefix);
        _isTrackedForDiagnostics = false;
    }

    private protected bool ResolveKeepCapsuleContentWarm() =>
        SettingsService is { } settingsService &&
        PerformanceSettingsPolicy.ResolveEffectiveKeepCapsuleContentWarm(settingsService.Settings);

    private protected bool IsAnyTrayOrSharedAnimationActive =>
        IsTrayShowAnimationInFlight ||
        IsHideAnimationRunning ||
        TrayAnimation.IsPositionTransitionActive ||
        WidgetCompactAnimationCoordinator.HasActiveAnimations;
}
