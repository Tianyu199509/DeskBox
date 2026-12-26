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
            view, host, showWindow: false, "show-desktop");
    }

    // The single-window click restore and the sibling/group restore share the
    // same boundary. A failed placement must never fall through to HWND_BOTTOM
    // while Explorer owns the desktop (#783).
    internal static bool RestoreDesktopIconLayer(
        IReadOnlyList<IntPtr> handles, IntPtr view, bool showWindow, string reason, out bool moved)
    {
        moved = false;
        if (handles.Count == 0 || Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred)) return false;
        IntPtr host = Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT);
        if (host == IntPtr.Zero) return false;
        if (Win32Helper.IsWindowTopMost(host))
        {
            moved = RestoreAboveShowDesktopHost(handles, host, showWindow, view);
            return moved;
        }

        bool attached = true;
        foreach (IntPtr handle in handles)
        {
            if (!Win32Helper.IsWindowInCurrentProcess(handle)) return false;
            attached &= TryAttachToDesktopIconView(handle, view, preserveTopMost: false);
        }

        // Even if Explorer refuses ownership we can still place relative to
        // its verified host. Never force a hidden sibling visible on repair.
        if (Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host) return false;
        if (attached && IsRestingDesktopOrder(handles, host, showWindow)) return true;
        moved = PlaceAboveNormalDesktopHost(handles, view, host, showWindow, reason);
        return moved;
    }

    // A correct order has both a ceiling (foreign apps) and a floor (the
    // actual root of this DefView). An empty or truncated walk is not proof
    // that a widget is above the desktop. Check the requested peer order in
    // the same walk, ignoring unrelated peers between requested windows.
    private static bool IsRestingDesktopOrder(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow)
    {
        const int WS_MINIMIZE = 0x20000000;
        IntPtr current = handles[0];
        int matched = 0;
        for (int i = 0; current != IntPtr.Zero && i < MaxBeddingWalkWindows + handles.Count; i++)
        {
            if (current == host) return matched == handles.Count && !Win32Helper.IsWindowTopMost(host);
            if (matched < handles.Count && current == handles[matched])
            {
                if (Win32Helper.IsWindowTopMost(current) ||
                    (showWindow && !Win32Helper.IsWindowVisible(current))) return false;
                matched++;
            }
            else if (ClassifyWindowForBedding(current, WS_MINIMIZE) == DesktopLayerBeddingWindowKind.ForeignAppWindow &&
                     !WidgetManager.IsTaskbarWindow(current))
            {
                return false;
            }
            current = Win32Helper.GetWindow(current, Win32Helper.GW_HWNDNEXT);
        }
        return false;
    }

    private static bool PlaceAboveNormalDesktopHost(
        IReadOnlyList<IntPtr> handles, IntPtr view, IntPtr host, bool showWindow, string reason)
    {
        // Explorer can adjust a successful positioning request. Verify the
        // committed order and recompute the predecessor once in this turn.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            IntPtr previous = Win32Helper.GetWindow(host, Win32Helper.GW_HWNDPREV);
            for (int i = 0; i < handles.Count && handles.Contains(previous); i++)
            {
                previous = Win32Helper.GetWindow(previous, Win32Helper.GW_HWNDPREV);
            }
            if (handles.Contains(previous) || Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) != host ||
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
        if (!peers.Contains(preferred) || !Win32Helper.IsWindowInCurrentProcess(preferred) ||
            !Win32Helper.IsWindowVisible(preferred) || MonitorAndBackdropInterop.IsIconic(preferred) != 0 ||
            Win32Helper.IsWindowCloaked(preferred) || Win32Helper.IsWindowTopMost(preferred) ||
            !Win32Helper.GetWindowRect(preferred, out var bounds)) return false;

        IntPtr highest = IntPtr.Zero;
        IntPtr previous = Win32Helper.GetWindow(preferred, Win32Helper.GW_HWNDPREV);
        for (int i = 0; i < MaxBeddingWalkWindows && previous != IntPtr.Zero; i++)
        {
            if (Win32Helper.IsWindowTopMost(previous)) break;
            if (Win32Helper.IsWindowVisible(previous) && MonitorAndBackdropInterop.IsIconic(previous) == 0 &&
                !Win32Helper.IsWindowCloaked(previous))
            {
                if (!peers.Contains(previous) || !Win32Helper.IsWindowInCurrentProcess(previous)) break;
                if (Win32Helper.GetWindowRect(previous, out var peerBounds) && RectsIntersect(bounds, peerBounds))
                    highest = previous;
            }
            previous = Win32Helper.GetWindow(previous, Win32Helper.GW_HWNDPREV);
        }
        if (highest == IntPtr.Zero) return false;
        IntPtr anchor = Win32Helper.GetWindow(highest, Win32Helper.GW_HWNDPREV);
        if (anchor == IntPtr.Zero || Win32Helper.IsWindowTopMost(anchor)) anchor = Win32Helper.HWND_TOP;
        return Win32Helper.SetWindowPos(preferred, anchor, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_NOOWNERZORDER);
    }

    private static readonly HashSet<IntPtr> s_showDesktopLiftedWindows = [];

    private static IntPtr GetPromotedDesktopHost(IntPtr windowHandle)
    {
        if (!ShouldAttachRestingWindowToDesktop()) return IntPtr.Zero;
        IntPtr view = ResolveDesktopIconView(windowHandle);
        IntPtr root = Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT);
        return root != IntPtr.Zero && Win32Helper.IsWindowTopMost(root) ? root : IntPtr.Zero;
    }

    private static bool RestoreAboveShowDesktopHost(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow) =>
        RestoreAboveShowDesktopHost(handles, host, showWindow, FindDesktopIconView());

    internal static bool RestoreAboveShowDesktopHost(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow, IntPtr desktopIconView)
    {
        if (Volatile.Read(ref s_startupDesktopLayerAttachmentDeferred) || desktopIconView == IntPtr.Zero ||
            Win32Helper.GetAncestor(desktopIconView, Win32Helper.GA_ROOT) != host ||
            !Win32Helper.IsWindowTopMost(host))
        {
            return false;
        }

        bool applied = true;
        // Inserting each peer immediately before the host preserves highest-first order.
        foreach (IntPtr handle in handles)
        {
            if (!showWindow && !Win32Helper.IsWindowVisible(handle))
            {
                continue;
            }

            applied &= TryAttachToDesktopIconView(
                handle, desktopIconView, preserveTopMost: true) &&
                PlaceAboveShowDesktopHost(handle, host, showWindow);
        }

        return applied;
    }

    internal static bool PlaceAboveShowDesktopHost(
        IntPtr window, IntPtr host, bool showWindow, bool raiseAbovePeers = false)
    {
        if (!Win32Helper.IsWindowTopMost(host) || !Win32Helper.IsWindow(window) ||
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

        if (!Win32Helper.SetWindowPos(window, anchor, 0, 0, 0, 0, flags))
        {
            return false;
        }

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

            lock (s_desktopLayerLock)
            {
                s_showDesktopLiftedWindows.Add(window);
            }
        }

        return aboveHost;
    }

    internal static HashSet<IntPtr>? ReleaseShowDesktopLifts()
    {
        HashSet<IntPtr> lifted;
        lock (s_desktopLayerLock)
        {
            if (s_showDesktopLiftedWindows.Count == 0) return null;
            lifted = [.. s_showDesktopLiftedWindows];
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
        lock (s_desktopLayerLock)
        {
            if (!s_showDesktopLiftedWindows.Remove(windowHandle))
            {
                return;
            }
        }

        if (Win32Helper.IsWindowInCurrentProcess(windowHandle) && Win32Helper.IsWindowTopMost(windowHandle))
        {
            Win32Helper.ClearWindowTopMost(windowHandle);
        }
    }
}
