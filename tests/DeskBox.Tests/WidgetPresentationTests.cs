using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetPresentationTests
{
    [Fact]
    public void CollapseCannotLowerAnIndividualPeerAfterF7OrADynamicClickTakesOver()
    {
        var batch = new WidgetPresentation();
        var temporary = WidgetTemporaryRaiseLeasePolicy.Acquire(default, [21, 22]);
        batch.Begin([11, 12], global: true);
        Assert.True(batch.OwnsPosition(11, true, default));
        Assert.False(batch.OwnsPosition(11, false, default));
        Assert.False(batch.OwnsPosition(13, true, temporary));
        Assert.True(batch.OwnsPosition(21, false, temporary));
        batch.Forget(11);
        Assert.False(batch.OwnsPosition(11, true, temporary));
        temporary = WidgetTemporaryRaiseLeasePolicy.Release(temporary, temporary.Generation);
        Assert.False(batch.OwnsPosition(21, false, temporary));
    }

    [Fact]
    public void AnAuxiliaryCloseCanReturnFocusOnlyToTheLiveRaisedScope()
    {
        var batch = new WidgetPresentation();
        batch.Begin([22]);
        Assert.False(batch.CanReturnFocusTo(11, 99, 99));
        Assert.False(batch.CanReturnFocusTo(22, 99, 77));
        Assert.True(batch.CanReturnFocusTo(22, 99, 99));
        batch.Yield();
        Assert.False(batch.CanReturnFocusTo(22, 99, 99));
        batch.Resumed();
        batch.Forget(22);
        Assert.False(batch.CanReturnFocusTo(22, 99, 99));
    }

    [Theory]
    [InlineData(SettingsService.WidgetLayerModeDynamic, SettingsService.WidgetLayerModeQuickReveal)]
    [InlineData(SettingsService.WidgetLayerModeDesktopPinned, SettingsService.WidgetLayerModeDynamic)]
    [InlineData(SettingsService.WidgetLayerModeQuickReveal, SettingsService.WidgetLayerModeDesktopPinned)]
    public void RevertingAModeDuringAFilePromptLeavesNoDeferredRefresh(string original, string intermediate)
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-layer-operation-");
        try
        {
            var settings = new SettingsService(root.FullName);
            settings.Settings.WidgetLayerMode = original;
            var files = new FileService();
            var manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
                new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(root.FullName)),
                () => root.FullName, recycleManagedFolderDeletes: false);
            using var prompt = manager.SessionManager.BeginInteraction("dialog", WidgetInteractionKind.Shell, 1);
            settings.Settings.WidgetLayerMode = intermediate;
            manager.ApplyWidgetLayerModeIfChanged(_ => Assert.Fail("changed during prompt"));
            Assert.True(manager.HasDeferredLayerWork);
            settings.Settings.WidgetLayerMode = original;
            manager.ApplyWidgetLayerModeIfChanged(_ => Assert.Fail("reapplied old setting"));
            Assert.False(manager.HasDeferredLayerWork);
            Assert.True(prompt.IsCurrent);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AStaleExitCannotHideANewPresentationOrConsumeANewerRequest()
    {
        var batch = new WidgetPresentation();
        batch.Begin([1, 2]);
        long first = batch.RequestExit(false)!.Value;
        Assert.Null(batch.RequestExit(false));
        batch.Begin([3]);
        long second = batch.RequestExit(false)!.Value;
        Assert.False(batch.ConsumeExit(first, false));
        Assert.True(batch.ConsumeExit(second, false));
        Assert.False(batch.ConsumeExit(second, false));
        Assert.False(batch.Contains(1));
        Assert.True(batch.Contains(3));
    }

    [Fact]
    public void NewInputAndPendingChoicesPreventDismissEvenInsideTheAsyncGate()
    {
        var batch = new WidgetPresentation();
        batch.Begin([1, 2]);
        Assert.Null(batch.RequestExit(true));
        var first = batch.RequestExit(false)!.Value;
        batch.Advance();
        Assert.False(batch.ConsumeExit(first, false));
        var second = batch.RequestExit(false)!.Value;
        Assert.False(batch.ConsumeExit(second, true));
        Assert.True(WidgetManager.ShouldSkipTrayMouseSamplerTick(true, false, false, false, interactive: true));
        Assert.False(WidgetManager.ShouldSkipTrayMouseSamplerTick(true, false, false, false, interactive: false));
    }

    [Fact]
    public void OnlyAcquiredTopMostMembersOfTheLiveBatchAreReleased()
    {
        var batch = new WidgetPresentation();
        batch.Begin([1, 2, 3]);
        batch.RecordTopMost(1);
        batch.RecordTopMost(2);
        batch.RecordTopMost(4);
        batch.Forget(2);
        Assert.True(batch.Contains(3));
        Assert.False(batch.OwnsTopMost(3));
        Assert.Equal(new nint[] { 1 }, batch.Yield());
        Assert.Empty(batch.Yield());
        batch.Resumed();
        Assert.Equal(new nint[] { 1 }, batch.Yield());
        batch.Begin([]);
        Assert.Null(batch.RequestExit(false));
        Assert.Empty(batch.Yield());
    }

    [Fact]
    public void CopyProgressDoesNotLockPresentationAndPromptWaitCannotTimeOut()
    {
        var session = new WidgetSessionManager();
        using var scope = new ShellTransferInteraction(action => action(),
            () => session.BeginInteraction("transfer", WidgetInteractionKind.Shell, 1));
        Assert.True(session.HasPendingDialog);
        scope.Progress();
        Assert.False(session.IsInteractionActive);
        scope.Waiting(true);
        scope.Progress();
        session.ForceResetInteractions("foreign-window");
        Assert.True(session.HasPendingDialog);
        scope.Waiting(false);
        Assert.False(session.HasPendingDialog);
        scope.Waiting(true);
        scope.Dispose();
        scope.Waiting(true);
        Assert.False(session.IsInteractionActive);
    }

    [Fact]
    public void OutOfOrderStaNotificationsDoNotResumeAnOldTransfer()
    {
        var ui = new Stack<Action>();
        var session = new WidgetSessionManager();
        int grants = 0;
        using var scope = new ShellTransferInteraction(ui.Push, () =>
        {
            grants++;
            return session.BeginInteraction("transfer", WidgetInteractionKind.Shell, 1);
        });
        scope.Progress();
        scope.Waiting(true);
        scope.Dispose();
        while (ui.TryPop(out var callback)) callback();
        Assert.False(session.IsInteractionActive);
        Assert.Equal(0, grants);
    }
}
