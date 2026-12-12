using DeskBox.Platform;

namespace DeskBox.Services;

internal readonly record struct ShowDesktopWidget(IntPtr Handle, bool CanRepair, bool KeepDetached = false);

/// <summary>Observes Explorer's desktop promotion and foreground transitions on the UI thread.</summary>
internal sealed class ShowDesktopLayerSession
{
    private readonly Dictionary<IntPtr, WindowFacts> _last = [];
    private readonly HashSet<IntPtr> _placed = [];
    private enum Phase { Resting, DesktopForeground, Promoted }
    private Phase _phase;
    private IntPtr _host;
    private int _round;

    internal void Reset()
    {
        WidgetLayerService.ReleaseShowDesktopLifts();
        _last.Clear();
        _placed.Clear();
        _phase = Phase.Resting;
        _host = IntPtr.Zero;
    }

    internal void Observe(IntPtr desktopView, IntPtr foreground, Func<IEnumerable<ShowDesktopWidget>> windows,
        string source, Action<string> log)
    {
        IntPtr host = Win32Helper.GetAncestor(desktopView, Win32Helper.GA_ROOT);
        if (host == IntPtr.Zero || (_host != IntPtr.Zero && _host != host)) Reset();
        if (host == IntPtr.Zero) return;
        _host = host;

        bool promoted = Win32Helper.IsWindowTopMost(host);
        bool desktopForeground = foreground == host || foreground == desktopView;
        var phase = promoted ? Phase.Promoted : desktopForeground ? Phase.DesktopForeground : Phase.Resting;
        bool edge = phase != _phase;
        bool leavingTopMost = _phase == Phase.Promoted && !promoted;
        if (edge && _phase == Phase.Resting) _round++;
        _phase = phase;

        // Undo only our own promotions, even if a foreground edge was
        // coalesced. An owned HWND can also follow Explorer down on its own.
        var released = promoted ? null : WidgetLayerService.ReleaseShowDesktopLifts();
        bool idle = !edge && phase == Phase.Resting && released == null && _placed.Count == 0;
        if (idle && source == "foreground") return;

        // A desktop reorder can arrive after focus has already moved on.
        // Rank, not the TOPMOST bit or owner, tells us who is obscured.
        var ranks = ReadRanks();
        if (!ranks.TryGetValue(host, out int hostRank)) return;
        var samples = new List<(ShowDesktopWidget Widget, WindowFacts Before, string Action)>();
        var displaced = new List<ShowDesktopWidget>();
        foreach (var widget in windows().OrderBy(w => ranks.GetValueOrDefault(w.Handle, int.MaxValue)))
        {
            IntPtr hwnd = widget.Handle;
            if (!ranks.TryGetValue(hwnd, out int rank) || (idle && rank < hostRank)) continue;
            if (!Win32Helper.IsWindowInCurrentProcess(hwnd)) continue;
            WindowFacts before = ReadWindow(hwnd, host, desktopView, ranks);
            bool wasLifted = released?.Contains(hwnd) == true;
            bool detached = widget.KeepDetached || hwnd == foreground;
            bool followedHost = leavingTopMost && before.Owned &&
                _last.TryGetValue(hwnd, out var prior) && prior.TopMost;
            // Explorer can lower its normal-band host separately from the
            // foreground notification. Re-anchor only peers we actually moved
            // and only when an application has come between them and the host.
            bool stranded = phase == Phase.Resting && _placed.Contains(hwnd) && !detached &&
                ((ranks.TryGetValue(foreground, out int appRank) && rank < appRank && appRank < hostRank) ||
                 WidgetLayerService.FindForeignWindowBelow(hwnd) != IntPtr.Zero);
            bool rebed = !detached && !before.TopMost && (wasLifted || followedHost || stranded);
            string action = wasLifted ? "release" : "none";
            if (widget.CanRepair && before.Visible && !before.Minimized && !before.Cloaked &&
                (rank > hostRank || rebed))
            {
                displaced.Add(widget with { KeepDetached = detached });
                action = rebed ? "rebed" : "place";
            }
            samples.Add((widget, before, action));
        }

        if (displaced.Count > 0)
        {
            WidgetLayerService.RepairShowDesktopOrder(desktopView, host, promoted, displaced);
            ranks = ReadRanks();
        }
        string phaseName = promoted ? "show" : desktopForeground ? "desktop-foreground" : "restore";
        foreach ((ShowDesktopWidget widget, WindowFacts before, string action) in samples)
        {
            IntPtr hwnd = widget.Handle;
            WindowFacts after = displaced.Count > 0 ? ReadWindow(hwnd, host, desktopView, ranks) : before;
            string result = action is "place" or "rebed" && after.Order != "above" ? "place-failed" : action;
            if (result is "place" or "rebed") _placed.Add(hwnd);
            if (edge || action != "none" || !_last.TryGetValue(hwnd, out var last) || last != after || before != after)
            {
                log($"[ShowDesktop] round={_round} phase={phaseName} source={source} hwnd=0x{hwnd:X} " +
                    $"host=0x{host:X} hostTopMost={promoted} desktopForeground={desktopForeground} " +
                    $"visibleBefore={before.Visible} minimizedBefore={before.Minimized} ownedBefore={before.Owned} " +
                    $"owned={after.Owned} visible={after.Visible} minimized={after.Minimized} cloaked={after.Cloaked} " +
                    $"topMost={after.TopMost} eligible={widget.CanRepair} orderBefore={before.Order} orderAfter={after.Order} action={result}");
            }
            _last[hwnd] = after;
        }
        if (phase == Phase.Resting && source == "shell-settled")
        {
            _placed.Clear();
            _last.Clear();
        }
    }

    private static Dictionary<IntPtr, int> ReadRanks()
    {
        Dictionary<IntPtr, int> ranks = [];
        Win32Helper.EnumWindows((hwnd, _) =>
        {
            ranks[hwnd] = ranks.Count;
            return true;
        }, IntPtr.Zero);
        return ranks;
    }

    private static WindowFacts ReadWindow(IntPtr hwnd, IntPtr host, IntPtr view, Dictionary<IntPtr, int> ranks) =>
        new(Win32Helper.GetWindowLongPtr(hwnd, Win32Helper.GWLP_HWNDPARENT) == view,
            Win32Helper.IsWindowVisible(hwnd), MonitorAndBackdropInterop.IsIconic(hwnd) != 0,
            Win32Helper.IsWindowCloaked(hwnd), Win32Helper.IsWindowTopMost(hwnd),
            ranks.TryGetValue(hwnd, out int widgetRank) && ranks.TryGetValue(host, out int hostRank)
                ? widgetRank < hostRank ? "above" : "below" : "unknown");

    private readonly record struct WindowFacts(bool Owned, bool Visible, bool Minimized, bool Cloaked, bool TopMost, string Order);
}
