using Microsoft.UI.Dispatching;
using DeskBox.Models;

using DeskBox.Contracts;

namespace DeskBox.Services;

/// <summary>
/// Owns opt-in memory diagnostics and the UI-thread responsiveness watchdog.
/// Extracted from App.xaml.cs to reduce God Class complexity.
/// </summary>
public sealed class AppDiagnosticsService : IDisposable
{
    private DispatcherQueueTimer? _memoryDiagnosticTimer;
    private System.Threading.Timer? _uiWatchdogTimer;
    private readonly UiHeartbeat _heartbeat = new();
    private readonly DispatcherQueueHandler _receiveHeartbeat;
    private uint _uiThreadId;
    private int _lifecycleEventCount;
    private DateTimeOffset? _lastLifecycleEventAt;
    private string _lastLifecycleReason = string.Empty;
    private readonly DispatcherQueue _dispatcherQueue;
    private volatile bool _isDisposed;

    public AppDiagnosticsService(DispatcherQueue dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue;
        _receiveHeartbeat = ReceiveHeartbeat;
    }

    /// <summary>
    /// Starts all diagnostic loops. Called once during app startup.
    /// </summary>
    public void StartAll()
    {
        if (_isDisposed || _uiWatchdogTimer is not null)
        {
            return;
        }

        ScheduleMemoryDiagnostics();
        StartUiThreadWatchdog();
    }

    public int LifecycleEventCount => Volatile.Read(ref _lifecycleEventCount);
    public DateTimeOffset? LastLifecycleEventAt => _lastLifecycleEventAt;
    public string LastLifecycleReason => _lastLifecycleReason;

    public AppRuntimeHealthSnapshot GetRuntimeHealthSnapshot(
        EverythingSearchService? everythingSearch,
        IEnumerable<FolderWatcherHealthSnapshot>? folderWatchers = null)
    {
        var folderHealth = folderWatchers?.ToList() ?? [];
        EverythingConnectionSnapshot? everything = everythingSearch?.CurrentSnapshot;
        return new AppRuntimeHealthSnapshot(
            LifecycleEventCount,
            LastLifecycleEventAt,
            LastLifecycleReason,
            SearchWatcherCount: 0,
            SearchWatcherRecoveryCount: 0,
            LastSearchWatcherRecoveryTime: null,
            IndexedEntryCount: 0,
            IsSearchScanning: everything?.State == EverythingConnectionState.Checking,
            LastSearchScanTime: null,
            FailedSearchWatcherCount: 0,
            OfflineSearchRootCount: 0,
            PartialSearchRootCount: 0,
            SearchScanCapacityLimited: false,
            IsUsnIndexAvailable: false,
            IsUsnIndexScanning: false,
            IsUsnIndexIncrementalSyncing: false,
            OfflineFolderCount: folderHealth.Count(item => item.Status == FolderWatcherHealth.Unavailable),
            DegradedFolderCount: folderHealth.Count(item => item.Status == FolderWatcherHealth.Degraded),
            AccessDeniedFolderCount: folderHealth.Count(item => item.Status == FolderWatcherHealth.AccessDenied),
            EverythingState: everything?.State,
            EverythingVersion: everything?.Version,
            IsUIAccessActive: UIAccessRelayService.IsRelayActive);
    }

    /// <summary>
    /// Records a lifecycle recovery signal alongside the regular watchdog
    /// diagnostics so field logs show whether external-state recovery ran.
    /// </summary>
    public void RecordLifecycleEvent(string reason)
    {
        int count = Interlocked.Increment(ref _lifecycleEventCount);
        _lastLifecycleEventAt = DateTimeOffset.Now;
        _lastLifecycleReason = reason;
        App.Log($"[Diagnostics] Lifecycle recovery #{count} reason={reason}");
    }

