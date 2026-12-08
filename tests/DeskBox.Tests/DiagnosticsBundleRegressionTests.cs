using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox.Tests;

public sealed class DiagnosticsBundleRegressionTests
{
    [Fact]
    public async Task DisplayTopologyTransitionCoordinator_ResumesOnlyWhenAllGateReasonsOpen()
    {
        DispatcherQueueController controller = DispatcherQueueController.CreateOnDedicatedThread();

        try
        {
            int restorePassCount = 0;
            var backdropRecovered = new TaskCompletionSource<int>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var restoredAfterFullOpen = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var coordinator = new DisplayTopologyTransitionCoordinator(
                controller.DispatcherQueue,
                static () => "sig-1440x900",
                (_, reasons) =>
                {
                    int pass = Interlocked.Increment(ref restorePassCount);
                    if (pass >= 2)
                    {
                        restoredAfterFullOpen.TrySetResult(reasons);
                    }

                    return Task.FromResult(true);
                },
                () => backdropRecovered.SetResult(Volatile.Read(ref restorePassCount)));

            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                coordinator.Gate.Close(DisplayTopologyGateReason.SessionLocked);
                coordinator.Gate.Close(DisplayTopologyGateReason.UserInteraction);
                coordinator.RequestRestore("display-area-watcher");

                // Opening UserInteraction while SessionLocked is still closed must
                // NOT unpark or run any restore pass.
                coordinator.Gate.Open(DisplayTopologyGateReason.UserInteraction);
            });

