using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetSessionManagerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedInteractionsCanEndInEitherOrderAndOnlyOnce(bool raised)
    {
        var session = new WidgetSessionManager();
        if (raised) session.MarkRaisedSession("raised");
        var changes = new List<bool>();
        session.InteractionActiveChanged += () => changes.Add(session.IsInteractionActive);
        var first = session.BeginInteraction("begin");
        var second = session.BeginInteraction("begin");
        var completed = new List<long>();
        session.InteractionCompleted += item => completed.Add(item.Id);
        first.Dispose();
        first.Dispose();
        Assert.Equal(WidgetSessionState.InteractionActive, session.State);
        Assert.True(second.IsCurrent);
        second.Dispose();
        Assert.False(session.IsInteractionActive);
        Assert.Equal(raised, session.IsRaised);
        Assert.Equal(raised ? WidgetSessionState.RaisedSession : WidgetSessionState.DesktopResting, session.State);
        Assert.Equal(new[] { true, false }, changes);
        Assert.Equal(new[] { first.Id, second.Id }, completed);
    }

    [Theory]
    [InlineData("hide")]
    [InlineData("reset")]
    [InlineData("retire")]
    public void ADelayedCompletionCannotEndAReopenedSession(string path)
    {
        var session = new WidgetSessionManager();
        session.MarkRaisedSession("old");
        var old = session.BeginInteraction("edit");
        if (path == "hide")
        {
            session.MarkHidden("hide");
            Assert.Equal(WidgetSessionState.Hidden, session.State);
        }
        else if (path == "reset") session.ForceResetInteractions("expired");
        else session.InvalidateInteractions("mode");
        Assert.False(session.IsInteractionActive);
        Assert.False(old.IsCurrent);
        session.MarkRaisedSession("reopen");
        var current = session.BeginInteraction("edit");
        int completions = 0;
        session.InteractionCompleted += _ => completions++;
        old.Dispose();
        Assert.True(session.IsInteractionActive);
        Assert.Equal(0, completions);
        current.Dispose();
        Assert.Equal(1, completions);
        Assert.False(session.IsInteractionActive);
        Assert.Equal(WidgetSessionState.RaisedSession, session.State);
    }

    [Fact]
    public void TransferAdmissionOnlyReleasesItsOwnDragAndKeepsAnExistingPrompt()
    {
        var session = new WidgetSessionManager();
        var first = session.BeginInteraction("drag", WidgetInteractionKind.FileDrag, 1, "a");
        var second = session.BeginInteraction("drag", WidgetInteractionKind.FileDrag, 1, "b");
        var shell = session.BeginInteraction("transfer", WidgetInteractionKind.Shell, 1);
        session.HandoffDrag("a");
        session.HandoffDrag("a");
        Assert.False(first.IsCurrent);
        Assert.True(second.IsCurrent);
        Assert.True(session.HasPendingDialog);
        session.HandoffDrag("b");
        Assert.False(session.HasFileDrag);
        Assert.True(session.IsInteractionActive);
        shell.Dispose();
        Assert.False(session.IsInteractionActive);
    }

    [Fact]
    public void LostDropEndOnlyReleasesUnregisteredGesturesOutsideAModalWait()
    {
        var session = new WidgetSessionManager();
        var old = session.BeginInteraction("old", WidgetInteractionKind.FileDrag, 1, "old");
        var live = session.BeginInteraction("live", WidgetInteractionKind.FileDrag, 1, "live");
        var modal = session.BeginInteraction("prompt", WidgetInteractionKind.Shell, 2);
        session.ReconcileAbandonedDrags(_ => false);
        Assert.True(old.IsCurrent);
        modal.Dispose();
        session.ReconcileAbandonedDrags(id => id == "live");
        Assert.False(old.IsCurrent);
        Assert.True(live.IsCurrent);
        live.Dispose();
        Assert.False(session.IsInteractionActive);
    }

    [Fact]
    public void LongRunningShellAndDragOperationsSurviveTheControlWatchdog()
    {
        var session = new WidgetSessionManager();
        var drag = session.BeginInteraction("drag", WidgetInteractionKind.FileDrag, 1);
        var shell = session.BeginInteraction("confirm", WidgetInteractionKind.Shell, 2);
        session.ForceResetInteractions("timeout");
        Assert.True(session.HasPendingDialog);
        Assert.True(session.HasFileDrag);
        drag.Dispose();
        session.MarkRaisedSession("new presentation");
        session.ForceResetInteractions("timeout");
        Assert.True(session.HasPendingDialog);
        Assert.False(session.HasFileDrag);
        shell.Dispose();
        Assert.Equal(WidgetSessionState.RaisedSession, session.State);
        Assert.False(session.HasExternalOperation);
    }
}
