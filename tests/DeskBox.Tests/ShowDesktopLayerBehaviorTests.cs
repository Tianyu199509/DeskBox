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
        Assert.True(Win32Helper.IsWindowTopMost(widget.Handle));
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
            Assert.Null(WidgetLayerService.ReleaseShowDesktopLifts());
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
    public void PinnedFileClickRestoresAnOwnedWindowBeforeTheForegroundObserverRuns()
    {
        using var wallpaper = new TestWindow();
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var peer = new TestWindow();
        using var widget = new TestWindow();
        PlaceAfter(wallpaper.Handle, Win32Helper.HWND_BOTTOM);
        PlaceAfter(host.Handle, Win32Helper.HWND_BOTTOM);
        PlaceAfter(wallpaper.Handle, host.Handle);
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "initial", out _));
        PlaceAfter(widget.Handle, peer.Handle);
        var session = new ShowDesktopLayerSession();
        var log = new List<string>();
        void Observe(IntPtr foreground) => session.Observe(view.Handle, foreground,
            () => [new(widget.Handle, true)], "foreground", log.Add);

        for (int click = 0; click < 3; click++)
        {
            Observe(host.Handle);
            PlaceAfter(widget.Handle, host.Handle);
            Assert.True(Above(host.Handle, widget.Handle));
            Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
                [widget.Handle], view.Handle, false, "file-surface-pointer", out bool moved));
            Assert.True(moved);
            Assert.True(Above(widget.Handle, host.Handle));
            Assert.True(Above(peer.Handle, widget.Handle));
            Assert.True(Above(host.Handle, wallpaper.Handle));
            Assert.Equal(view.Handle, Owner(widget.Handle));
            Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
            Observe(widget.Handle);
        }
        Assert.DoesNotContain(log, line => line.Contains("action=place", StringComparison.Ordinal));
    }

    [Fact]
    public void PinnedGroupUsesTheHostBoundaryAndDoesNotMoveHealthyPeersOnTheNextClick()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var peer = new TestWindow();
        using var app = new TestWindow();
        IntPtr[] handles = [first.Handle, second.Handle];
        bool Restore(out bool moved) => WidgetLayerService.RestoreDesktopIconLayer(
            handles, view.Handle, false, "pinned-siblings", out moved);
        Assert.True(Restore(out _));

        // The second target is the host's immediate predecessor. The first
        // has slipped behind it. Never use a member of the batch as anchor.
        PlaceAfter(peer.Handle, app.Handle);
        PlaceAfter(host.Handle, peer.Handle);
        PlaceAfter(second.Handle, peer.Handle);
        PlaceAfter(first.Handle, host.Handle);
        Assert.True(Restore(out bool changed));
        Assert.True(changed);
        Assert.True(Above(app.Handle, peer.Handle));
        Assert.True(Above(peer.Handle, first.Handle));
        Assert.True(Above(first.Handle, second.Handle));
        Assert.True(Above(second.Handle, host.Handle));
        Assert.Equal(view.Handle, Owner(first.Handle));
        Assert.Equal(view.Handle, Owner(second.Handle));

        // A healthy peer between members is not a reason to reorder them.
        PlaceAfter(peer.Handle, first.Handle);
        Assert.True(Restore(out changed));
        Assert.False(changed);
        Assert.True(Above(first.Handle, peer.Handle));
        Assert.True(Above(peer.Handle, second.Handle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PinnedRestoreChecksTheCommittedOrderAndRetriesAtMostOnce(bool blockBoth)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        bool Restore(out bool moved) => WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "click", out moved);
        Assert.True(Restore(out _));
        PlaceAfter(widget.Handle, host.Handle);

        // USER32 can accept the request without committing the requested
        // order. Suppress the first move (or both) inside our test HWND.
        int requests = 0;
        bool unsafeMove = false;
        const uint required = Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER;
        Win32Helper.SubclassProc filter = (hwnd, msg, wParam, lParam, _, _) =>
        {
            if (msg == Win32Helper.WM_WINDOWPOSCHANGING &&
                Win32Helper.TryReadWindowPos(lParam, out var pos) &&
                (pos.flags & Win32Helper.SWP_NOZORDER) == 0)
            {
                requests++;
                unsafeMove |= pos.hwndInsertAfter == Win32Helper.HWND_BOTTOM ||
                    (pos.flags & required) != required || (pos.flags & Win32Helper.SWP_SHOWWINDOW) != 0;
                if (requests == 1 || blockBoth)
                    Win32Helper.SuppressWindowPosZOrder(lParam, pos);
            }
            return Win32Helper.DefSubclassProc(hwnd, msg, wParam, lParam);
        };
        Assert.True(Win32Helper.SetWindowSubclass(widget.Handle, filter, 783, 0));
        try
        {
            Assert.Equal(!blockBoth, Restore(out bool moved));
            Assert.Equal(!blockBoth, moved);
            Assert.Equal(2, requests);
            Assert.False(unsafeMove);
            Assert.Equal(!blockBoth, Above(widget.Handle, host.Handle));
            if (!blockBoth)
            {
                Assert.True(Restore(out moved));
                Assert.False(moved);
                Assert.Equal(2, requests);
            }
        }
        finally
        {
            Win32Helper.RemoveWindowSubclass(widget.Handle, filter, 783);
        }
    }

    [Fact]
    public void PinnedRestoreShowsOnlyOnAnExplicitShowRequest()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow(visible: false);
        PlaceAfter(widget.Handle, host.Handle);
        bool Restore(bool show) => WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, show, "visibility", out _);
        Assert.True(Restore(false));
        Assert.False(Win32Helper.IsWindowVisible(widget.Handle));
        Assert.True(Restore(true));
        Assert.True(Win32Helper.IsWindowVisible(widget.Handle));
        Assert.True(Above(widget.Handle, host.Handle));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalDesktopReorderRepairsAllSevenPeersAfterDynamicInteraction(bool clickedAbove)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var third = new TestWindow();
        using var fourth = new TestWindow();
        using var fifth = new TestWindow();
        using var sixth = new TestWindow();
        using var clicked = new TestWindow();
        using var app = new TestWindow();
        ShowDesktopWidget[] widgets = [new(clicked.Handle, true), new(sixth.Handle, true),
            new(fifth.Handle, true), new(fourth.Handle, true), new(third.Handle, true),
            new(second.Handle, true), new(first.Handle, true)];
        var session = new ShowDesktopLayerSession();
        var log = new List<string>();
        // The foreground callback sees an intact group. Explorer then moves
        // the normal-band host above the detached peers without minimizing them.
        session.Observe(view.Handle, host.Handle, () => widgets, "foreground", log.Add);
        PlaceAfter(host.Handle, clickedAbove ? clicked.Handle : app.Handle);
        Assert.True(Above(host.Handle, sixth.Handle));
        Assert.Equal(clickedAbove, Above(clicked.Handle, host.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(host.Handle));
        session.Observe(view.Handle, host.Handle, () => widgets, "shell-settled", log.Add);

        IntPtr previous = app.Handle;
        foreach (var widget in widgets)
        {
            Assert.True(Above(previous, widget.Handle));
            Assert.True(Above(widget.Handle, host.Handle));
            Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
            Assert.True(Win32Helper.IsWindowVisible(widget.Handle));
            previous = widget.Handle;
        }
        int lines = log.Count;
        session.Observe(view.Handle, host.Handle, () => widgets, "shell-settled", log.Add);
        Assert.Equal(lines, log.Count);
    }

    [Fact]
    public void ClickBetweenRoundsCanDetachTheGroupWithoutLosingAnyPeer()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var peer = new TestWindow();
        using var clicked = new TestWindow();
        using var app = new TestWindow();
        var session = new ShowDesktopLayerSession();
        bool leased = false;
        void Observe(IntPtr foreground, string source) => session.Observe(view.Handle, foreground,
            () => [new(clicked.Handle, true, leased), new(peer.Handle, true, leased)], source, output.WriteLine);

        for (int round = 0; round < 3; round++)
        {
            PlaceAfter(host.Handle, app.Handle);
            Observe(host.Handle, "shell-settled");
            Assert.True(Above(app.Handle, clicked.Handle));
            Assert.True(Above(clicked.Handle, peer.Handle));
            Assert.True(Above(peer.Handle, host.Handle));
            Assert.Equal(view.Handle, Owner(peer.Handle));
            Assert.Equal(view.Handle, Owner(clicked.Handle));

            // The next click raises both peers. A retained foreground HWND
            // does not imply the other peers still have a desktop owner.
            Assert.True(WidgetLayerService.BringGroupToNormalBandWithoutActivation(
                [clicked.Handle, peer.Handle], "test-click"));
            leased = true;
            Observe(clicked.Handle, "foreground");
            PlaceAfter(host.Handle, clicked.Handle);
            Observe(clicked.Handle, "shell-settled");
            Assert.True(Above(clicked.Handle, peer.Handle));
            Assert.True(Above(peer.Handle, host.Handle));
            Assert.Equal(IntPtr.Zero, Owner(peer.Handle));
            Assert.Equal(IntPtr.Zero, Owner(clicked.Handle));
            Assert.False(Win32Helper.IsWindowTopMost(peer.Handle));
            leased = false;
            PlaceAfter(app.Handle, Win32Helper.HWND_TOP);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalHostReturningBehindAnAppDoesNotStrandARepairedWidgetAboveIt(bool lateReorder)
    {
        using var widget = new TestWindow();
        using var app = new TestWindow();
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        var session = new ShowDesktopLayerSession();
        void Observe(IntPtr foreground, string source) => session.Observe(view.Handle, foreground,
            () => [new(widget.Handle, true)], source, output.WriteLine);
        Observe(host.Handle, "foreground");
        Assert.True(Above(widget.Handle, host.Handle));

        if (lateReorder) Observe(app.Handle, "foreground");
        PlaceAfter(host.Handle, app.Handle);
        Observe(app.Handle, lateReorder ? "shell-settled" : "foreground");
        Assert.True(Above(app.Handle, widget.Handle));
        Assert.True(Above(widget.Handle, host.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
    }

    [Fact]
    public void PromotedDesktopReturnsDetachedAndRestingPeersWithoutTakingAnotherTopmost()
    {
        using var rest = new TestWindow();
        using var active = new TestWindow();
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var overlay = new TestWindow(topMost: true);
        var session = new ShowDesktopLayerSession();
        ShowDesktopWidget[] widgets = [new(active.Handle, true, true), new(rest.Handle, true), new(overlay.Handle, true)];
        void Observe(IntPtr foreground) => session.Observe(view.Handle, foreground, () => widgets,
            "shell-settled", output.WriteLine);

        Observe(host.Handle);
        Assert.True(Above(overlay.Handle, active.Handle));
        Assert.True(Above(active.Handle, rest.Handle));
        Assert.True(Above(rest.Handle, host.Handle));
        Assert.Equal(IntPtr.Zero, Owner(active.Handle));
        Assert.Equal(view.Handle, Owner(rest.Handle));
        Win32Helper.ClearWindowTopMost(host.Handle);
        using var app = new TestWindow();
        Observe(app.Handle);
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(active.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(rest.Handle));
        Assert.True(Above(app.Handle, rest.Handle));
        Assert.True(Above(rest.Handle, host.Handle));
        Assert.Equal(IntPtr.Zero, Owner(active.Handle));
    }

    [Fact]
    public void LostHostReleasesOnlyTemporaryLiftsAndReplacementIsObserved()
    {
        using var widget = new TestWindow();
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var overlay = new TestWindow(topMost: true);
        var session = new ShowDesktopLayerSession();
        void Observe(IntPtr desktop) => session.Observe(desktop, IntPtr.Zero,
            () => [new(widget.Handle, true, true), new(overlay.Handle, true)], "shell-settled", output.WriteLine);
        Observe(view.Handle);
        Assert.True(Win32Helper.IsWindowTopMost(widget.Handle));
        Observe(IntPtr.Zero);
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        using var replacement = new TestWindow();
        using var newView = new TestWindow(parent: replacement.Handle);
        Observe(newView.Handle);
        Assert.True(Above(widget.Handle, replacement.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
    }

    [Fact]
    public void DetachedHiddenMinimizedAndTransitioningPeersAreNotShownOrReowned()
    {
        using var hidden = new TestWindow(visible: false);
        using var minimized = new TestWindow();
        using var animating = new TestWindow();
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        Win32Helper.ShowWindow(minimized.Handle, 7);
        var session = new ShowDesktopLayerSession();
        void Observe(bool ready) => session.Observe(view.Handle, host.Handle,
            () => [new(hidden.Handle, true), new(minimized.Handle, true), new(animating.Handle, ready)],
            "shell-settled", output.WriteLine);
        Observe(false);
        Assert.True(Above(host.Handle, animating.Handle));
        Assert.Equal(IntPtr.Zero, Owner(animating.Handle));
        Observe(true);
        Assert.True(Above(animating.Handle, host.Handle));
        Assert.Equal(IntPtr.Zero, Owner(hidden.Handle));
        Assert.Equal(IntPtr.Zero, Owner(minimized.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.NotEqual(0, MonitorAndBackdropInterop.IsIconic(minimized.Handle));
    }

    [Fact]
    public void BlockedLastDesktopNotificationRequestsAnotherSampleAndPreservesVisibility()
    {
        using var widget = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        var session = new ShowDesktopLayerSession();
        void Sample(bool ready, string source) => session.Observe(view.Handle, host.Handle,
            () => [new(widget.Handle, ready), new(hidden.Handle, false)], source, output.WriteLine);

        Sample(false, "shell-settled");
        Assert.True(session.NeedsRecheck);
        Assert.True(Above(host.Handle, widget.Handle));
        Sample(true, "recheck");
        Assert.True(Above(widget.Handle, host.Handle));
        Assert.False(session.NeedsRecheck);
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
    }

    [Fact]
    public void ApplicationCanReturnBeforeNormalDesktopCommitsItsFinalOrder()
    {
        using var widget = new TestWindow();
        using var app = new TestWindow();
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        var session = new ShowDesktopLayerSession();
        void Observe(IntPtr fg, string source) => session.Observe(view.Handle, fg,
            () => [new(widget.Handle, true)], source, output.WriteLine);

        Observe(host.Handle, "foreground");
        Observe(app.Handle, "foreground");
        Observe(app.Handle, "shell-settled");
        Assert.True(session.NeedsRecheck);
        PlaceAfter(host.Handle, app.Handle);
        Observe(app.Handle, "recheck");
        Assert.True(Above(app.Handle, widget.Handle));
        Assert.True(Above(widget.Handle, host.Handle));
        Assert.False(session.NeedsRecheck);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void CoalescedDesktopGestureOnlyLowersRestingPinnedPeers(
        bool pinned, bool leased, bool expectDescent)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var app = new TestWindow();
        using var widget = new TestWindow();
        using var overlay = new TestWindow(topMost: true);
        var session = new ShowDesktopLayerSession();
        session.Observe(view.Handle, app.Handle, () => [
            new(widget.Handle, true, leased, pinned), new(overlay.Handle, true, false, true)
        ], "shell-settled", output.WriteLine);
        Assert.Equal(expectDescent, Above(app.Handle, widget.Handle));
        Assert.True(Above(widget.Handle, host.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
    }

    [Fact]
    public void SelectedPeerReturnsAboveItsOverlapWithoutCrossingAnotherApplication()
    {
        using var selected = new TestWindow();
        using var overlapping = new TestWindow();
        using var app = new TestWindow();
        using var other = new TestWindow();
        HashSet<IntPtr> peers = [selected.Handle, overlapping.Handle, other.Handle];
        Assert.True(WidgetLayerService.RestoreOverlappingPeerOrder(selected.Handle, peers));
        Assert.True(Above(app.Handle, selected.Handle));
        Assert.True(Above(other.Handle, app.Handle));
        Assert.True(Above(selected.Handle, overlapping.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(selected.Handle));
        Assert.False(WidgetLayerService.RestoreOverlappingPeerOrder(selected.Handle, peers));
    }

    [Fact]
    public void PreferredPeerDoesNotChangeAnIndependentTopmostOrHiddenWindow()
    {
        using var hidden = new TestWindow(visible: false);
        using var preferred = new TestWindow();
        using var overlay = new TestWindow(topMost: true);
        HashSet<IntPtr> peers = [hidden.Handle, preferred.Handle, overlay.Handle];
        Assert.False(WidgetLayerService.RestoreOverlappingPeerOrder(preferred.Handle, peers));
        Assert.False(WidgetLayerService.RestoreOverlappingPeerOrder(hidden.Handle, peers));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(preferred.Handle));
    }

    private static IntPtr Owner(IntPtr hwnd) =>
        Win32Helper.GetWindowLongPtr(hwnd, Win32Helper.GWLP_HWNDPARENT);

    private static void PlaceAfter(IntPtr hwnd, IntPtr anchor) =>
        Assert.True(Win32Helper.SetWindowPos(hwnd, anchor, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE |
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER));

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
