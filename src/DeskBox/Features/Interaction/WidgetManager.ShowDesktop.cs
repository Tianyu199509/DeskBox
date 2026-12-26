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
        if (ResolveDesktopSignalForIme(signal) is not { } source) return;
        IntPtr foreground = Win32Helper.GetForegroundWindow();
        bool outside = !_widgetsRaisedFromTray && !_sessionManager.IsInteractionActive &&
            !_isTogglingWidgetsDesktopLayer && !ShellContextMenuProxy.IsMenuRoundInFlight;
        bool external = outside && IsExternalApplicationForeground(foreground);
        bool desktop = outside && IsDesktopShellWindow(foreground) && !Win32Helper.IsAnyMouseButtonDown();
        if ((external || desktop) && source is "shell-settled" or "ime-settled")
            RestoreDynamicDesktop(desktop ? "desktop-foreground" : "external-foreground");

        if (source is "recheck" or "shell-settled") RetryDesktopReturns();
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
                if (App.IsShuttingDown || (!_showDesktopSession.NeedsRecheck && _pendingDesktopReturns.Count == 0)) break;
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

    internal void RestorePreferredPeerOrder()
    {
        if (App.IsShuttingDown || _widgetsRaisedFromTray || _isTogglingWidgetsDesktopLayer ||
            _sessionManager.IsInteractionActive || ShellContextMenuProxy.IsMenuRoundInFlight) return;
        IntPtr preferred = PreferredPeerHandle();
        if (preferred == IntPtr.Zero) return;
        var peers = GetShowDesktopWindows(pinned: false)
            .Where(w => w.CanRepair)
            .Select(w => w.Handle)
            .ToHashSet();
        if (peers.Contains(preferred) && peers.Count > 1)
            WidgetLayerService.RestoreOverlappingPeerOrder(preferred, peers);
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
            bool leased = (_widgetsRaisedFromTray && _presentation.Contains(handle)) ||
                _temporaryRaiseLease.ActiveWindowHandles.Contains(handle) ||
                (!pinned && _expandedWidgetLayerLease.WindowHandle == handle);
            bool restingPinned = pinned &&
                (window is not WidgetWindowBase widget || !widget.IsHoldingDesktopPinnedInputOrPopupFocus());
            yield return new ShowDesktopWidget(handle, eligible, leased, restingPinned);
        }
    }
}
