using System.Diagnostics;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;

namespace DeskBox;

public partial class App
{
    private static readonly TimeSpan PostStartupMemorySettleDelay = TimeSpan.FromSeconds(12);
    private static long s_workingSetTrimEpoch;
    private static long s_lastCommittedWakePrefetchEpoch;

    internal static long WorkingSetTrimEpoch => Interlocked.Read(ref s_workingSetTrimEpoch);

    /// <summary>
    /// Triggered ONLY on explicit, committed user wake gestures (F7 toggle, Alt+D Search,
    /// Alt+V Quick Paste, or tray click) — never on hover — to batch-fault trimmed code
    /// pages asynchronously in a single kernel pass when a working-set trim occurred since
    /// the previous wake. Preserves low idle Task Manager Working Set 100%.
    /// </summary>
    internal static void PrefetchHotModulesOnCommittedWake()
    {
        long trimEpoch = Interlocked.Read(ref s_workingSetTrimEpoch);
        if (trimEpoch <= 0 ||
            Interlocked.Exchange(ref s_lastCommittedWakePrefetchEpoch, trimEpoch) == trimEpoch)
        {
            return;
        }

        _ = Task.Run(static () =>
        {
            try
            {
                ReadOnlySpan<nint> modules =
                [
                    Kernel32NativeMethods.GetModuleHandle(null),
                    Kernel32NativeMethods.GetModuleHandle("Microsoft.ui.xaml.dll")
                ];
                Kernel32NativeMethods.TryPrefetchLoadedModuleImages(modules);
            }
            catch
            {
            }
        });
    }

    internal void RefreshMonitorOcclusionNow() =>
        _monitorOcclusionTracker?.RefreshNow();

    private readonly QuiescenceWorkingSetTrimTracker _quiescenceWorkingSetTrimTracker = new();
    private DispatcherQueueTimer? _quiescenceWorkingSetTrimTimer;
    private DispatcherQueueTimer? _postStartupMemorySettleTimer;
    private long _lastObservedInputTick;
    private int _postStartupMemorySettleAttempts;
    private int _noThumbnailLedgerPrewarmClaimed;

    private bool IsQuiescenceWorkingSetTrimEnabled =>
        SettingsService.Settings.Performance.IdleWorkingSetTrimEnabled;

    /// <summary>
    /// User-selected quiet time before an idle working-set trim (settings:
    /// 空闲时压缩内存占用). Shared by the quiescence tracker and the
    /// grace period after the tray animation finishes.
    /// </summary>
    private TimeSpan GetIdleWorkingSetTrimDelay() =>
        TimeSpan.FromSeconds(
            PerformanceSettingsPolicy.NormalizeIdleWorkingSetTrimDelaySeconds(
                SettingsService.Settings.Performance.IdleWorkingSetTrimDelaySeconds));

    private void ApplyIdleWorkingSetTrimDelay() =>
        _quiescenceWorkingSetTrimTracker.ConfigureQuietDuration(GetIdleWorkingSetTrimDelay());

    // EmptyWorkingSet only moves cold physical pages to the OS standby list and
    // advances s_workingSetTrimEpoch, so collapsed
    // capsules are neither re-measured nor hibernated by a working-set trim.
    // Never suppress working-set trim merely because a collapsed capsule is on
    // the desktop with KeepCapsuleContentWarm enabled.
    private bool ShouldSuppressWorkingSetTrimForWarmCapsules => false;

    private void StartQuiescenceWorkingSetTrim()
    {
        WidgetAnimationDisplayTiming.WarmInBackground();
        EnsureQuiescenceWorkingSetTrimTimerCreated();
        ReconcileQuiescenceWorkingSetTrimSchedule();
        SchedulePostStartupMemorySettle();
    }

    private void OnClipboardOcrIdleEngineReleased() =>
        RequestDeferredFeatureMemoryReclaim("ocr-engine-idle");

