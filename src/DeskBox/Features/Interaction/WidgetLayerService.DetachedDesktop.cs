using DeskBox.Platform;

namespace DeskBox.Services;

public static partial class WidgetLayerService
{
    internal static DesktopPlacement RestoreWithoutDesktopView(
        IReadOnlyList<IntPtr> handles, bool showWindow, string reason, bool attach, bool startup)
    {
        if (handles.Count == 0) return DesktopPlacement.Unchanged;
        if (!handles.All(Win32Helper.IsWindowInCurrentProcess)) return DesktopPlacement.Failed;
        // Explorer can unregister its shell before destroying the old DefView.
        // Preserve a live attachment for a retry, without authorizing any new
        // attachment, Win+D lift or gesture against the outgoing shell.
        if (attach && !startup && handles.Any(HasLiveDesktopOwner))
        {
            // An outgoing shell can still own one member while the others
            // have already detached. It must not veto a show for those peers.
            var detached = handles.Where(h => !HasLiveDesktopOwner(h)).ToList();
            if (detached.Count != 0) RestoreWithoutHost(detached, reason, showWindow);
            return DesktopPlacement.HostChanged;
        }

        bool applied = RestoreWithoutHost(handles, reason, showWindow);
        if (startup) return DesktopPlacement.Deferred;
        if (!attach) return applied ? DesktopPlacement.Positioned : DesktopPlacement.Failed;
        if (!applied) return DesktopPlacement.Deferred;
        const int wsMinimizeStyle = 0x20000000;
        return ReadDetachedPlacement(handles, static h => ClassifyWindowForBedding(h, wsMinimizeStyle),
            IsPassiveDesktopSurface);
    }

    // A successful SetWindowPos or an empty walk cannot confirm a desktop.
    // Read the committed order once, requiring every member above the same
    // observed replacement desktop with no ordinary application in between.
    internal static DesktopPlacement ReadDetachedPlacement(IReadOnlyList<IntPtr> handles,
        Func<IntPtr, DesktopLayerBeddingWindowKind> classify, Func<IntPtr, bool> isPassiveDesktop)
    {
        if (handles.Count == 0) return DesktopPlacement.Unchanged;
        int matched = 0;
        foreach (IntPtr current in WalkBeddingOrder(handles[0]))
        {
            if (matched < handles.Count && current == handles[matched])
            {
                if (!IsDetachedRestingPeer(current)) return DesktopPlacement.Deferred;
                matched++;
                continue;
            }

            // With no registered shell the generic classifier treats Progman
            // as a shell window by class alone. Require the same passive
            // desktop evidence whether it was classified as shell or foreign.
            var kind = classify(current);
            if (kind is DesktopLayerBeddingWindowKind.DeskBoxWindow or DesktopLayerBeddingWindowKind.IgnoredWindow ||
                WidgetManager.IsTaskbarWindow(current))
                continue;
            if (matched == handles.Count && !Win32Helper.IsWindowTopMost(current) && isPassiveDesktop(current))
                return DesktopPlacement.RestingDetached;
            break;
        }
        return DesktopPlacement.Deferred;
    }

    internal static bool IsDetachedRestingPeer(IntPtr handle) =>
        IsVisiblePeer(handle) && !Win32Helper.IsWindowTopMost(handle) &&
        Win32Helper.GetWindowLongPtr(handle, Win32Helper.GWLP_HWNDPARENT) == IntPtr.Zero;

    private static bool HasLiveDesktopOwner(IntPtr handle)
    {
        if (IsWindowOwnedByDesktopIconLayer(handle)) return true;
        lock (s_desktopLayerLock)
        {
            return s_desktopLayerAttachments.TryGetValue(handle, out var attachment) &&
                attachment.Matches(Win32Helper.GetWindowLongPtr(handle, Win32Helper.GWLP_HWNDPARENT));
        }
    }

    // A long run of hidden windows is common in a busy session. Keep the
    // short walk for adjacent peers, then use a finite snapshot for the
    // unvisited suffix instead of treating the walk limit as the desktop.
    private static IEnumerable<IntPtr> WalkBeddingOrder(IntPtr current, bool upwards = false)
    {
        var direction = upwards ? Win32Helper.GW_HWNDPREV : Win32Helper.GW_HWNDNEXT;
        for (int i = 0; current != IntPtr.Zero && i < MaxBeddingWalkWindows; ++i)
        {
            yield return current;
            current = Win32Helper.GetWindow(current, direction);
        }

        if (current == IntPtr.Zero) yield break;
        var snapshot = SnapshotToHost(IntPtr.Zero);
        int first = snapshot.IndexOf(current);
        if (first < 0) yield break;
        for (int i = first; (uint)i < (uint)snapshot.Count; i += upwards ? -1 : 1)
            yield return snapshot[i];
    }

