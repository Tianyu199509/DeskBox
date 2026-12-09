using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The immediate reclaim paths (post-startup settle, deferred feature-disable
/// reclaim) run outside the quiescence tracker, so they carry their own
/// activity gate: a blocking compacting collection must not start under a drag
/// or an in-flight animation, and a working-set trim must additionally wait
/// until the user is fully away — re-read on the UI thread after the collection.
/// </summary>
public sealed class ImmediateReclaimTimingPolicyTests
{
    private static MemoryCleanupActivitySnapshot Idle { get; } = new(
        HasVisibleWidgets: true,
        IsWidgetInteractionActive: false,
        IsSettingsOpen: false,
        IsOnboardingOpen: false,
        IsSearchPopupVisible: false,
        IsDeskBoxForeground: false,
        IsPointerOverDeskBox: false,
        IsDesktopOrganizationOpen: false);

    [Fact]
    public void FullyAwaySnapshot_IsNeitherBusyNorBlocked()
    {
        Assert.False(MemoryCleanupPolicy.IsImmediateReclaimUserBusy(Idle, hasActiveVisualWork: false));
        Assert.False(MemoryCleanupPolicy.IsImmediateReclaimBlocked(Idle, hasActiveVisualWork: false));
    }

    [Fact]
    public void ActiveWidgetDrag_VetoesCollectionAndTrim()
    {
        var dragging = Idle with { IsWidgetInteractionActive = true };

        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimBlocked(dragging, hasActiveVisualWork: false));
        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimUserBusy(dragging, hasActiveVisualWork: false));
    }

    [Fact]
    public void ActiveVisualWork_VetoesCollectionAndTrim()
    {
        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimBlocked(Idle, hasActiveVisualWork: true));
        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimUserBusy(Idle, hasActiveVisualWork: true));
    }

    public static TheoryData<string> PresenceOnlyBlockers => new()
    {
        "foreground",
        "pointer-over-deskbox",
        "settings-open",
        "onboarding-open",
        "search-popup-visible",
        "desktop-organization-open",
    };

    [Theory]
    [MemberData(nameof(PresenceOnlyBlockers))]
    public void UserPresence_VetoesTrimButNotCollection(string blocker)
    {
        MemoryCleanupActivitySnapshot snapshot = blocker switch
        {
            "foreground" => Idle with { IsDeskBoxForeground = true },
            "pointer-over-deskbox" => Idle with { IsPointerOverDeskBox = true },
            "settings-open" => Idle with { IsSettingsOpen = true },
            "onboarding-open" => Idle with { IsOnboardingOpen = true },
            "search-popup-visible" => Idle with { IsSearchPopupVisible = true },
            "desktop-organization-open" => Idle with { IsDesktopOrganizationOpen = true },
            _ => throw new ArgumentOutOfRangeException(nameof(blocker), blocker, null),
        };

        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimUserBusy(snapshot, hasActiveVisualWork: false));
        Assert.False(MemoryCleanupPolicy.IsImmediateReclaimBlocked(snapshot, hasActiveVisualWork: false));
    }

    [Fact]
    public void DragVeto_OutranksCollectionGate_EvenWithHiddenWidgets()
    {
        // Lyrics-off music widget rehydrating inside a collapsed capsule: no
        // visible widget, but the capsule arrangement drag is still running.
        var hiddenWhileDragging = Idle with
        {
            HasVisibleWidgets = false,
            IsWidgetInteractionActive = true,
        };

        Assert.True(MemoryCleanupPolicy.IsImmediateReclaimBlocked(hiddenWhileDragging, hasActiveVisualWork: false));
    }

    [Fact]
    public void DeferredFeatureReclaim_GatesOnActivityBeforeCollection_AndRechecksBeforeTrim()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/App.QuiescenceWorkingSetTrim.cs"));
        string tick = Slice(
            source,
            "private void DeferredFeatureMemoryReclaimTimer_Tick(",
            "private static readonly TimeSpan WorkingSetTrimRecheckTimeout");

        // The drag/animation veto runs on the UI thread before the collection
        // leaves for the thread pool, and releasing the running flag keeps the
        // next request from being swallowed by a skipped one.
        int gateIndex = tick.IndexOf("MemoryCleanupPolicy.IsImmediateReclaimBlocked(", StringComparison.Ordinal);
        int collectIndex = tick.IndexOf("MemoryReclaimer.TryCollect(", StringComparison.Ordinal);
        Assert.True(gateIndex >= 0, "The feature-disable tick must veto a collection under a drag or animation.");
        Assert.True(collectIndex > gateIndex, "The veto must run before the blocking collection.");
        string vetoBranch = tick[..collectIndex];
        Assert.Contains("Volatile.Write(ref _deferredFeatureMemoryReclaimRunning, 0);", vetoBranch, StringComparison.Ordinal);

        Assert.Contains("MemoryCleanupPolicy.IsImmediateReclaimUserBusy(activity, hasActiveVisualWork)", tick, StringComparison.Ordinal);

        // The trim is no longer reachable from the thread-pool lambda without
        // the post-collection UI-thread re-check.
        string lambda = tick[tick.IndexOf("Task.Run(async", StringComparison.Ordinal)..];
        int trimIndex = lambda.IndexOf("Win32Helper.TrimWorkingSet()", StringComparison.Ordinal);
        Assert.True(trimIndex >= 0);
        Assert.Contains("await CanTrimWorkingSetNowAsync().ConfigureAwait(false)", lambda[..trimIndex], StringComparison.Ordinal);
        Assert.DoesNotContain("Win32Helper.TrimWorkingSet()", lambda[(trimIndex + 1)..], StringComparison.Ordinal);
    }

    [Fact]
    public void PostStartupSettle_RechecksBeforeTrim()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/App.QuiescenceWorkingSetTrim.cs"));
        string tick = Slice(
            source,
            "private void PostStartupMemorySettleTimer_Tick(",
            "private DispatcherQueueTimer? _deferredFeatureMemoryReclaimTimer;");

        Assert.Contains("bool isUserBusy = IsImmediateReclaimUserBusyNow(activity);", tick, StringComparison.Ordinal);
        string lambda = tick[tick.IndexOf("Task.Run(async", StringComparison.Ordinal)..];
        int trimIndex = lambda.IndexOf("Win32Helper.TrimWorkingSet()", StringComparison.Ordinal);
        Assert.True(trimIndex >= 0);
        Assert.Contains("await CanTrimWorkingSetNowAsync().ConfigureAwait(false)", lambda[..trimIndex], StringComparison.Ordinal);
    }

    [Fact]
    public void WorkingSetTrimRecheck_RunsOnUiThread_AndFailsClosed()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/App.QuiescenceWorkingSetTrim.cs"));
        string recheck = Slice(
            source,
            "private async Task<bool> CanTrimWorkingSetNowAsync()",
            "private void StopQuiescenceWorkingSetTrim()");

        Assert.Contains("Platform.UiDispatch", recheck, StringComparison.Ordinal);
        Assert.Contains(".RunAsync<bool>(", recheck, StringComparison.Ordinal);
        Assert.Contains("IsImmediateReclaimUserBusyNow()", recheck, StringComparison.Ordinal);
        Assert.Contains(".WaitAsync(WorkingSetTrimRecheckTimeout)", recheck, StringComparison.Ordinal);
        Assert.Contains("catch (Exception)", recheck, StringComparison.Ordinal);
        Assert.Contains("return false;", recheck[recheck.IndexOf("catch (Exception)", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }
}