    private void OnWarmCacheBudgetExceeded()
    {
        if (IsShuttingDown || UiDispatcherQueue is null)
        {
            return;
        }

        if (UiDispatcherQueue.HasThreadAccess)
        {
            RearmVisibleIdleMaintenanceIfDormant();
        }
        else
        {
            UiDispatcherQueue.TryEnqueue(RearmVisibleIdleMaintenanceIfDormant);
        }
    }

    private void RearmVisibleIdleMaintenanceIfDormant()
    {
        if (IsShuttingDown ||
            _visibleIdleMemoryMaintenanceTimer is not { IsRunning: false } ||
            WidgetManager?.CaptureMemoryCleanupVisibilitySnapshot().HasNativeVisibleWidgets != true)
        {
            return;
        }

        EffectivePerformanceSettings perf =
            PerformanceSettingsPolicy.Resolve(SettingsService.Settings);
        if (!ConfigureVisibleIdleMemoryTracker(perf))
        {
            return;
        }

        _visibleIdleMemoryTracker.Reset();
        _visibleIdleMemoryTracker.Observe(
            DateTimeOffset.UtcNow,
            MemoryCleanupPolicy.IsVisibleIdleCandidate(CaptureMemoryCleanupActivity()));
        ScheduleVisibleIdleMemoryMaintenance(GetVisibleIdleMaintenanceScheduleDelay(perf));
    }

    private static TimeSpan? ResolveNextVisibleIdleMaintenanceDelay(
        EffectivePerformanceSettings performance,
        TimeSpan? lyricsPendingDelay)
    {
        TimeSpan minAge = TimeSpan.FromSeconds(
            Math.Max(1, performance.VisibleIdleCacheCleanupDelaySeconds));
        TimeSpan? shortest = Helpers.IconHelper.GetPendingWarmExcessDelay(minAge);
        if (lyricsPendingDelay is TimeSpan lyricsDelay && lyricsDelay > TimeSpan.Zero)
        {
            shortest = shortest is null || lyricsDelay < shortest.Value
                ? lyricsDelay
                : shortest;
        }

        if (shortest is null)
        {
            return null;
        }

        TimeSpan floor = GetVisibleIdleMaintenanceScheduleDelay(performance);
        return shortest.Value > floor ? shortest.Value : floor;
    }

    private void EnsureQuiescenceWorkingSetTrimTimerCreated()
    {
        if (_quiescenceWorkingSetTrimTimer is not null)
        {
            return;
        }

        ClipboardOcrService.IdleEngineReleased -= OnClipboardOcrIdleEngineReleased;
        ClipboardOcrService.IdleEngineReleased += OnClipboardOcrIdleEngineReleased;
        Helpers.IconHelper.WarmBudgetExceeded -= OnWarmCacheBudgetExceeded;
        Helpers.IconHelper.WarmBudgetExceeded += OnWarmCacheBudgetExceeded;
        _quiescenceWorkingSetTrimTimer = UiDispatcherQueue.CreateTimer();
        _quiescenceWorkingSetTrimTimer.IsRepeating = false;
        _quiescenceWorkingSetTrimTimer.Tick += QuiescenceWorkingSetTrimTimer_Tick;
    }

    internal void ReconcileQuiescenceWorkingSetTrimSchedule() =>
        ReconcileQuiescenceWorkingSetTrimSchedule(null);

    private void ReconcileQuiescenceWorkingSetTrimSchedule(TimeSpan? minimumDelay)
    {
        if (IsShuttingDown)
        {
            _quiescenceWorkingSetTrimTimer?.Stop();
            return;
        }

        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(ReconcileQuiescenceWorkingSetTrimSchedule);
            return;
        }

