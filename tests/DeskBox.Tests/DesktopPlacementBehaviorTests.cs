using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class DesktopPlacementBehaviorTests
{
    [Fact]
    public void RevealReleasesTheDesktopOwnerBeforeShowingTheHiddenWindow()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "pinned", out _));
        Assert.Equal(view.Handle, Owner(widget.Handle));
        Win32Helper.ShowWindow(widget.Handle, Win32Helper.SW_HIDE);

        WidgetLayerService.DetachFromDesktopIconLayerIfNeeded(widget.Handle);
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
        Assert.False(Win32Helper.IsWindowVisible(widget.Handle));
        Win32Helper.ShowWindow(widget.Handle, Win32Helper.SW_SHOWNOACTIVATE);
        WidgetLayerService.HoldGroupTopMostWithoutActivation([widget.Handle]);
        Assert.True(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(host.Handle));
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
            DisplaceBeforeAttaching(widget.Handle, host.Handle, view.Handle);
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
        DisplaceBeforeAttaching(first.Handle, host.Handle, view.Handle);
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
        DisplaceBeforeAttaching(widget.Handle, host.Handle, view.Handle);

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
        DisplaceBeforeAttaching(widget.Handle, host.Handle, view.Handle);
        bool Restore(bool show) => WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, show, "visibility", out _);
        Assert.True(Restore(false));
        Assert.False(Win32Helper.IsWindowVisible(widget.Handle));
        Assert.True(Restore(true));
        Assert.True(Win32Helper.IsWindowVisible(widget.Handle));
        Assert.True(Above(widget.Handle, host.Handle));
    }

    [Theory]
    [InlineData(254)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(280)]
    public void HealthyWindowWithLongHiddenTailNeverSwapsWithItsPeer(int count)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var peer = new TestWindow();
        using var widget = new TestWindow();
        var hidden = new List<TestWindow>();
        bool Restore(out bool moved) => WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "long-tail", out moved);
        Assert.True(Restore(out _));
        try
        {
            PlaceAfter(peer.Handle, widget.Handle);
            IntPtr previous = peer.Handle;
            for (int i = 0; i < count; ++i)
            {
                var extra = new TestWindow(visible: false);
                hidden.Add(extra);
                PlaceAfter(extra.Handle, previous);
                previous = extra.Handle;
            }
            PlaceAfter(host.Handle, previous);
            Assert.True(Restore(out bool moved));
            Assert.False(moved);
            Assert.True(Above(widget.Handle, peer.Handle));
            Assert.True(Above(peer.Handle, host.Handle));
            DisplaceBeforeAttaching(widget.Handle, host.Handle, view.Handle);
            Assert.True(Restore(out moved));
            Assert.True(moved);
            Assert.True(Above(widget.Handle, host.Handle));
            Assert.All(hidden, h => Assert.False(Win32Helper.IsWindowVisible(h.Handle)));
        }
        finally { foreach (var other in hidden) other.Dispose(); }
    }

    [Fact]
    public void CorrectPromotedGroupDoesNotRotateOnEveryRestore()
    {
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var second = new TestWindow();
        using var first = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        IntPtr[] group = [first.Handle, second.Handle, hidden.Handle];
        Assert.True(WidgetLayerService.RestoreAboveShowDesktopHost(group, host.Handle, false, view.Handle));
        int writes = 0;
        Win32Helper.SubclassProc monitor = (h, msg, w, l, _, _) =>
        {
            if (msg == Win32Helper.WM_WINDOWPOSCHANGING && Win32Helper.TryReadWindowPos(l, out var pos) &&
                (pos.flags & Win32Helper.SWP_NOZORDER) == 0) writes++;
            return Win32Helper.DefSubclassProc(h, msg, w, l);
        };
        foreach (var handle in group) Assert.True(Win32Helper.SetWindowSubclass(handle, monitor, 784, 0));
        try
        {
            for (int i = 0; i < 3; ++i)
                Assert.Equal(DesktopPlacement.Unchanged, WidgetLayerService.PlaceDesktopMembers(
                    group, view.Handle, false, "promoted", attach: true));
            Assert.Equal(0, writes);
            Assert.True(Above(first.Handle, second.Handle));
            Assert.True(Above(second.Handle, host.Handle));
            Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        }
        finally
        {
            foreach (var handle in group) Win32Helper.RemoveWindowSubclass(handle, monitor, 784);
            Win32Helper.ClearWindowTopMost(host.Handle);
            WidgetLayerService.ReleaseShowDesktopLifts();
        }
    }

    [Fact]
    public void ExpandedAndIdlePeerReorderingNeverCrossesAnUnrelatedWindow()
    {
        using var host = new TestWindow();
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var unrelated = new TestWindow();
        using var active = new TestWindow();
        IntPtr[] target = [first.Handle, active.Handle, second.Handle];
        Assert.True(WidgetLayerService.EnsurePeerOrderHighestToLowest(target));
        Assert.True(Above(active.Handle, unrelated.Handle));
        Assert.True(Above(unrelated.Handle, first.Handle));
        Assert.True(Above(first.Handle, second.Handle));
        Assert.True(Above(second.Handle, host.Handle));
        Assert.True(WidgetLayerService.ApplyPeerOrderHighestToLowest([second.Handle, first.Handle, active.Handle]));
        Assert.True(Above(active.Handle, unrelated.Handle));
        Assert.True(Above(unrelated.Handle, second.Handle));
        Assert.True(Above(second.Handle, first.Handle));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoApplicationReturnStaysAboveDesktopAndHonorsAttachmentPreference(bool attach)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var back = new TestWindow();
        using var front = new TestWindow();
        using var first = new TestWindow();
        using var second = new TestWindow();
        // Request the opposite peer order so placement must be committed.
        Assert.Equal(DesktopPlacement.Positioned, WidgetLayerService.PlaceDesktopMembers(
            [first.Handle, second.Handle], view.Handle, false, "external", attach));
        Assert.True(Above(front.Handle, back.Handle));
        Assert.True(Above(back.Handle, first.Handle));
        Assert.True(Above(first.Handle, second.Handle));
        Assert.True(Above(second.Handle, host.Handle));
        Assert.Equal(attach ? view.Handle : IntPtr.Zero, Owner(first.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(first.Handle));
        Win32Helper.ShowWindow(front.Handle, 7);
        Assert.True(Above(back.Handle, first.Handle));
    }

    // USER32 may silently clamp a SetWindowPos request on an owned
    // HWND. Require a real displacement before invoking the production code.
    private static void DisplaceBeforeAttaching(IntPtr window, IntPtr host, IntPtr view)
    {
        Win32Helper.SetWindowLongPtr(window, Win32Helper.GWLP_HWNDPARENT, IntPtr.Zero);
        PlaceAfter(window, host);
        Win32Helper.SetWindowLongPtr(window, Win32Helper.GWLP_HWNDPARENT, view);
        Assert.Equal(view, Owner(window));
        Assert.True(Above(host, window));
    }

    [Fact]
    public void QuickRevealHoldsAllVisibleMembersAndLeavesHiddenMinimizedAndIndependentWindowsAlone()
    {
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        using var minimized = new TestWindow();
        using var tool = new TestWindow(topMost: true);
        Win32Helper.ShowWindow(minimized.Handle, 7);
        IntPtr[] group = [first.Handle, second.Handle, first.Handle, hidden.Handle, minimized.Handle];
        WidgetLayerService.HoldGroupTopMostWithoutActivation(group);
        Assert.True(Win32Helper.IsWindowTopMost(first.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(second.Handle));
        Assert.True(Above(first.Handle, second.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(hidden.Handle));
        Assert.NotEqual(0, MonitorAndBackdropInterop.IsIconic(minimized.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(minimized.Handle));
        WidgetLayerService.YieldWindowForPrompt(first.Handle);
        WidgetLayerService.YieldWindowForPrompt(second.Handle);
        Assert.False(Win32Helper.IsWindowTopMost(first.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(second.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(tool.Handle));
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
