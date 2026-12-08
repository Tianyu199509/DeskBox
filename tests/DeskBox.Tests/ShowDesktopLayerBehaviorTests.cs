using DeskBox.Services;
using Xunit.Abstractions;

namespace DeskBox.Tests;

public sealed class ShowDesktopLayerBehaviorTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ColdManagerRefreshesEachCommittedSwitchChangeOnce(bool initial)
    {
        string root = Directory.CreateTempSubdirectory("DeskBox-Layer-").FullName;
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.WidgetLayerMode = SettingsService.WidgetLayerModeDynamic;
            settings.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop = initial;
            var files = new FileService();
            var manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
                new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(root)), () => root,
                recycleManagedFolderDeletes: false);
            var refreshes = new List<bool>();
            void Refresh(string reason)
            {
                Assert.Equal("show-desktop-visibility-changed", reason);
                refreshes.Add(settings.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop);
            }
            manager.ApplyWidgetLayerModeIfChanged(Refresh);
            settings.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop = !initial;
            manager.ApplyWidgetLayerModeIfChanged(Refresh);
            manager.ApplyWidgetLayerModeIfChanged(Refresh);
            settings.Settings.WidgetShell.KeepWidgetsVisibleOnShowDesktop = initial;
            manager.ApplyWidgetLayerModeIfChanged(Refresh);
            Assert.Equal(new[] { !initial, initial }, refreshes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReattachPlacesWidgetAboveHostAndOnlyUndoesItsOwnLift()
    {
        using var host = new TestWindow(topMost: true);
        using var widget = new TestWindow();
        using var overlay = new TestWindow(topMost: true);
        using var hidden = new TestWindow(visible: false);
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.True(Above(overlay.Handle, host.Handle));
        Assert.True(WidgetLayerService.PlaceAboveShowDesktopHost(widget.Handle, host.Handle, false));
        Assert.True(Above(widget.Handle, host.Handle));
        Assert.True(Above(overlay.Handle, widget.Handle));
        Assert.True(WidgetLayerService.WasLiftedForShowDesktop(widget.Handle));
        Assert.True(WidgetLayerService.PlaceAboveShowDesktopHost(overlay.Handle, host.Handle, false));
        Assert.False(WidgetLayerService.PlaceAboveShowDesktopHost(hidden.Handle, host.Handle, false));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Win32Helper.ClearWindowTopMost(host.Handle);
        WidgetLayerService.ClearShowDesktopLift(widget.Handle);
        WidgetLayerService.ClearShowDesktopLift(overlay.Handle);
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.False(WidgetLayerService.PlaceAboveShowDesktopHost(widget.Handle, host.Handle, false));
    }

    [Fact]
    public void HoverLeaveRestoresOwnedPeersAbovePromotedDesktopInRequestedOrder()
    {
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var first = new TestWindow();
        using var second = new TestWindow();

        void Restore(params IntPtr[] handles) =>
            Assert.True(WidgetLayerService.RestoreAboveShowDesktopHost(handles, host.Handle, false, view.Handle));

        Restore(first.Handle, second.Handle);
        Assert.True(WidgetLayerService.PlaceAboveShowDesktopHost(second.Handle, host.Handle, false, raiseAbovePeers: true));
        Assert.True(Above(second.Handle, first.Handle));
        // The hover raise detaches the window. Exercise the single-window
        // collapse restore, followed by the manager's whole-group restore.
        WidgetLayerService.ReleaseWindow(second.Handle);
        Restore(second.Handle);
        Assert.Equal(view.Handle, Win32Helper.GetWindowLongPtr(second.Handle, Win32Helper.GWLP_HWNDPARENT));
        Assert.True(Above(second.Handle, host.Handle));
        Restore(first.Handle, second.Handle);
        Assert.True(Above(first.Handle, second.Handle));
        Assert.True(Above(second.Handle, host.Handle));
        Assert.True(Win32Helper.IsWindowVisible(first.Handle));
        Assert.True(Win32Helper.IsWindowVisible(second.Handle));
    }

    [Fact]
    public void ThreeShowDesktopCyclesRepairAnAlreadyOwnedWidgetWithoutPointerInput()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        using var minimized = new TestWindow();
        var session = new ShowDesktopLayerSession();
        var log = new List<string>();
        ShowDesktopWidget[] widgets = [new(widget.Handle, true), new(hidden.Handle, false), new(minimized.Handle, true)];

        foreach (var item in widgets)
        {
            Win32Helper.SetWindowLongPtr(item.Handle, Win32Helper.GWLP_HWNDPARENT, view.Handle);
            Assert.Equal(view.Handle, Win32Helper.GetWindowLongPtr(item.Handle, Win32Helper.GWLP_HWNDPARENT));
        }
        Win32Helper.ShowWindow(minimized.Handle, 7); // SW_SHOWMINNOACTIVE
        void Record(string line)
        {
            log.Add(line);
            output.WriteLine(line);
        }
        void Observe() => session.Observe(view.Handle, IntPtr.Zero, () => widgets, "shell-settled", Record);

        for (int round = 1; round <= 3; round++)
        {
            Win32Helper.SetWindowTopMost(host.Handle);
            // Demoting an owned HWND can demote its owner too. Model the
            // failing order explicitly while keeping Explorer's band intact.
            Assert.True(Win32Helper.SetWindowPos(widget.Handle, host.Handle, 0, 0, 0, 0,
                Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER));
            Assert.True(Win32Helper.IsWindowTopMost(host.Handle));
            Assert.True(Above(host.Handle, widget.Handle));
            Observe();
            Assert.True(Above(widget.Handle, host.Handle));
            Assert.Equal(view.Handle, Win32Helper.GetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT));
            Assert.True(Win32Helper.IsWindowVisible(widget.Handle));
            Assert.Equal(0, MonitorAndBackdropInterop.IsIconic(widget.Handle));
            Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
            Assert.NotEqual(0, MonitorAndBackdropInterop.IsIconic(minimized.Handle));

            string Entry(IntPtr hwnd, string phase) => Assert.Single(log.Where(line =>
                line.Contains($"round={round} phase={phase} ", StringComparison.Ordinal) &&
                line.Contains($"hwnd=0x{hwnd:X} ", StringComparison.Ordinal)));
            string repaired = Entry(widget.Handle, "show");
            Assert.Contains("owned=True visible=True minimized=False", repaired);
            Assert.Contains("orderBefore=below orderAfter=above action=place", repaired);
            Assert.Contains("visible=False", Entry(hidden.Handle, "show"));
            Assert.Contains("minimized=True", Entry(minimized.Handle, "show"));
            int lines = log.Count;
            Observe();
            Assert.Equal(lines, log.Count);

            Win32Helper.ClearWindowTopMost(host.Handle);
            Observe();
            Assert.False(WidgetLayerService.WasLiftedForShowDesktop(widget.Handle));
            Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
            Assert.True(Above(widget.Handle, host.Handle));
            Assert.True(Win32Helper.IsWindowVisible(widget.Handle));
            Assert.Equal(0, MonitorAndBackdropInterop.IsIconic(widget.Handle));
            Assert.Contains("orderAfter=above", Entry(widget.Handle, "restore"));
            Assert.Contains("hostTopMost=False", Entry(widget.Handle, "restore"));
            Assert.Contains("orderAfter=", Entry(hidden.Handle, "restore"));
            Assert.Contains("minimized=True", Entry(minimized.Handle, "restore"));
        }
    }

    [Fact]
    public void DesktopForegroundRepairsBelowHostWithoutPromotingANormalWidget()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        Win32Helper.SetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT, view.Handle);
        Assert.True(Win32Helper.SetWindowPos(widget.Handle, host.Handle, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER));
        Assert.True(Above(host.Handle, widget.Handle));

        var log = new List<string>();
        var session = new ShowDesktopLayerSession();
        session.Observe(view.Handle, host.Handle, () => [new(widget.Handle, true)], "foreground", log.Add);

        Assert.True(Above(widget.Handle, host.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.Contains("orderBefore=below orderAfter=above action=place", Assert.Single(log));
    }

    private static bool Above(IntPtr window, IntPtr other)
    {
        for (IntPtr previous = Win32Helper.GetWindow(other, Win32Helper.GW_HWNDPREV);
            previous != IntPtr.Zero; previous = Win32Helper.GetWindow(previous, Win32Helper.GW_HWNDPREV))
        {
            if (previous == window) return true;
        }
        return false;
    }

    private sealed class TestWindow : IDisposable
    {
        public IntPtr Handle { get; }
        public TestWindow(bool visible = true, IntPtr parent = default, bool topMost = false)
        {
            int style = parent == IntPtr.Zero ? Win32Helper.WS_POPUP : Win32Helper.WS_CHILD;
            int extended = Win32Helper.WS_EX_NOACTIVATE | Win32Helper.WS_EX_TOOLWINDOW;
            Handle = Win32Helper.CreateWindowEx(extended | (topMost ? Win32Helper.WS_EX_TOPMOST : 0),
                "STATIC", null, style | (visible ? Win32Helper.WS_VISIBLE : 0),
                -30000, -30000, 1, 1, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Assert.NotEqual(IntPtr.Zero, Handle);
        }

        public void Dispose()
        {
            WidgetLayerService.ReleaseWindow(Handle);
            Win32Helper.DestroyWindow(Handle);
        }
    }
}
