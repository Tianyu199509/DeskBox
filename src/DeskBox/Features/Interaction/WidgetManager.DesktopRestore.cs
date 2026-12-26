using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    // Only the intention to return survives. Resolve the live owner, target
    // eligibility and desktop root again at every retry. A new activation,
    // hide or HWND teardown cancels the pending intention for that window.
    private readonly HashSet<IntPtr> _pendingDesktopReturns = [];
    private bool _retryingDesktopReturns;

    internal void ForgetDesktopReturn(IntPtr handle) => _pendingDesktopReturns.Remove(handle);

    internal void RecordDesktopPlacement(IntPtr handle, DesktopPlacement result, string reason)
    {
        if (result.Settled())
        {
            ForgetDesktopReturn(handle);
            return;
        }
        if (handle == IntPtr.Zero || App.IsShuttingDown || !_pendingDesktopReturns.Add(handle)) return;
        App.LogVerbose($"[WidgetLayer] deferred hwnd=0x{handle:X} result={result} reason={reason}");
        if (!_showDesktopRetryPending && !_retryingDesktopReturns)
            _ = RecheckShowDesktopOrderAsync();
    }

    private bool CanReturnToDesktop(IDesktopWidgetWindow window) =>
        CanRepairRestingLayer(window) &&
        (window is not WidgetWindowBase widget || !widget.IsHoldingDesktopPinnedInputOrPopupFocus()) &&
        Win32Helper.IsWindowInCurrentProcess(window.WindowHandle) &&
        Win32Helper.IsWindowVisible(window.WindowHandle) &&
        !Win32Helper.IsWindowCloaked(window.WindowHandle) &&
        MonitorAndBackdropInterop.IsIconic(window.WindowHandle) == 0;

    private bool ReturnToDesktop(IEnumerable<IDesktopWidgetWindow> candidates, string reason)
    {
        var windows = new List<IDesktopWidgetWindow>();
        bool complete = true;
        foreach (var window in candidates.DistinctBy(w => w.WindowHandle))
        {
            if (!window.Visible || window.WindowHandle == IntPtr.Zero) continue;
            if (!CanReturnToDesktop(window))
            {
                RecordDesktopPlacement(window.WindowHandle, DesktopPlacement.Deferred, reason);
                complete = false;
                continue;
            }
            windows.Add(window);
        }
        if (windows.Count == 0) return complete;

        var ordered = GetWindowsInIdleHighestFirstOrder(windows).Select(w => w.WindowHandle).ToList();
        IdleWidgetZOrderPolicy.PreferPeer(ordered, PreferredPeerHandle());
        // A no-op sibling check must not deactivate editors or repaint
        // the backdrop. Only hosts leaving a raised state need finalization.
        var leaving = windows.Where(w => w.IsRaisedAboveDesktopLayer).ToList();
        foreach (var window in leaving) window.PrepareForGroupDesktopRestoreFromManager();
        _idlePeerOrderGeneration++;
        var result = WidgetLayerService.RestoreDesktopPosition(ordered, false, reason);
        foreach (var window in windows)
        {
            RecordDesktopPlacement(window.WindowHandle, result, reason);
        }
        if (result.Settled())
            foreach (var window in leaving) window.CompleteGroupDesktopRestoreFromManager(true);
        App.LogVerbose($"[WidgetLayer] return reason={reason} count={windows.Count} result={result}");
        return complete && result.Settled();
    }

    private void RetryDesktopReturns()
    {
        if (_retryingDesktopReturns || _pendingDesktopReturns.Count == 0 || _sessionManager.IsInteractionActive ||
            _isTogglingWidgetsDesktopLayer || ShellContextMenuProxy.IsMenuRoundInFlight ||
            WidgetLayerService.UsesQuickRevealMode()) return;
        _retryingDesktopReturns = true;
        try
        {
            var windows = GetLoadedDesktopWindows().Where(w => w.Visible).ToList();
            _pendingDesktopReturns.IntersectWith(windows.Select(w => w.WindowHandle));
            _pendingDesktopReturns.ExceptWith(_temporaryRaiseLease.ActiveWindowHandles);
            _pendingDesktopReturns.RemoveWhere(_presentation.Contains);
            ReturnToDesktop(windows.Where(w => _pendingDesktopReturns.Contains(w.WindowHandle)),
                "desktop-placement-recheck");
        }
        finally { _retryingDesktopReturns = false; }
    }

    private void ReturnOutsideClickScope(IReadOnlyCollection<IntPtr> authorized, string reason)
    {
        if (_widgetsRaisedFromTray || _isTogglingWidgetsDesktopLayer) return;
        var targets = authorized.ToHashSet();
        var old = _temporaryRaiseLease.ActiveWindowHandles.ToHashSet();
        // The foreground belongs to the newly selected widget here. The
        // preserve-foreground policy cannot lower a leaked passive sibling.
        var passive = GetLoadedDesktopWindows().Where(w =>
            w.Visible && w.WindowHandle != IntPtr.Zero && !targets.Contains(w.WindowHandle) &&
            (old.Contains(w.WindowHandle) || w.IsRaisedAboveDesktopLayer ||
             WidgetLayerService.FindForeignWindowBelow(w.WindowHandle) != IntPtr.Zero));
        ReturnToDesktop(passive, reason);
    }

    private void RestoreDynamicDesktop(string reason)
    {
        if (WidgetLayerService.UsesDesktopPinnedMode() || WidgetLayerService.UsesQuickRevealMode() ||
            _isTogglingWidgetsDesktopLayer || _widgetsRaisedFromTray || _sessionManager.IsInteractionActive ||
            ShellContextMenuProxy.IsMenuRoundInFlight || HasActiveVisualWork) return;
        if (_temporaryRaiseLease.IsActive)
            RestoreTemporarilyRaisedWidgetsToDesktopLayer(reason);
        var remaining = GetLoadedDesktopWindows().Where(w => w.Visible &&
            w.IsRaisedAboveDesktopLayer && !IsTemporarilyRaisedPeer(w.WindowHandle) &&
            (w is not WidgetWindowBase { HasExpandedWidgetLayerLease: true } ||
             WidgetLayerService.FindForeignWindowBelow(w.WindowHandle) != IntPtr.Zero));
        ReturnToDesktop(remaining, reason);
    }
}
