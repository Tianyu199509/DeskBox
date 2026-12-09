using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Bug review PR-2: the throttler's percent-step math divides by the total.
/// A total of zero (an empty Content-Length) must never reach that division;
/// such a report is "final" on its own and passes.
/// </summary>
public sealed class AppUpdateDownloadProgressThrottleZeroTotalTests
{
    [Fact]
    public void ZeroTotal_AfterAnAcceptedReport_DoesNotDivideByZero()
    {
        var throttle = new AppUpdateDownloadProgressThrottle();
        Assert.True(throttle.ShouldPush(new AppUpdateDownloadProgress(1, 1_000), nowTicks: 1000));

        Exception? thrown = Record.Exception(() =>
            throttle.ShouldPush(new AppUpdateDownloadProgress(2, 0), nowTicks: 1000));

        Assert.Null(thrown);
    }

    [Fact]
    public void ZeroTotal_IsAcceptedAsTheFinalReport()
    {
        var throttle = new AppUpdateDownloadProgressThrottle();
        Assert.True(throttle.ShouldPush(new AppUpdateDownloadProgress(1, 1_000), nowTicks: 1000));

        // bytesReceived >= total(0) makes this the final report, inside the
        // time floor and without a percent step.
        Assert.True(throttle.ShouldPush(new AppUpdateDownloadProgress(2, 0), nowTicks: 1000));
    }

    [Fact]
    public void ZeroTotal_OnTheFirstReport_StillPasses()
    {
        var throttle = new AppUpdateDownloadProgressThrottle();

        Assert.True(throttle.ShouldPush(new AppUpdateDownloadProgress(0, 0), nowTicks: 1000));
    }
}