        if (!IsQuiescenceWorkingSetTrimEnabled ||
            WidgetManager is not { } manager ||
            ShouldSuppressWorkingSetTrimForWarmCapsules ||
            manager.CaptureMemoryCleanupVisibilitySnapshot().LoadedWindowCount == 0)
        {
            _quiescenceWorkingSetTrimTimer?.Stop();
            _quiescenceWorkingSetTrimTracker.NoteActivity();
            return;
        }

        if (_hiddenTrimTransition.IsWaitingForTray)
        {
            _quiescenceWorkingSetTrimTimer?.Stop();
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        ApplyIdleWorkingSetTrimDelay();
        QuiescenceTrimActivitySnapshot activity = CaptureQuiescenceTrimActivity();
        _ = _quiescenceWorkingSetTrimTracker.Observe(
            now,
            activity,
            static () => Environment.WorkingSet);

        TimeSpan? nextDelay = _quiescenceWorkingSetTrimTracker.GetNextEvaluationDelay(
            now,
            activity);
        if (nextDelay is null)
        {
            _quiescenceWorkingSetTrimTimer?.Stop();
            return;
        }

        EnsureQuiescenceWorkingSetTrimTimerCreated();
        _quiescenceWorkingSetTrimTimer!.Stop();
        _quiescenceWorkingSetTrimTimer.Interval = minimumDelay is { } floor && nextDelay.Value < floor
            ? floor : nextDelay.Value;
        _quiescenceWorkingSetTrimTimer.Start();
    }

    private void SchedulePostStartupMemorySettle()
    {
        if (_postStartupMemorySettleTimer is null)
        {
            _postStartupMemorySettleTimer = UiDispatcherQueue.CreateTimer();
            _postStartupMemorySettleTimer.IsRepeating = false;
            _postStartupMemorySettleTimer.Interval = PostStartupMemorySettleDelay;
            _postStartupMemorySettleTimer.Tick += PostStartupMemorySettleTimer_Tick;
        }

        _postStartupMemorySettleAttempts = 0;
        _postStartupMemorySettleTimer.Start();
    }

    private void PostStartupMemorySettleTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (IsShuttingDown)
        {
            return;
        }

