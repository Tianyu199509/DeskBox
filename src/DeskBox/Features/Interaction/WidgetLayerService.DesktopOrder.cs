using DeskBox.Platform;

namespace DeskBox.Services;

internal enum DesktopPlacement
{
    Unchanged,
    Positioned,
    // Resting above a replacement desktop. Attach only when Explorer returns.
    RestingDetached,
    Deferred,
    HostChanged,
    Failed
}

internal static class DesktopPlacementExtensions
{
    internal static bool Settled(this DesktopPlacement placement) =>
        placement is DesktopPlacement.Unchanged or DesktopPlacement.Positioned or DesktopPlacement.RestingDetached;
}

public static partial class WidgetLayerService
{
    // A registered handle is a hint, not authority to move it. Settings and
    // Studio run in separate processes. Check their live PID as well as the
    // local process when consuming deferred foreground or visibility work.
    internal static bool IsManagedBandGuest(IntPtr handle, out uint process)
    {
        Win32Helper.GetWindowThreadProcessId(handle, out process);
        return process != 0 && (process == Environment.ProcessId ||
            (App.Current is { } app &&
             (app.BelongsToSettingsHostProcess(process) || app.BelongsToStudioHostProcess(process))));
    }

    // Most widgets are adjacent to the host. A bounded walk is a fast path;
    // only a snapshot can distinguish truncation from an actual displacement.
    private static bool IsRestingDesktopOrder(
        IReadOnlyList<IntPtr> handles, IntPtr host, bool showWindow)
    {
        int matched = 0;
        IntPtr current = handles[0];
        for (int i = 0; i < MaxBeddingWalkWindows + handles.Count; i++)
        {
            if (current == IntPtr.Zero) return false;
            if (current == host) return matched == handles.Count && !Win32Helper.IsWindowTopMost(host);
            if (!AcceptRestingWindow(current, handles, showWindow, ref matched)) return false;
            current = Win32Helper.GetWindow(current, Win32Helper.GW_HWNDNEXT);
        }

        var order = SnapshotToHost(host);
        int index = order.IndexOf(handles[0]);
        if (index < 0 || order.Count == 0 || order[^1] != host) return false;
        matched = 0;
        for (; index < order.Count - 1; index++)
            if (!AcceptRestingWindow(order[index], handles, showWindow, ref matched)) return false;
        return matched == handles.Count && !Win32Helper.IsWindowTopMost(host);
    }

    private static bool AcceptRestingWindow(
        IntPtr current, IReadOnlyList<IntPtr> handles, bool showWindow, ref int matched)
    {
        if (matched < handles.Count && current == handles[matched])
        {
            matched++;
            return !Win32Helper.IsWindowTopMost(current) &&
                (!showWindow || Win32Helper.IsWindowVisible(current));
        }

        const int WS_MINIMIZE = 0x20000000;
        return ClassifyWindowForBedding(current, WS_MINIMIZE) != DesktopLayerBeddingWindowKind.ForeignAppWindow ||
            WidgetManager.IsTaskbarWindow(current);
    }

    private static List<IntPtr> SnapshotToHost(IntPtr host)
    {
        var order = new List<IntPtr>();
        Win32Helper.EnumWindows((hwnd, _) =>
        {
            order.Add(hwnd);
            return hwnd != host;
        }, IntPtr.Zero);
        return order;
    }

    private static bool IsPromotedDesktopOrder(IReadOnlyList<IntPtr> handles, IntPtr host,
        bool showWindow, IntPtr view)
    {
        int expected = 0;
        foreach (IntPtr handle in SnapshotToHost(host))
        {
            if (handle == host)
                return expected == handles.Count && Win32Helper.IsWindowTopMost(host) &&
                    Win32Helper.GetAncestor(view, Win32Helper.GA_ROOT) == host;
            if (expected == handles.Count || handle != handles[expected]) continue;
            if (!Win32Helper.IsWindowTopMost(handle) ||
                (showWindow && !Win32Helper.IsWindowVisible(handle)) ||
                Win32Helper.GetWindowLongPtr(handle, Win32Helper.GWLP_HWNDPARENT) != view) return false;
            expected++;
        }
        return false;
    }