    /// <summary>
    /// When perf logging is enabled, samples memory and cache statistics
    /// every 30 seconds so long-running memory trends can be observed.
    /// </summary>
    private void ScheduleMemoryDiagnostics()
    {
        if (!PerformanceLogger.IsEnabled)
        {
            return;
        }

        _memoryDiagnosticTimer = _dispatcherQueue.CreateTimer();
        _memoryDiagnosticTimer.Interval = TimeSpan.FromSeconds(30);
        _memoryDiagnosticTimer.IsRepeating = true;
        _memoryDiagnosticTimer.Tick += MemoryDiagnosticTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerCreated();
        _memoryDiagnosticTimer.Start();
        App.Log("[Perf] Memory diagnostics timer started (30s interval)");
    }

    private static void MemoryDiagnosticTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        PerformanceLogger.SampleMemory();
    }

    // The timer must keep running when the WinUI dispatcher is blocked. At
    // most one callback can be outstanding, even during a prolonged hang.
    private void StartUiThreadWatchdog()
    {
        _uiThreadId = Platform.Win32Helper.GetCurrentThreadId();
        _uiWatchdogTimer = new System.Threading.Timer(
            CheckHeartbeat, null, UiHeartbeat.IntervalMs, UiHeartbeat.IntervalMs);
    }

    private void CheckHeartbeat(object? state)
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            var sample = _heartbeat.Tick(Environment.TickCount64);
            if (sample.Post)
            {
                bool posted = false;
                try
                {
                    posted = _dispatcherQueue.TryEnqueue(_receiveHeartbeat);
                }
                finally
                {
                    if (!posted)
                    {
                        _heartbeat.Acknowledge(Environment.TickCount64);
                    }
                }
                return;
            }

            if (!sample.Report || _isDisposed)
            {
                return;
            }

            int handles = 0;
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                handles = process.HandleCount;
            }
            catch { }

            var recent = Platform.InteractionBreadcrumbRecorder.Snapshot().TakeLast(8).ToArray();
            App.Log($"[Watchdog] UI thread unresponsive (miss #{sample.Misses}), " +
                $"uiTid={_uiThreadId} heartbeatDelayMs={sample.DelayMs} handles={handles}, " +
                $"gen0={GC.CollectionCount(0)}, gen1={GC.CollectionCount(1)}, gen2={GC.CollectionCount(2)}, " +
                $"lastBreadcrumb={recent.LastOrDefault() ?? "none"} prior={string.Join(" | ", recent.SkipLast(1))}");
        }
        catch (Exception ex)
        {
            App.Log($"[Watchdog] Error: {ex.Message}");
        }
    }

    private void ReceiveHeartbeat()
    {
        if (_heartbeat.Acknowledge(Environment.TickCount64) is long delay && !_isDisposed)
        {
            App.Log($"[Watchdog] UI thread recovered uiTid={_uiThreadId} heartbeatDelayMs={delay}");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        if (_memoryDiagnosticTimer is not null)
        {
            _memoryDiagnosticTimer.Stop();
            _memoryDiagnosticTimer.Tick -= MemoryDiagnosticTimer_Tick;
            _memoryDiagnosticTimer = null;
            PerformanceLogger.RecordTransientUiTimerReleased();
        }
        _uiWatchdogTimer?.Dispose();
        _uiWatchdogTimer = null;
    }
}

public sealed record AppRuntimeHealthSnapshot(
    int LifecycleEventCount,
    DateTimeOffset? LastLifecycleEventAt,
    string LastLifecycleReason,
    int SearchWatcherCount,
    int SearchWatcherRecoveryCount,
    DateTime? LastSearchWatcherRecoveryTime,
    int IndexedEntryCount,
    bool IsSearchScanning,
    DateTime? LastSearchScanTime,
    int FailedSearchWatcherCount = 0,
    int OfflineSearchRootCount = 0,
    int PartialSearchRootCount = 0,
    bool SearchScanCapacityLimited = false,
    bool IsUsnIndexAvailable = false,
    bool IsUsnIndexScanning = false,
    bool IsUsnIndexIncrementalSyncing = false,
    int OfflineFolderCount = 0,
    int DegradedFolderCount = 0,
    int AccessDeniedFolderCount = 0,
    EverythingConnectionState? EverythingState = null,
    string? EverythingVersion = null,
    bool IsUIAccessActive = false);
