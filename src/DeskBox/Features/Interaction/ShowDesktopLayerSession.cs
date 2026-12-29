using DeskBox.Platform;

namespace DeskBox.Services;

internal readonly record struct ShowDesktopWidget(
    IntPtr Handle, bool CanRepair, bool KeepDetached = false, bool DesktopPinned = false);

/// <summary>Observes Explorer's desktop promotion and foreground transitions on the UI thread.</summary>
internal sealed class ShowDesktopLayerSession
{
    private readonly Dictionary<IntPtr, WindowFacts> _last = [];
    private readonly HashSet<IntPtr> _placed = [];
    private enum Phase { Resting, DesktopForeground, Promoted }
    private Phase _phase;
    private IntPtr _host;
    private int _round;
    internal bool NeedsRecheck { get; private set; }
    internal bool RepairedOrder { get; private set; }

    internal void Reset()
    {
        WidgetLayerService.ReleaseShowDesktopLifts();
        _last.Clear();
        _placed.Clear();
        NeedsRecheck = false;
        _phase = Phase.Resting;
        _host = IntPtr.Zero;
    }

    internal void Observe(IntPtr desktopView, IntPtr foreground, Func<IEnumerable<ShowDesktopWidget>> windows,
        string source, Action<string> log)
    {
        RepairedOrder = false;
        IntPtr host = Win32Helper.GetAncestor(desktopView, Win32Helper.GA_ROOT);
        if (host == IntPtr.Zero || (_host != IntPtr.Zero && _host != host)) Reset();
        if (host == IntPtr.Zero)
        {
            NeedsRecheck = true;
            return;
        }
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
        if (idle && source == "foreground" && !NeedsRecheck) return;
        NeedsRecheck = false;

        // A desktop reorder can arrive after focus has already moved on.
        // Rank, not the TOPMOST bit or owner, tells us who is obscured.
        var ranks = ReadRanks();
        if (!ranks.TryGetValue(host, out int hostRank))
        {
            NeedsRecheck = true;
            return;
        }
        bool hasAppRank = ranks.TryGetValue(foreground, out int appRank);
        var beforeRanks = ranks;
        int beforeHost = hostRank;
        int beforeForeground = hasAppRank ? appRank : -1;
        // A rapid desktop <-> app gesture can be coalesced into a single
        // resting sample. Pinned windows do not need a previous placement by
        // this observer to qualify for correction below the foreground app.
        bool checkPinned = phase == Phase.Resting && hasAppRank &&
            appRank < hostRank && Win32Helper.IsWindowVisible(foreground) &&
            MonitorAndBackdropInterop.IsIconic(foreground) == 0 && !Win32Helper.IsWindowCloaked(foreground);
        bool waitingForDescent = false;
        var samples = new List<(ShowDesktopWidget Widget, WindowFacts Before, string Action)>();
        var displaced = new List<ShowDesktopWidget>();
        foreach (var widget in windows().OrderBy(w => ranks.GetValueOrDefault(w.Handle, int.MaxValue)))
        {
            IntPtr hwnd = widget.Handle;
            if (!ranks.TryGetValue(hwnd, out int rank)) continue;
            bool pinnedAboveApp = checkPinned && widget.DesktopPinned && rank < appRank;
            if (idle && rank < hostRank && !pinnedAboveApp) continue;
            if (!Win32Helper.IsWindowInCurrentProcess(hwnd)) continue;
            WindowFacts before = ReadWindow(hwnd, host, desktopView, ranks);
            bool wasLifted = released?.Contains(hwnd) == true;
            bool detached = widget.KeepDetached || hwnd == foreground;
            // Explorer may have lifted an already-owned resting widget
            // before our first sample. Its own descent need not lower that
            // widget. Do not adopt a detached, interactive or unrelated lift.
            if (promoted && !detached && widget.CanRepair && before.Owned && before.TopMost &&
                before.Visible && !before.Minimized && !before.Cloaked)
                WidgetLayerService.RecordShowDesktopLift(hwnd, desktopView);
            bool followedHost = leavingTopMost && before.Owned &&
                _last.TryGetValue(hwnd, out var prior) && prior.TopMost;
            // Explorer can lower its normal-band host separately from the
            // foreground notification. Dynamic windows need our placement
            // evidence; resting pinned windows must also respect the foreground
            // when Explorer changed the owner band's order without our help.
            bool pending = _placed.Contains(hwnd);
            bool stranded = phase == Phase.Resting && !detached &&
                (pinnedAboveApp || (pending &&
                    ((hasAppRank && rank < appRank && appRank < hostRank) ||
                     WidgetLayerService.FindForeignWindowBelow(hwnd) != IntPtr.Zero)));
            bool rebed = !detached && !before.TopMost && (wasLifted || followedHost || stranded);
            string action = wasLifted ? "release" : "none";
            if (before.Visible && !before.Minimized && (rank > hostRank || rebed))
            {
                if (widget.CanRepair && !before.Cloaked)
                {
                    displaced.Add(widget with { KeepDetached = detached });
                    action = rebed ? "rebed" : "place";
                }
                else
                {
                    // DWM cloak and tray/bounds transitions can end after the
                    // last Explorer event. Never show or move a blocked HWND.
                    NeedsRecheck = true;
                    if (rebed) _placed.Add(hwnd);
                }
            }
            if (phase == Phase.Resting && pending && !detached && before.Visible &&
                !before.Minimized && (!hasAppRank || hostRank < appRank))
            {
                waitingForDescent = true;
            }
            samples.Add((widget, before, action));
        }

        // USER32 can accept a placement without committing the requested
        // order. Verify both sides of the normal band before yielding. Limit
        // this to one fresh attempt, then let the settled observer take over.
        for (int attempt = 0; displaced.Count > 0 && attempt < 2; attempt++)
        {
            RepairedOrder = true;
            WidgetLayerService.RepairShowDesktopOrder(desktopView, host, promoted, displaced);
            ranks = ReadRanks();
            // A deferred positioning transaction changes both boundaries.
            // Never compare a committed widget index with an old app index.
            if (!ranks.TryGetValue(host, out hostRank) ||
                Win32Helper.GetAncestor(desktopView, Win32Helper.GA_ROOT) != host ||
                Win32Helper.IsWindowTopMost(host) != promoted)
            {
                NeedsRecheck = true;
                return;
            }
            hasAppRank = ranks.TryGetValue(foreground, out appRank);
            checkPinned = phase == Phase.Resting && hasAppRank && appRank < hostRank &&
                Win32Helper.IsWindowVisible(foreground) && MonitorAndBackdropInterop.IsIconic(foreground) == 0 &&
                !Win32Helper.IsWindowCloaked(foreground);
            if (promoted || attempt != 0 || !displaced.Any(w =>
                ranks.TryGetValue(w.Handle, out int rank) &&
                (rank > hostRank || (checkPinned && !w.KeepDetached && rank < appRank))))
                break;

            // The previous move can synchronously start a transition, close a
            // widget or change its lease. Never repeat a stale group operation.
            var eligible = windows().Where(w => w.CanRepair)
                .Select(w => w with { KeepDetached = w.KeepDetached || w.Handle == foreground }).ToHashSet();
            if (displaced.Any(w => !eligible.Contains(w) ||
                    !ranks.ContainsKey(w.Handle) || !Win32Helper.IsWindowInCurrentProcess(w.Handle) ||
                    !Win32Helper.IsWindowVisible(w.Handle) || MonitorAndBackdropInterop.IsIconic(w.Handle) != 0 ||
                    Win32Helper.IsWindowCloaked(w.Handle) || Win32Helper.IsWindowTopMost(w.Handle)))
            {
                NeedsRecheck = true;
                break;
            }
        }
        string phaseName = promoted ? "show" : desktopForeground ? "desktop-foreground" : "restore";
        foreach ((ShowDesktopWidget widget, WindowFacts before, string action) in samples)
        {
            IntPtr hwnd = widget.Handle;
            WindowFacts after = displaced.Count > 0 ? ReadWindow(hwnd, host, desktopView, ranks) : before;
            string result = action is "place" or "rebed" && after.Order != "above" ? "place-failed" : action;
            if (result is "place" or "rebed") _placed.Add(hwnd);
            if (result == "place-failed") NeedsRecheck = true;
            if (phase == Phase.Resting && !widget.KeepDetached &&
                ((widget.DesktopPinned && checkPinned) || _placed.Contains(hwnd)) &&
                after.Visible && !after.Minimized && !after.TopMost &&
                hasAppRank && appRank < hostRank && ranks.TryGetValue(hwnd, out int finalRank) && finalRank < appRank)
            {
                NeedsRecheck = true;
                if (result == "rebed") result = "rebed-pending";
            }
            if (edge || action != "none" || !_last.TryGetValue(hwnd, out var last) || last != after || before != after)
            {
                log($"[ShowDesktop] round={_round} phase={phaseName} source={source} hwnd=0x{hwnd:X} " +
                    $"host=0x{host:X} hostTopMost={promoted} desktopForeground={desktopForeground} " +
                    $"visibleBefore={before.Visible} minimizedBefore={before.Minimized} ownedBefore={before.Owned} " +
                    $"owned={after.Owned} visible={after.Visible} minimized={after.Minimized} cloaked={after.Cloaked} " +
                    $"topMost={after.TopMost} eligible={widget.CanRepair} orderBefore={before.Order} orderAfter={after.Order} action={result} rank={ranks.GetValueOrDefault(hwnd,-1)} appRank={(hasAppRank ? appRank : -1)} hostRank={hostRank} " +
                    $"rankBefore={beforeRanks.GetValueOrDefault(hwnd,-1)} appRankBefore={beforeForeground} hostRankBefore={beforeHost}");
            }
            _last[hwnd] = after;
        }
        if (phase == Phase.Resting && source is "shell-settled" or "recheck")
        {
            // The foreground may change before Explorer commits the host
            // descent. Keep the evidence through that edge, including when a
            // transition prevented the first repair.
            if (waitingForDescent && (source == "shell-settled" || foreground != IntPtr.Zero))
                NeedsRecheck = true;
            if (!NeedsRecheck)
            {
                _placed.Clear();
                _last.Clear();
            }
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
