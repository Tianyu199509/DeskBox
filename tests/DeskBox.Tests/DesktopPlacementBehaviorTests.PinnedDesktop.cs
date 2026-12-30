using System.Runtime.InteropServices;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class DesktopPlacementBehaviorTests
{
    [Theory]
    [InlineData(0x03, true)]  // first activation, no WM_MOUSEACTIVATE required
    [InlineData(0x13, false)] // passive sibling in the very same native batch
    [InlineData(0x07, false)] // no Z-order change
    [InlineData(0x43, false)] // show
    [InlineData(0x83, false)] // hide
    [InlineData(0x23, false)] // frame/style change
    [InlineData(0x01, false)] // move
    [InlineData(0x02, false)] // resize
    public void OnlyTheActivatingPinnedMemberMayMove(int flags, bool expected) =>
        Assert.Equal(expected, WidgetLayerService.IsPinnedActivationRequest((uint)flags));

    [Fact]
    public void FirstActivationLeavesAnAllowedNativeRequestIntactAndRejectsAStaleOwner()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var peer = new TestWindow();
        using var clicked = new TestWindow();
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [peer.Handle, clicked.Handle], view.Handle, false, "initial", out _));
        Assert.True(Above(peer.Handle, clicked.Handle));
        var request = new Win32Helper.WINDOWPOS
        {
            hwnd = clicked.Handle, hwndInsertAfter = peer.Handle,
            flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE
        };
        IntPtr pos = Marshal.AllocHGlobal(Marshal.SizeOf<Win32Helper.WINDOWPOS>());
        try
        {
            Marshal.StructureToPtr(request, pos, false);
            Assert.True(WidgetLayerService.TryAllowPinnedActivation(
                pos, clicked.Handle, view.Handle, static _ => false));
            Assert.True(Win32Helper.TryReadWindowPos(pos, out var unchanged));
            Assert.Equal(request.flags, unchanged.flags);
            Assert.Equal(peer.Handle, unchanged.hwndInsertAfter);
            Assert.False(WidgetLayerService.TryAllowPinnedActivation(
                pos, peer.Handle, view.Handle, static _ => false));
            WidgetLayerService.DetachFromDesktopIconLayerIfNeeded(clicked.Handle);
            Assert.False(WidgetLayerService.TryAllowPinnedActivation(
                pos, clicked.Handle, view.Handle, static _ => false));
        }
        finally
        {
            Marshal.FreeHGlobal(pos);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstClickPreservesActivationAndStopsAtTheFirstProtectedWindow(bool expanded)
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var clicked = new TestWindow();
        using var sibling = new TestWindow();
        using var barrier = new TestWindow();
        using var higher = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        var members = new[] { higher.Handle, barrier.Handle, sibling.Handle, clicked.Handle };
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            members, view.Handle, false, "first-activation", out _));
        if (!expanded) WidgetLayerService.DetachFromDesktopIconLayerIfNeeded(barrier.Handle);
        PlaceAfter(barrier.Handle, higher.Handle);
        PlaceAfter(sibling.Handle, barrier.Handle);
        PlaceAfter(clicked.Handle, sibling.Handle);
        PlaceAfter(hidden.Handle, sibling.Handle);
        Assert.True(Above(barrier.Handle, clicked.Handle));

        bool Protected(IntPtr h) => h == higher.Handle || (expanded && h == barrier.Handle);
        IntPtr pos = Marshal.AllocHGlobal(Marshal.SizeOf<Win32Helper.WINDOWPOS>());
        try
        {
            var request = new Win32Helper.WINDOWPOS
            {
                hwnd = clicked.Handle, hwndInsertAfter = Win32Helper.HWND_TOP, x = 37, y = 41,
                flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE
            };
            Marshal.StructureToPtr(request, pos, false);
            Assert.True(WidgetLayerService.TryAllowPinnedActivation(pos, clicked.Handle, view.Handle, Protected));
            Assert.True(Win32Helper.TryReadWindowPos(pos, out var constrained));
            Assert.Equal(barrier.Handle, constrained.hwndInsertAfter);
            Assert.Equal(request.flags | Win32Helper.SWP_NOOWNERZORDER, constrained.flags);
            Assert.Equal(request.x, constrained.x);
            Assert.Equal(request.y, constrained.y);
            Assert.True(Above(sibling.Handle, clicked.Handle)); // no nested placement in callback
            PlaceAfter(clicked.Handle, constrained.hwndInsertAfter);
            Assert.True(Above(barrier.Handle, clicked.Handle));
            Assert.True(Above(clicked.Handle, sibling.Handle));
            Assert.True(Above(clicked.Handle, host.Handle));
            Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
            Assert.Equal(view.Handle, Owner(clicked.Handle));

            request.hwnd = sibling.Handle;
            request.flags |= Win32Helper.SWP_NOACTIVATE;
            Marshal.StructureToPtr(request, pos, false);
            Assert.False(WidgetLayerService.TryAllowPinnedActivation(pos, sibling.Handle, view.Handle, Protected));
            Assert.True(Win32Helper.TryReadWindowPos(pos, out var passive));
            Assert.Equal(request.flags, passive.flags);
            Assert.Equal(request.hwndInsertAfter, passive.hwndInsertAfter);
        }
        finally
        {
            Marshal.FreeHGlobal(pos);
        }
    }

    [Fact]
    public void MissingIconViewNeverLowersPastTheDesktopOrRaisesAnAlreadyLowerMember()
    {
        using var desktop = new TestWindow();
        using var lower = new TestWindow();
        using var back = new TestWindow();
        using var foreground = new TestWindow();
        using var active = new TestWindow();
        PlaceAfter(foreground.Handle, active.Handle);
        PlaceAfter(back.Handle, foreground.Handle);
        PlaceAfter(lower.Handle, back.Handle);
        PlaceAfter(desktop.Handle, lower.Handle);
        Assert.False(WidgetLayerService.IsVerifiedDesktopIconView(desktop.Handle));
        Assert.True(WidgetLayerService.LowerDetachedMembers([active.Handle, lower.Handle], IntPtr.Zero, "no-shell"));
        Assert.True(Above(active.Handle, foreground.Handle));
        Assert.True(WidgetLayerService.LowerDetachedMembers(
            [active.Handle, lower.Handle], foreground.Handle, "no-floor"));
        Assert.True(Above(foreground.Handle, active.Handle));
        Assert.True(Above(active.Handle, back.Handle));
        Assert.True(Above(back.Handle, lower.Handle));
        Assert.True(WidgetLayerService.LowerDetachedMembers(
            [active.Handle, lower.Handle], back.Handle, "replacement-desktop"));
        Assert.True(Above(back.Handle, active.Handle));
        Assert.True(Above(active.Handle, lower.Handle));
        Assert.True(Above(lower.Handle, desktop.Handle));
        Assert.Equal(IntPtr.Zero, Owner(active.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(active.Handle));

        using var view = new TestWindow(parent: desktop.Handle);
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [active.Handle, lower.Handle], view.Handle, false, "explorer-back", out _));
        Assert.Equal(view.Handle, Owner(active.Handle));
        Assert.True(Above(lower.Handle, desktop.Handle));
    }

    [Fact]
    public void OnlyAFullVirtualDesktopWithAnEmptySameProcessViewCanStopTheDetachedWalk()
    {
        var bounds = new Win32Helper.RECT { Left = -1920, Top = -120, Right = 2560, Bottom = 1440 };
        bool Matches(Win32Helper.RECT view, uint pid) => WidgetLayerService.MatchesDetachedDesktop(
            bounds, view, 123, pid, -1920, -120, 4480, 1560);
        Assert.True(Matches(default, 123));
        Assert.False(Matches(default, 0));
        Assert.False(Matches(default, 124));
        Assert.False(Matches(new Win32Helper.RECT { Right = 1, Bottom = 1 }, 123));
        bounds.Left = 0;
        Assert.False(Matches(default, 123));
    }

    [Fact]
    public void DetachedFallbackRejectsHiddenOrTopmostAnchorsWithoutMovingPeers()
    {
        using var desktop = new TestWindow();
        using var active = new TestWindow();
        using var hidden = new TestWindow(visible: false);
        using var overlay = new TestWindow(topMost: true);
        foreach (var anchor in new[] { hidden.Handle, overlay.Handle, active.Handle })
            Assert.False(WidgetLayerService.LowerDetachedMembers([active.Handle], anchor, "stale"));

        Assert.True(Above(active.Handle, desktop.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(active.Handle));
        Assert.False(Win32Helper.IsWindowVisible(hidden.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
    }
}
