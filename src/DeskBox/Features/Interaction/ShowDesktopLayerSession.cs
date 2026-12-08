using DeskBox.Platform;

namespace DeskBox.Services;

internal readonly record struct ShowDesktopWidget(IntPtr Handle, bool CanRepair);

/// <summary>Observes Explorer's desktop promotion and foreground transitions on the UI thread.</summary>
internal sealed class ShowDesktopLayerSession
{
    private readonly Dictionary<IntPtr, WindowFacts> _last = [];
    private string _phase = "restore";
    private IntPtr _host;
    private int _round;
    private bool _sawPromotion;

    internal void Reset()
    {
        _last.Clear();
        _phase = "restore";
        _host = IntPtr.Zero;
        _sawPromotion = false;
    }

    internal void Observe(IntPtr desktopView, IntPtr foreground, Func<IEnumerable<ShowDesktopWidget>> windows,
        string source, Action<string> log)
    {
        IntPtr host = Win32Helper.GetAncestor(desktopView, Win32Helper.GA_ROOT);
        if (host == IntPtr.Zero) return;
        if (_host != host)
        {
            Reset();
            _host = host;
        }

        bool promoted = Win32Helper.IsWindowTopMost(host);
        bool desktopForeground = foreground == host || foreground == desktopView;
        string phase = promoted ? "show" : desktopForeground ? "desktop-foreground" : "restore";
        if (_phase == "restore" && phase == "restore") return;

        bool edge = phase != _phase;
        if (edge && (_phase == "restore" || (promoted && _sawPromotion)))
        {
            _round++;
            _sawPromotion = false;
        }
        _sawPromotion |= promoted;
        _phase = phase;

        // One Z-order snapshot for all widgets, including hidden HWNDs. A
        // missing handle is unknown, never evidence that it is below Explorer.
        var ranks = ReadRanks();
        var samples = new List<(ShowDesktopWidget Widget, WindowFacts Before, string Action)>();
        bool changed = false;
        // Insert displaced peers highest-first to preserve their relative order.
        foreach (ShowDesktopWidget widget in windows().OrderBy(w => ranks.GetValueOrDefault(w.Handle, int.MaxValue)))
        {
            IntPtr hwnd = widget.Handle;
            if (!Win32Helper.IsWindowInCurrentProcess(hwnd)) continue;
            WindowFacts before = ReadWindow(hwnd, host, desktopView, ranks);
            string action = "none";
            WindowFacts current = before;
            if (!promoted && WidgetLayerService.WasLiftedForShowDesktop(hwnd))
            {
                WidgetLayerService.ClearShowDesktopLift(hwnd);
                action = "release";
                current = ReadWindow(hwnd, host, desktopView, ReadRanks());
            }
            if (widget.CanRepair && current.Owned && current.Visible &&
                !current.Minimized && !current.Cloaked && current.Order == "below")
            {
                // Keep the current owner. Crossing a promoted host may require
                // a temporary TOPMOST lift; a normal-band host never does.
                bool placed = promoted
                    ? WidgetLayerService.PlaceAboveShowDesktopHost(hwnd, host, showWindow: false)
                    : PlaceAboveNormalDesktop(hwnd, host);
                action = placed ? "place" : "place-failed";
            }

            changed |= action != "none";
            samples.Add((widget, before, action));
        }

        if (changed) ranks = ReadRanks();
        foreach ((ShowDesktopWidget widget, WindowFacts before, string action) in samples)
        {
            IntPtr hwnd = widget.Handle;
            WindowFacts after = changed ? ReadWindow(hwnd, host, desktopView, ranks) : before;
            string result = action == "place" && after.Order != "above" ? "place-failed" : action;
            if (edge || !_last.TryGetValue(hwnd, out var last) || last != after || before != after)
            {
                log($"[ShowDesktop] round={_round} phase={phase} source={source} hwnd=0x{hwnd:X} " +
                    $"host=0x{host:X} hostTopMost={promoted} desktopForeground={desktopForeground} " +
                    $"visibleBefore={before.Visible} minimizedBefore={before.Minimized} " +
                    $"owned={after.Owned} visible={after.Visible} minimized={after.Minimized} cloaked={after.Cloaked} " +
                    $"topMost={after.TopMost} eligible={widget.CanRepair} orderBefore={before.Order} orderAfter={after.Order} action={result}");
            }
            _last[hwnd] = after;
        }
        if (phase == "restore") _last.Clear();
    }

    private static bool PlaceAboveNormalDesktop(IntPtr hwnd, IntPtr host)
    {
        IntPtr predecessor = Win32Helper.GetWindow(host, Win32Helper.GW_HWNDPREV);
        if (!Win32Helper.IsWindow(host) || Win32Helper.IsWindowTopMost(host)) return false;
        IntPtr anchor = predecessor == IntPtr.Zero || Win32Helper.IsWindowTopMost(predecessor)
            ? Win32Helper.HWND_TOP : predecessor;
        return Win32Helper.SetWindowPos(hwnd, anchor, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER);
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