    internal static IntPtr SelectDetachedAnchor(IntPtr first, IntPtr foreground,
        Func<IntPtr, DesktopLayerBeddingWindowKind> classify)
    {
        IntPtr lowestForeign = IntPtr.Zero;
        IntPtr confirmedForeground = IntPtr.Zero;
        foreach (IntPtr current in WalkBeddingOrder(first))
        {
            var kind = classify(current);
            if (kind == DesktopLayerBeddingWindowKind.ShellDesktopWindow) return lowestForeign;
            if (kind != DesktopLayerBeddingWindowKind.ForeignAppWindow) continue;
            lowestForeign = current;
            if (current == foreground) confirmedForeground = current;
        }

        // Without a desktop boundary the lowest normal window can itself
        // be the desktop. Only yield to an observed foreground application.
        return confirmedForeground;
    }

    // Some shells paint the entire virtual desktop in a normal Progman
    // tool window and expose a placeholder DefView for wallpaper clients
    // (#784). This is ONLY a stop condition when lowering detached widgets.
    // It cannot authorize shell gestures, ownership or lifting a window.
    private static bool IsPassiveDesktopSurface(IntPtr handle)
    {
        if (Win32Helper.GetWindow(handle, Win32Helper.GW_OWNER) != IntPtr.Zero ||
            (Win32Helper.GetWindowLong(handle, Win32Helper.GWL_EXSTYLE) &
                Win32Helper.WS_EX_TOOLWINDOW) == 0 ||
            !string.Equals(GetWindowClassNameString(handle), "Progman", StringComparison.Ordinal) ||
            !Win32Helper.GetWindowRect(handle, out var bounds)) return false;

        IntPtr view = Win32Helper.FindWindowEx(handle, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (view == IntPtr.Zero || !Win32Helper.GetWindowRect(view, out var placeholder)) return false;
        Win32Helper.GetWindowThreadProcessId(handle, out uint rootProcess);
        Win32Helper.GetWindowThreadProcessId(view, out uint viewProcess);
        return MatchesDetachedDesktop(bounds, placeholder, rootProcess, viewProcess,
            Win32Helper.GetSystemMetrics(Win32Helper.SM_XVIRTUALSCREEN),
            Win32Helper.GetSystemMetrics(Win32Helper.SM_YVIRTUALSCREEN),
            Win32Helper.GetSystemMetrics(Win32Helper.SM_CXVIRTUALSCREEN),
            Win32Helper.GetSystemMetrics(Win32Helper.SM_CYVIRTUALSCREEN));
    }

    internal static bool MatchesDetachedDesktop(
        Win32Helper.RECT bounds, Win32Helper.RECT placeholder, uint rootProcess, uint viewProcess,
        int left, int top, int width, int height) =>
        rootProcess != 0 && rootProcess == viewProcess &&
        width > 0 && height > 0 && bounds.Left == left && bounds.Top == top &&
        bounds.Right == (long)left + width && bounds.Bottom == (long)top + height &&
        placeholder.Left == placeholder.Right && placeholder.Top == placeholder.Bottom;

    // Never promote a widget already behind the anchor. This remains true
    // even if another shell exposes a desktop-shaped HWND: only our own
    // windows above a real application can move down, with no owner change.
    internal static bool LowerDetachedMembers(
        IReadOnlyList<IntPtr> handles, IntPtr anchor, string reason)
    {
        if (handles.Count == 0) return true;
        if (handles.Any(h => !Win32Helper.IsWindowInCurrentProcess(h) ||
                Win32Helper.IsWindowTopMost(h))) return false;
        if (anchor != IntPtr.Zero)
        {
            var before = SnapshotToHost(anchor);
            if (before.Count == 0 || before[^1] != anchor || handles.Contains(anchor) ||
                !Win32Helper.IsWindowVisible(anchor) || Win32Helper.IsWindowTopMost(anchor) ||
                MonitorAndBackdropInterop.IsIconic(anchor) != 0 || Win32Helper.IsWindowCloaked(anchor))
                return false;
            var moving = handles.Where(before.Contains).ToList();
            if (moving.Count != 0 && !ApplyWindowOrderHighestToLowest(moving, anchor, reason))
                return false;
        }

        return handles.Count == 1 || ApplyPeerOrderHighestToLowest(handles);
    }
}
