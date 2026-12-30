using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class DesktopPlacementBehaviorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASeparateExpansionCannotMaskAnOverlapInTheSameBand(bool promoted)
    {
        using var old = new TestWindow(topMost: promoted);
        using var current = new TestWindow(topMost: promoted);
        using var tab = new TestWindow(topMost: promoted);
        using var outside = new TestWindow(topMost: promoted);
        // The newer capsule sits on another monitor and covers neither
        // peer. The clicked tab still covers the older expansion.
        Assert.True(Win32Helper.SetWindowPos(current.Handle, IntPtr.Zero, -29000, -29000, 0, 0,
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOZORDER));
        IntPtr[] members = [tab.Handle, current.Handle, old.Handle];
        IntPtr[] priority = [current.Handle, old.Handle];
        Assert.True(Above(tab.Handle, current.Handle) && Above(current.Handle, old.Handle));
        Assert.True(WidgetLayerService.OrderWithinPeerBands(members, preferences: priority));
        Assert.True(Above(old.Handle, tab.Handle));
        Assert.True(Above(outside.Handle, current.Handle));
        Assert.Equal(promoted, Win32Helper.IsWindowTopMost(old.Handle));
        // No overlap inversion remains. Do not move a disjoint peer just
        // because its expansion generation is newer.
        PlaceAfter(current.Handle, tab.Handle);
        Assert.True(WidgetLayerService.OrderWithinPeerBands(members, preferences: priority));
        Assert.True(Above(tab.Handle, current.Handle));
        PlaceAfter(outside.Handle, old.Handle);
        PlaceAfter(tab.Handle, old.Handle);
        PlaceAfter(old.Handle, outside.Handle);
        Assert.True(Above(tab.Handle, outside.Handle) && Above(outside.Handle, old.Handle));
        Assert.True(WidgetLayerService.OrderWithinPeerBands(members, preferences: priority));
        Assert.True(Above(tab.Handle, outside.Handle) && Above(outside.Handle, old.Handle));
    }

    [Fact]
    public void QuickRevealCreationIncludesAnEarlierExpansionAndDoesNotAdoptOtherWindows()
    {
        using var expanded = new TestWindow();
        using var earlier = new TestWindow();
        using var created = new TestWindow();
        using var independent = new TestWindow();
        var session = new WidgetPresentation();
        session.Begin([expanded.Handle, earlier.Handle]);
        session.Join(created.Handle);
        IdleWidgetZOrderCandidate[] windows =
        [
            new(independent.Handle, "A", 0, 0, "other", true),
            new(earlier.Handle, "A", 400, 0, "peer"),
            new(created.Handle, "A", 100, 0, "new"),
            new(expanded.Handle, "A", 0, 0, "open", true)
        ];
        var order = IdleWidgetZOrderPolicy.OrderHighestToLowest(
            windows.Where(w => session.Contains(w.WindowHandle)), created.Handle);
        WidgetLayerService.HoldGroupTopMostWithoutActivation(order.Select(w => w.WindowHandle).ToList());
        Assert.True(Above(expanded.Handle, created.Handle) && Above(created.Handle, earlier.Handle));
        Assert.All(order, w => Assert.True(Win32Helper.IsWindowTopMost(w.WindowHandle)));
        Assert.False(Win32Helper.IsWindowTopMost(independent.Handle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningExpandedPeerCanRejoinItsOwnBandWithoutChangingTopmost(bool promoted)
    {
        using var expanded = new TestWindow(topMost: promoted);
        using var tab = new TestWindow(topMost: promoted);
        using var unrelated = new TestWindow(topMost: promoted);
        HashSet<IntPtr> peers = [expanded.Handle, tab.Handle];
        Assert.True(Above(tab.Handle, expanded.Handle));
        Assert.True(WidgetLayerService.RestoreOverlappingPeerOrder(expanded.Handle, peers));
        Assert.True(Above(unrelated.Handle, expanded.Handle));
        Assert.True(Above(expanded.Handle, tab.Handle));
        Assert.Equal(promoted, Win32Helper.IsWindowTopMost(expanded.Handle));
        Assert.False(WidgetLayerService.RestoreOverlappingPeerOrder(expanded.Handle, peers));
    }

    [Theory]
    [InlineData("Single", "22")]
    [InlineData("CurrentDisplay", "11,22,33")]
    [InlineData("AllDisplays", "11,44,22,33")]
    public void TabActivationCannotReplaceAnExpansionOrGrantAnotherDisplay(string scope, string expected)
    {
        IdleWidgetZOrderCandidate[] windows =
        [
            new(22, "B", 100, 20, "group"),
            new(33, "B", 800, 20, "lower"),
            new(11, "B", 0, 20, "expanded", HasExpandedLease: true),
            new(44, "A", 0, 20, "persisted", IsExpandedCapsule: true),
            new(22, "B", 100, 20, "same-host")
        ];
        var participants = DynamicClickScope.Select(windows, 22, scope,
            w => w.WindowHandle, h => h == 44 ? 2 : 1);
        var order = IdleWidgetZOrderPolicy.OrderHighestToLowest(participants, preferred: 22);
        Assert.Equal(expected, string.Join(",", order.Select(w => w.WindowHandle)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedActivationAndDelayedTrayRepairUseLiveExpansionOrder(bool retainedLease)
    {
        using var expanded = new TestWindow();
        using var other = new TestWindow();
        using var tab = new TestWindow();
        IdleWidgetZOrderCandidate[] windows =
        [
            new(tab.Handle, "A", 100, 0, "tab"),
            new(other.Handle, "A", 200, 0, "other"),
            new(expanded.Handle, "A", 0, 0, "expanded", retainedLease, true)
        ];
        var order = IdleWidgetZOrderPolicy.OrderHighestToLowest(windows, tab.Handle)
            .Select(w => w.WindowHandle).ToList();
        Assert.True(Above(tab.Handle, expanded.Handle));
        Assert.Equal(expanded.Handle, order[0]);
        Assert.True(WidgetLayerService.BringGroupToNormalBandWithoutActivation(order, "tab-switch"));
        Assert.True(Above(expanded.Handle, tab.Handle));
        Assert.True(Above(tab.Handle, other.Handle));
        // The native click changes order again while the manager's previous
        // selection still matches. A passive recheck must actually repair it.
        PlaceAfter(expanded.Handle, tab.Handle);
        Assert.True(Above(tab.Handle, expanded.Handle));
        Assert.True(WidgetLayerService.ApplyPeerOrderHighestToLowest(order));
        Assert.True(Above(expanded.Handle, tab.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(expanded.Handle));
        windows[2] = windows[2] with { HasExpandedLease = false, IsExpandedCapsule = false };
        var collapsed = IdleWidgetZOrderPolicy.OrderHighestToLowest(windows.Reverse(), tab.Handle);
        Assert.Equal(tab.Handle, collapsed[0].WindowHandle);
        Assert.True(WidgetLayerService.ApplyPeerOrderHighestToLowest(collapsed.Select(w => w.WindowHandle).ToList()));
        Assert.True(Above(tab.Handle, expanded.Handle));
    }

    [Fact]
    public void ANewExpansionPreemptsTheOldLeaseAndIsNotLostOnStaleRelease()
    {
        var first = WidgetExpandedLayerLeasePolicy.Acquire(default, 11);
        var current = WidgetExpandedLayerLeasePolicy.Acquire(first, 22);
        current = WidgetExpandedLayerLeasePolicy.Release(current, 11, first.Generation);
        IdleWidgetZOrderCandidate[] peers =
        [
            new(11, "A", 0, 0, "earlier", WidgetExpandedLayerLeasePolicy.Owns(current, 11, first.Generation), true),
            new(22, "B", 0, 0, "later", WidgetExpandedLayerLeasePolicy.Owns(current, 22, current.Generation), true),
            new(33, "A", 500, 0, "ordinary")
        ];
        Assert.Equal(new IntPtr[] { 22, 11, 33 },
            IdleWidgetZOrderPolicy.OrderHighestToLowest(peers, 33).Select(w => w.WindowHandle));
        Assert.Equal(new IntPtr[] { 11, 33 },
            IdleWidgetZOrderPolicy.OrderHighestToLowest(peers.Where(w => w.WindowHandle != 22), 22)
                .Select(w => w.WindowHandle));
    }
}
