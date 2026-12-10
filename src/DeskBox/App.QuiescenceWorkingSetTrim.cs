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
    private int _postStartupMemorySettleAttempts;
    private int _noThumbnailLedgerPrewarmClaimed;
    private int _quiescenceWorkingSetTrimRunning;

    private bool IsQuiescenceWorkingSetTrimEnabled =>
        SettingsService.Settings.Performance.IdleWorkingSetTrimEnabled;

    /// <summary>
    /// User-selected quiet time before an idle working-set trim (settings:
    /// 空闲时压缩内存占用). Shared by the quiescence tracker and the
    /// immediate-hidden grace.
    /// </summary>
    private TimeSpan GetIdleWorkingSetTrimDelay() =>
        TimeSpan.FromSeconds(
            PerformanceSettingsPolicy.NormalizeIdleWorkingSetTrimDelaySeconds(
                SettingsService.Settings.Performance.IdleWorkingSetTrimDelaySeconds));

    private void ApplyIdleWorkingSetTrimDelay() =>
        _quiescenceWorkingSetTrimTracker.ConfigureQuietDuration(GetIdleWorkingSetTrimDelay());

    // EmptyWorkingSet only moves cold physical pages to the OS standby list and
    // advances s_workingSetTrimEpoch (never s_memoryCleanupEpoch), so collapsed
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

    internal void ReconcileQuiescenceWorkingSetTrimSchedule()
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
        _quiescenceWorkingSetTrimTimer.Interval = nextDelay.Value;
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

        MemoryCleanupActivitySnapshot activity = CaptureMemoryCleanupActivity();
        bool isUserBusy = IsImmediateReclaimUserBusyNow(activity);
        if (isUserBusy)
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

        // Read on the UI thread: the setting and the activity snapshot below
        // are captured before leaving for the collection.
        bool workingSetTrimAllowed = IsWorkingSetTrimAllowed();
        _ = Task.Run(async () =>
        {
            if (IsShuttingDown)
            {
                return;
            }

            MemoryReclaimResult result = MemoryReclaimer.TryCollect(
                "post-startup-settle",
                bypassCooldown: true,
                updateCooldown: false);
            bool workingSetTrimmed = false;
            long workingSetAfter = Environment.WorkingSet;
            if (result.Executed &&
                !IsShuttingDown &&
                workingSetTrimAllowed &&
                await CanTrimWorkingSetNowAsync().ConfigureAwait(false))
            {
                workingSetTrimmed = Win32Helper.TrimWorkingSet();
                workingSetAfter = CompleteWorkingSetTrim(
                    workingSetTrimmed,
                    "post-startup-settle");
                RequestQuiescenceScheduleReconcile();
            }

            Log(
                $"[Memory] Post-startup GC settle status={result.Status} " +
                $"heapBeforeMB={result.HeapBeforeBytes / (1024.0 * 1024):F1} " +
                $"heapAfterMB={result.HeapAfterBytes / (1024.0 * 1024):F1} " +
                $"privateBeforeMB={result.PrivateBeforeBytes / (1024.0 * 1024):F1} " +
                $"privateAfterMB={result.PrivateAfterBytes / (1024.0 * 1024):F1} " +
                $"workingSetTrimmed={workingSetTrimmed} " +
                $"workingSetAfterMB={workingSetAfter / (1024.0 * 1024):F1} " +
                $"durationMs={result.DurationMilliseconds}");
            RunIdleCrashDumpCleanupInBackground();
        });
    }

    private DispatcherQueueTimer? _deferredFeatureMemoryReclaimTimer;
    private DispatcherBackupTimer? _dispatcherBackupTimer;
    private string _pendingFeatureMemoryReclaimReason = "feature-disabled";
    private int _deferredFeatureMemoryReclaimRunning;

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

        _pendingFeatureMemoryReclaimReason = string.IsNullOrWhiteSpace(reason)
            ? "feature-disabled"
            : reason;
        if (_deferredFeatureMemoryReclaimTimer is null)
        {
            _deferredFeatureMemoryReclaimTimer = UiDispatcherQueue.CreateTimer();
            _deferredFeatureMemoryReclaimTimer.IsRepeating = false;
            _deferredFeatureMemoryReclaimTimer.Interval = TimeSpan.FromMilliseconds(2200);
            _deferredFeatureMemoryReclaimTimer.Tick += DeferredFeatureMemoryReclaimTimer_Tick;
        }

        _deferredFeatureMemoryReclaimTimer.Stop();
        _deferredFeatureMemoryReclaimTimer.Start();
    }

    private void DeferredFeatureMemoryReclaimTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (IsShuttingDown ||
            Interlocked.CompareExchange(ref _deferredFeatureMemoryReclaimRunning, 1, 0) != 0)
        {
            return;
        }

        string reason = _pendingFeatureMemoryReclaimReason;
        Localized.PruneDeadTargets();
        Helpers.WidgetTextShadow.CompactTrackedReferences();

        // The disabled feature is commonly applied while the desktop is busy:
        // a music view model constructed with lyrics off (startup restore,
        // capsule rehydration) reaches this tick 2.2 s later, which can land in
        // the middle of a drag or a show animation. The blocking compacting
        // collection would freeze both, so an in-flight interaction or
        // animation skips the reclaim; the hidden deep-cleanup path collects
        // later.
        MemoryCleanupActivitySnapshot activity = CaptureMemoryCleanupActivity();
        bool hasActiveVisualWork = WidgetManager?.HasActiveVisualWork == true;
        if (MemoryCleanupPolicy.IsImmediateReclaimBlocked(activity, hasActiveVisualWork))
        {
            Volatile.Write(ref _deferredFeatureMemoryReclaimRunning, 0);
            Log(
                "[Memory] Feature-disable reclaim skipped reason=interaction-or-animation " +
                $"activeVisualWork={hasActiveVisualWork} trigger={reason}");
            return;
        }

        bool workingSetTrimAllowed =
            !MemoryCleanupPolicy.IsImmediateReclaimUserBusy(activity, hasActiveVisualWork) &&
            IsWorkingSetTrimAllowed();
        _ = Task.Run(async () =>
        {
            try
            {
                if (IsShuttingDown)
                {
                    return;
                }

                MemoryReclaimResult result = MemoryReclaimer.TryCollect(
                    $"feature-disable:{reason}",
                    bypassCooldown: true,
                    updateCooldown: false);
                bool workingSetTrimmed = false;
                long workingSetAfter = Environment.WorkingSet;
                if (result.Executed &&
                    !IsShuttingDown &&
                    workingSetTrimAllowed &&
                    await CanTrimWorkingSetNowAsync().ConfigureAwait(false))
                {
                    workingSetTrimmed = Win32Helper.TrimWorkingSet();
                    workingSetAfter = CompleteWorkingSetTrim(
                        workingSetTrimmed,
                        $"feature-disable:{reason}");
                    RequestQuiescenceScheduleReconcile();
                }

                Log(
                    $"[Memory] Feature-disable reclaim reason={reason} status={result.Status} " +
                    $"heapBeforeMB={result.HeapBeforeBytes / (1024.0 * 1024):F1} " +
                    $"heapAfterMB={result.HeapAfterBytes / (1024.0 * 1024):F1} " +
                    $"workingSetTrimmed={workingSetTrimmed} " +
                    $"workingSetAfterMB={workingSetAfter / (1024.0 * 1024):F1}");
            }
            finally
            {
                Volatile.Write(ref _deferredFeatureMemoryReclaimRunning, 0);
            }
        });
    }

    // Upper bound on the UI-thread re-read in front of an immediate trim. The
    // UI thread services the probe at normal priority; a queue that stays busy
    // longer than this is itself a reason not to trim under the user.
    private static readonly TimeSpan WorkingSetTrimRecheckTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether the immediate reclaim paths may trim the working set at all:
    /// the idle-trim master switch, read on the UI thread before the reclaim
    /// leaves for the thread pool.
    /// </summary>
    private bool IsWorkingSetTrimAllowed() =>
        IsQuiescenceWorkingSetTrimEnabled && !ShouldSuppressWorkingSetTrimForWarmCapsules;

    /// <summary>
    /// User-busy snapshot for the immediate reclaim paths. Must run on the UI
    /// thread: both inputs are live UI-thread state.
    /// </summary>
    private bool IsImmediateReclaimUserBusyNow(MemoryCleanupActivitySnapshot? activity = null) =>
        MemoryCleanupPolicy.IsImmediateReclaimUserBusy(
            activity ?? CaptureMemoryCleanupActivity(),
            WidgetManager?.HasActiveVisualWork == true);

    /// <summary>
    /// Fail-closed re-check for a working-set trim that was approved before a
    /// blocking collection: the collection can take long enough for the user
    /// to come back. The gates are re-read on the UI thread; no answer within
    /// <see cref="WorkingSetTrimRecheckTimeout"/>, a shut-down dispatcher, or
    /// any dispatch failure means "do not trim".
    /// </summary>
    private async Task<bool> CanTrimWorkingSetNowAsync()
    {
        try
        {
            bool userBusy = await Platform.UiDispatch
                .RunAsync<bool>(() => Task.FromResult(IsImmediateReclaimUserBusyNow()))
                .WaitAsync(WorkingSetTrimRecheckTimeout)
                .ConfigureAwait(false);
            return !userBusy;
        }
        catch (Exception)
        {
            // Fail closed: timeout, shutdown cancel, or a failed probe all
            // mean the activity gates are unknown, and unknown is busy.
            return false;
        }
    }

    private void StopQuiescenceWorkingSetTrim()
    {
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
        MemoryCleanupActivitySnapshot activity = CaptureMemoryCleanupActivity();
        bool hasUnoccludedVisibleWidgets =
            WidgetManager?.HasUnoccludedVisibleWidgets ?? activity.HasVisibleWidgets;
        return new QuiescenceTrimActivitySnapshot(
            HasVisibleWidgets: hasUnoccludedVisibleWidgets,
            IsWidgetInteractionActive: activity.IsWidgetInteractionActive,
            HasActiveVisualWork: WidgetManager?.HasActiveVisualWork == true,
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
        if (Volatile.Read(ref _quiescenceWorkingSetTrimRunning) != 0)
        {
            return;
        }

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
        if (Interlocked.Exchange(ref _quiescenceWorkingSetTrimRunning, 1) != 0)
        {
            return;
        }

        try
        {
            if (ShouldSuppressWorkingSetTrimForWarmCapsules)
            {
                return;
            }

            QuiescenceTrimDecision recheck = _quiescenceWorkingSetTrimTracker.Observe(
                DateTimeOffset.UtcNow,
                CaptureQuiescenceTrimActivity(),
                static () => Environment.WorkingSet);
            if (!recheck.ShouldTrim)
            {
                Log(
                    $"[Memory] Quiescence working-set trim skipped " +
                    $"reason={recheck.Reason} tier={decision.Tier}");
                return;
            }

            long workingSetBefore = Environment.WorkingSet;
            long started = Stopwatch.GetTimestamp();
            bool trimmed = await Task.Run(Win32Helper.TrimWorkingSet);
            long workingSetAfter = CompleteWorkingSetTrim(
                trimmed,
                $"quiescence:{decision.Tier}");
            Log(
                $"[Memory] Quiescence working-set trim completed trimmed={trimmed} " +
                $"tier={decision.Tier} quietSeconds={decision.QuietDuration.TotalSeconds:F1} " +
                $"durationMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} " +
                $"workingSetBeforeMB={workingSetBefore / (1024.0 * 1024):F1} " +
                $"workingSetAfterMB={workingSetAfter / (1024.0 * 1024):F1}");
        }
        finally
        {
            Volatile.Write(ref _quiescenceWorkingSetTrimRunning, 0);
            ReconcileQuiescenceWorkingSetTrimSchedule();
        }
    }

    /// <summary>
    /// Shared bookkeeping for every working-set trim path. Tells the
    /// quiescence tracker a trim happened so its cooldown and settle gates
    /// account for trims it did not initiate.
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
