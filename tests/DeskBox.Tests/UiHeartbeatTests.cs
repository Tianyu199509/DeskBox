using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class UiHeartbeatTests
{
    [Fact]
    public void HealthyDispatcher_PostsOnlyOneCallbackPerIntervalAndStaysSilent()
    {
        var heartbeat = new UiHeartbeat();
        for (int i = 0; i < 10; i++)
        {
            long now = i * UiHeartbeat.IntervalMs;
            var sample = heartbeat.Tick(now);
            Assert.True(sample.Post);
            Assert.False(sample.Report);
            Assert.False(heartbeat.Tick(now + 1).Post);
            Assert.Null(heartbeat.Acknowledge(now + 2));
        }
    }

    [Fact]
    public void HungDispatcher_ThrottlesReportsWithoutFillingItsQueueAndRecordsRecoveryOnce()
    {
        var heartbeat = new UiHeartbeat();
        Assert.True(heartbeat.Tick(0).Post);
        for (int i = 1; i <= 40; i++)
        {
            long now = i * UiHeartbeat.IntervalMs;
            var sample = heartbeat.Tick(now);
            Assert.False(sample.Post);
            Assert.Equal(i, sample.Misses);
            Assert.Equal(now, sample.DelayMs);
            Assert.Equal(i is 1 or 5 or 20 or 40, sample.Report);
        }

        Assert.Equal(600_025L, heartbeat.Acknowledge(600_025));
        Assert.Null(heartbeat.Acknowledge(600_030));
        Assert.True(heartbeat.Tick(615_000).Post);
        Assert.Equal(1, heartbeat.Tick(630_000).Misses);
    }

    [Fact]
    public void ResumeAfterSleep_GivesPendingHeartbeatAnIntervalWithoutQueuingAnother()
    {
        var heartbeat = new UiHeartbeat();
        Assert.True(heartbeat.Tick(1).Post);
        var resumed = heartbeat.Tick(300_000);
        Assert.False(resumed.Post);
        Assert.False(resumed.Report);
        var missed = heartbeat.Tick(315_000);
        Assert.True(missed.Report);
        Assert.Equal(15_000, missed.DelayMs);
    }
}
