namespace DeskBox.Tests;

/// <summary>
/// Pins the startup/shutdown interleaving contract. Every shutdown step is
/// awaited, so a launch that is still in flight keeps running its own
/// continuations between the teardown steps; startup must notice the shutdown
/// instead of creating surfaces or restarting services the teardown already
/// closed, and a human-paced question shown from the activation path must not
/// read as a stalled startup.
/// </summary>
public sealed class StartupShutdownInterleaveRegressionTests
{
    [Fact]
    public void OnLaunched_StopsBeforeAndAfterWidgetRestoreOnceShutdownBegan()
    {
        string app = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.xaml.cs"));

        int launchStart = app.IndexOf(
            "protected override async void OnLaunched",
            StringComparison.Ordinal);
        int restore = app.IndexOf(
            "await widgetManager.RestoreWidgetsAsync();",
            launchStart,
            StringComparison.Ordinal);
        int restoreFailureLogged = app.IndexOf(
            "[Startup] Optional step 'restore-widgets' failed",
            restore,
            StringComparison.Ordinal);
        int firstServiceAfterRestore = app.IndexOf(
            "\"global-hotkey-service\"",
            restoreFailureLogged,
            StringComparison.Ordinal);
        Assert.True(launchStart >= 0, "OnLaunched not found.");
        Assert.True(restore > launchStart, "Widget restore call not found.");
        Assert.True(restoreFailureLogged > restore, "Restore failure log not found.");
        Assert.True(firstServiceAfterRestore > restoreFailureLogged, "global-hotkey-service step not found.");

        // Before the restore: a shutdown that began while the optional steps
        // above were awaiting must not start creating widget windows.
        int guardBeforeRestore = app.LastIndexOf(
            "if (IsShuttingDown) return;",
            restore,
            StringComparison.Ordinal);
        Assert.True(
            guardBeforeRestore > launchStart,
            "OnLaunched must check for shutdown before restoring widgets.");
        Assert.True(
            guardBeforeRestore > app.LastIndexOf("\"storage-folder-entries\"", restore, StringComparison.Ordinal),
            "The pre-restore shutdown check must follow the last awaited step before the restore.");

        // After the restore: the restore yields between widgets, so shutdown can
        // begin while it runs; none of the service starts below may run inside
        // the teardown.
        int guardAfterRestore = app.LastIndexOf(
            "if (IsShuttingDown) return;",
            firstServiceAfterRestore,
            StringComparison.Ordinal);
        Assert.True(
            guardAfterRestore > restoreFailureLogged,
            "OnLaunched must check for shutdown again once the restore has returned.");
        Assert.True(
            guardAfterRestore < firstServiceAfterRestore,
            "The post-restore shutdown check must precede the first service start.");
    }

    [Fact]
    public void UsableSurfaceCheck_DoesNotRaiseFatalExitDuringShutdown()
    {
        string startup = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.Startup.cs"));

        string surface = Slice(
            startup,
            "private async Task EnsureStartupProducedUsableSurfaceAsync",
            "private void WatchShellAboveAppTrayFailure");
        int trayWait = surface.IndexOf("await Task.Delay(500);", StringComparison.Ordinal);
        int shutdownGate = surface.IndexOf("if (IsShuttingDown)", StringComparison.Ordinal);
        int lifelineBranch = surface.IndexOf("if (IsStartupLifelineEstablished)", StringComparison.Ordinal);
        int fatal = surface.IndexOf(
            "FailStartup(\"no usable tray or widget surface was created\"",
            StringComparison.Ordinal);

        Assert.True(trayWait >= 0, "The tray-retry wait loop not found.");
        Assert.True(shutdownGate >= 0, "The surface check must test for an in-flight shutdown.");
        Assert.True(
            shutdownGate > trayWait && shutdownGate < lifelineBranch,
            "The shutdown gate must sit between the tray-retry wait and every surface verdict.");
        Assert.True(fatal > shutdownGate, "The fatal path must remain behind the shutdown gate.");
    }

    [Fact]
    public void RecoveryOffer_KeepsStartupProgressAliveWhileAwaitingTheDecision()
    {
        string app = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.xaml.cs"));
        string startup = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.Startup.cs"));

        // The external-activation path awaits the same offer while the startup
        // watchdog is still armed on a tray-less session, so the feed must live
        // inside the offer itself rather than in one caller's loop.
        string offer = Slice(
            app,
            "private async Task<RecoveryOfferOutcome> ShowRecoveryOfferIfNeededAsync",
            "private async Task<bool> TryScheduleRecoveryRestoreAsync");
        Assert.Contains(
            "await AwaitKeepingStartupWatchdogAliveAsync(_recoveryOfferWindow.Completion);",
            offer,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "await _recoveryOfferWindow.Completion;",
            offer,
            StringComparison.Ordinal);

        string helper = Slice(
            startup,
            "AwaitKeepingStartupWatchdogAliveAsync<T>(",
            "/// <summary>The startup step results collected so far");
        Assert.Contains("while (!decisionTask.IsCompleted)", helper, StringComparison.Ordinal);
        Assert.Contains("mark();", helper, StringComparison.Ordinal);
        Assert.Contains("Task.WhenAny(decisionTask", helper, StringComparison.Ordinal);
        Assert.Contains("return await decisionTask;", helper, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AwaitKeepingStartupWatchdogAliveAsync_FeedsProgressWhileTheDecisionIsPending()
    {
        var decision = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int progressMarks = 0;

        Task<int> awaiting = App.AwaitKeepingStartupWatchdogAliveAsync(
            decision.Task,
            () => Interlocked.Increment(ref progressMarks));

        // The mark must precede the wait: an unanswered question keeps the
        // stall watchdog fed from the first moment it is on screen.
        Assert.Equal(1, Volatile.Read(ref progressMarks));
        Assert.False(awaiting.IsCompleted);

        decision.SetResult(42);
        int result = await awaiting.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(42, result);
        Assert.Equal(1, Volatile.Read(ref progressMarks));
    }

    [Fact]
    public async Task AwaitKeepingStartupWatchdogAliveAsync_ReturnsCompletedDecisionWithoutWaiting()
    {
        int progressMarks = 0;

        int result = await App.AwaitKeepingStartupWatchdogAliveAsync(
            Task.FromResult(7),
            () => Interlocked.Increment(ref progressMarks));

        Assert.Equal(7, result);
        Assert.Equal(0, Volatile.Read(ref progressMarks));
    }

    [Fact]
    public async Task AwaitKeepingStartupWatchdogAliveAsync_PropagatesAFaultedDecision()
    {
        var decision = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int progressMarks = 0;

        Task<int> awaiting = App.AwaitKeepingStartupWatchdogAliveAsync(
            decision.Task,
            () => Interlocked.Increment(ref progressMarks));
        decision.SetException(new InvalidOperationException("offer window failed"));

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => awaiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("offer window failed", thrown.Message);
        Assert.Equal(1, Volatile.Read(ref progressMarks));
    }

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found: {endMarker}");
        return source[start..end];
    }
}
