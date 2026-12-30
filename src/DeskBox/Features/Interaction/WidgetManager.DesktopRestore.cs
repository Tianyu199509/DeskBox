using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Views;

namespace DeskBox.Services;

// A verified replacement desktop can keep a widget at rest indefinitely.
// Do not repeat that placement on a timer. A later Explorer event may still
// attach the same live widget, unless its presentation has changed.
internal sealed class DesktopReturnQueue
{
    private readonly HashSet<IntPtr> _pending = [];
    private readonly HashSet<IntPtr> _awaitingHost = [];

    internal bool HasPending => _pending.Count != 0;
    internal bool AwaitingHost => _awaitingHost.Count != 0;

    internal void Forget(IntPtr handle)
    {
        _pending.Remove(handle);
        _awaitingHost.Remove(handle);
    }

    internal bool Record(IntPtr handle, DesktopPlacement result)
    {
        if (result == DesktopPlacement.RestingDetached)
        {
            _pending.Remove(handle);
            _awaitingHost.Add(handle);
            return false;
        }
        _awaitingHost.Remove(handle);
        if (!result.Settled()) return _pending.Add(handle);
        _pending.Remove(handle);
        return false;
    }

    internal void Select(HashSet<IntPtr> eligible, bool hostAvailable)
    {
        _pending.IntersectWith(eligible);
        _awaitingHost.IntersectWith(eligible);
        if (hostAvailable && AwaitingHost)
        {
            // A new owner or explicit topmost state supersedes a passive
            // attachment request, even if the widget ID has not changed.
            _pending.UnionWith(_awaitingHost.Where(WidgetLayerService.IsDetachedRestingPeer));
            _awaitingHost.Clear();
        }
        eligible.IntersectWith(_pending);
    }
}

public sealed partial class WidgetManager
{
    // Only the intention to return survives. Resolve the live owner, target
    // eligibility and desktop root again at every retry. A new activation,
    // hide or HWND teardown cancels the pending intention for that window.
    private readonly DesktopReturnQueue _desktopReturns = new();
    private bool _retryingDesktopReturns;

    internal void ForgetDesktopReturn(IntPtr handle) => _desktopReturns.Forget(handle);

    internal void RecordDesktopPlacement(IntPtr handle, DesktopPlacement result, string reason)
    {
        if (handle == IntPtr.Zero || App.IsShuttingDown) return;
        // The fullscreen observation can precede the group's return. Recheck
        // once after all windows have committed their logical desktop state.
        if (result == DesktopPlacement.RestingDetached && _occludedMonitors.Count != 0)
            QueueOcclusionCheck();
        if (!_desktopReturns.Record(handle, result)) return;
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

        var ordered = GetWindowsInIdleHighestFirstOrder(windows, preferred: PreferredPeerHandle())
            .Select(w => w.WindowHandle).ToList();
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
        if (_retryingDesktopReturns || (!_desktopReturns.HasPending && !_desktopReturns.AwaitingHost) ||
            _sessionManager.IsInteractionActive ||
            _isTogglingWidgetsDesktopLayer || ShellContextMenuProxy.IsMenuRoundInFlight ||
            WidgetLayerService.UsesQuickRevealMode()) return;
        _retryingDesktopReturns = true;
        try
        {
            bool hostAvailable = _desktopReturns.AwaitingHost && WidgetLayerService.FindDesktopIconView() != IntPtr.Zero;
            if (!_desktopReturns.HasPending && !hostAvailable) return;
            var windows = GetLoadedDesktopWindows().Where(w => w.Visible).ToList();
            var eligible = windows.Select(w => w.WindowHandle).ToHashSet();
            eligible.ExceptWith(_temporaryRaiseLease.ActiveWindowHandles);
            eligible.RemoveWhere(_presentation.Contains);
            _desktopReturns.Select(eligible, hostAvailable);
            ReturnToDesktop(windows.Where(w => eligible.Contains(w.WindowHandle)),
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
