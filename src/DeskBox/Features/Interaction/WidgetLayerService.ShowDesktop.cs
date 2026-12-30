using DeskBox.Platform;

namespace DeskBox.Services;

public static partial class WidgetLayerService
{
    // A dynamic raise deliberately detaches its HWND. Membership in that
    // session affects ownership, never the minimum position above Explorer.
    internal static void RepairShowDesktopOrder(
        IntPtr view, IntPtr host, bool promoted, IReadOnlyList<ShowDesktopWidget> displaced)
    {
        if (displaced.Count == 0 || Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred) ||
            displaced.Any(w => !w.CanRepair || !IsVisiblePeer(w.Handle)) ||
            Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
            Win32Helper.IsWindowTopMost(host) != promoted)
        {
            return;
        }

        foreach (var widget in displaced)
        {
            if (!widget.KeepDetached && Win32Helper.GetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT) == IntPtr.Zero)
            {
                // An owner alone does not guarantee order. Even if Explorer
                // refuses the attachment, still attempt nonactivating placement.
                _ = TryAttachToDesktopIconView(widget.Handle, view, preserveTopMost: true);
            }
        }

        if (promoted)
        {
            foreach (var widget in displaced)
            {
                PlaceAboveShowDesktopHost(widget.Handle, host, showWindow: false);
            }
            return;
        }

        _ = PlaceAboveNormalDesktopHost(displaced.Select(w => w.Handle).ToList(),
            view, host, showWindow: false, "show-desktop", attempts: 1);
    }

    // The single-window click restore and the sibling/group restore share the
    // same boundary. A failed placement must never fall through to HWND_BOTTOM
    // while Explorer owns the desktop (#783).
    internal static bool RestoreDesktopIconLayer(
        IReadOnlyList<IntPtr> handles, IntPtr view, bool showWindow, string reason, out bool moved)
    {
        var result = PlaceDesktopMembers(handles, view, showWindow, reason, attach: true);
        moved = result == DesktopPlacement.Positioned;
        return result.Settled();
    }

    internal static DesktopPlacement PlaceDesktopMembers(
        IReadOnlyList<IntPtr> handles, IntPtr view, bool showWindow, string reason, bool attach)
    {
        if (handles.Count == 0) return DesktopPlacement.Unchanged;
        if (Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred))
            return DesktopPlacement.Deferred;
        IntPtr host = Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT);
        if (host == IntPtr.Zero || !Win32Helper.IsWindow(host)) return DesktopPlacement.HostChanged;
        if (Win32Helper.IsWindowTopMost(host))
        {
            // Explicit Dynamic opt-out: keep the windows detached and let
            // Explorer minimize them. Never grant a Win+D lift here.
            return attach ? RestorePromotedOrder(handles, host, showWindow, view)
                : DesktopPlacement.Deferred;
        }

        bool attached = true;
        foreach (IntPtr handle in handles)
        {
            if (!Win32Helper.IsWindowInCurrentProcess(handle)) return DesktopPlacement.Failed;
            if (attach)
                attached &= TryAttachToDesktopIconView(handle, view, preserveTopMost: false);
            else
            {
                DetachFromDesktopIconLayerIfNeeded(handle);
                if (Win32Helper.IsWindowTopMost(handle)) Win32Helper.ClearWindowTopMost(handle);
            }
        }

        if (Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
            Win32Helper.IsWindowTopMost(host)) return DesktopPlacement.HostChanged;
        if (attached && IsRestingDesktopOrder(handles, host, showWindow)) return DesktopPlacement.Unchanged;
        bool placed = PlaceAboveNormalDesktopHost(handles, view, host, showWindow, reason);
        if (Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
            Win32Helper.IsWindowTopMost(host)) return DesktopPlacement.HostChanged;
        if (!placed || !attached || (attach && handles.Any(h =>
                Win32Helper.GetWindowLongPtr(h, Win32Helper.GWLP_HWNDPARENT) != view)))
            return DesktopPlacement.Failed;
        return DesktopPlacement.Positioned;
    }

    private static bool PlaceAboveNormalDesktopHost(
        IReadOnlyList<IntPtr> handles, IntPtr view, IntPtr host, bool showWindow, string reason, int attempts = 2)
    {
        // Explorer can adjust a successful positioning request. Verify the
        // committed order and recompute the predecessor once in this turn.
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0 && handles.Any(h =>
                    (!showWindow && !Win32Helper.IsWindowVisible(h)) ||
                    MonitorAndBackdropInterop.IsIconic(h) != 0 || Win32Helper.IsWindowCloaked(h) ||
                    App.Current?.WidgetManager?.FindWidgetWindowByHandle(h) is { IsDesktopLayerRepairBlocked: true }))
                return false;
            IntPtr previous = Win32Helper.GetWindow(host, Win32Helper.GW_HWNDPREV);
            for (int i = 0; i < handles.Count && handles.Contains(previous); i++)
            {
                previous = Win32Helper.GetWindow(previous, Win32Helper.GW_HWNDPREV);
            }
            if (handles.Contains(previous) || handles.Any(h => !Win32Helper.IsWindowInCurrentProcess(h)) ||
                Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
                !Win32Helper.IsWindow(host) || Win32Helper.IsWindowTopMost(host)) return false;
            IntPtr anchor = previous == IntPtr.Zero || Win32Helper.IsWindowTopMost(previous)
                ? Win32Helper.HWND_TOP : previous;
            bool applied = ApplyWindowOrderHighestToLowest(handles, anchor, reason, showWindow);
            if (Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host) return false;
            if (IsRestingDesktopOrder(handles, host, showWindow)) return true;
            App.LogVerbose(
                $"[ZOrder] Desktop placement verification failed reason={reason} applied={applied} " +
                $"attempt={attempt + 1} highest=0x{handles[0]:X} host=0x{host:X} anchor=0x{anchor:X}");
        }
        return false;
    }

    // A peer preference only changes overlap *inside* the current widget
    // band. Never step over another application, popup, or a TOPMOST boundary.
    // One nonactivating move keeps unrelated siblings in their existing order.
    internal static bool RestoreOverlappingPeerOrder(IntPtr preferred, IReadOnlySet<IntPtr> peers)
    {
        if (!peers.Contains(preferred) || !IsVisiblePeer(preferred) ||
            !Win32Helper.GetWindowRect(preferred, out var bounds)) return false;

        bool topMost = Win32Helper.IsWindowTopMost(preferred);
        IntPtr highest = IntPtr.Zero;
        foreach (var previous in WalkBeddingOrder(
            Win32Helper.GetWindow(preferred, Win32Helper.GW_HWNDPREV), upwards: true))
        {
            if (Win32Helper.IsWindowTopMost(previous) != topMost) break;
            if (Win32Helper.IsWindowVisible(previous) && MonitorAndBackdropInterop.IsIconic(previous) == 0 &&
                !Win32Helper.IsWindowCloaked(previous))
            {
                if (!peers.Contains(previous) || !Win32Helper.IsWindowInCurrentProcess(previous)) break;
                if (Win32Helper.GetWindowRect(previous, out var peerBounds) && RectsIntersect(bounds, peerBounds))
                    highest = previous;
            }
        }
        if (highest == IntPtr.Zero) return false;
        IntPtr anchor = Win32Helper.GetWindow(highest, Win32Helper.GW_HWNDPREV);
        if (!IsVisiblePeer(preferred) || !IsVisiblePeer(highest) ||
            Win32Helper.IsWindowTopMost(preferred) != topMost || Win32Helper.IsWindowTopMost(highest) != topMost)
            return false;
        if (anchor == IntPtr.Zero || Win32Helper.IsWindowTopMost(anchor) != topMost)
            anchor = topMost ? Win32Helper.HWND_TOPMOST : Win32Helper.HWND_TOP;
        return Win32Helper.SetWindowPos(preferred, anchor, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_NOOWNERZORDER);
    }

    private static readonly Dictionary<IntPtr, IntPtr> s_showDesktopLiftedWindows = [];

    internal static void RecordShowDesktopLift(IntPtr window, IntPtr owner)
    {
        lock (s_desktopLayerLock) s_showDesktopLiftedWindows[window] = owner;
    }

    internal static bool RestoreAboveShowDesktopHost(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow, IntPtr desktopIconView) =>
        RestorePromotedOrder(handles, host, showWindow, desktopIconView).Settled();

    private static DesktopPlacement RestorePromotedOrder(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow, IntPtr view)
    {
        if (Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred)) return DesktopPlacement.Deferred;
        if (view == IntPtr.Zero || Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
            !Win32Helper.IsWindowTopMost(host)) return DesktopPlacement.HostChanged;

        var visible = handles.Where(h => showWindow || Win32Helper.IsWindowVisible(h)).ToList();
        if (visible.Count == 0) return DesktopPlacement.Unchanged;
        if (visible.Any(h => !Win32Helper.IsWindowInCurrentProcess(h))) return DesktopPlacement.Failed;
        if (IsPromotedDesktopOrder(visible, host, showWindow, view)) return DesktopPlacement.Unchanged;

        foreach (IntPtr handle in visible)
        {
            if (!TryAttachToDesktopIconView(handle, view, preserveTopMost: true) ||
                !PlaceAboveShowDesktopHost(handle, host, showWindow))
                return DesktopPlacement.Failed;
        }

        return IsPromotedDesktopOrder(visible, host, showWindow, view)
            ? DesktopPlacement.Positioned : DesktopPlacement.Failed;
    }

    internal static bool PlaceAboveShowDesktopHost(
        IntPtr window, IntPtr host, bool showWindow, bool raiseAbovePeers = false)
    {
        if (host == window || !Win32Helper.IsWindowTopMost(host) || !Win32Helper.IsWindowInCurrentProcess(window) ||
            (!showWindow && !Win32Helper.IsWindowVisible(window)))
        {
            return false;
        }

        bool wasTopMost = Win32Helper.IsWindowTopMost(window);
        IntPtr predecessor = Win32Helper.GetWindow(host, Win32Helper.GW_HWNDPREV);
        if (raiseAbovePeers)
        {
            // Expanded content may cover its resting siblings, while foreign
            // topmost surfaces immediately above the group keep their position.
            lock (s_desktopLayerLock)
            {
                while (predecessor == window || s_desktopLayerAttachments.ContainsKey(predecessor))
                {
                    predecessor = Win32Helper.GetWindow(predecessor, Win32Helper.GW_HWNDPREV);
                }
            }
        }

        if (predecessor == window && wasTopMost && Win32Helper.IsWindowVisible(window))
        {
            return true;
        }

        IntPtr anchor = predecessor == IntPtr.Zero || predecessor == window
            ? Win32Helper.HWND_TOPMOST
            : predecessor;
        uint flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE |
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER;
        if (showWindow)
        {
            flags |= Win32Helper.SWP_SHOWWINDOW;
        }

        if (!Win32Helper.IsWindowInCurrentProcess(window) || !Win32Helper.IsWindowTopMost(host) ||
            !Win32Helper.SetWindowPos(window, anchor, 0, 0, 0, 0, flags))
        {
            return false;
        }

        if (!Win32Helper.IsWindowInCurrentProcess(window)) return false;
        bool topMost = Win32Helper.IsWindowTopMost(window);
        // Explorer's owner rules may adjust the requested insertion point.
        bool aboveHost = topMost && Win32Helper.IsWindowTopMost(host) &&
            IsHighestPeer(window, [window, host]);
        if (topMost && !wasTopMost)
        {
            if (!aboveHost)
            {
                Win32Helper.ClearWindowTopMost(window);
                return false;
            }

            RecordShowDesktopLift(window, Win32Helper.GetWindowLongPtr(window, Win32Helper.GWLP_HWNDPARENT));
        }

        return aboveHost;
    }

    internal static HashSet<IntPtr>? ReleaseShowDesktopLifts()
    {
        HashSet<IntPtr> lifted;
        lock (s_desktopLayerLock)
        {
            if (s_showDesktopLiftedWindows.Count == 0) return null;
            lifted = [.. s_showDesktopLiftedWindows.Keys];
        }

        foreach (IntPtr hwnd in lifted) ClearShowDesktopLift(hwnd);
        return lifted;
    }

    /// <summary>
    /// Ends a Show Desktop lift once the desktop host is back in the normal
    /// band: the window returns to the level it had before Win+D.
    /// </summary>
    internal static void ClearShowDesktopLift(IntPtr windowHandle)
    {
        IntPtr liftOwner;
        lock (s_desktopLayerLock)
        {
            if (!s_showDesktopLiftedWindows.Remove(windowHandle, out liftOwner))
            {
                return;
            }
        }

        if (Win32Helper.IsWindowInCurrentProcess(windowHandle) && Win32Helper.IsWindowTopMost(windowHandle))
        {
            IntPtr owner = Win32Helper.GetWindowLongPtr(windowHandle, Win32Helper.GWLP_HWNDPARENT);
            if (owner == IntPtr.Zero || owner == liftOwner)
                Win32Helper.ClearWindowTopMost(windowHandle);
        }
    }
}
