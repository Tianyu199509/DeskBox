using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private readonly ShowDesktopLayerSession _showDesktopSession = new();
    private bool _showDesktopObservationQueued;
    private bool _showDesktopRetryPending;
    private WeakReference<WidgetWindowBase>? _lastPinnedSelection;

    // Called during WM_WINDOWPOSCHANGING. Do not materialize a surface
    // snapshot or reconcile lease state while USER32 is choosing an anchor.
    internal bool IsExpandedDesktopPeer(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWidgetWindow(handle)) return false;
        if (handle == ExpandedWidgetLayerOwner) return true;
        foreach (var window in _contentWidgets.Values)
            if (window.WindowHandle == handle) return window.IsExpandedCapsule;
        return false;
    }

    // WM_WINDOWPOSCHANGING is pre-commit. Coalesce callbacks from sibling
    // widgets and read the whole group after USER32 has committed its order.
    internal void QueueShowDesktopLayerObservation()
    {
        if (_showDesktopObservationQueued || App.UiDispatcherQueue is not { } dispatcher)
        {
            return;
        }

        _showDesktopObservationQueued = dispatcher.TryEnqueue(() =>
        {
            _showDesktopObservationQueued = false;
            ObserveShowDesktopLayer("widget-message");
        });
    }

    internal void ObserveShowDesktopLayer(string signal)
    {
        if (App.IsShuttingDown) return;
        // Reuse the foreground notification during the commit wait. This
        // only samples the handoff; the tray operation owns any placement.
        if (signal == "foreground" && _taskbarHandoff is { } pending)
            _ = ForegroundHandedOff(pending);
        if (ResolveDesktopSignalForIme(signal) is not { } source) return;
        IntPtr foreground = Win32Helper.GetForegroundWindow();
        bool outside = !_widgetsRaisedFromTray && !_sessionManager.IsInteractionActive &&
            !_isTogglingWidgetsDesktopLayer && !ShellContextMenuProxy.IsMenuRoundInFlight;
        bool external = outside && IsExternalApplicationForeground(foreground);
        bool desktop = outside && IsDesktopShellWindow(foreground) && !Win32Helper.IsAnyMouseButtonDown();
        if ((external || desktop) && source is "shell-settled" or "ime-settled")
            RestoreDynamicDesktop(desktop ? "desktop-foreground" : "external-foreground");

        if (source is "recheck" or "shell-settled" or "display-topology-restored") RetryDesktopReturns();
        if (!RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(_settingsService.Settings.WidgetShell))
        {
            _showDesktopSession.Reset();
            return;
        }
        bool pinned = external && WidgetLayerService.UsesDesktopPinnedMode();
        _showDesktopSession.Observe(WidgetLayerService.FindDesktopIconView(),
            foreground, () => GetShowDesktopWindows(pinned), source, App.Log);
        if (_showDesktopSession.RepairedOrder || source == "shell-settled")
            RestorePreferredPeerOrder();
        if (_showDesktopSession.NeedsRecheck && !_showDesktopRetryPending)
            _ = RecheckShowDesktopOrderAsync();
    }

    // One bounded run per burst. Every attempt re-reads the owner, foreground
    // and participating windows; never replay a captured placement.
    private async Task RecheckShowDesktopOrderAsync()
    {
        _showDesktopRetryPending = true;
        try
        {
            foreach (int delay in new[] { 100, 240, 500, 1000 })
            {
                await Task.Delay(delay);
                if (App.IsShuttingDown || (!_showDesktopSession.NeedsRecheck && !_desktopReturns.HasPending)) break;
                ObserveShowDesktopLayer("recheck");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[ShowDesktop] Deferred order check failed: {ex.Message}");
        }
        finally { _showDesktopRetryPending = false; }
    }

    internal void SelectPinnedPeer(WidgetWindowBase window)
    {
        _lastPinnedSelection = new(window);
        // The native activation handler and suppressed-click restore run
        // before this continuation. A newer click always owns the preference.
        UiDispatch.PostAfterCallback(RestorePreferredPeerOrder);
    }

    private IntPtr PreferredPeerHandle()
    {
        if (HasActiveExpandedWidgetLayerLease()) return _expandedWidgetLayerLease.WindowHandle;
        if (_lastPinnedSelection is null || !WidgetLayerService.UsesDesktopPinnedMode() ||
            !_lastPinnedSelection.TryGetTarget(out var selected) ||
            selected is not IDesktopWidgetWindow { Visible: true } window) return IntPtr.Zero;
        return window.WindowHandle;
    }

    // The initial lift runs against compact bounds. A shell or group handoff
    // can move a sibling during expansion. Reconcile only the current owner
    // after its final bounds commit, without acquiring a new presentation.
    internal void OnExpansionCommitted(IntPtr handle, long generation)
    {
        if (OwnsExpandedWidgetLayer(handle, generation)) RestorePreferredPeerOrder();
    }

    internal void RestorePreferredPeerOrder()
    {
        if (App.IsShuttingDown || _isTogglingWidgetsDesktopLayer || BlocksOutsideDismiss ||
            _sessionManager.IsInteractionActive || ShellContextMenuProxy.IsMenuRoundInFlight ||
            (_widgetsRaisedFromTray && _presentation.Yielded)) return;
        IntPtr preferred = _widgetsRaisedFromTray ? IntPtr.Zero : PreferredPeerHandle();
        if (preferred == IntPtr.Zero && ExpandedWidgetLayerOwner == IntPtr.Zero &&
            !_contentWidgets.Values.Any(static w => w.IsExpandedCapsule)) return;

        // After a second capsule collapses, a still-expanded first one no
        // longer owns a lease. Preserve all live expansions, even for Single
        // clicks. Only overlapping peers in the same band can move.
        var windows = GetLoadedDesktopWindows().Where(w => CanRepairRestingLayer(w) &&
            (!_widgetsRaisedFromTray || _presentation.Contains(w.WindowHandle))).ToList();
        if (windows.Count < 2) return;
        var preferences = windows.Where(w => w.WindowHandle == preferred ||
            w.WindowHandle == ExpandedWidgetLayerOwner || w is WidgetWindowBase { IsExpandedCapsule: true });
        var priority = GetWindowsInIdleHighestFirstOrder(preferences, ExpandedWidgetLayerOwner, preferred)
            .Select(w => w.WindowHandle).ToList();
        if (priority.Count == 0) return;
        var peers = windows.Select(w => w.WindowHandle);
        if (priority.Count == 1)
            WidgetLayerService.RestoreOverlappingPeerOrder(priority[0], peers.ToHashSet());
        else
            WidgetLayerService.OrderWithinPeerBands(peers.ToList(), preferences: priority);
    }

    private static bool CanRepairRestingLayer(IDesktopWidgetWindow window) =>
        window.Visible && !window.IsTrayHideInputSuppressed && !window.IsHideAnimationRunning &&
        !window.IsBoundsTransitionActive && !window.IsTitleBarDragTransitionActive &&
        window is not WidgetWindowBase { IsDesktopLayerRepairBlocked: true };

    private IEnumerable<ShowDesktopWidget> GetShowDesktopWindows(bool pinned)
    {
        foreach (var window in GetLoadedDesktopWindows())
        {
            IntPtr handle = window.WindowHandle;
            bool eligible = CanRepairRestingLayer(window);
            // A released group can still have IsRaisedAboveDesktopLayer set
            // (PreservePeerOrder). Only a live raise owns the next descent.
            bool leased = OwnsRaisedPosition(handle) ||
                (!pinned && _expandedWidgetLayerLease.WindowHandle == handle);
            bool restingPinned = pinned &&
                (window is not WidgetWindowBase widget || !widget.IsHoldingDesktopPinnedInputOrPopupFocus());
            yield return new ShowDesktopWidget(handle, eligible, leased, restingPinned);
        }
    }
}
