using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioComposerShortcutTests
{
    [Theory]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, true, false, true, true)]
    [InlineData(false, true, false, true, true)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, false, false, true)]
    public void EnterProtectsCandidateSelectionButCtrlCanSendImmediatelyAfterCommit(
        bool enterSends, bool ctrl, bool composing, bool justComposed, bool submits)
    {
        var queue = new Queue<Action>();
        string text = "原始";
        string? sent = null;
        var key = new StudioComposerShortcut(callback => { queue.Enqueue(callback); return true; }, () => sent = text);
        Assert.Equal(submits, key.Preview(enterSends, ctrl, false, false, composing, justComposed, false));
        if (ctrl) Assert.Equal(submits, key.Accelerate(composing, false, false));
        text = "原始内容";
        Assert.Equal(submits ? 1 : 0, queue.Count);
        while (queue.TryDequeue(out var action)) action();
        Assert.Equal(submits ? text : null, sent);
    }

    [Fact]
    public void NativeAcceleratorRecoversMissedControlAndDoesNotDoubleSend()
    {
        var queue = new Queue<Action>();
        int sends = 0;
        var key = new StudioComposerShortcut(callback => { queue.Enqueue(callback); return true; }, () => sends++);

        Assert.False(key.Preview(false, false, false, false, false, false, false));
        Assert.True(key.Accelerate(false, false, false));
        Assert.Single(queue);
        queue.Dequeue()();
        key.Release();

        Assert.True(key.Preview(false, true, false, false, false, false, false));
        Assert.True(key.Accelerate(false, false, false));
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.True(key.Preview(false, true, false, false, false, false, true));
        Assert.True(key.Accelerate(false, false, false));
        Assert.Empty(queue);
        Assert.Equal(2, sends);
    }

    [Fact]
    public void CompositionOwnerIsRememberedUntilReleaseAndFailedDispatchCanRetry()
    {
        bool busy = true;
        int attempts = 0;
        var key = new StudioComposerShortcut(action =>
        {
            if (busy) return false;
            action();
            return true;
        }, () => attempts++);
        Assert.False(key.Preview(false, true, false, false, true, false, false));
        Assert.False(key.Accelerate(false, false, false));
        key.Release();
        Assert.True(key.Accelerate(false, false, false));
        key.Release();
        busy = false;
        Assert.Equal(0, attempts);
        Assert.True(key.Preview(false, true, false, false, false, false, false));
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ShiftAndAltNeverSubmit(bool shift, bool alt)
    {
        var key = new StudioComposerShortcut(_ => throw new InvalidOperationException(), () => Assert.Fail("unexpected send"));
        Assert.False(key.Preview(true, true, shift, alt, false, false, false));
        Assert.False(key.Accelerate(false, shift, alt));
    }
}
