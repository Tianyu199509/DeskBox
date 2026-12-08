using DeskBox.Helpers;
using Xunit;

namespace DeskBox.Tests;

public sealed class ShadowAttachRetryTests
{
    [Fact]
    public void PersistentFailureStopsAfterThreeRetries()
    {
        var retry = new ShadowAttachRetry();
        foreach (int delay in new[] { 100, 300, 1000 })
        {
            Assert.True(retry.CanAttempt);
            Assert.True(retry.TrySchedule(out long ticket, out int actualDelay));
            Assert.Equal(delay, actualDelay);
            Assert.False(retry.CanAttempt);
            Assert.False(retry.TrySchedule(out _, out _));
            Assert.True(retry.Retire(ticket));
        }

        Assert.False(retry.TrySchedule(out _, out _));
        Assert.False(retry.CanAttempt);
        retry.Reset();
        Assert.True(retry.TrySchedule(out _, out int firstDelay));
        Assert.Equal(100, firstDelay);
    }

    [Fact]
    public void LateCallbackCannotConsumeTheNextAttachmentsRetry()
    {
        var retry = new ShadowAttachRetry();
        Assert.True(retry.TrySchedule(out long oldTicket, out _));
        retry.Stop();
        Assert.False(retry.CanAttempt);
        retry.Reset();
        Assert.True(retry.TrySchedule(out long currentTicket, out _));
        Assert.False(retry.Retire(oldTicket));
        Assert.False(retry.CanAttempt);
        Assert.True(retry.Retire(currentTicket));
        Assert.False(retry.Retire(currentTicket));
        Assert.True(retry.CanAttempt);
    }
}