            await Task.Delay(450);
            Assert.Equal(0, Volatile.Read(ref restorePassCount));
            Assert.False(backdropRecovered.Task.IsCompleted);

            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                coordinator.Gate.Open(DisplayTopologyGateReason.SessionLocked);
            });

            string completedReasons = await restoredAfterFullOpen.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Contains("display-area-watcher", completedReasons, StringComparison.Ordinal);
            Assert.Contains("gate-open", completedReasons, StringComparison.Ordinal);
            Assert.True(Volatile.Read(ref restorePassCount) >= 2);
            Assert.Equal(2, await backdropRecovered.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        finally
        {
            await controller.ShutdownQueueAsync();
        }
    }

    [Fact]
    public async Task FullscreenExitRecoversBackdropWithoutRepositioningWidgets()
    {
        DispatcherQueueController controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int positionPasses = 0;
            using var coordinator = new DisplayTopologyTransitionCoordinator(
                controller.DispatcherQueue, static () => "same display mode",
                (_, _) => { Interlocked.Increment(ref positionPasses); return Task.FromResult(true); },
                () => recovered.SetResult());
            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                coordinator.Gate.Close(DisplayTopologyGateReason.FullscreenApp);
                coordinator.Gate.Close(DisplayTopologyGateReason.SessionLocked);
                coordinator.Gate.Open(DisplayTopologyGateReason.FullscreenApp);
            });
            await Task.Delay(450);
            Assert.False(recovered.Task.IsCompleted);
            await EnqueueAsync(controller.DispatcherQueue, () => coordinator.Gate.Open(DisplayTopologyGateReason.SessionLocked));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(0, Volatile.Read(ref positionPasses));
        }
        finally
        {
            await controller.ShutdownQueueAsync();
        }
    }

    [Fact]
    public async Task ScreenshotBusyExitDoesNotScheduleLayoutOrMaterialWork()
    {
        var controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            int observations = 0, positions = 0, recoveries = 0;
            using var coordinator = new DisplayTopologyTransitionCoordinator(controller.DispatcherQueue,
                () => { Interlocked.Increment(ref observations); return "unchanged"; },
                (_, _) => { Interlocked.Increment(ref positions); return Task.FromResult(true); },
                () => Interlocked.Increment(ref recoveries));

            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                var gate = coordinator.Gate;
                // SHQueryUserNotificationState observed around PixPin F1 / Esc.
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(5));
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(2));
                Assert.Equal(DisplayTopologyGateReason.ShellBusy, Assert.Single(gate.ClosedReasons));
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(5));
                Assert.False(gate.IsClosed);
            });

            await Task.Delay(DisplayTopologyTransitionCoordinator.ObservationInterval * 3);
            Assert.Equal(0, Volatile.Read(ref observations));
            Assert.Equal(0, Volatile.Read(ref positions));
            Assert.Equal(0, Volatile.Read(ref recoveries));
        }
        finally { await controller.ShutdownQueueAsync(); }
    }

    [Theory]
    [InlineData(3)] // Exclusive D3D.
    [InlineData(4)] // Presentation mode.
    public async Task ExclusiveSessionReturningThroughBusyRecoversMaterialsOnce(int exclusiveState)
    {
        var controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            int positions = 0, recoveries = 0;
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var coordinator = new DisplayTopologyTransitionCoordinator(controller.DispatcherQueue,
                () => "unchanged",
                (_, _) => { Interlocked.Increment(ref positions); return Task.FromResult(true); },
                () => { Interlocked.Increment(ref recoveries); recovered.TrySetResult(); });
            var gate = coordinator.Gate;
            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                int fullOpens = 0;
                gate.GateOpened += _ => { if (!gate.IsClosed) fullOpens++; };
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(2));
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(exclusiveState));
                Assert.Equal(DisplayTopologyGateReason.FullscreenApp, Assert.Single(gate.ClosedReasons));
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(2));
                Assert.Equal(DisplayTopologyGateReason.ShellBusy, Assert.Single(gate.ClosedReasons));
                Assert.Equal(0, fullOpens);
            });
            await Task.Delay(DisplayTopologyTransitionCoordinator.ObservationInterval * 3);
            Assert.False(recovered.Task.IsCompleted);
            await EnqueueAsync(controller.DispatcherQueue, () =>
                gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(5)));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(0, Volatile.Read(ref positions));
            Assert.Equal(1, Volatile.Read(ref recoveries));
        }
        finally { await controller.ShutdownQueueAsync(); }
    }

    [Fact]
    public async Task RealDisplayChangeDuringCaptureRunsAfterOverlayExit()
    {
        var controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            var reasons = new List<string>();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var coordinator = new DisplayTopologyTransitionCoordinator(controller.DispatcherQueue,
                () => "changed-mode", (_, reason) => { reasons.Add(reason); return Task.FromResult(true); },
                () => completed.TrySetResult());
            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                coordinator.Gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(2));
                coordinator.RequestRestore("display-area-watcher");
            });
            await Task.Delay(DisplayTopologyTransitionCoordinator.ObservationInterval * 3);
            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                Assert.Empty(reasons);
                coordinator.Gate.ObserveFullscreenActivity(Win32Helper.ClassifyFullscreenActivity(5));
            });
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(new[] { "display-area-watcher,gate-open", "display-area-watcher,gate-open" }, reasons);
        }
        finally { await controller.ShutdownQueueAsync(); }
    }

    [Fact]
    public async Task PowerRecoveryWaitsForUnlockAndRefreshesOnlyTheBackdrop()
    {
        DispatcherQueueController controller = DispatcherQueueController.CreateOnDedicatedThread();
        try
        {
            int positionPasses = 0;
            int backdropPasses = 0;
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var coordinator = new DisplayTopologyTransitionCoordinator(
                controller.DispatcherQueue, static () => "unchanged",
                (_, _) => { Interlocked.Increment(ref positionPasses); return Task.FromResult(true); },
                () => { Interlocked.Increment(ref backdropPasses); recovered.TrySetResult(); });

            await EnqueueAsync(controller.DispatcherQueue, () =>
            {
                coordinator.Gate.Close(DisplayTopologyGateReason.SessionLocked);
                coordinator.RequestBackdropRecovery();
                coordinator.RequestBackdropRecovery();
            });
            await Task.Delay(450);
            Assert.False(recovered.Task.IsCompleted);
            await EnqueueAsync(controller.DispatcherQueue, () => coordinator.Gate.Open(DisplayTopologyGateReason.SessionLocked));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, Volatile.Read(ref backdropPasses));
            Assert.Equal(0, Volatile.Read(ref positionPasses));
        }
        finally
        {
            await controller.ShutdownQueueAsync();
        }
    }

    [Fact]
    public void PruneStaleInstallerDirectories_ReturnsCleanlyWhenUpdatesRootDoesNotExist()
    {
        string nonExistentRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox-MissingUpdatesRoot-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(nonExistentRoot));

        var service = new AppUpdateService(updateRootPath: nonExistentRoot);
        Exception? exception = Record.Exception(service.PruneStaleInstallerDirectories);

        Assert.Null(exception);
        Assert.False(Directory.Exists(nonExistentRoot));
    }

    private static Task EnqueueAsync(DispatcherQueue queue, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("DispatcherQueue rejected work item."));
        }

        return tcs.Task;
    }
}
