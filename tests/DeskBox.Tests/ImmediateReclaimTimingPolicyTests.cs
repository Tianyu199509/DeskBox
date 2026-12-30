using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class ImmediateReclaimTimingPolicyTests
{
    private const long MiB = 1024L * 1024;
    private static readonly MemoryCleanupActivitySnapshot Idle = new(
        HasVisibleWidgets: true, IsWidgetInteractionActive: false, IsSettingsOpen: false,
        IsOnboardingOpen: false, IsSearchPopupVisible: false, IsDeskBoxForeground: false,
        IsPointerOverDeskBox: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivityAlwaysVetoesBlockingWorkEvenWhenWindowsAreHidden(bool visible)
    {
        var idle = Idle with { HasVisibleWidgets = visible };
        Assert.False(MemoryCleanupPolicy.IsUserBusy(idle, false));
        Assert.True(MemoryCleanupPolicy.IsUserBusy(idle, true));
        Assert.False(MemoryCleanupPolicy.CanTrim(idle, true, true, true, 600 * MiB, 700 * MiB));
        foreach (var activity in new[]
        {
            idle with { IsWidgetInteractionActive = true },
            idle with { IsSettingsOpen = true },
            idle with { IsOnboardingOpen = true },
            idle with { IsSearchPopupVisible = true },
            idle with { IsDeskBoxForeground = true },
            idle with { IsPointerOverDeskBox = true },
            idle with { IsDesktopOrganizationOpen = true }
        })
        {
            Assert.True(MemoryCleanupPolicy.IsUserBusy(activity, false));
            Assert.False(MemoryCleanupPolicy.CanTrim(activity, false, true, true, 600 * MiB, 700 * MiB));
            Assert.False(MemoryCleanupPolicy.CanTrim(activity, false, true, false, 600 * MiB, 700 * MiB));
        }
    }

    [Theory]
    [InlineData(true, false, 239, 500, false)]
    [InlineData(true, false, 500, 259, false)]
    [InlineData(true, false, 240, 260, true)]
    [InlineData(true, true, 79, 700, false)]
    [InlineData(true, true, 80, 100, true)]
    [InlineData(false, false, 79, 150, false)]
    [InlineData(false, false, 80, 150, true)]
    public void OnlyIdleSessionsWithEnoughResidentPagesCanTrim(
        bool visible, bool pressure, int resident, int committed, bool expected)
    {
        var activity = Idle with { HasVisibleWidgets = visible };
        Assert.Equal(expected, MemoryCleanupPolicy.CanTrim(activity, false, true, pressure, resident * MiB, committed * MiB));
        Assert.False(MemoryCleanupPolicy.CanTrim(activity, false, false, pressure, resident * MiB, committed * MiB));
    }

    [Fact]
    public void SpeculativeStartupGcNeedsAReclaimSignal()
    {
        Assert.False(MemoryCleanupPolicy.ShouldCollectStartup(180 * MiB, 9 * MiB, 10 * MiB, false));
        Assert.False(MemoryCleanupPolicy.ShouldCollectStartup(180 * MiB, 12 * MiB, 10 * MiB, false));
        Assert.True(MemoryCleanupPolicy.ShouldCollectStartup(180 * MiB, 14 * MiB, 10 * MiB, false));
        Assert.True(MemoryCleanupPolicy.ShouldCollectStartup(260 * MiB, 10 * MiB, 10 * MiB, false));
        Assert.True(MemoryCleanupPolicy.ShouldCollectStartup(180 * MiB, 10 * MiB, 10 * MiB, true));
    }

    [Fact]
    public void StartupGrowthNeedsARealYoungCollectionBaselineAndNoFullCollection()
    {
        // Replayed single file widget: little unused commit, but over 7 MiB
        // accumulated since the last live-size sample.
        Assert.True(MemoryCleanupPolicy.ShouldCollectStartup(
            147 * MiB, 16211968, 13036832, false, 10459184 - 4817416, 0));
        Assert.True(MemoryCleanupPolicy.ShouldCollectStartup(
            147 * MiB, 16 * MiB, 13 * MiB, false, 9 * MiB, 0));
        Assert.False(MemoryCleanupPolicy.ShouldCollectStartup(
            147 * MiB, 16 * MiB, 13 * MiB, false, 9 * MiB + 1, 0));
        Assert.False(MemoryCleanupPolicy.ShouldCollectStartup(
            147 * MiB, 16 * MiB, 13 * MiB, false, 6 * MiB, 1));
        Assert.False(MemoryCleanupPolicy.ShouldCollectStartup(
            147 * MiB, 0, 13 * MiB, false, 0, 0));
    }

    [Fact]
    public async Task ConcurrentTriggersNeverRunTwoOperationsOrEvictAfterAReveal()
    {
        var gate = new MemoryMaintenanceGate();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<int> Request() => gate.RunAsync(() =>
        {
            checking.TrySetResult();
            return resume.Task;
        }, _ => Interlocked.Increment(ref calls), busy: -1, cancelled: -2);

        var work = Request();
        await checking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.IsRunning);
        Assert.Equal(-1, await Request());
        gate.Invalidate();
        resume.SetResult(true);
        Assert.Equal(-2, await work);
        Assert.False(gate.IsRunning);
        Assert.Equal(0, calls);
        Assert.Equal(1, await Request());
    }

    [Fact]
    public async Task InputBetweenStagesStopsLaterPassesAndKeepsTheLeaseUntilCompletion()
    {
        var gate = new MemoryMaintenanceGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var operation = gate.RunAsync(() => Task.FromResult(true), stillIdle =>
        {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return stillIdle();
        }, busy: false, cancelled: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gate.NoteInput();
        Assert.True(gate.IsRunning);
        release.Set();
        Assert.False(await operation);
        Assert.False(gate.IsRunning);
    }

    [Fact]
    public async Task RefusedChecksAndFaultsReleaseTheGate()
    {
        var gate = new MemoryMaintenanceGate();
        Assert.Equal(0, await gate.RunAsync(() => Task.FromResult(false), _ => 1, -1, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync(() => Task.FromResult(true), _ => throw new InvalidOperationException(), -1, 0));
        Assert.Equal(1, await gate.RunAsync(() => Task.FromResult(true), _ => 1, -1, 0));
    }

    [Fact]
    public void ADisplayHoldDoesNotDisableHiddenMaintenanceForTheEntireSession()
    {
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.MemoryMaintenance.cs"));
        Assert.Contains("_displayTopologyTransitionCoordinator?.IsApplyingLayout == true", source);
        Assert.DoesNotContain("_displayTopologyTransitionCoordinator?.Gate.IsClosed", source);
        string perWindow = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.WindowInteraction.cs"));
        Assert.Contains("!App.Current.CanMaintainHiddenWindow()", perWindow);
        Assert.Contains("generation == _contentVisibilityGeneration", perWindow);
        Assert.Contains("Win32Helper.IsWindowVisible(WindowHandle)", perWindow);
        Assert.Contains("MemoryCleanupPolicy.GetCappedBackgroundRetryDelay", perWindow);
    }

    [Fact]
    public void OneWorkerChecksUiActivityBeforeEveryBlockingPath()
    {
        static string Read(string file) => File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + file));
        string shared = Read("App.MemoryMaintenance.cs");
        string timer = Read("App.QuiescenceWorkingSetTrim.cs");
        string app = Read("App.xaml.cs");
        Assert.Contains("UiDispatch.RunAsync<bool>", shared);
        Assert.Contains(".WaitAsync(MemoryIdleRecheckTimeout)", shared);
        Assert.Contains("CanStartMemoryMaintenance() && (stillNeeded?.Invoke() ?? true)", shared);
        Assert.Contains("ConfirmIdleAsync(StillDue)", timer);
        Assert.Contains("MemoryCleanupPolicy.CanTrim(", timer);
        Assert.Contains("s_memoryMaintenance.RunAsync(", timer);
        Assert.Contains("s_memoryMaintenance.RunAsync(", shared);
        Assert.Contains("generation == Volatile.Read(ref s_backgroundMemoryCleanupGeneration)", app);
        Assert.Contains("generation == _featureMemoryReclaimGeneration", timer);
        Assert.DoesNotContain("Win32Helper.TrimWorkingSet(", app);
        Assert.DoesNotContain("Win32Helper.TrimWorkingSet(", Read("App.ImmediateHiddenWorkingSetTrim.cs"));
        Assert.DoesNotContain("MemoryReclaimer.TryCollect(", timer);
        Assert.DoesNotContain("MemoryReclaimer.TryCollect(", app);
        Assert.DoesNotContain("bypassCooldown: true", shared);
    }
}