        // The first caller of the no-thumbnail ledger pays a one-time file read under its
        // lock, and that caller is normally the UI thread hydrating a widget. Take that
        // read here on the pool instead. It runs once per process, before the busy check
        // below, which only governs the GC settle and can defer this tick several times.
        if (Interlocked.CompareExchange(ref _noThumbnailLedgerPrewarmClaimed, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                if (IsShuttingDown)
                {
                    return;
                }

                try
                {
                    _ = Helpers.ShellNoThumbnailLedger.Current.EntryCount;
                }
                catch (Exception ex)
                {
                    App.LogVerbose($"[Memory] No-thumbnail ledger prewarm skipped: {ex.Message}");
                }
            });
        }

        if (!CanStartMemoryMaintenance())
        {
            _postStartupMemorySettleAttempts++;
            if (_postStartupMemorySettleAttempts == 3)
            {
                Log("[Memory] Post-startup GC settle deferred while user remains active");
            }

            sender.Interval = PostStartupMemorySettleDelay;
            sender.Start();
            return;
        }

        _postStartupMemorySettleTimer!.Tick -= PostStartupMemorySettleTimer_Tick;
        _postStartupMemorySettleTimer = null;

        RunIdleCrashDumpCleanupInBackground();
        if (MemoryReclaimer.GetRemainingCooldown() > TimeSpan.Zero ||
            s_memoryMaintenance.IsRunning || !IsStartupCollectionWorthwhile())
        {
            LogVerbose("[Memory] Post-startup GC settle skipped reason=recent-or-small");
            return;
        }

        SafeFireAndForget(async () =>
        {
            MemoryReclaimResult result = await CollectWhenIdleAsync("post-startup-settle");
            Log(
                $"[Memory] Post-startup GC settle status={result.Status} " +
                $"heapBeforeMB={result.HeapBeforeBytes / (1024.0 * 1024):F1} " +
                $"heapAfterMB={result.HeapAfterBytes / (1024.0 * 1024):F1} " +
                $"privateBeforeMB={result.PrivateBeforeBytes / (1024.0 * 1024):F1} " +
                $"privateAfterMB={result.PrivateAfterBytes / (1024.0 * 1024):F1} " +
                $"workingSetTrimmed=false durationMs={result.DurationMilliseconds}");
        });
    }

    private DispatcherQueueTimer? _deferredFeatureMemoryReclaimTimer;
    private DispatcherBackupTimer? _dispatcherBackupTimer;
    private string _pendingFeatureMemoryReclaimReason = "feature-disabled";
    private long _featureMemoryReclaimGeneration;
    private long _featureReclaimEpoch;

    private DispatcherBackupTimer CreateSmartDispatcherBackupTimer()
    {
        var timer = new DispatcherBackupTimer(UiDispatcherQueue, ResolveNextBackupWakeDelay);
        _dispatcherBackupTimer = timer;
        return timer;
    }

    internal static TimeSpan? ComputeNextBackupWakeDelay(
        AutomaticBackupOptions localOptions,
        bool cloudConfigured,
        int cloudIntervalMinutes)
    {
        int minMinutes = int.MaxValue;
        if (localOptions.IsEnabled)
        {
            minMinutes = Math.Min(minMinutes, Math.Max(1, localOptions.IntervalMinutes));
        }

        if (cloudConfigured)
        {
            minMinutes = Math.Min(minMinutes, Math.Max(1, cloudIntervalMinutes));
        }

        return minMinutes == int.MaxValue
            ? null
            : TimeSpan.FromMinutes(Math.Clamp(minMinutes, 1, 15));
    }

    private TimeSpan? ResolveNextBackupWakeDelay()
    {
        Models.AppSettings settings = SettingsService.Settings;
        AutomaticBackupOptions localOptions = DataBackupSettingsPolicy.GetOptions(settings);
        CloudBackupOptions cloudOptions = CloudBackupSettingsPolicy.GetOptions(settings);
        return ComputeNextBackupWakeDelay(
            localOptions,
            cloudOptions.IsConfigured,
            cloudOptions.IntervalMinutes);
    }

    private bool HasAnyLiveCustomWidgetConfigured()
    {
        Models.WidgetLayoutSettingsSlice layout = SettingsService.Settings.WidgetLayout;
        if (layout.Widgets.Count == 0)
        {
            return false;
        }

        HashSet<string>? deleted = layout.DeletedWidgetIds.Count > 0
            ? layout.DeletedWidgetIds.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        for (int i = 0; i < layout.Widgets.Count; i++)
        {
            Models.WidgetConfig w = layout.Widgets[i];
            if (w.WidgetKind == Models.WidgetKind.Custom &&
                (deleted is null || !deleted.Contains(w.Id)))
            {
                return true;
            }
        }

        return false;
    }

    private void RunIdleCrashDumpCleanupInBackground()
    {
        DeskBoxDataPathService? pathService = DeskBoxDataPathService.Current;
        string? rootDir = pathService?.RootPath;
        string? dataDir = pathService?.DataDirectory;
        if (string.IsNullOrWhiteSpace(rootDir) && string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            (int deleted, long bytes) = Platform.StaleCrashDumpCleaner.TryPruneExpiredCrashDumpsOnce(rootDir, dataDir);
            if (deleted > 0)
            {
                Log($"[Maintenance] Pruned {deleted} expired crash dump(s), reclaimed {bytes / (1024 * 1024.0):F1} MB.");
            }
        });
    }

    internal void RequestDeferredFeatureMemoryReclaim(string reason)
    {
        if (IsShuttingDown || UiDispatcherQueue is null)
        {
            return;
        }

        if (!UiDispatcherQueue.HasThreadAccess)
        {
            UiDispatcherQueue.TryEnqueue(() => RequestDeferredFeatureMemoryReclaim(reason));
            return;
        }

        _featureMemoryReclaimGeneration++;
        _featureReclaimEpoch = MemoryReclaimer.CompletedReclaimEpoch;
        _pendingFeatureMemoryReclaimReason = string.IsNullOrWhiteSpace(reason)
            ? "feature-disabled"
            : reason;
        if (_deferredFeatureMemoryReclaimTimer is null)
        {
            _deferredFeatureMemoryReclaimTimer = UiDispatcherQueue.CreateTimer();
            _deferredFeatureMemoryReclaimTimer.IsRepeating = false;
            _deferredFeatureMemoryReclaimTimer.Tick += DeferredFeatureMemoryReclaimTimer_Tick;
        }

        _deferredFeatureMemoryReclaimTimer.Stop();
        _deferredFeatureMemoryReclaimTimer.Interval = TimeSpan.FromMilliseconds(2200);
        _deferredFeatureMemoryReclaimTimer.Start();
    }

    private void DeferredFeatureMemoryReclaimTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (IsShuttingDown) return;

        string reason = _pendingFeatureMemoryReclaimReason;
        long generation = _featureMemoryReclaimGeneration;
        // A different collection that completed after this release already
        // covered it. Don't queue another full GC just to expire a cooldown.
        if (_featureReclaimEpoch != MemoryReclaimer.CompletedReclaimEpoch) return;
        if (!CanStartMemoryMaintenance() || s_memoryMaintenance.IsRunning)
        {
            RetryFeatureReclaim(generation);
            return;
        }

        Localized.PruneDeadTargets();
        Helpers.WidgetTextShadow.CompactTrackedReferences();
        SafeFireAndForget(async () =>
        {
            MemoryReclaimResult result = await CollectWhenIdleAsync(
                $"feature-disable:{reason}", () => generation == _featureMemoryReclaimGeneration);
            if (result.Deferred)
            {
                RetryFeatureReclaim(generation);
                return;
            }

            Log(
                $"[Memory] Feature-disable reclaim reason={reason} status={result.Status} " +
                $"heapBeforeMB={result.HeapBeforeBytes / (1024.0 * 1024):F1} " +
                $"heapAfterMB={result.HeapAfterBytes / (1024.0 * 1024):F1} " +
                $"workingSetTrimmed=false durationMs={result.DurationMilliseconds}");
        });
    }

    private void RetryFeatureReclaim(long generation)
    {
        if (IsShuttingDown || generation != _featureMemoryReclaimGeneration ||
            _featureReclaimEpoch != MemoryReclaimer.CompletedReclaimEpoch ||
            _deferredFeatureMemoryReclaimTimer is not { } timer) return;
        timer.Interval = ResolveDeepReclaimCooldownRetryDelay(
            MemoryReclaimer.GetRemainingCooldown(), 1, 15, 30);
        timer.Start();
    }

    private void StopQuiescenceWorkingSetTrim()
    {
        s_memoryMaintenance.Invalidate();
        _hiddenTrimTransition.CancelPending();
        _featureMemoryReclaimGeneration++;
        ClipboardOcrService.IdleEngineReleased -= OnClipboardOcrIdleEngineReleased;
        Helpers.IconHelper.WarmBudgetExceeded -= OnWarmCacheBudgetExceeded;
        if (_deferredFeatureMemoryReclaimTimer is not null)
        {
            _deferredFeatureMemoryReclaimTimer.Stop();
            _deferredFeatureMemoryReclaimTimer.Tick -= DeferredFeatureMemoryReclaimTimer_Tick;
            _deferredFeatureMemoryReclaimTimer = null;
        }

        if (_postStartupMemorySettleTimer is not null)
        {
            _postStartupMemorySettleTimer.Stop();
            _postStartupMemorySettleTimer.Tick -= PostStartupMemorySettleTimer_Tick;
            _postStartupMemorySettleTimer = null;
        }

        if (_quiescenceWorkingSetTrimTimer is null)
        {
            return;
        }

        _quiescenceWorkingSetTrimTimer.Stop();
        _quiescenceWorkingSetTrimTimer.Tick -= QuiescenceWorkingSetTrimTimer_Tick;
        _quiescenceWorkingSetTrimTimer = null;
    }

    private void NoteQuiescenceWorkingSetTrimActivity()
    {
        _quiescenceWorkingSetTrimTracker.NoteActivity();
        if (IsShuttingDown || !IsQuiescenceWorkingSetTrimEnabled)
        {
            _quiescenceWorkingSetTrimTimer?.Stop();
            return;
        }

        ReconcileQuiescenceWorkingSetTrimSchedule();
    }

    private QuiescenceTrimActivitySnapshot CaptureQuiescenceTrimActivity()
    {
        // The last input may already be outside the short animation guard
        // when the timer wakes. It must still restart the configured delay.
        long lastInput = s_memoryMaintenance.LastInputTick;
        if (lastInput != _lastObservedInputTick)
        {
            _lastObservedInputTick = lastInput;
            _quiescenceWorkingSetTrimTracker.NoteActivity();
        }

        MemoryCleanupActivitySnapshot activity = CaptureMemoryCleanupActivity();
        bool hasUnoccludedVisibleWidgets =
            WidgetManager?.HasUnoccludedVisibleWidgets ?? activity.HasVisibleWidgets;
        return new QuiescenceTrimActivitySnapshot(
            HasVisibleWidgets: hasUnoccludedVisibleWidgets,
            IsWidgetInteractionActive: activity.IsWidgetInteractionActive,
            HasActiveVisualWork: IsMemoryMaintenanceBlocked(),
            IsTransientUiOpen:
                activity.IsSettingsOpen ||
                activity.IsOnboardingOpen ||
                activity.IsSearchPopupVisible ||
                activity.IsDesktopOrganizationOpen,
            IsDeskBoxForeground: activity.IsDeskBoxForeground,
            IsPointerOverDeskBox: activity.IsPointerOverDeskBox,
            HasAmbientVisualWork: WidgetManager?.HasAmbientVisualWork == true,
            HasNativeVisibleWidgets: activity.HasVisibleWidgets);
    }

    private void QuiescenceWorkingSetTrimTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_hiddenTrimTransition.IsWaitingForTray) return;

        if (!IsQuiescenceWorkingSetTrimEnabled ||
            WidgetManager is not { } manager ||
            ShouldSuppressWorkingSetTrimForWarmCapsules ||
            manager.CaptureMemoryCleanupVisibilitySnapshot().LoadedWindowCount == 0)
        {
            _quiescenceWorkingSetTrimTracker.NoteActivity();
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        ApplyIdleWorkingSetTrimDelay();
        QuiescenceTrimActivitySnapshot activity = CaptureQuiescenceTrimActivity();
        QuiescenceTrimDecision decision = _quiescenceWorkingSetTrimTracker.Observe(
            now,
            activity,
            static () => Environment.WorkingSet);
        if (decision.ShouldTrim)
        {
            SafeFireAndForget(() => RunQuiescenceWorkingSetTrimAsync(decision));
            return;
        }

        TimeSpan? nextDelay = _quiescenceWorkingSetTrimTracker.GetNextEvaluationDelay(
            now,
            activity);
        if (nextDelay is not null && _quiescenceWorkingSetTrimTimer is not null)
        {
            _quiescenceWorkingSetTrimTimer.Interval = nextDelay.Value;
            _quiescenceWorkingSetTrimTimer.Start();
        }
    }

    private async Task RunQuiescenceWorkingSetTrimAsync(QuiescenceTrimDecision decision)
    {
        long started = Stopwatch.GetTimestamp();
        long workingSetBefore = 0;
        long privateBefore = 0;

        bool StillDue()
        {
            if (!IsQuiescenceWorkingSetTrimEnabled || _hiddenTrimTransition.IsWaitingForTray ||
                _postStartupMemorySettleTimer?.IsRunning == true ||
                WidgetManager is not { } manager ||
                manager.CaptureMemoryCleanupVisibilitySnapshot().LoadedWindowCount == 0)
                return false;

            var activity = CaptureQuiescenceTrimActivity();
            var recheck = _quiescenceWorkingSetTrimTracker.Observe(DateTimeOffset.UtcNow,
                activity, static () => Environment.WorkingSet);
            if (!recheck.ShouldTrim || recheck.Tier != decision.Tier ||
                !Win32Helper.TryGetCurrentProcessMemoryBytes(out workingSetBefore, out privateBefore))
                return false;

            return MemoryCleanupPolicy.CanTrim(
                    CaptureMemoryCleanupActivity(), activity.HasActiveVisualWork,
                    IsQuiescenceWorkingSetTrimEnabled, PhysicalMemoryPressure.IsLow(),
                    workingSetBefore, privateBefore) &&
                !manager.HasProtectedMemoryInteraction;
        }

        long workingSetAfter = 0;
        bool trimmed = await s_memoryMaintenance.RunAsync(
            () => ConfirmIdleAsync(StillDue),
            current =>
            {
                if (!current() || !Win32Helper.TrimWorkingSet()) return false;
                workingSetAfter = CompleteWorkingSetTrim(true, $"quiescence:{decision.Tier}");
                return true;
            },
            busy: false, cancelled: false);

        if (trimmed)
        {
            _ = Win32Helper.TryGetCurrentProcessMemoryBytes(out _, out long privateAfter);
            Log(
                $"[Memory] Quiescence working-set trim completed trimmed=True " +
                $"tier={decision.Tier} quietSeconds={decision.QuietDuration.TotalSeconds:F1} " +
                $"durationMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} " +
                $"workingSetBeforeMB={workingSetBefore / (1024.0 * 1024):F1} " +
                $"workingSetAfterMB={workingSetAfter / (1024.0 * 1024):F1} " +
                $"privateBeforeMB={privateBefore / (1024.0 * 1024):F1} " +
                $"privateAfterMB={privateAfter / (1024.0 * 1024):F1}");
        }

        // A warm visible desktop can remain above 80 MiB indefinitely.
        // Never turn a protection veto into a 250 ms polling loop.
        TimeSpan? retry = trimmed ? null :
            workingSetBefore > 0 ? QuiescenceWorkingSetTrimTracker.BelowEpisodeFloorRetryInterval :
            QuiescenceWorkingSetTrimTracker.BlockedRetryInterval;
        ReconcileQuiescenceWorkingSetTrimSchedule(retry);
    }

    /// <summary>
    /// Record successful trims separately from view teardown. Only the
    /// quiescence timer can authorize a process-wide trim.
    /// </summary>
    private long CompleteWorkingSetTrim(bool trimmed, string reason)
    {
        _ = reason;
        long workingSetAfter = Environment.WorkingSet;
        if (trimmed)
        {
            // SetProcessWorkingSetSize(-1, -1) only pages cold physical frames
            // to standby and does not invalidate XAML Measure/Arrange or Visual
            // state; advancing MemoryCleanupEpoch here used to wake every
            // collapsed capsule into a full-size re-layout + 2-frame DComp
            // warmup right after the trim, faulting ~60 MB straight back in.
            // Track a dedicated WorkingSetTrimEpoch instead so idle capsules
            // stay asleep while the first post-trim expand knows its expanded
            // visual pages are cold and uses shell-first deferred hydration.
            Interlocked.Increment(ref s_workingSetTrimEpoch);
            _quiescenceWorkingSetTrimTracker.CommitTrim(DateTimeOffset.UtcNow);
        }

        return workingSetAfter;
    }
}
