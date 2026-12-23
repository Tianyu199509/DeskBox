using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private static readonly UIntPtr GroupWheelSubclassId = new(0xDDB4);
    private bool _groupingInitialized;
    private bool _groupPickerInteractionOpen;
    private IDisposable? _groupDetachCompactInteractionLease;
    private string? _groupDetachDragMemberId;
    private int _groupDetachDragOffsetX;
    private int _groupDetachDragOffsetY;
    private double _groupDetachStartDpiScale = 1.0;
    private SizeInt32 _groupDetachPreviewSize;
    private CancellationTokenSource? _groupDetachPreviewCancellation;
    private WidgetDetachPlacementPreviewWindow? _groupDetachPlacementPreview;
    private bool _groupDetachCommitInProgress;
    private volatile bool _groupDetachDragCanceled;
    private bool _groupDetachPreviewWarmupQueued;
    private Microsoft.UI.Xaml.Input.PointerEventHandler? _groupDetachPreviewPointerHandler;
    private Win32Helper.SubclassProc? _groupWheelSubclassProc;
    private bool _isGroupWheelSubclassInstalled;
    private bool _nativeGroupWheelEnabled;
    private bool _nativeCompactGroupWheelEnabled;

    protected void InitializeWidgetGrouping()
    {
        if (_groupingInitialized)
        {
            return;
        }

        _groupingInitialized = true;
        WidgetShellControl.StackInputBlocked = () => IsClosing || IsDragging || IsResizing ||
            _groupPickerInteractionOpen || _groupDetachDragMemberId is not null || HasBlockingFlyoutOpen();
        InstallGroupWheelSubclass();
        WidgetShellControl.GroupMemberInvoked += WidgetShellControl_GroupMemberInvoked;
        WidgetShellControl.GroupMemberRemoveRequested += WidgetShellControl_GroupMemberRemoveRequested;
        WidgetShellControl.GroupMemberDetachRequested += WidgetShellControl_GroupMemberDetachRequested;
        WidgetShellControl.GroupMemberDetachDragStarted += WidgetShellControl_GroupMemberDetachDragStarted;
        WidgetShellControl.GroupMemberDetachDragCompleted += WidgetShellControl_GroupMemberDetachDragCompleted;
        WidgetShellControl.GroupMemberDetachPreviewUpdated += WidgetShellControl_GroupMemberDetachPreviewUpdated;
        WidgetShellControl.GroupMemberReorderRequested += WidgetShellControl_GroupMemberReorderRequested;
        WidgetShellControl.GroupDissolveRequested += WidgetShellControl_GroupDissolveRequested;
        WidgetShellControl.GroupPickerOpened += WidgetShellControl_GroupPickerOpened;
        WidgetShellControl.GroupPickerClosed += WidgetShellControl_GroupPickerClosed;
        _groupDetachPreviewPointerHandler = WidgetShellControl_GroupTitlePointerPressed;
        WidgetShellControl.AddHandler(
            Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
            _groupDetachPreviewPointerHandler,
            handledEventsToo: true);

        if (App.Current.WidgetManager is { } manager)
        {
            _stackManager = manager;
            manager.StackPlacementChanged += QueueStackHostRefresh;
            manager.WidgetGroupsChanged += WidgetManager_WidgetGroupsChanged;
        }

        RefreshWidgetGroupPresentation();
    }

    public void PrewarmGroupDropPreview()
    {
        WidgetShellControl.PrewarmGroupDropPreview();
    }

    public void SetGroupDropPreview(WidgetGroupDropPreviewState state)
    {
        WidgetShellControl.SetGroupDropPreview(state);
    }

    /// <summary>
    /// Shrinks this window into a crisp GPU thumbnail around the pointer grab
    /// anchor while hovering a joinable merge target.
    /// </summary>
    public void SetGroupDragSourcePreview(
        bool active,
        double anchorNormalizedX = 0.5,
        double anchorNormalizedY = 0.06)
    {
        WidgetShellControl.SetGroupDragSourcePreview(
            active,
            anchorNormalizedX,
            anchorNormalizedY);
    }

    public void SetGroupDragSourceCommitting(bool committing)
    {
        WidgetShellControl.SetGroupDragSourceCommitting(committing);
    }

    /// <summary>
    /// Drops every optimistic group-gesture state (wheel cursor, wheel
    /// accumulator, hover flags) after the group surface was interrupted by a
    /// stow, member removal or dissolve. Callers run on the UI thread.
    /// </summary>
    internal void NotifyGroupInteractionInterrupted()
    {
        WidgetShellControl.NotifyGroupInteractionInterrupted();
    }

    public RectInt32? GetGroupMergeTitleScreenBounds() =>
        GetElementScreenBounds(WidgetShellControl.GroupMergeTitleTargetElement);

    public RectInt32? GetGroupMergeSurfaceScreenBounds() =>
        GetElementScreenBounds(WidgetShellControl.GroupMergeSurfaceElement);

    private RectInt32? GetElementScreenBounds(Microsoft.UI.Xaml.FrameworkElement? element)
    {
        if (element?.XamlRoot is null ||
            element.ActualWidth <= 0 ||
            element.ActualHeight <= 0)
        {
            return null;
        }

        try
        {
            Windows.Foundation.Rect rect = element.TransformToVisual(null)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            double scale = element.XamlRoot.RasterizationScale;
            PointInt32 windowPosition = AppWindow.Position;
            int left = windowPosition.X + (int)Math.Floor(rect.Left * scale);
            int top = windowPosition.Y + (int)Math.Floor(rect.Top * scale);
            int right = windowPosition.X + (int)Math.Ceiling(rect.Right * scale);
            int bottom = windowPosition.Y + (int)Math.Ceiling(rect.Bottom * scale);
            return new RectInt32(
                left,
                top,
                Math.Max(1, right - left),
                Math.Max(1, bottom - top));
        }
        catch
        {
            return null;
        }
    }

    protected void CleanupWidgetGrouping()
    {
        if (!_groupingInitialized)
        {
            return;
        }

        _groupingInitialized = false;
        if (_stackManager is { } stackManager)
        {
            stackManager.StackPlacementChanged -= QueueStackHostRefresh;
            _stackManager = null;
        }
        WidgetShellControl.StackInputBlocked = null;
        CloseGroupDetachPlacementPreview();
        RemoveGroupWheelSubclass();
        WidgetShellControl.GroupMemberInvoked -= WidgetShellControl_GroupMemberInvoked;
        WidgetShellControl.GroupMemberRemoveRequested -= WidgetShellControl_GroupMemberRemoveRequested;
        WidgetShellControl.GroupMemberDetachRequested -= WidgetShellControl_GroupMemberDetachRequested;
        WidgetShellControl.GroupMemberDetachDragStarted -= WidgetShellControl_GroupMemberDetachDragStarted;
        WidgetShellControl.GroupMemberDetachDragCompleted -= WidgetShellControl_GroupMemberDetachDragCompleted;
        WidgetShellControl.GroupMemberDetachPreviewUpdated -= WidgetShellControl_GroupMemberDetachPreviewUpdated;
        WidgetShellControl.GroupMemberReorderRequested -= WidgetShellControl_GroupMemberReorderRequested;
        WidgetShellControl.GroupDissolveRequested -= WidgetShellControl_GroupDissolveRequested;
        WidgetShellControl.GroupPickerOpened -= WidgetShellControl_GroupPickerOpened;
        WidgetShellControl.GroupPickerClosed -= WidgetShellControl_GroupPickerClosed;
        if (_groupDetachPreviewPointerHandler is not null)
        {
            WidgetShellControl.RemoveHandler(
                Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
                _groupDetachPreviewPointerHandler);
            _groupDetachPreviewPointerHandler = null;
        }

        if (App.Current?.WidgetManager is { } manager)
        {
            manager.WidgetGroupsChanged -= WidgetManager_WidgetGroupsChanged;
        }

        if (_groupPickerInteractionOpen)
        {
            _groupPickerInteractionOpen = false;
            ReleaseInteractionLayer("widget-group-picker-cleanup");
        }

        ClearGroupDetachDragAnchor();
        StopGroupDetachPreviewPolling();
        if (!_groupDetachCommitInProgress)
        {
            CloseGroupDetachPlacementPreview();
        }
        _nativeGroupWheelEnabled = false;
        _nativeCompactGroupWheelEnabled = false;
    }

    private void InstallGroupWheelSubclass()
    {
        if (_isGroupWheelSubclassInstalled || HWnd == IntPtr.Zero)
        {
            return;
        }

        _groupWheelSubclassProc ??= CallbackDepth.WrapSubclassProc(GroupWheelSubclassProc);
        _isGroupWheelSubclassInstalled = Win32Helper.SetWindowSubclass(
            HWnd,
            _groupWheelSubclassProc,
            GroupWheelSubclassId,
            UIntPtr.Zero);
        App.LogVerbose(
            $"[WidgetGroup] Native wheel hook hwnd=0x{HWnd.ToInt64():X} " +
            $"installed={_isGroupWheelSubclassInstalled}");
    }

    private void RemoveGroupWheelSubclass()
    {
        if (!_isGroupWheelSubclassInstalled ||
            _groupWheelSubclassProc is null ||
            HWnd == IntPtr.Zero)
        {
            return;
        }

        Win32Helper.RemoveWindowSubclass(
            HWnd,
            _groupWheelSubclassProc,
            GroupWheelSubclassId);
        _isGroupWheelSubclassInstalled = false;
    }

    private IntPtr GroupWheelSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData)
    {
        try
        {
            if (message == Win32Helper.WM_NCHITTEST && IsStackGutterGap(lParam))
            {
                return new IntPtr(-1); // HTTRANSPARENT
            }

            if (message == Win32Helper.WM_MOUSEWHEEL &&
                TryQueueNativeGroupWheel(wParam, lParam))
            {
                return IntPtr.Zero;
            }

            if (message == Win32Helper.WM_NCDESTROY)
            {
                RemoveGroupWheelSubclass();
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Native wheel hook failed: {ex}");
        }

        return Win32Helper.DefSubclassProc(
            hWnd,
            message,
            wParam,
            lParam);
    }

    private bool TryQueueNativeGroupWheel(UIntPtr wParam, IntPtr lParam)
    {
        int delta = unchecked((short)(wParam.ToUInt64() >> 16));
        long packedPoint = lParam.ToInt64();
        var clientPoint = new Win32Helper.POINT
        {
            X = unchecked((short)(packedPoint & 0xFFFF)),
            Y = unchecked((short)((packedPoint >> 16) & 0xFFFF))
        };
        if ((!_nativeGroupWheelEnabled && !_nativeCompactGroupWheelEnabled) ||
            delta == 0 ||
            !Win32Helper.ScreenToClient(HWnd, ref clientPoint))
        {
            return false;
        }

        double scale = Win32Helper.GetDpiScaleForWindow(
            HWnd,
            xamlRoot: null);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1;
        }

        bool isCollapsed = WidgetShellControl.IsCollapsed;
        bool isRtl = RootElement.FlowDirection == Microsoft.UI.Xaml.FlowDirection.RightToLeft;
        var logicalPoint = new Windows.Foundation.Point(
            (isRtl ? Math.Max(0, AppWindow.Size.Width - clientPoint.X) : clientPoint.X) / scale,
            clientPoint.Y / scale);
        if (!isCollapsed && WidgetShellControl.IsStackVisible)
        {
            return _nativeGroupWheelEnabled && RootElement.IsLoaded &&
                WidgetShellControl.HandleNativeStackWheel(RootElement, logicalPoint, delta,
                    (wParam.ToUInt64() & 0x007F) != 0);
        }

        if (isCollapsed)
        {
            int compactLeftZoneWidth = Math.Max(
                1,
                (int)Math.Ceiling(60 * scale));
            bool inPhysicalZone = isRtl
                ? clientPoint.X >= Math.Max(0, AppWindow.Size.Width - compactLeftZoneWidth) &&
                  clientPoint.X <= AppWindow.Size.Width
                : clientPoint.X >= 0 && clientPoint.X <= compactLeftZoneWidth;
            if (!_nativeCompactGroupWheelEnabled ||
                clientPoint.Y < 0 ||
                !inPhysicalZone ||
                clientPoint.Y > AppWindow.Size.Height ||
                (RootElement.IsLoaded &&
                 !WidgetShellControl.IsPointOverCompactGroupWheelZone(RootElement, logicalPoint)))
            {
                return false;
            }
        }
        else
        {
            int titleHeightPixels = ResolveExpandedGroupWheelTitleHeightPixels(
                WidgetShellControl.ActualTitleBarHeight,
                scale);
            if (!_nativeGroupWheelEnabled ||
                clientPoint.X < 0 ||
                clientPoint.Y < 0 ||
                clientPoint.X > AppWindow.Size.Width ||
                clientPoint.Y > titleHeightPixels ||
                (RootElement.IsLoaded &&
                 !WidgetShellControl.IsPointOverGroupTitleBar(RootElement, logicalPoint)))
            {
                return false;
            }
        }

        int capturedX = clientPoint.X;
        int capturedY = clientPoint.Y;
        return DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                var queuedLogicalPoint = new Windows.Foundation.Point(
                    capturedX / scale,
                    capturedY / scale);
                if (WidgetShellControl.IsPointOverGroupTitleBar(
                        RootElement,
                        queuedLogicalPoint))
                {
                    WidgetShellControl.HandleNativeGroupTitleWheel(delta);
                }
                else if (WidgetShellControl.IsPointOverCompactGroupWheelZone(
                        RootElement,
                        queuedLogicalPoint))
                {
                    WidgetShellControl.HandleNativeCompactGroupWheel(delta);
                }
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetGroup] Queued native wheel failed: {ex}");
            }
        });
    }

    internal static int ResolveExpandedGroupWheelTitleHeightPixels(
        double actualTitleBarHeightDip,
        double dpiScale)
    {
        const double FallbackTitleBarHeightDip = 40.0;
        double effectiveDip = double.IsFinite(actualTitleBarHeightDip) && actualTitleBarHeightDip > 0.5
            ? actualTitleBarHeightDip
            : FallbackTitleBarHeightDip;
        double safeScale = double.IsFinite(dpiScale) && dpiScale > 0
            ? dpiScale
            : 1.0;
        return Math.Max(1, (int)Math.Ceiling(effectiveDip * safeScale));
    }

    protected void RefreshWidgetGroupPresentation(
        bool animateIdentity = false,
        WidgetGroupSwitchOrigin origin = WidgetGroupSwitchOrigin.Programmatic,
        bool forward = true)
    {
        WidgetGroupPresentation? presentation =
            App.Current?.WidgetManager?.GetWidgetGroupPresentation(Config.Id);
        _nativeGroupWheelEnabled =
            presentation is { WheelSwitchEnabled: true } &&
            presentation.Members.Count > 1;
        _nativeCompactGroupWheelEnabled =
            presentation is not null &&
            presentation.Members.Count > 1;
        Diagnostics.SetSurfaceId(presentation?.SurfaceId);
        WidgetShellControl.SetGroupPresentation(
            presentation,
            animateIdentity,
            origin,
            forward);
        OnWidgetGroupPresentationChanged(presentation);
        QueueStackHostRefresh();
    }

    protected virtual void OnWidgetGroupPresentationChanged(
        WidgetGroupPresentation? presentation)
    {
    }

    protected void SynchronizeWidgetGroupLayout()
    {
        WidgetManager? manager = App.Current?.WidgetManager;
        manager?.SynchronizeGroupLayoutFromMember(Config);
        manager?.CaptureCurrentTopologyLayout(Config);
    }

    private void WidgetManager_WidgetGroupsChanged()
    {
        if (IsClosing)
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            RefreshWidgetGroupState();
        }
        else
        {
            DispatcherQueue.TryEnqueue(RefreshWidgetGroupState);
        }
    }

    private void RefreshWidgetGroupState()
    {
        RefreshWidgetGroupPresentation();
        if (!_collapseInitialized || IsClosing)
        {
            return;
        }

        // Group members share one persistent window. A behavior change or an
        // in-place member switch replaces Config without recreating that host,
        // so refresh the effective behavior and its hover recovery explicitly.
        SynchronizeCompactStateAfterMemberSwitch();
        if (_lastEffectiveCollapseBehavior != EffectiveCollapseBehavior)
        {
            ApplyCompactTooltips();
            ApplyEffectiveCollapseBehavior(animate: true);
            return;
        }

        StartCompactHoverRecoveryProbe();
        SynchronizeCompactHoverFromCurrentCursor();
    }

    private async void WidgetShellControl_GroupMemberInvoked(
        object? sender,
        WidgetGroupMemberEventArgs e)
    {
        if (App.Current?.WidgetManager is not { } manager)
        {
            return;
        }

        bool succeeded = false;
        try
        {
            // Selecting the currently visible member while another one is
            // still loading is a valid request to cancel that pending switch.
            succeeded = await manager.SwitchWidgetGroupMemberAsync(
                e.WidgetId,
                e.Origin,
                e.PreferredForward);
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Switch failed target={e.WidgetId}: {ex}");
        }
        finally
        {
            WidgetShellControl.NotifyGroupMemberInvocationCompleted(
                e.WidgetId,
                succeeded,
                e.TabSelectionRequestVersion);
        }
    }

    private async void WidgetShellControl_GroupMemberRemoveRequested(
        object? sender,
        WidgetGroupMemberEventArgs e)
    {
        if (App.Current?.WidgetManager is { } manager)
        {
            try
            {
                await manager.RemoveWidgetFromGroupAsync(e.WidgetId, revealStandalone: true);
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetGroup] Remove member failed id={e.WidgetId}: {ex}");
            }
        }
    }

    private async void WidgetShellControl_GroupMemberDetachRequested(
        object? sender,
        WidgetGroupMemberEventArgs e)
    {
        // None is also the native result for Esc/canceled drags. Only a
        // normal release outside the whole window may separate a member.
        if (_groupDetachDragCanceled || Win32Helper.IsKeyDown(0x1B) ||
            Win32Helper.IsAnyMouseButtonDown())
        {
            ClearGroupDetachDragAnchor();
            CloseGroupDetachPlacementPreview();
            e.Complete(false);
            return;
        }
        if (!Win32Helper.GetCursorPos(out Win32Helper.POINT cursor))
        {
            ClearGroupDetachDragAnchor();
            CloseGroupDetachPlacementPreview();
            e.Complete(false);
            return;
        }

        bool isOutside = e.IsTabsLiveDrag || IsCursorOutsideGroupWindow(cursor);
        PointInt32? detachedPosition = TryResolveDetachedPosition(
            e.WidgetId,
            cursor);
        if (!isOutside ||
            detachedPosition is null ||
            App.Current?.WidgetManager is not { } manager)
        {
            ClearGroupDetachDragAnchor();
            CloseGroupDetachPlacementPreview();
            e.Complete(false);
            return;
        }

        _groupDetachCommitInProgress = true;
        StopGroupDetachPreviewPolling();
        double dropDpiScale = Win32Helper.GetDpiScaleForPoint(cursor.X, cursor.Y);
        if (!double.IsFinite(dropDpiScale) || dropDpiScale <= 0)
        {
            dropDpiScale = _groupDetachStartDpiScale > 0 ? _groupDetachStartDpiScale : 1.0;
        }
        SizeInt32 previewSize = _groupDetachPreviewSize is { Width: > 0, Height: > 0 }
            ? _groupDetachPreviewSize
            : AppWindow.Size;
        if (_groupDetachStartDpiScale > 0 && Math.Abs(dropDpiScale - _groupDetachStartDpiScale) > 0.05)
        {
            double ratio = dropDpiScale / _groupDetachStartDpiScale;
            previewSize = new SizeInt32(
                Math.Max(1, (int)Math.Round(previewSize.Width * ratio)),
                Math.Max(1, (int)Math.Round(previewSize.Height * ratio)));
        }
        var detachedBounds = new RectInt32(
            detachedPosition.Value.X,
            detachedPosition.Value.Y,
            previewSize.Width,
            previewSize.Height);
        _groupDetachPlacementPreview?.MarkCommitted(detachedBounds);
        ClearGroupDetachDragAnchor();
        bool detached = false;
        try
        {
            detached = await manager.RemoveWidgetFromGroupAsync(
                e.WidgetId,
                revealStandalone: true,
                detachedPosition: detachedPosition);
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetGroup] Drag detach failed id={e.WidgetId}: {ex}");
        }
        finally
        {
            _groupDetachCommitInProgress = false;
            WidgetDetachPlacementPreviewWindow? preview =
                _groupDetachPlacementPreview;
            _groupDetachPlacementPreview = null;
            // The standalone widget has presented its first frame by now; the
            // silhouette fades out over it rather than vanishing.
            preview?.Hide();
            ReleaseGroupDetachCompactInteractionLease();
            e.Complete(detached);
        }
    }

    private void WidgetShellControl_GroupMemberDetachDragStarted(
        object? sender,
        WidgetGroupMemberEventArgs e)
    {
        _groupDetachDragCanceled = false;
        WidgetManager? manager = App.Current?.WidgetManager;
        manager?.CancelWidgetSurfaceSwitch(Config.Id);
        if (!Win32Helper.GetCursorPos(out Win32Helper.POINT cursor))
        {
            ClearGroupDetachDragAnchor();
            return;
        }

        double dpiScale = Win32Helper.GetDpiScaleForPoint(cursor.X, cursor.Y);
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
        {
            dpiScale = RootElement.XamlRoot?.RasterizationScale ?? 1.0;
        }

        SizeInt32 previewSize = manager?.ResolveDetachedMemberPhysicalSize(
            e.WidgetId,
            dpiScale,
            AppWindow.Size) ?? AppWindow.Size;
        _groupDetachDragMemberId = e.WidgetId;
        _groupDetachPreviewSize = previewSize;
        _groupDetachStartDpiScale = dpiScale;
        _groupDetachCompactInteractionLease ??= AcquireCompactInteraction("group-detach-drag");
        // Anchor the cursor horizontally centered on the preview's simulated
        // title strip so dragging a right-side tab never projects a wide box
        // far off to the left.
        _groupDetachDragOffsetX = Math.Max(24, previewSize.Width / 2);
        _groupDetachDragOffsetY = Math.Clamp(
            (int)Math.Round(19 * dpiScale),
            12,
            Math.Max(12, previewSize.Height / 2));
        if (e.IsTabsLiveDrag)
        {
            PrepareTabsGroupDetachPlacementPreview();
        }
        else
        {
            StartGroupDetachPlacementPreview(cursor);
        }
    }

    private void PrepareTabsGroupDetachPlacementPreview()
    {
        CloseGroupDetachPlacementPreview();
        _groupDetachCommitInProgress = false;

        try
        {
            App app = App.Current
                ?? throw new InvalidOperationException("DeskBox application is unavailable.");
            WidgetManager manager = app.WidgetManager
                ?? throw new InvalidOperationException("Widget manager is unavailable.");
            string caption = app.LocalizationService.T(
                "Widget.Group.DetachDragCaption");
            _groupDetachPlacementPreview = manager.AcquireWidgetDetachPlacementPreview(
                BuildDetachPreviewAppearance(caption, _groupDetachDragMemberId));
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Failed to prepare tabs detach preview: {ex}");
        }
    }

    private void WidgetShellControl_GroupMemberDetachPreviewUpdated(
        object? sender,
        WidgetGroupDetachPreviewEventArgs e)
    {
        if (_groupDetachCommitInProgress ||
            !string.Equals(e.WidgetId, _groupDetachDragMemberId, StringComparison.Ordinal))
        {
            return;
        }

        if (Win32Helper.IsKeyDown(0x1B))
        {
            _groupDetachDragCanceled = true;
        }

        if (_groupDetachPlacementPreview is not { } preview)
        {
            if (!e.IsOutsideWindow || _groupDetachDragCanceled)
            {
                e.OnCollapsedToCapsule?.Invoke();
                return;
            }

            PrepareTabsGroupDetachPlacementPreview();
            preview = _groupDetachPlacementPreview;
            if (preview is null)
            {
                return;
            }
        }

        if (!Win32Helper.GetCursorPos(out Win32Helper.POINT cursor))
        {
            return;
        }

        double windowScale = RootElement.XamlRoot?.RasterizationScale ??
            Win32Helper.GetDpiScaleForWindow(HWnd, xamlRoot: null);
        if (!double.IsFinite(windowScale) || windowScale <= 0)
        {
            windowScale = _groupDetachStartDpiScale > 0 ? _groupDetachStartDpiScale : 1.0;
        }

        double currentDpi = Win32Helper.GetDpiScaleForPoint(cursor.X, cursor.Y);
        if (!double.IsFinite(currentDpi) || currentDpi <= 0)
        {
            currentDpi = windowScale;
        }

        double startDpiScale = _groupDetachStartDpiScale > 0 ? _groupDetachStartDpiScale : windowScale;
        SizeInt32 basePreviewSize = _groupDetachPreviewSize is { Width: > 0, Height: > 0 }
            ? _groupDetachPreviewSize
            : AppWindow.Size;
        double logicalPreviewWidth = basePreviewSize.Width / startDpiScale;
        double logicalPreviewHeight = basePreviewSize.Height / startDpiScale;
        double logicalOffsetX = _groupDetachDragOffsetX / startDpiScale;
        double logicalOffsetY = _groupDetachDragOffsetY / startDpiScale;

        int scaledWidth = Math.Max(1, (int)Math.Round(logicalPreviewWidth * currentDpi));
        int scaledHeight = Math.Max(1, (int)Math.Round(logicalPreviewHeight * currentDpi));
        int scaledOffsetX = Math.Max(1, (int)Math.Round(logicalOffsetX * currentDpi));
        int scaledOffsetY = Math.Max(1, (int)Math.Round(logicalOffsetY * currentDpi));
        var expandedBounds = new RectInt32(
            cursor.X - scaledOffsetX,
            cursor.Y - scaledOffsetY,
            scaledWidth,
            scaledHeight);

        PointInt32 windowPos = AppWindow.Position;
        var capsuleScreenBounds = new RectInt32(
            windowPos.X + (int)Math.Round(e.CapsuleRectInWindow.X * windowScale),
            windowPos.Y + (int)Math.Round(e.CapsuleRectInWindow.Y * windowScale),
            Math.Max(1, (int)Math.Round(e.CapsuleRectInWindow.Width * windowScale)),
            Math.Max(1, (int)Math.Round(e.CapsuleRectInWindow.Height * windowScale)));

        preview.UpdateMorph(
            expandedBounds,
            capsuleScreenBounds,
            e.CapsuleCornerRadius,
            currentDpi,
            e.IsOutsideWindow && !_groupDetachDragCanceled,
            e.OnCollapsedToCapsule);
    }

    private void WidgetShellControl_GroupMemberDetachDragCompleted(
        object? sender,
        WidgetGroupMemberEventArgs e)
    {
        if (!_groupDetachCommitInProgress)
        {
            ClearGroupDetachDragAnchor();
            CloseGroupDetachPlacementPreview();
        }
    }

    private void StartGroupDetachPlacementPreview(Win32Helper.POINT cursor)
    {
        CloseGroupDetachPlacementPreview();
        _groupDetachCommitInProgress = false;

        WidgetDetachPlacementPreviewWindow preview;
        try
        {
            App app = App.Current
                ?? throw new InvalidOperationException("DeskBox application is unavailable.");
            WidgetManager manager = app.WidgetManager
                ?? throw new InvalidOperationException("Widget manager is unavailable.");
            string caption = app.LocalizationService.T(
                "Widget.Group.DetachDragCaption");
            preview = manager
                .AcquireWidgetDetachPlacementPreview(
                    BuildDetachPreviewAppearance(caption, _groupDetachDragMemberId));
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Failed to create detach preview: {ex}");
            return;
        }

        _groupDetachPlacementPreview = preview;
        var sourcePosition = AppWindow.Position;
        var sourceSize = AppWindow.Size;
        SizeInt32 previewSize = _groupDetachPreviewSize is { Width: > 0, Height: > 0 }
            ? _groupDetachPreviewSize
            : sourceSize;
        double startDpiScale = _groupDetachStartDpiScale > 0 ? _groupDetachStartDpiScale : 1.0;
        double logicalPreviewWidth = previewSize.Width / startDpiScale;
        double logicalPreviewHeight = previewSize.Height / startDpiScale;
        double logicalOffsetX = _groupDetachDragOffsetX / startDpiScale;
        double logicalOffsetY = _groupDetachDragOffsetY / startDpiScale;
        int offsetX = _groupDetachDragOffsetX;
        int offsetY = _groupDetachDragOffsetY;
        preview.Update(
            new RectInt32(
                cursor.X - offsetX,
                cursor.Y - offsetY,
                previewSize.Width,
                previewSize.Height),
            visible: false);

        var cancellation = new CancellationTokenSource();
        _groupDetachPreviewCancellation = cancellation;
        CancellationToken token = cancellation.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (Win32Helper.IsKeyDown(0x1B))
                    {
                        _groupDetachDragCanceled = true;
                    }
                    if (Win32Helper.GetCursorPos(out Win32Helper.POINT point))
                    {
                        double currentDpi = Win32Helper.GetDpiScaleForPoint(point.X, point.Y);
                        if (!double.IsFinite(currentDpi) || currentDpi <= 0)
                        {
                            currentDpi = startDpiScale;
                        }

                        int releaseMargin = Math.Max(1, (int)Math.Round(2 * currentDpi));
                        bool outside =
                            point.X < sourcePosition.X - releaseMargin ||
                            point.Y < sourcePosition.Y - releaseMargin ||
                            point.X > sourcePosition.X +
                                sourceSize.Width + releaseMargin ||
                            point.Y > sourcePosition.Y +
                                sourceSize.Height + releaseMargin;
                        int scaledWidth = Math.Max(1, (int)Math.Round(logicalPreviewWidth * currentDpi));
                        int scaledHeight = Math.Max(1, (int)Math.Round(logicalPreviewHeight * currentDpi));
                        int scaledOffsetX = Math.Max(1, (int)Math.Round(logicalOffsetX * currentDpi));
                        int scaledOffsetY = Math.Max(1, (int)Math.Round(logicalOffsetY * currentDpi));
                        preview.Update(
                            new RectInt32(
                                point.X - scaledOffsetX,
                                point.Y - scaledOffsetY,
                                scaledWidth,
                                scaledHeight),
                            outside && !_groupDetachDragCanceled);
                    }

                    await Task.Delay(16, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetGroup] Detach preview tracking failed: {ex}");
            }
        }, token);
    }

    private void StopGroupDetachPreviewPolling()
    {
        CancellationTokenSource? cancellation =
            _groupDetachPreviewCancellation;
        _groupDetachPreviewCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        cancellation.Dispose();
    }

    private void CloseGroupDetachPlacementPreview()
    {
        StopGroupDetachPreviewPolling();
        WidgetDetachPlacementPreviewWindow? preview =
            _groupDetachPlacementPreview;
        _groupDetachPlacementPreview = null;
        preview?.Hide();
        ReleaseGroupDetachCompactInteractionLease();
    }

    private void ReleaseGroupDetachCompactInteractionLease()
    {
        IDisposable? lease = _groupDetachCompactInteractionLease;
        _groupDetachCompactInteractionLease = null;
        lease?.Dispose();
    }

    private void WidgetShellControl_GroupTitlePointerPressed(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_groupingInitialized ||
            !WidgetShellControl.HasWidgetGroup ||
            !e.GetCurrentPoint(WidgetShellControl).Properties.IsLeftButtonPressed)
        {
            return;
        }

        QueueGroupDetachPreviewWarmup();
    }

    private void QueueGroupDetachPreviewWarmup()
    {
        App? app = App.Current;
        WidgetManager? manager = app?.WidgetManager;
        if (_groupDetachPreviewWarmupQueued ||
            app is not { } currentApp ||
            manager is null ||
            manager.HasWidgetDetachPlacementPreview)
        {
            return;
        }

        _groupDetachPreviewWarmupQueued = true;
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal,
            () =>
            {
                _groupDetachPreviewWarmupQueued = false;
                WidgetManager? currentManager = currentApp.WidgetManager;
                if (!_groupingInitialized ||
                    !WidgetShellControl.HasWidgetGroup ||
                    currentManager is null)
                {
                    return;
                }

                string caption = currentApp.LocalizationService.T(
                    "Widget.Group.DetachDragCaption");
                currentManager.PrewarmWidgetDetachPlacementPreview(
                    BuildDetachPreviewAppearance(caption));
            });
    }

    private WidgetDetachPreviewAppearance BuildDetachPreviewAppearance(
        string caption,
        string? memberId = null)
    {
        bool isDark = RootElement.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark;
        double cornerRadius = GetCurrentSurfaceCornerRadius();
        Windows.UI.Color accentColor = App.Current?.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        Windows.UI.Color? customBackgroundColor = null;
        if (WidgetShellControl.CustomBackgroundColorHex is { } customHex &&
            AccentColorHelper.TryParseHex(customHex, out Windows.UI.Color parsedCustom))
        {
            customBackgroundColor = parsedCustom;
        }

        WidgetGroupMemberPresentation? member = null;
        if (!string.IsNullOrWhiteSpace(memberId) &&
            WidgetShellControl.CurrentGroupPresentation?.Members is { } members)
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (string.Equals(members[i].WidgetId, memberId, StringComparison.Ordinal))
                {
                    member = members[i];
                    break;
                }
            }
        }

        var (borderThickness, borderColor, _) = GetWidgetBorderVisuals(isDark, accentColor);
        return new WidgetDetachPreviewAppearance(
            caption,
            cornerRadius,
            isDark,
            accentColor,
            customBackgroundColor,
            borderThickness,
            borderColor,
            MemberTitle: member?.Name ?? string.Empty,
            MemberGlyph: member?.Glyph ?? WidgetShellControl.TitleGlyph,
            MemberIconKind: member?.IconKind ?? WidgetShellControl.TitleIconKind,
            MemberIconMode: WidgetShellControl.TitleIconMode,
            MemberCustomEmoji: member?.CustomTitleIconEmoji ?? string.Empty,
            FlowDirection: RootElement.FlowDirection);
    }

    private PointInt32? TryResolveDetachedPosition(
        string widgetId,
        Win32Helper.POINT cursor)
    {
        if (!string.Equals(
                widgetId,
                _groupDetachDragMemberId,
                StringComparison.Ordinal))
        {
            return null;
        }

        double currentDpi = Win32Helper.GetDpiScaleForPoint(cursor.X, cursor.Y);
        if (!double.IsFinite(currentDpi) || currentDpi <= 0 || _groupDetachStartDpiScale <= 0)
        {
            return new PointInt32(
                cursor.X - _groupDetachDragOffsetX,
                cursor.Y - _groupDetachDragOffsetY);
        }

        double ratio = currentDpi / _groupDetachStartDpiScale;
        int scaledOffsetX = (int)Math.Round(_groupDetachDragOffsetX * ratio);
        int scaledOffsetY = (int)Math.Round(_groupDetachDragOffsetY * ratio);
        return new PointInt32(
            cursor.X - scaledOffsetX,
            cursor.Y - scaledOffsetY);
    }

    private void ClearGroupDetachDragAnchor()
    {
        _groupDetachDragMemberId = null;
        _groupDetachDragOffsetX = 0;
        _groupDetachDragOffsetY = 0;
        _groupDetachStartDpiScale = 1.0;
        _groupDetachPreviewSize = default;
    }

    private bool IsCursorOutsideGroupWindow(Win32Helper.POINT cursor)
    {
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        double dpiScale = Win32Helper.GetDpiScaleForPoint(cursor.X, cursor.Y);
        int releaseMargin = Math.Max(1, (int)Math.Round(2 * (double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0)));
        return cursor.X < position.X - releaseMargin ||
               cursor.Y < position.Y - releaseMargin ||
               cursor.X > position.X + size.Width + releaseMargin ||
               cursor.Y > position.Y + size.Height + releaseMargin;
    }

    private async void WidgetShellControl_GroupMemberReorderRequested(
        object? sender,
        WidgetGroupReorderEventArgs e)
    {
        bool succeeded = false;
        try
        {
            if (App.Current?.WidgetManager is { } manager)
            {
                succeeded = await manager.ReorderWidgetGroupMemberAsync(
                    e.SourceWidgetId,
                    e.TargetWidgetId,
                    e.ExpectedGroupId,
                    e.ExpectedMemberIds);
                if (!IsClosing)
                {
                    RefreshWidgetGroupPresentation();
                }
            }
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetGroup] Reorder failed source={e.SourceWidgetId} " +
                $"target={e.TargetWidgetId}: {ex}");
        }
        finally
        {
            e.Complete(succeeded);
        }
    }

    private async void WidgetShellControl_GroupDissolveRequested(object? sender, EventArgs e)
    {
        if (App.Current?.WidgetManager is { } manager)
        {
            try
            {
                await manager.DissolveWidgetGroupContainingAsync(Config.Id);
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetGroup] Dissolve failed member={Config.Id}: {ex}");
            }
        }
    }

    private void WidgetShellControl_GroupPickerOpened(object? sender, EventArgs e)
    {
        if (_groupPickerInteractionOpen)
        {
            return;
        }

        _groupPickerInteractionOpen = true;
        BeginInteractionLayer("widget-group-picker");
    }

    private void WidgetShellControl_GroupPickerClosed(object? sender, EventArgs e)
    {
        if (!_groupPickerInteractionOpen)
        {
            return;
        }

        _groupPickerInteractionOpen = false;
        ReleaseInteractionLayer("widget-group-picker");
    }
}
