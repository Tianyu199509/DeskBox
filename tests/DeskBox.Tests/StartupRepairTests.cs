using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StartupRepairTests
{
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(2, 1500, true)]
    [InlineData(100, 15500, false)]
    public void VolumeRecovery_OnlyWaitsWhileOffline(int readyAfter, int expectedDelay, bool ready)
    {
        int elapsed = 0, attempts = 0;
        Assert.Equal(ready, StartupRecovery.WaitForDataVolume(
            () => attempts < readyAfter, delay => elapsed += delay, () => attempts++));
        Assert.Equal(expectedDelay, elapsed);
        Assert.InRange(attempts, 0, 5);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, false)]
    public void NotificationCapture_DefersOnlyOrdinaryPrimaryLogon(
        bool primary, bool startup, bool notification, bool expected) =>
        Assert.Equal(expected, StartupRecovery.DeferNotificationCapture(primary, startup, notification));
}