    private static bool RaiseWithinCurrentPeerBand(IntPtr handle)
    {
        if (App.Current?.WidgetManager is not { } manager || !manager.IsWidgetWindow(handle)) return false;
        return EnsurePeerOrderHighestToLowest(manager.GetAllWidgetWindowHandles()
            .Where(h => h != handle && Win32Helper.IsWindowVisible(h)).Prepend(handle).ToList());
    }

    // Passive ordering never carries a member across an unrelated visible
    // window or the topmost boundary. A separate explicit raise grants that.
    internal static bool OrderWithinPeerBands(IReadOnlyList<IntPtr> requested, bool onlyFirstBand = false,
        IReadOnlyList<IntPtr>? preferences = null)
    {
        if (requested.Count < 2) return true;
        var wanted = requested.ToHashSet();
        var bands = new List<List<IntPtr>>();
        List<IntPtr>? band = null;
        int seen = 0;
        bool topMost = false;
        foreach (var hwnd in SnapshotToHost(IntPtr.Zero))
        {
            if (wanted.Contains(hwnd))
            {
                if (!Win32Helper.IsWindowInCurrentProcess(hwnd) ||
                    !Win32Helper.IsWindowVisible(hwnd) || Win32Helper.IsWindowCloaked(hwnd) ||
                    MonitorAndBackdropInterop.IsIconic(hwnd) != 0)
                {
                    band = null;
                    continue;
                }
                bool top = Win32Helper.IsWindowTopMost(hwnd);
                if (band is null || top != topMost)
                {
                    band = [];
                    bands.Add(band);
                    topMost = top;
                }
                band.Add(hwnd);
                if (++seen == requested.Count) break;
            }
            else if (band is not null && Win32Helper.IsWindowVisible(hwnd) &&
                     !Win32Helper.IsWindowCloaked(hwnd) && MonitorAndBackdropInterop.IsIconic(hwnd) == 0)
                band = null;
        }

        bool applied = true;
        foreach (var group in bands)
        {
            if (group.Count < 2 || (onlyFirstBand && !group.Contains(requested[0]))) continue;
            var members = group.ToHashSet();
            var target = preferences is null
                ? requested.Where(members.Contains).ToList()
                : OrderOverlappingPeers(group, members, preferences);
            if (target.SequenceEqual(group)) continue;
            IntPtr previous = Win32Helper.GetWindow(group[0], Win32Helper.GW_HWNDPREV);
            bool top = Win32Helper.IsWindowTopMost(group[0]);
            if (group.Contains(previous)) return false;
            IntPtr anchor = previous == IntPtr.Zero || Win32Helper.IsWindowTopMost(previous) != top
                ? (top ? Win32Helper.HWND_TOPMOST : Win32Helper.HWND_TOP) : previous;
            applied &= ApplyWindowOrderHighestToLowest(target, anchor, "peer-in-band");
        }
        return applied;
    }

    // An expanded peer on another monitor can be between the two windows
    // that overlap. Resolve all priorities against one committed band, not
    // a sequence of moves that mistakes an earlier preference for a barrier.
    private static List<IntPtr> OrderOverlappingPeers(
        List<IntPtr> group, HashSet<IntPtr> members, IReadOnlyList<IntPtr> preferences)
    {
        bool displaced = false;
        List<IntPtr> ordered = [];
        foreach (IntPtr preferred in preferences)
        {
            if (!members.Remove(preferred)) continue;
            ordered.Add(preferred);
            if (displaced || !Win32Helper.GetWindowRect(preferred, out var bounds)) continue;
            foreach (IntPtr above in group)
            {
                if (above == preferred) break;
                if (!members.Contains(above) || !Win32Helper.GetWindowRect(above, out var other) ||
                    !RectsIntersect(bounds, other)) continue;
                displaced = true;
                break;
            }
        }
        if (!displaced) return group;
        ordered.AddRange(group.Where(members.Contains));
        return ordered;
    }
}
