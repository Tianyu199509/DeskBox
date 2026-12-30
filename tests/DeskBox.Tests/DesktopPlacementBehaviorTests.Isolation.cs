using System.Diagnostics;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class DesktopPlacementBehaviorTests
{
    [Fact]
    public async Task ExternalHandleIsNeverATargetEvenIfAStaleRegistrationSuppliesIt()
    {
        // The foreign HWND belongs to a disposable helper. Never use Explorer,
        // the real foreground application, or a user's window as a test target.
        string name = "DeskBox.LayerTest." + Guid.NewGuid().ToString("N");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell",
            "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($$"""
            $ErrorActionPreference='Stop'
            Add-Type -AssemblyName System.Windows.Forms
            $release=[Threading.EventWaitHandle]::OpenExisting('{{name}}')
            $p=New-Object System.Windows.Forms.CreateParams
            $p.X=$p.Y=-30000
            $p.Width=$p.Height=4
            $p.Style=-1879048192
            $p.ExStyle=0x08000080
            $w=New-Object System.Windows.Forms.NativeWindow
            $w.CreateHandle($p)
            try {
              [Console]::WriteLine($w.Handle.ToInt64())
              $timer=[Diagnostics.Stopwatch]::StartNew()
              while($timer.ElapsedMilliseconds -lt 15000 -and !$release.WaitOne(20)){
                [System.Windows.Forms.Application]::DoEvents()
              }
            } finally { $w.DestroyHandle() }
            """);
        using var process = Process.Start(start)!;
        try
        {
            string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(long.TryParse(line, out long raw));
            IntPtr foreign = (IntPtr)raw;
            Win32Helper.GetWindowThreadProcessId(foreign, out uint pid);
            Assert.Equal((uint)process.Id, pid);
            Assert.False(Win32Helper.IsWindowTopMost(foreign));
            using var host = new TestWindow(topMost: true);
            using var view = new TestWindow(parent: host.Handle);
            using var widget = new TestWindow();
            Assert.Equal(TrayWindowState.Unavailable, TrayToggleDecisionPolicy.Observe(foreign, true, false));
            Assert.False(WidgetLayerService.PlaceAboveShowDesktopHost(foreign, host.Handle, false));
            WidgetLayerService.RepairShowDesktopOrder(view.Handle, host.Handle, true,
                [new(widget.Handle, true), new(foreign, true)]);
            Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
            Assert.False(WidgetLayerService.BringGroupToNormalBandWithoutActivation(
                [widget.Handle, foreign], "stale"));
            Assert.Equal(DesktopPlacement.Failed, WidgetLayerService.RestoreWithoutDesktopView(
                [foreign], false, "stale", attach: false, startup: false));
            WidgetLayerService.HoldWindowAboveRaisedWidgets(foreign);
            Assert.False(Win32Helper.IsWindowTopMost(foreign));
            Assert.Equal(IntPtr.Zero, Owner(foreign));
            // GetWindow's fast walk cannot stop at a long run of hidden
            // tools. A covered pinned peer must not activate through it.
            var hidden = new List<TestWindow>();
            try
            {
                IntPtr above = foreign;
                for (int n = 0; n < 260; ++n)
                {
                    var extra = new TestWindow(visible: false);
                    hidden.Add(extra);
                    PlaceAfter(extra.Handle, above);
                    above = extra.Handle;
                }
                PlaceAfter(widget.Handle, above);
                Assert.True(WidgetLayerService.IsWindowCoveredByForeignWindow(widget.Handle));
                Assert.All(hidden, h => Assert.False(Win32Helper.IsWindowVisible(h.Handle)));
                Assert.False(Win32Helper.IsWindowTopMost(foreign));
            }
            finally { foreach (var h in hidden) h.Dispose(); }
        }
        finally
        {
            release.Set();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public void ExplicitToggleRequiresAPresentedWindowAndDoesNotReviveAStaleHandle()
    {
        using var window = new TestWindow();
        TrayWindowState State(bool logical, bool preparing = false) =>
            TrayToggleDecisionPolicy.Observe(window.Handle, logical, preparing);
        Assert.Equal(TrayWindowState.Presented, State(true));
        Assert.Equal(TrayWindowState.NeedsShow, State(false));
        Assert.Equal(TrayWindowState.NeedsShow, State(false, preparing: true));

        Win32Helper.ShowWindow(window.Handle, 7); // SW_SHOWMINNOACTIVE keeps WS_VISIBLE.
        Assert.True(Win32Helper.IsWindowVisible(window.Handle));
        Assert.Equal(TrayWindowState.NeedsShow, State(true));
        Win32Helper.ShowWindow(window.Handle, Win32Helper.SW_HIDE);
        Assert.Equal(TrayWindowState.NeedsShow, State(true));
        Assert.Equal(TrayWindowState.Unavailable, TrayToggleDecisionPolicy.Observe(IntPtr.Zero, true, false));
        Assert.False(Win32Helper.IsWindowVisible(window.Handle));
    }

    [Fact]
    public void ShowBatch_IncludesNativeHiddenAndMinimizedInBothVisualPreparationAndCompletion()
    {
        using var ordinary = new TestWindow();
        using var nativeHidden = new TestWindow();
        using var minimized = new TestWindow();
        Win32Helper.ShowWindow(nativeHidden.Handle, Win32Helper.SW_HIDE);
        Win32Helper.ShowWindow(minimized.Handle, 7);
        var candidates = new List<IntPtr> { ordinary.Handle, nativeHidden.Handle, minimized.Handle, IntPtr.Zero };
        var pending = TrayToggleDecisionPolicy.PlanShow(candidates,
            handle => TrayToggleDecisionPolicy.Observe(handle, logicalVisible: true, preparedCloak: false));
        Assert.Equal([ordinary.Handle, nativeHidden.Handle, minimized.Handle], candidates);
        Assert.Equal([nativeHidden.Handle, minimized.Handle], pending);
        foreach (var handle in pending)
            Win32Helper.ShowWindow(handle, Win32Helper.SW_SHOWNOACTIVATE);
        Assert.All(candidates, handle => Assert.Equal(TrayWindowState.Presented,
            TrayToggleDecisionPolicy.Observe(handle, true, false)));
        Assert.Equal(2, pending.Count);
    }

    [Fact]
    public void OnlyTheCurrentTrayPreparationMayRevealItsOwnCloakedWindow()
    {
        using var window = new TestWindow();
        Win32Helper.TrySetWindowCloaked(window.Handle, true);
        // A software-only test desktop can reject DWM cloaking.
        if (!Win32Helper.IsWindowCloaked(window.Handle)) return;
        try
        {
            Assert.Equal(TrayWindowState.Unavailable, TrayToggleDecisionPolicy.Observe(window.Handle, true, false));
            Assert.Equal(TrayWindowState.NeedsShow, TrayToggleDecisionPolicy.Observe(window.Handle, false, true));
            Assert.True(Win32Helper.IsWindowCloaked(window.Handle));
        }
        finally { Win32Helper.TrySetWindowCloaked(window.Handle, false); }
    }

    [Fact]
    public void EndingShowDesktopBeforeExplorerDescendsReleasesOnlyTheWidget()
    {
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        var session = new ShowDesktopLayerSession();
        session.Observe(view.Handle, host.Handle, () => [new(widget.Handle, true)], "shell-settled", _ => { });
        Assert.True(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.Equal(view.Handle, Owner(widget.Handle));

        // A mode change, host replacement or shutdown resets the session
        // before the old desktop root has left the TOPMOST band.
        session.Reset();
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(host.Handle));
        Assert.Null(WidgetLayerService.ReleaseShowDesktopLifts());
    }

    [Fact]
    public void ExplorerMayLiftItsGroupBeforeTheFirstSampleAndDescendAlone()
    {
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var resting = new TestWindow(topMost: true);
        using var interactive = new TestWindow(topMost: true);
        using var overlay = new TestWindow(topMost: true);
        foreach (var h in new[] { resting.Handle, interactive.Handle })
            Win32Helper.SetWindowLongPtr(h, Win32Helper.GWLP_HWNDPARENT, view.Handle);
        var session = new ShowDesktopLayerSession();
        void Sample() => session.Observe(view.Handle, IntPtr.Zero,
            () => [new(resting.Handle, true), new(interactive.Handle, true, KeepDetached: true),
                new(overlay.Handle, true)], "shell-settled", _ => { });
        Sample();
        Win32Helper.ClearWindowTopMost(host.Handle);
        Assert.True(Win32Helper.IsWindowTopMost(resting.Handle));
        Sample();
        Assert.False(Win32Helper.IsWindowTopMost(resting.Handle));
        Assert.True(Above(resting.Handle, host.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(overlay.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(interactive.Handle));
    }

    [Fact]
    public void RaisingOrYieldingAnAuxiliaryWindowDoesNotPromoteItsOwnedPopup()
    {
        using var guest = new TestWindow();
        using var popup = new TestWindow();
        Win32Helper.SetWindowLongPtr(popup.Handle, Win32Helper.GWLP_HWNDPARENT, guest.Handle);
        Assert.Equal(guest.Handle, Owner(popup.Handle));
        WidgetLayerService.HoldWindowAboveRaisedWidgets(guest.Handle);
        Assert.True(Win32Helper.IsWindowTopMost(guest.Handle));
        Assert.False(Win32Helper.IsWindowTopMost(popup.Handle));
        WidgetLayerService.YieldWindowForPrompt(guest.Handle);
        Assert.False(Win32Helper.IsWindowTopMost(popup.Handle));
        Assert.Equal(guest.Handle, Owner(popup.Handle));
    }

    [Fact]
    public void GuestReleaseDoesNotUseATopmostForegroundAsTheNormalBandAnchor()
    {
        using var otherTopMost = new TestWindow(topMost: true);
        using var foreground = new TestWindow(topMost: true);
        using var guest = new TestWindow(topMost: true);
        WidgetLayerService.ReleaseRaisedBandWindow(guest.Handle,
            RaisedBandReleasePlacement.BelowForeignForeground, foreground.Handle);
        Assert.False(Win32Helper.IsWindowTopMost(guest.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(foreground.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(otherTopMost.Handle));
        Assert.True(Above(otherTopMost.Handle, guest.Handle));
    }

    [Fact]
    public void LostShellKeepsAttachedPeersButStillShowsANewDetachedPeer()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        using var detached = new TestWindow(visible: false);
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "initial", out _));
        Assert.Equal(DesktopPlacement.HostChanged, WidgetLayerService.RestoreWithoutDesktopView(
            [widget.Handle, detached.Handle], true, "explicit", attach: true, startup: false));
        Assert.Equal(view.Handle, Owner(widget.Handle));
        Assert.Equal(IntPtr.Zero, Owner(detached.Handle));
        Assert.True(Win32Helper.IsWindowVisible(detached.Handle));
    }

    [Fact]
    public void ExistingDesktopOwnerIsNeverRecordedAsItsOwnRestoreTarget()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        Win32Helper.SetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT, view.Handle);
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "adopt", out _));
        WidgetLayerService.DetachFromDesktopIconLayerIfNeeded(widget.Handle);
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleaseDuringShowDesktopClearsOnlyARecordedLiftWhenOwnerIsGone(bool previouslyAttached)
    {
        using var host = new TestWindow(topMost: true);
        using var view = new TestWindow(parent: host.Handle);
        using var widget = new TestWindow();
        if (previouslyAttached)
        {
            Assert.True(WidgetLayerService.RestoreAboveShowDesktopHost(
                [widget.Handle], host.Handle, false, view.Handle));
            Win32Helper.SetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT, IntPtr.Zero);
        }
        else Assert.True(WidgetLayerService.PlaceAboveShowDesktopHost(widget.Handle, host.Handle, false));

        Assert.True(Win32Helper.IsWindowTopMost(widget.Handle));
        WidgetLayerService.ReleaseWindow(widget.Handle);
        Assert.False(Win32Helper.IsWindowTopMost(widget.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(host.Handle));
        Assert.Equal(IntPtr.Zero, Owner(widget.Handle));
    }

    [Fact]
    public void DesktopDetachDoesNotRemoveAReplacementOwnerOrItsBand()
    {
        using var host = new TestWindow();
        using var view = new TestWindow(parent: host.Handle);
        using var popupOwner = new TestWindow(topMost: true);
        using var widget = new TestWindow();
        Assert.True(WidgetLayerService.RestoreDesktopIconLayer(
            [widget.Handle], view.Handle, false, "initial", out _));
        Win32Helper.SetWindowLongPtr(widget.Handle, Win32Helper.GWLP_HWNDPARENT, popupOwner.Handle);
        Assert.Equal(popupOwner.Handle, Owner(widget.Handle));
        WidgetLayerService.ReleaseWindow(widget.Handle);
        Assert.Equal(popupOwner.Handle, Owner(widget.Handle));
        Assert.True(Win32Helper.IsWindowTopMost(popupOwner.Handle));
    }
}
