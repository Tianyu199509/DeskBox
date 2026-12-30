using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class DesktopPlacementBehaviorTests
{
    [Fact]
    public void MissingShellPreservesOnlyTheLiveRecordedAttachmentUntilANewViewTakesOver()
    {
        using var originalHost = new TestWindow();
        using var originalView = new TestWindow(parent: originalHost.Handle);
        using var newHost = new TestWindow();
        using var newView = new TestWindow(parent: newHost.Handle);
        using var widget = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        DesktopPlacement MissingView(bool attach = true) => WidgetLayerService.RestoreWithoutDesktopView(
            [hidden.Handle, widget.Handle], false, "shell-replacement", attach, startup: false);

        // Neither test view qualifies as a shell window. A record of a
        // successful attachment protects only that exact existing owner.
        Assert.False(WidgetLayerService.IsVerifiedDesktopIconView(originalView.Handle));
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], originalView.Handle, false, "original", out _));
        Assert.Equal(DesktopPlacement.HostChanged, MissingView());
        Assert.Equal(originalView.Handle, Owner(widget.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.Equal(IntPtr.Zero, Owner(hidden.Handle));

        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], newView.Handle, false, "replacement", out _));
        Assert.Equal(DesktopPlacement.HostChanged, MissingView());
        Assert.Equal(newView.Handle, Owner(widget.Handle));
        Assert.False(WidgetLayerService.IsWindowOwnedByDesktopIconLayer(widget.Handle));

        // An explicit opt-out must restore the original owner, even after
        // the replacement. No stale record can hold a detached group.
        Assert.Equal(DesktopPlacement.Positioned, MissingView(attach: false));
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
        Assert.Equal(DesktopPlacement.Deferred, MissingView());
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
    }

    [Fact]
    public void MissingShellDoesNotKeepAnAttachmentAfterTheNativeOwnerIsLost()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "owner", out _));
        Win32Helper.SetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT, IntPtr.Zero);
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
        Assert.Equal(DesktopPlacement.Deferred, WidgetLayerService.RestoreWithoutDesktopView(
            [widget.Handle], false, "owner-lost", attach: true, startup: false));
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfirmedDetachedWidgetsCanSuspendBeforeExplorerReturnsAndReattachWhenItDoes(bool shellRegistered)
    {
        using var desktop = new TestWindow();
        using var app = new TestWindow();
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        IntPtr[] peers = [first.Handle, second.Handle];
        PlaceAfter(app.Handle, first.Handle);
        PlaceAfter(second.Handle, app.Handle);
        PlaceAfter(desktop.Handle, second.Handle);
        DesktopLayerBeddingWindowKind Classify(IntPtr h)
        {
            if (h == desktop.Handle && !shellRegistered) return DesktopLayerBeddingWindowKind.ShellDesktopWindow;
            return h == app.Handle || h == desktop.Handle
                ? DesktopLayerBeddingWindowKind.ForeignAppWindow : DesktopLayerBeddingWindowKind.IgnoredWindow;
        }
        DesktopPlacement Read() => WidgetLayerService.ReadDetachedPlacement(peers, Classify, h => h == desktop.Handle);

        // An application still splits the band. Never assume a successful
        // lowering request is sufficient evidence of the committed order.
        Assert.Equal(DesktopPlacement.Deferred, Read());
        Assert.True(WidgetLayerService.LowerDetachedMembers(peers, app.Handle, "detached-rest"));
        PlaceAfter(hidden.Handle, second.Handle);
        var result = Read();
        Assert.Equal(DesktopPlacement.RestingDetached, result);
        Assert.Equal(WidgetOcclusionTransition.Suspend, WidgetManager.ResolveOcclusionTransition(
            visible: true, suspended: false, shouldSuspend: result.Settled(), nativeVisible: true));

        var returns = new DesktopReturnQueue();
        foreach (var peer in peers)
        {
            Assert.Equal(IntPtr.Zero, Owner(peer));
            Assert.False(Win32Helper.IsWindowTopMost(peer));
            Assert.False(returns.Record(peer, result));
        }
        Assert.False(returns.HasPending);
        Assert.True(returns.AwaitingHost);
        var eligible = peers.ToHashSet();
        returns.Select(eligible, hostAvailable: false);
        Assert.Empty(eligible);
        Assert.True(returns.AwaitingHost);
        Assert.True(Above(app.Handle, first.Handle));
        Assert.True(Above(second.Handle, desktop.Handle));

        // Resolve a different, live desktop host. Never adopt the passive surface.
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        PlaceAfter(host.Handle, second.Handle);
        eligible = peers.ToHashSet();
        returns.Select(eligible, hostAvailable: true);
        Assert.True(eligible.SetEquals(peers));
        var attached = WidgetLayerService.PlaceDesktopMembers(peers, view.Handle, false, "desktop-return", attach: true);
        Assert.True(attached is DesktopPlacement.Unchanged or DesktopPlacement.Positioned);
        foreach (var peer in peers)
        {
            Assert.Equal(view.Handle, Owner(peer));
            Assert.False(returns.Record(peer, attached));
        }
        Assert.False(returns.AwaitingHost);
        Assert.False(returns.HasPending);
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.True(Above(second.Handle, host.Handle));
    }

    [Fact]
    public void MissingOrStaleDesktopEvidenceDoesNotSettleADetachedPlacement()
    {
        using var desktop = new TestWindow();
        using var first = new TestWindow();
        using var second = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        using var overlay = new TestWindow(topMost: true);
        PlaceAfter(desktop.Handle, first.Handle);
        PlaceAfter(second.Handle, desktop.Handle);
        DesktopPlacement Read(IntPtr[] peers, DesktopLayerBeddingWindowKind kind, bool passive = true) =>
            WidgetLayerService.ReadDetachedPlacement(peers, h => h == desktop.Handle
                ? kind : DesktopLayerBeddingWindowKind.IgnoredWindow, h => passive && h == desktop.Handle);
        const DesktopLayerBeddingWindowKind foreign = DesktopLayerBeddingWindowKind.ForeignAppWindow;
        Assert.Equal(DesktopPlacement.Deferred, Read([first.Handle, second.Handle], foreign));
        Assert.Equal(DesktopPlacement.Deferred, Read([first.Handle], foreign, passive: false));
        Assert.Equal(DesktopPlacement.Deferred, Read([first.Handle], DesktopLayerBeddingWindowKind.ShellDesktopWindow, false));
        Assert.Equal(DesktopPlacement.Deferred, Read([first.Handle], DesktopLayerBeddingWindowKind.IgnoredWindow));
        Assert.Equal(DesktopPlacement.Deferred, Read([hidden.Handle], foreign));
        Assert.Equal(DesktopPlacement.Deferred, Read([overlay.Handle], foreign));
        Win32Helper.SetWindowLongPtr(first.Handle, Win32Helper.GWLP_HWNDPARENT, desktop.Handle);
        Assert.Equal(desktop.Handle, Owner(first.Handle));
        Assert.Equal(DesktopPlacement.Deferred, Read([first.Handle], foreign));
        Assert.Equal(desktop.Handle, Owner(first.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
    }

    [Fact]
    public void HostReturnDropsHiddenClosedAndNewlyRaisedWidgetsAndKeepsOrdinaryRetriesIndependent()
    {
        using var waiting = new TestWindow();
        var returns = new DesktopReturnQueue();
        foreach (IntPtr peer in new IntPtr[] { 1, waiting.Handle, 3, 4 })
            Assert.False(returns.Record(peer, DesktopPlacement.RestingDetached));
        returns.Forget(1); // reactivated or closed
        Assert.True(returns.Record(4, DesktopPlacement.HostChanged));
        Assert.False(returns.Record(4, DesktopPlacement.Deferred));
        HashSet<IntPtr> eligible = [1, waiting.Handle, 4]; // 3 hidden or excluded by an active raise
        returns.Select(eligible, hostAvailable: false);
        Assert.Equal((IntPtr)4, Assert.Single(eligible));
        Assert.False(returns.Record(4, DesktopPlacement.Positioned));
        Assert.False(returns.HasPending);
        eligible = [1, waiting.Handle, 3, 4];
        returns.Select(eligible, hostAvailable: true);
        Assert.Equal(waiting.Handle, Assert.Single(eligible));
        Assert.False(returns.Record(waiting.Handle, DesktopPlacement.RestingDetached)); // lost host during commit
        Assert.False(returns.HasPending);
        Assert.True(returns.AwaitingHost);
        Assert.False(returns.Record(waiting.Handle, DesktopPlacement.Unchanged)); // explicit detach preference
        Assert.False(returns.AwaitingHost);
    }

    [Fact]
    public void ReturningHostDoesNotReclaimPeersAfterOwnerBandOrNativeVisibilityChanges()
    {
        using var owner = new TestWindow();
        using var acquired = new TestWindow();
        using var elevated = new TestWindow();
        using var hidden = new TestWindow();
        using var ordinary = new TestWindow();
        var queue = new DesktopReturnQueue();
        IntPtr[] handles = [acquired.Handle, elevated.Handle, hidden.Handle, ordinary.Handle];
        foreach (var h in handles)
            Assert.False(queue.Record(h, DesktopPlacement.RestingDetached));
        Win32Helper.SetWindowLongPtr(acquired.Handle, Win32Helper.GWLP_HWNDPARENT, owner.Handle);
        Win32Helper.SetWindowTopMost(elevated.Handle, showWindow: false);
        Win32Helper.ShowWindow(hidden.Handle, Win32Helper.SW_HIDE);
        var eligible = handles.ToHashSet();
        queue.Select(eligible, hostAvailable: true);
        Assert.Equal(ordinary.Handle, Assert.Single(eligible));
        Assert.False(queue.Record(ordinary.Handle, DesktopPlacement.Unchanged));
        Assert.False(queue.AwaitingHost);
        Assert.False(queue.HasPending);
        Assert.True(Win32Helper.IsWindowTopMost(elevated.Handle));
        Assert.Equal(owner.Handle, Owner(acquired.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
    }

    [Fact]
    public void DetachedReturnFindsTheLastApplicationPastHiddenWindowsWithoutCrossingTheDesktop()
    {
        using var helper = new TestWindow();
        using var desktop = new TestWindow();
        using var back = new TestWindow();
        using var front = new TestWindow();
        using var widget = new TestWindow();
        var hidden = new List<TestWindow>();
        try
        {
            PlaceAfter(front.Handle, widget.Handle);
            IntPtr previous = front.Handle;
            for (int i = 0; i < 260; ++i)
            {
                var extra = new TestWindow(visible: false);
                hidden.Add(extra);
                PlaceAfter(extra.Handle, previous);
                previous = extra.Handle;
            }
            PlaceAfter(back.Handle, previous);
            PlaceAfter(desktop.Handle, back.Handle);
            PlaceAfter(helper.Handle, desktop.Handle);

            // Supply only the identities of our synthetic application and
            // desktop HWNDs. The order comes from USER32, including the tail.
            IntPtr Select(IntPtr foreground, bool knownFloor) =>
                WidgetLayerService.SelectDetachedAnchor(widget.Handle, foreground, h =>
                {
                    if (knownFloor && h == desktop.Handle) return DesktopLayerBeddingWindowKind.ShellDesktopWindow;
                    if (h == front.Handle || h == back.Handle || h == desktop.Handle || h == helper.Handle)
                        return DesktopLayerBeddingWindowKind.ForeignAppWindow;
                    return DesktopLayerBeddingWindowKind.IgnoredWindow;
                });
            Assert.Equal(IntPtr.Zero, Select(widget.Handle, knownFloor: false));
            Assert.Equal(front.Handle, Select(front.Handle, knownFloor: false));
            Assert.Equal(back.Handle, Select(front.Handle, knownFloor: true));
            IntPtr anchor = Select(widget.Handle, knownFloor: true);
            Assert.Equal(back.Handle, anchor);
            Assert.True(WidgetLayerService.LowerDetachedMembers([widget.Handle], anchor, "busy-desktop"));
            Assert.True(Above(front.Handle, back.Handle));
            Assert.True(Above(back.Handle, widget.Handle));
            Assert.True(Above(widget.Handle, desktop.Handle));
            Assert.True(Above(desktop.Handle, helper.Handle));
            Assert.All(hidden, h => Assert.False(Win32Helper.IsWindowVisible(h.Handle)));
        }
        finally
        {
            foreach (var extra in hidden) extra.Dispose();
        }
    }
}
