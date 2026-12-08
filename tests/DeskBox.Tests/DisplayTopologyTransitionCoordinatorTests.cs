using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox.Tests;

public sealed class DisplayTopologyTransitionCoordinatorTests
{
    [Fact]
    public void StabilityTracker_RequiresConsecutiveMatchingSignatures()
    {
        var tracker = new DisplayTopologyStabilityTracker(requiredObservations: 2);

        Assert.False(tracker.Observe("display-a"));
        Assert.False(tracker.Observe("display-b"));
        Assert.True(tracker.Observe("display-b"));
    }

    [Fact]
    public void StabilityTracker_ResetRequiresFreshStablePair()
    {
        var tracker = new DisplayTopologyStabilityTracker(requiredObservations: 2);
        Assert.False(tracker.Observe("display-a"));
        Assert.True(tracker.Observe("display-a"));

        tracker.Reset();

        Assert.Null(tracker.LastSignature);
        Assert.False(tracker.Observe("display-a"));
        Assert.True(tracker.Observe("display-a"));
    }

    [Fact]
    public async Task RestoreStopsAfterBudgetAndAcceptsTheNextDisplayChange()
    {
        var controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            bool working = false;
            using var coordinator = new DisplayTopologyTransitionCoordinator(controller.DispatcherQueue,
                () => "display", (_, _) =>
                {
                    Interlocked.Increment(ref attempts);
                    return Task.FromResult(Volatile.Read(ref working));
                },
                () => (Volatile.Read(ref working) ? second : first).TrySetResult());
            coordinator.RequestRestore("unavailable");
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(9, Volatile.Read(ref attempts));
            Volatile.Write(ref working, true);
            coordinator.RequestRestore("reconnected");
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(11, Volatile.Read(ref attempts));
        }
        finally { await controller.ShutdownQueueAsync(); }
    }

    [Fact]
    public void AlternatingDisplaysBackOffUntilAStablePairOrReset()
    {
        var tracker = new DisplayTopologyStabilityTracker(2);
        for (int i = 0; i < 60; i++)
            Assert.False(tracker.Observe(i % 2 == 0 ? "monitor-a" : "monitor-b"));
        Assert.Equal(TimeSpan.FromSeconds(2), tracker.ObservationDelay);
        Assert.True(tracker.Observe("monitor-b"));
        Assert.Equal(DisplayTopologyTransitionCoordinator.ObservationInterval, tracker.ObservationDelay);
        tracker.Reset();
        Assert.False(tracker.Observe("monitor-b"));
    }

    [Fact]
    public void CombineReasons_DeduplicatesSignalsWithinOneGeneration()
    {
        string reasons = DisplayTopologyTransitionCoordinator.CombineReasons(
            string.Empty,
            "widget-window-message");
        reasons = DisplayTopologyTransitionCoordinator.CombineReasons(
            reasons,
            "display-area-watcher");
        reasons = DisplayTopologyTransitionCoordinator.CombineReasons(
            reasons,
            "widget-window-message");

        Assert.Equal("widget-window-message,display-area-watcher", reasons);
    }
}
