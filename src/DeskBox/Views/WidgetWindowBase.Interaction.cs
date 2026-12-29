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
    protected void ElevateForInteraction()
    {
        if (App.Current.WidgetManager is { WidgetsRaisedFromTray: true })
        {
            return;
        }

        // While an expanded capsule lease is held, the expand flow already
        // owns this window's layer (band top below app windows, or band
        // bottom in pinned mode until collapse). The TOPMOST interaction
        // pulse would make it jump above application windows — and in
        // pinned mode would bury it — for the pulse duration.
        if (HasExpandedWidgetLayerLease || IsExpandedCapsule)
        {
            LastElevateForInteractionUtc = DateTime.UtcNow;
            OnElevated();
            return;
        }

        LastElevateForInteractionUtc = DateTime.UtcNow;
        HoldTemporaryTopMost();
        OnElevated();
    }

    protected void HoldTemporaryTopMost(bool showWindow = true)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode())
        {
            IsRaisedFromManager = false;
            KeepRaisedUntilDeactivate = false;
            RestoreDesktopLayerWhenIdle = false;
            RestoreWindowToDesktop(showWindow, "pinned-interaction");
            App.LogVerbose($"[ZOrder] {LogPrefix} HoldTemporaryTopMost skipped pinned hwnd=0x{HWnd.ToInt64():X}");
            return;
        }

        IsAtDesktopLayer = false;
        KeepRaisedUntilDeactivate = true;
        RestoreDesktopLayerWhenIdle = false;
        WidgetLayerService.HoldTemporaryTopMost(HWnd, showWindow);
        App.LogVerbose($"[ZOrder] {LogPrefix} HoldTemporaryTopMost hwnd=0x{HWnd.ToInt64():X}");
        StartTopMostSafetyTimer();
    }

    internal void EmphasizeNewPlacement() => WidgetShellControl.PlayLayerRaiseMicroImpulse();

    public void RaiseTemporarilyFromManager()
    {
        if (!Visible || IsClosing)
        {
            return;
        }

        LastElevateForInteractionUtc = DateTime.UtcNow;
        HoldTemporaryTopMost();
        IsRaisedFromManager = !IsAtDesktopLayer;
    }

    internal void AdoptManagerRaisedStateAfterPreparedShow()
    {
        if (!Visible || IsClosing)
        {
            return;
        }

        // ShowPreparedRaisedFromTray already settled the native Z-order while
        // the HWND was cloaked. Preserve the manager-owned raised lifetime
        // without issuing a second visible Z-order transaction.
        LastElevateForInteractionUtc = DateTime.UtcNow;
        IsRaisedFromManager = !IsAtDesktopLayer;
    }

    protected void StartTopMostSafetyTimer()
    {
        // Temporary raises intentionally pulse TOPMOST and immediately return
        // to the normal band. Logical desktop-layer state, not WS_EX_TOPMOST,
        // determines whether a safety restoration is still required.
        if (!WidgetTemporaryRaiseLeasePolicy.CanRestoreDesktopLayer(
                Visible,
                IsHideAnimationRunning,
                IsClosing) ||
            !WidgetTemporaryRaiseLeasePolicy.ShouldArmSafetyRestore(
                IsAtDesktopLayer))
        {
            TopMostSafetyTimer?.Stop();
            return;
        }

        if (TopMostSafetyTimer is null)
        {
            TopMostSafetyTimer = DispatcherQueue.CreateTimer();
            TopMostSafetyTimer.IsRepeating = false;
            TopMostSafetyTimer.Interval = TimeSpan.FromSeconds(2);
            TopMostSafetyTimer.Tick += TopMostSafetyTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }
        else
        {
            TopMostSafetyTimer.Stop();
        }
        _safetyRestoreLeaseDeferrals = 0;
        TopMostSafetyTimer.Start();
    }

    private static int _safetyForceRestoreLoggedThisSession;

    // Lease deferrals are bounded (unlike the four routine defer predicates,
    // which re-arm indefinitely by design): if the lease's owner gave up, the
    // net must still reach the window within a few intervals.
    private const int MaxSafetyRestoreLeaseDeferrals = 3;
    private int _safetyRestoreLeaseDeferrals;

    private void TopMostSafetyTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!WidgetTemporaryRaiseLeasePolicy.CanRestoreDesktopLayer(
                Visible,
                IsHideAnimationRunning,
                IsClosing))
        {
            CancelPendingDesktopLayerRestore();
            return;
        }

        if (!IsAtDesktopLayer &&
            App.Current.WidgetManager is not { WidgetsRaisedFromTray: true })
        {
            // The manager's temporary-raise lease owns this window's descent
            // (settle ~2.3s plus busy retries) and cancels this timer when it
            // lands; deferring while it is held stops the net from stealing
            // the restore 300ms early on every startup raise.
            bool routineDefer = WidgetTemporaryRaiseLeasePolicy.ShouldDeferSafetyRestore(
                IsDragging,
                IsResizing,
                HasBlockingFlyoutOpen(),
                App.Current.WidgetManager is { IsWidgetInteractionActive: true });
            bool leaseDefer = IsRaisedFromManager &&
                _safetyRestoreLeaseDeferrals < MaxSafetyRestoreLeaseDeferrals;
            if (routineDefer || leaseDefer)
            {
                if (leaseDefer && !routineDefer)
                {
                    _safetyRestoreLeaseDeferrals++;
                }

                App.LogVerbose(
                    $"[ZOrder] {LogPrefix} safety timer: defer restore hwnd=0x{HWnd.ToInt64():X} " +
                    $"routine={routineDefer} lease={leaseDefer}");
                sender.Start();
                return;
            }

            // The restore itself is routine — the normal descent path
            // missed and this net is the designed backstop. Only the
            // first hit per session stays at the default level so a
            // regression still surfaces in field logs.
            string forceRestoreLine =
                $"[ZOrder] {LogPrefix} safety timer: force restore hwnd=0x{HWnd.ToInt64():X}";
            if (System.Threading.Interlocked.Exchange(ref _safetyForceRestoreLoggedThisSession, 1) == 0)
            {
                App.Log(forceRestoreLine);
            }
            else
            {
                App.LogVerbose(forceRestoreLine);
            }

            RestoreDesktopLayer(force: true);
        }
    }

    protected void ReleaseTopMostSafetyTimer()
    {
        DispatcherQueueTimer? timer = TopMostSafetyTimer;
        if (timer is null)
        {
            return;
        }

        TopMostSafetyTimer = null;
        timer.Stop();
        timer.Tick -= TopMostSafetyTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    protected virtual bool OwnsTransientForegroundWindow(IntPtr foregroundWindow) =>
        HWnd != IntPtr.Zero &&
        WidgetEditorPopoverWindow.IsPopoverOwnedBy(foregroundWindow, HWnd);

    internal bool OwnsVisibleTransient(IntPtr foregroundWindow) =>
        Visible && !IsClosing && !IsHideAnimationRunning && OwnsTransientForegroundWindow(foregroundWindow);

    protected bool ShouldDeferDesktopLayerRestore()
    {
        if (IsDragging ||
            IsResizing ||
            HasBlockingFlyoutOpen() ||
            App.Current.WidgetManager is { IsWidgetInteractionActive: true })
        {
            return true;
        }

        IntPtr foregroundWindow = Win32Helper.GetForegroundWindow();
        if (foregroundWindow == IntPtr.Zero)
        {
            return false;
        }

        return WidgetLayerService.IsWindowOrOwnedByWidget(foregroundWindow, HWnd) ||
               OwnsTransientForegroundWindow(foregroundWindow);
    }

    protected void RestoreDesktopLayer(bool force = false)
    {
        if (!WidgetTemporaryRaiseLeasePolicy.CanRestoreDesktopLayer(
                Visible,
                IsHideAnimationRunning,
                IsClosing))
        {
            CancelPendingDesktopLayerRestore();
            return;
        }

        if (!force && !RestoreDesktopLayerWhenIdle && KeepRaisedUntilDeactivate)
        {
            return;
        }

        if (!force && (IsDragging || IsResizing || HasBlockingFlyoutOpen()))
        {
            // Deep review R17 (G1 audit): the inner `force ||` was dead
            // (always false here) — simplified to the plain idempotent set.
            RestoreDesktopLayerWhenIdle = true;
            return;
        }

        CancelPendingDesktopLayerRestore();
        ClearTopMostOnly();
        ApplyBackdropPreference();
    }

    protected void CancelPendingDesktopLayerRestore()
    {
        TopMostSafetyTimer?.Stop();
        IsRaisedFromManager = false;
        KeepRaisedUntilDeactivate = false;
        RestoreDesktopLayerWhenIdle = false;
    }

    protected WidgetManager? LayerManager => App.Current?.WidgetManager;

    protected bool RestoreWindowToDesktop(bool showWindow, string reason)
    {
        var result = WidgetLayerService.RestoreDesktopPosition([HWnd], showWindow, reason);
        IsAtDesktopLayer = result.Settled();
        LayerManager?.RecordDesktopPlacement(HWnd, result, reason);
        return IsAtDesktopLayer;
    }

    protected void ClearTopMostOnly()
    {
        IsRaisedFromManager = false;
        IntPtr foreground = WidgetLayerService.ClearTopMostPreservingForeground(
            HWnd, out RelativeLayerRestoreDisposition disposition, out var placement);
        IsAtDesktopLayer = disposition == RelativeLayerRestoreDisposition.DesktopBottom;
        if (IsAtDesktopLayer || disposition == RelativeLayerRestoreDisposition.Deferred)
            LayerManager?.RecordDesktopPlacement(HWnd, placement, "deactivation");
        else
            LayerManager?.QueueIdleWidgetZOrderNormalization($"{LogPrefix}-desktop-layer-restored");
        App.LogVerbose($"[ZOrder] {LogPrefix} ClearTopMostOnly hwnd=0x{HWnd:X} fg=0x{foreground:X} disposition={disposition}");
    }

    // ── Drag logic ─────────────────────────────────────────────

    protected virtual void OnWidgetBoundsInteractionStarting()
    {
    }

    protected void BeginWindowDragCore(PointerRoutedEventArgs e, FrameworkElement captureElement)
    {
        OnWidgetBoundsInteractionStarting();
        CancelPendingTitleBarDragFrame();
        _titleBarDragFrameMetrics = new BoundsInteractionFrameMetrics();
        BeginWidgetBoundsInteraction();
        IsDragging = true;
        InteractionBreadcrumbRecorder.Record(
            "drag-start",
            $"kind={Config.WidgetKind} compact={IsCompactBoundsStateActive}");
        _deferTitleBarDragConfigUpdates = true;
        SimplifyBackdropForInteraction();
        HasMovedTitleBarDrag = false;
        DisplayChangeWatcher?.SuppressRestore();
        if (!Win32Helper.TryGetPointerScreenPoint(HWnd, RootElement, e, out InitialPointerPt))
        {
            Win32Helper.GetCursorPos(out InitialPointerPt);
        }
        RectInt32 initialBounds = GetActualWindowBounds();
        InitialWindowPos = new PointInt32(initialBounds.X, initialBounds.Y);
        InitialWindowSize = new SizeInt32(initialBounds.Width, initialBounds.Height);
        double initScale = Win32Helper.GetDpiScaleForPoint(InitialPointerPt.X, InitialPointerPt.Y);
        _initialDragDpiScale = double.IsFinite(initScale) && initScale > 0 ? initScale : 1.0;
        WidgetShellControl.SetDragHandleToolTipSuppressed(true);
        App? app = App.Current;
        WidgetManager? manager = app?.WidgetManager;
        _isCoordinatedMoveDrag =
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Control) &&
            manager?.TryBeginCoordinatedMove(HWnd) == true;
        if (!_isCoordinatedMoveDrag)
        {
            ElevateForInteraction();
        }

        bool movesCapsuleBar = !_isCoordinatedMoveDrag && BeginCompactArrangementDrag();
        DragCaptureElement = captureElement;
        captureElement.CapturePointer(e.Pointer);
        e.Handled = true;

        if (!movesCapsuleBar && !_isCoordinatedMoveDrag)
        {
            app?.ResizeGuideOverlay.BeginDrag(HWnd, RootElement);
            if (!IsCompactBoundsStateActive)
            {
                double anchorNormX = initialBounds.Width > 0
                    ? (double)(InitialPointerPt.X - initialBounds.X) / initialBounds.Width
                    : 0.5;
                double anchorNormY = initialBounds.Height > 0
                    ? (double)(InitialPointerPt.Y - initialBounds.Y) / initialBounds.Height
                    : 0.06;
                manager?.BeginWidgetGroupDragSession(Config.Id, anchorNormX, anchorNormY);
            }
        }
    }

    protected void ContinueWindowDragCore(PointerRoutedEventArgs e)
    {
        if (!IsDragging)
        {
            return;
        }

        if (!e.GetCurrentPoint(RootElement).Properties.IsLeftButtonPressed &&
            !Win32Helper.IsKeyPressed(Windows.System.VirtualKey.LeftButton))
        {
            EndWindowDragCore(e);
            return;
        }

        if (!Win32Helper.TryGetPointerScreenPoint(HWnd, RootElement, e, out var currentPt) &&
            !Win32Helper.GetCursorPos(out currentPt))
        {
            e.Handled = true;
            return;
        }
        int deltaX = currentPt.X - InitialPointerPt.X;
        int deltaY = currentPt.Y - InitialPointerPt.Y;
        int dragDistanceSquared = (deltaX * deltaX) + (deltaY * deltaY);

        if (!HasMovedTitleBarDrag)
        {
            if (dragDistanceSquared < 16)
            {
                e.Handled = true;
                return;
            }

            HasMovedTitleBarDrag = true;
            WidgetShellControl.NotifyCompactDragMoved();
        }

        QueueTitleBarDragFrame(deltaX, deltaY);
        e.Handled = true;
    }

    private void QueueTitleBarDragFrame(int deltaX, int deltaY)
    {
        _titleBarDragFrameMetrics?.RecordPointerSample();
        _pendingTitleBarDragFrame = new PendingTitleBarDragFrame(
            new RectInt32(
                InitialWindowPos.X + deltaX,
                InitialWindowPos.Y + deltaY,
                InitialWindowSize.Width,
                InitialWindowSize.Height),
            deltaX,
            deltaY);
        _titleBarDragFrameRegistration ??=
            WidgetCompactAnimationCoordinator.Register(ApplyPendingTitleBarDragFrame, HWnd, paceToDisplay: true, onFault: CancelPendingTitleBarDragFrame);
    }

    private void ApplyPendingTitleBarDragFrame()
    {
        if (!IsDragging || _pendingTitleBarDragFrame is not { } frame)
        {
            return;
        }

        // PointerMoved may arrive much faster than DWM can present frames,
        // especially on Win10 with several Acrylic HWNDs. Consume only the
        // latest pointer sample for this frame so snap/group work and native
        // window commits never scale with raw mouse-report frequency.
        _pendingTitleBarDragFrame = null;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            ApplyTitleBarDragFrame(frame);
        }
        finally
        {
            _titleBarDragFrameMetrics?.RecordUpdate(
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                WidgetCompactAnimationCoordinator.GetFrameBudgetMilliseconds(HWnd));
        }
    }

    private void ApplyTitleBarDragFrame(PendingTitleBarDragFrame frame)
    {
        if (_isCoordinatedMoveDrag)
        {
            App.Current?.WidgetManager?.UpdateCoordinatedMove(
                HWnd,
                frame.DeltaX,
                frame.DeltaY);
            return;
        }

        if (TryMoveCompactArrangement(frame.ProposedBounds, out _))
        {
            return;
        }

        int currentPointerX = InitialPointerPt.X + frame.DeltaX;
        int currentPointerY = InitialPointerPt.Y + frame.DeltaY;
        double targetScale = Win32Helper.GetDpiScaleForPoint(currentPointerX, currentPointerY);
        RectInt32 crossDpiBounds = WidgetPositioningService.CalculateCrossDpiDragBounds(
            InitialWindowPos,
            InitialWindowSize,
            new PointInt32(InitialPointerPt.X, InitialPointerPt.Y),
            _initialDragDpiScale,
            new PointInt32(currentPointerX, currentPointerY),
            targetScale);

        // Resolve the merge candidate first: while the pointer rests on a
        // joinable target, edge snapping is suspended so the two intents
        // (align beside / stack onto) never fight over the window position.
        bool groupTargetEngaged =
            !IsCompactBoundsStateActive &&
            App.Current?.WidgetManager?.UpdateWidgetGroupDragPreview(
                Config.Id,
                new PointInt32(currentPointerX, currentPointerY)) == true;
        RectInt32 snappedBounds =
            App.Current?.ResizeGuideOverlay.UpdateGuidesAndSnapForDrag(
                crossDpiBounds,
                suspendSnap: groupTargetEngaged || Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu))
            ?? crossDpiBounds;
        ApplyWindowBounds(
            snappedBounds.X,
            snappedBounds.Y,
            snappedBounds.Width,
            snappedBounds.Height,
            persist: false,
            updateConfig: false);
    }

    private void FlushPendingTitleBarDragFrame()
    {
        if (CallbackDepth.Depth == 0)
        {
            ApplyPendingTitleBarDragFrame();
        }
        CancelPendingTitleBarDragFrame();
        CompleteBoundsInteractionFrameMetrics(ref _titleBarDragFrameMetrics, "drag");
    }

    /// <summary>
    /// Physical bounds the window had when the current title drag began;
    /// a drag-merge undo returns the widget here.
    /// </summary>
    private RectInt32 GetTitleBarDragOriginBounds() =>
        new(
            InitialWindowPos.X,
            InitialWindowPos.Y,
            InitialWindowSize.Width,
            InitialWindowSize.Height);

    private void CancelPendingTitleBarDragFrame()
    {
        _pendingTitleBarDragFrame = null;
        _titleBarDragFrameRegistration?.Dispose();
        _titleBarDragFrameRegistration = null;
    }

    protected void EndWindowDragCore(PointerRoutedEventArgs e)
    {
        if (!IsDragging)
        {
            return;
        }

        FlushPendingTitleBarDragFrame();
        _deferTitleBarDragConfigUpdates = false;
        IsDragging = false;
        bool hasMoved = HasMovedTitleBarDrag;
        FrameworkElement? dragCaptureElement = DragCaptureElement;
        DragCaptureElement = null;
        InteractionBreadcrumbRecorder.Record("drag-end", $"kind={Config.WidgetKind} moved={hasMoved}");
        TryReleasePointerCapture(dragCaptureElement, e, "drag-ended");

        FinishTitleBarDragCore(
            hasMoved,
            "coordinated-drag-ended",
            "drag-ended");
        e.Handled = true;
    }

    /// <summary>
    /// Releases pointer capture without letting a closed Microsoft.UI.Input
    /// pointer abort the rest of a gesture's cleanup. Once the shell was
    /// re-templated during the gesture, the event args hand out Input objects
    /// that are already closed (ObjectDisposedException); the capture left
    /// with that pointer either way, and skipping the remaining teardown here
    /// used to strand the bounds interaction and the desktop-layer restore.
    /// </summary>
    private static void TryReleasePointerCapture(
        UIElement? captureElement,
        PointerRoutedEventArgs e,
        string gesture)
    {
        if (captureElement is null)
        {
            return;
        }

        try
        {
            captureElement.ReleasePointerCapture(e.Pointer);
        }
        catch (Exception ex) when (
            ex is ObjectDisposedException or
            System.Runtime.InteropServices.COMException or
            ArgumentException or
            InvalidOperationException)
        {
            App.Log(
                $"[Interaction] Pointer capture release skipped gesture={gesture} " +
                $"hr=0x{ex.HResult:X8} type={ex.GetType().Name}");
        }
    }

    private void FinishTitleBarDragCore(
        bool hasMoved,
        string coordinatedRestoreReason,
        string normalRestoreReason)
    {
        WidgetShellControl.SetDragHandleToolTipSuppressed(false);
        App? app = App.Current;
        app?.ResizeGuideOverlay.EndDrag();
        WidgetManager? manager = app?.WidgetManager;
        // During capture this window cannot be reordered. A press with no
        // movement can still activate it. Reconcile the live peers after
        // either release or capture loss, once the bounds transaction ends.
        if (manager is not null) UiDispatch.PostAfterCallback(manager.RestorePreferredPeerOrder);

        if (_isCoordinatedMoveDrag &&
            manager?.CompleteCoordinatedMove(HWnd, hasMoved) == true)
        {
            _isCoordinatedMoveDrag = false;
            manager.CancelWidgetGroupDrag(Config.Id);
            HasMovedTitleBarDrag = false;
            manager.RestoreTemporarilyRaisedWidgetsToDesktopLayer(
                coordinatedRestoreReason);
            return;
        }

        _isCoordinatedMoveDrag = false;

        // If the release lands on an armed merge target, cloak the dragged
        // source immediately and skip the redundant drag placement commit and
        // 8-window Z-order bounce; fallback runs only if the merge is rejected.
        if (hasMoved &&
            !IsCompactBoundsStateActive &&
            manager?.IsWidgetGroupDragMergeReady(Config.Id) == true)
        {
            RectInt32 originBounds = GetTitleBarDragOriginBounds();
            RectInt32? mergeFallbackExpandedStart = _expandedInteractionStartBounds;
            RectInt32? mergeFallbackCompactStart = _compactInteractionStartBounds;
            EndWidgetBoundsInteraction();
            DisplayChangeWatcher?.ResumeRestore();
            RestoreBackdropAfterInteraction();
            HasMovedTitleBarDrag = false;
            _ = manager.CompleteWidgetGroupDragAsync(
                Config.Id,
                originBounds,
                onNotMergedFallback: () =>
                {
                    if (!IsClosing)
                    {
                        _expandedInteractionStartBounds = mergeFallbackExpandedStart;
                        _compactInteractionStartBounds = mergeFallbackCompactStart;
                        try
                        {
                            CompleteNonMergedDragPlacementAndRestore(
                                hasMoved: true,
                                normalRestoreReason,
                                endBoundsInteraction: false);
                        }
                        finally
                        {
                            _expandedInteractionStartBounds = null;
                            _compactInteractionStartBounds = null;
                        }
                    }
                });
            return;
        }

        manager?.CancelWidgetGroupDrag(Config.Id);
        HasMovedTitleBarDrag = false;
        CompleteNonMergedDragPlacementAndRestore(
            hasMoved,
            normalRestoreReason,
            endBoundsInteraction: true);
    }

    private void CompleteNonMergedDragPlacementAndRestore(
        bool hasMoved,
        string layerRestoreReason,
        bool endBoundsInteraction)
    {
        try
        {
            if (hasMoved)
            {
                CompleteCompactArrangementDrag();
                RectInt32 finalBounds = GetActualWindowBounds();
                finalBounds = CompleteExpandedWidgetDrag(finalBounds);
                CommitUserPlacementFromWindow(WidgetPlacementSource.Drag);
                if (_targetCollapsed)
                {
                    // The pointer is still resting on the just-dropped capsule; an
                    // immediate Smart hover-expand would look like the placement
                    // snapped back on its own.
                    _suppressHoverExpansionAfterDragUntilPointerExit = true;
                }
            }
        }
        finally
        {
            if (endBoundsInteraction)
            {
                EndWidgetBoundsInteraction();
                DisplayChangeWatcher?.ResumeRestore();
            }
        }

        OnDragEnd(hasMoved);
        if (hasMoved) _stackManager?.NotifyStackPlacementChanged();
        RestoreBackdropAfterInteraction();
        QueueBackdropRefresh();
        App.Current?.WidgetManager?.RestoreTemporarilyRaisedWidgetsToDesktopLayer(
            layerRestoreReason);
    }

    // ── Resize logic ───────────────────────────────────────────

    protected void ResizeBorder_PointerPressedCore(object sender, PointerRoutedEventArgs e)
    {
        if (IsSizeLocked || IsResizing || sender is not FrameworkElement element)
        {
            return;
        }

        string direction = WidgetCompactInteractionPolicy.ResolveResizeDirection(
            IsCompactBoundsStateActive,
            element.Tag as string);
        if (!CanResizeCurrentWidgetState(direction))
        {
            return;
        }

        var properties = e.GetCurrentPoint(element).Properties;
        if (!properties.IsLeftButtonPressed)
        {
            return;
        }

        try
        {
            if (!_resizeGesture.TryStart(() => element.CapturePointer(e.Pointer)))
            {
                return;
            }
        }
        catch (Exception ex) when (
            ex is ObjectDisposedException or
            System.Runtime.InteropServices.COMException or
            ArgumentException or
            InvalidOperationException)
        {
            App.Log(
                $"[Interaction] Resize capture refused hr=0x{ex.HResult:X8} " +
                $"type={ex.GetType().Name}");
            return;
        }

        OnWidgetBoundsInteractionStarting();
        BeginWidgetBoundsInteraction();
        _resizeStartedInCompactBoundsState = IsCompactBoundsStateActive;
        InteractionBreadcrumbRecorder.Record(
            "resize-start",
            $"kind={Config.WidgetKind} compact={_resizeStartedInCompactBoundsState}");
        // Per-commit config sync from AppWindow.Changed would fight the
        // frame-coordinator cadence; the final bounds are persisted once in
        // ResizeBorder_PointerReleasedCore instead.
        _deferInteractiveResizeConfigUpdates = true;
        ResizeDirection = direction;
        DisplayChangeWatcher?.SuppressRestore();
        OnResizeStart();
        if (!Win32Helper.TryGetPointerScreenPoint(HWnd, RootElement, e, out InitialPointerPt))
        {
            Win32Helper.GetCursorPos(out InitialPointerPt);
        }
        RectInt32 initialBounds = GetActualWindowBounds();
        InitialWindowPos = new PointInt32(initialBounds.X, initialBounds.Y);
        InitialWindowSize = new SizeInt32(initialBounds.Width, initialBounds.Height);
        double initScale = Win32Helper.GetDpiScaleForPoint(InitialPointerPt.X, InitialPointerPt.Y);
        _initialDragDpiScale = double.IsFinite(initScale) && initScale > 0 ? initScale : 1.0;
        _interactiveResizeMinimumSize = GetPhysicalMinimumWindowSize(
            initialBounds.X,
            initialBounds.Y,
            initialBounds.Width,
            initialBounds.Height);
        if (!_resizeStartedInCompactBoundsState)
        {
            _interactiveResizeMinimumSize = ApplyExpandedCapsuleFloor(_interactiveResizeMinimumSize);
        }
        _gridResize = !_resizeStartedInCompactBoundsState && SettingsService.Settings.WidgetShell.FileGridSnapEnabled
            ? CaptureFileGrid(initialBounds) : null;
        _gridLatch = default;
        BeginInteractiveResizePerformanceSession();
        SimplifyBackdropForInteraction();
        App.Current.ResizeGuideOverlay.BeginResize(HWnd, RootElement);
        e.Handled = true;
    }

    protected void ResizeBorder_PointerMovedCore(object sender, PointerRoutedEventArgs e)
    {
        if (!IsResizing)
        {
            return;
        }

        if (Win32Helper.TryGetPointerScreenPoint(HWnd, RootElement, e, out var currentPt) ||
            Win32Helper.GetCursorPos(out currentPt))
        {
            QueueInteractiveResizePointer(new PointInt32(currentPt.X, currentPt.Y));
        }
        e.Handled = true;
    }

    private FileGridResize? _gridResize;
    private FileGridLatch _gridLatch;
    private RectInt32? _gridWorkArea;
    private protected virtual FileGridResize? CaptureFileGrid(RectInt32 bounds) => null;
    private protected virtual void ShowGridSize((double Columns, double Rows)? size) { }

    private RectInt32 ResolveInteractiveResizeBounds(PointInt32 currentPt)
    {
        int deltaX = currentPt.X - InitialPointerPt.X;
        int deltaY = currentPt.Y - InitialPointerPt.Y;

        int newWidth = InitialWindowSize.Width;
        int newHeight = InitialWindowSize.Height;
        int newX = InitialWindowPos.X;
        int newY = InitialWindowPos.Y;

        // The gesture keeps the bounds math of the state it started in. An
        // expansion landing mid-gesture must not move a capsule resize onto
        // the expanded math, which pins the height to the capsule height
        // captured at press and is then persisted as the expanded size.
        if (_resizeStartedInCompactBoundsState)
        {
            var limits = GetCompactPhysicalWidthLimits();
            if (ResizeDirection == "Right")
            {
                newWidth = Math.Clamp(InitialWindowSize.Width + deltaX, limits.MinWidth, limits.MaxWidth);
            }
            else if (ResizeDirection == "Left")
            {
                int rightEdge = InitialWindowPos.X + InitialWindowSize.Width;
                newWidth = Math.Clamp(InitialWindowSize.Width - deltaX, limits.MinWidth, limits.MaxWidth);
                newX = rightEdge - newWidth;
            }

            var compactProposed = new RectInt32(newX, newY, newWidth, newHeight);
            var compactSnapped = App.Current.ResizeGuideOverlay.UpdateGuidesAndSnap(
                compactProposed,
                ResizeDirection,
                limits.MinWidth,
                limits.MaxWidth,
                bypass: Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu));
            return compactSnapped;
        }

        var overlay = App.Current.ResizeGuideOverlay;
        if (_gridResize is { } captured)
        {
            var display = overlay.ResizeDisplay(currentPt);
            if (!_gridWorkArea.Equals(display.WorkArea) || Math.Abs(display.Scale - captured.Scale) > .0001)
            {
                _gridLatch = default;
                _gridWorkArea = display.WorkArea;
                _gridResize = captured.AtScale(display.Scale);
                if (display.WorkArea is { } area)
                    _interactiveResizeMinimumSize = ApplyExpandedCapsuleFloor(
                        GetPhysicalMinimumWindowSize(area.X, area.Y, area.Width, area.Height));
            }
        }
        SizeInt32 minSize = _interactiveResizeMinimumSize;

        if (ResizeDirection.Contains("Right"))
        {
            newWidth = Math.Max(minSize.Width, InitialWindowSize.Width + deltaX);
        }
        else if (ResizeDirection.Contains("Left"))
        {
            int rightEdge = InitialWindowPos.X + InitialWindowSize.Width;
            newWidth = Math.Max(minSize.Width, InitialWindowSize.Width - deltaX);
            newX = rightEdge - newWidth;
        }

        if (ResizeDirection.Contains("Bottom"))
        {
            newHeight = Math.Max(minSize.Height, InitialWindowSize.Height + deltaY);
        }
        else if (ResizeDirection.Contains("Top"))
        {
            int bottomEdge = InitialWindowPos.Y + InitialWindowSize.Height;
            newHeight = Math.Max(minSize.Height, InitialWindowSize.Height - deltaY);
            newY = bottomEdge - newHeight;
        }

        var proposed = new RectInt32(newX, newY, newWidth, newHeight);
        bool bypass = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu);
        var snapped = overlay.UpdateGuidesAndSnap(proposed, ResizeDirection, minimumWidth: minSize.Width,
            minimumHeight: minSize.Height, bypass: bypass);
        if (_gridResize is { } grid)
        {
            if (bypass) _gridLatch = default;
            else
                snapped = grid.Snap(snapped, ResizeDirection, minSize.Width, minSize.Height,
                    overlay.ResizeXMatched || deltaX == 0, overlay.ResizeYMatched || deltaY == 0, _gridWorkArea, ref _gridLatch);
            ShowGridSize(bypass ? null : grid.Measure(snapped));
        }
        return AnchorExpandedResizeBounds(snapped);
    }

    private void CommitInteractiveResizeBounds(Action releaseCapture)
    {
        _resizeGesture.Finish(
            () =>
            {
                // Commit the displayed geometry. Never run a second rounding policy on release.
                FlushPendingInteractiveResizeBounds();
                return GetActualWindowBounds();
            },
            PersistCompletedWidgetResize,
            () =>
            {
                if (_gridResize.HasValue) ShowGridSize(null);
                _gridLatch = default;
                _gridResize = null;
                _gridWorkArea = null;
                _resizeStartedInCompactBoundsState = false;
                _deferInteractiveResizeConfigUpdates = false;
                try
                {
                    releaseCapture();
                }
                finally
                {
                    CompleteWidgetResizeGesture();
                }
            });
    }

    protected void ResizeBorder_PointerReleasedCore(object sender, PointerRoutedEventArgs e)
    {
        if (!IsResizing || sender is not FrameworkElement element)
        {
            return;
        }

        e.Handled = true;
        CommitInteractiveResizeBounds(() => TryReleasePointerCapture(element, e, "resize-released"));
    }

    /// <summary>
    /// Gesture teardown shared by the released and capture-lost paths.
    /// </summary>
    private void CompleteWidgetResizeGesture()
    {
        InteractionBreadcrumbRecorder.Record("resize-end", $"kind={Config.WidgetKind}");
        App.Current.ResizeGuideOverlay.EndResize();
        ResizeDirection = string.Empty;
        EndWidgetBoundsInteraction();
        OnResizeEnd();
        _stackManager?.NotifyStackPlacementChanged();
        EndInteractiveResizePerformanceSession();
        DisplayChangeWatcher?.ResumeRestore();
        RestoreBackdropAfterInteraction();
        QueueBackdropRefresh();
    }

    /// <summary>
    /// Handles PointerCaptureLost for resize borders.  If the system steals
    /// pointer capture mid-resize (e.g., alt-tab, UAC, tablet mode), the
    /// PointerReleased event never fires and the resize guide highlights
    /// would be leaked forever.  This method ensures cleanup.
    /// </summary>
    protected void ResizeBorder_PointerCaptureLostCore(object sender, PointerRoutedEventArgs e)
    {
        if (!IsResizing)
        {
            return;
        }

        e.Handled = true;
        CommitInteractiveResizeBounds(static () => { });
    }

    protected InputSystemCursorShape GetResizeCursorShapeForCurrentState(string? direction)
    {
        string resolvedDirection = WidgetCompactInteractionPolicy.ResolveResizeDirection(
            IsCompactBoundsStateActive,
            direction);
        if (IsSizeLocked || !CanResizeCurrentWidgetState(resolvedDirection))
        {
            return InputSystemCursorShape.Arrow;
        }

        return resolvedDirection switch
        {
            "Left" or "Right" => InputSystemCursorShape.SizeWestEast,
            "Top" or "Bottom" => InputSystemCursorShape.SizeNorthSouth,
            "TopLeft" or "BottomRight" => InputSystemCursorShape.SizeNorthwestSoutheast,
            "TopRight" or "BottomLeft" => InputSystemCursorShape.SizeNortheastSouthwest,
            _ => InputSystemCursorShape.Arrow
        };
    }

    /// <summary>
    /// Handles PointerCaptureLost for drag-move.  Same rationale as
    /// ResizeBorder_PointerCaptureLostCore — ensures EndDrag is called
    /// even when the system steals pointer capture mid-drag.
    /// </summary>
    protected void DragPointerCaptureLostCore(object sender, PointerRoutedEventArgs e)
    {
        if (!IsDragging)
        {
            return;
        }

        FlushPendingTitleBarDragFrame();
        _deferTitleBarDragConfigUpdates = false;
        IsDragging = false;
        bool hasMoved = HasMovedTitleBarDrag;
        DragCaptureElement = null;

        FinishTitleBarDragCore(
            hasMoved,
            "coordinated-drag-capture-lost",
            "drag-capture-lost");
        e.Handled = true;
    }

    // ── Interaction layer helpers ──────────────────────────────

    private WidgetInteraction? _groupPickerInteraction;

    protected void BeginInteractionLayer(string reason, bool elevate = true)
    {
        BeginCompactInteraction();
        _groupPickerInteraction ??= App.Current.WidgetManager?.BeginWidgetInteraction(reason);
        if (elevate)
        {
            ElevateForInteraction();
        }
    }

    protected void ReleaseInteractionLayer(string reason)
    {
        EndCompactInteraction();
        Interlocked.Exchange(ref _groupPickerInteraction, null)?.Dispose();
        // While the tray raised session is alive its restore monitor owns the
        // layer; outside a session this window restores itself.
        if (App.Current.WidgetManager is { WidgetsRaisedFromTray: true })
        {
            return;
        }

        RestoreDesktopLayer();
    }

    // ── Chained flyout handoff ───────────────────────────────

    /// <summary>
    /// Holds the compact and widget-manager interaction leases across a
    /// chained flyout transition, where one flyout closes and a successor
    /// opens on a later dispatcher turn (for example a context menu handing
    /// off to the foreground color picker). The lease intentionally does not
    /// elevate; the successor flyout's own show path owns Z-order.
    /// </summary>
    protected IDisposable AcquireFlyoutHandoff(string reason)
    {
        BeginCompactInteraction();
        return new FlyoutInteractionHandoff(this, App.Current.WidgetManager?.BeginWidgetInteraction(reason));
    }

    protected void QueueInteractionGuardedShow(
        IDisposable? interactionHandoff,
        Func<Task> showAsync)
    {
        if (DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                // The show delegate acquires its own interaction (see the
                // window-level flyout show helpers) before this handoff is
                // released, so a grouped Smart capsule cannot collapse
                // between the two flyouts.
                await showAsync();
            }
            catch (Exception ex)
            {
                App.Log($"{LogPrefix} Queued flyout failed: {ex}");
            }
            finally
            {
                interactionHandoff?.Dispose();
            }
        }))
        {
            return;
        }

        interactionHandoff?.Dispose();
    }

    private sealed class FlyoutInteractionHandoff(WidgetWindowBase host, WidgetInteraction? interaction) : IDisposable
    {
        private WidgetWindowBase? _owner = host;

        public void Dispose()
        {
            WidgetWindowBase? owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            owner.EndCompactInteraction();
            interaction?.Dispose();
        }
    }

    // ── Tray animation helpers ─────────────────────────────────

    private WidgetAnimationOptions? _trayAnimationOptionsOverride;

    protected WidgetAnimationOptions GetEffectiveTrayAnimationOptions() =>
        _trayAnimationOptionsOverride ?? WidgetAnimationSettings.From(SettingsService.Settings);

    protected void SetTrayAnimationOptionsOverrideCore(WidgetAnimationOptions? optionsOverride)
    {
        _trayAnimationOptionsOverride = optionsOverride;
    }

    protected WidgetTrayAnimationProfile GetTrayAnimationProfile(bool isShowing = true)
    {
        // DeskBox exposes its own explicit tray show/hide animation toggle
        // (EffectNone = off). Keep v1.5.9 parity so turning off global Windows
        // UI animations does not silently break DeskBox's explicit tray
        // animation setting (#1261), while still honoring High Contrast.
        return TrayAnimation.CreateProfile(
            GetEffectiveTrayAnimationOptions(),
            isShowing,
            !WindowsCompatibilityService.IsHighContrast);
    }

    protected WidgetTrayAnimationProfile GetSingleWidgetAnimationProfile(bool isShowing)
    {
        return TrayAnimation.CreateSingleWidgetLifecycleProfile(
            GetEffectiveTrayAnimationOptions(),
            isShowing,
            !WindowsCompatibilityService.IsHighContrast);
    }

    protected void LogTrayWindow(string message)
    {
        App.LogVerbose(Diagnostics.FormatTrayWindowMessage(message));
    }

    // ── Cleanup ────────────────────────────────────────────────
}
