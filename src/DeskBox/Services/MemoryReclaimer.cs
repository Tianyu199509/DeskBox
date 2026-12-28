using System.Diagnostics;

namespace DeskBox.Services;

internal enum MemoryReclaimStatus
{
    Completed,
    SkippedCooldown,
    SkippedActivity,
    SkippedInProgress,
    Failed
}

/// <summary>
/// Runs an intentionally infrequent full managed collection for disconnected
/// WinUI/WinRT object graphs. The application normally uses cache eviction only;
/// this boundary exists because native allocations are not visible to the GC's
/// managed-allocation trigger.
/// </summary>
internal readonly record struct MemoryReclaimResult(
    MemoryReclaimStatus Status,
    int CollectionsBefore,
    int CollectionsAfter,
    long HeapBeforeBytes,
    long HeapAfterBytes,
    long PrivateBeforeBytes,
    long PrivateAfterBytes,
    long DurationMilliseconds,
    string Detail)
{
    internal bool Executed => Status == MemoryReclaimStatus.Completed;

    internal bool Deferred => Status is MemoryReclaimStatus.SkippedInProgress
        or MemoryReclaimStatus.SkippedActivity or MemoryReclaimStatus.SkippedCooldown;

    internal static MemoryReclaimResult DeferredResult(MemoryReclaimStatus status) =>
        new(status, 0, 0, 0, 0, 0, 0, 0, status.ToString());

    internal long ReleasedHeapBytes => Math.Max(
        0,
        HeapBeforeBytes - HeapAfterBytes);

    // Native allocations (WinRT/composition wrappers) are invisible to
    // HeapSizeBytes; the private-bytes delta is what makes a reclaim's real
    // effect on the native heap observable.
    internal long ReleasedPrivateBytes => Math.Max(
        0,
        PrivateBeforeBytes - PrivateAfterBytes);
}

internal static class MemoryReclaimer
{
    internal const int MinimumCooldownSeconds = 120;

    private static long s_lastCompletedTimestamp;
    private static int s_collectionRunning;
    private static long s_completedReclaimEpoch;

    internal static long CompletedReclaimEpoch =>
        Interlocked.Read(ref s_completedReclaimEpoch);

    internal static event Action? ReclaimCompleted;

    internal static TimeSpan GetRemainingCooldown()
    {
        long lastCompletedTimestamp = Volatile.Read(ref s_lastCompletedTimestamp);
        if (lastCompletedTimestamp == 0)
        {
            return TimeSpan.Zero;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(lastCompletedTimestamp);
        TimeSpan cooldown = TimeSpan.FromSeconds(MinimumCooldownSeconds);
        return elapsed < cooldown ? cooldown - elapsed : TimeSpan.Zero;
    }

    internal static void NotifyReclaimCompletedForTesting()
    {
        Interlocked.Increment(ref s_completedReclaimEpoch);
        RaiseReclaimCompleted();
    }

    internal static MemoryReclaimResult TryCollect(
        string reason,
        bool bypassCooldown = false,
        bool updateCooldown = true,
        Func<bool>? isCurrent = null)
    {
        reason = string.IsNullOrWhiteSpace(reason)
            ? "unspecified"
            : reason.Trim();
        long startedTimestamp = Stopwatch.GetTimestamp();

        if (Interlocked.Exchange(ref s_collectionRunning, 1) != 0)
        {
            return CreateSkippedResult(
                MemoryReclaimStatus.SkippedInProgress,
                startedTimestamp,
                "collection-in-progress");
        }

        try
        {
            long lastCompletedTimestamp = Volatile.Read(
                ref s_lastCompletedTimestamp);
            if (!bypassCooldown &&
                lastCompletedTimestamp != 0 &&
                Stopwatch.GetElapsedTime(lastCompletedTimestamp) <
                    TimeSpan.FromSeconds(MinimumCooldownSeconds))
            {
                return CreateSkippedResult(
                    MemoryReclaimStatus.SkippedCooldown,
                    startedTimestamp,
                    $"cooldown:{MinimumCooldownSeconds}s");
            }

            int collectionsBefore = GC.CollectionCount(GC.MaxGeneration);
            long heapBeforeBytes = GetHeapSizeBytes();
            long privateBeforeBytes = GetPrivateBytes();

            if (isCurrent?.Invoke() == false)
                return MemoryReclaimResult.DeferredResult(MemoryReclaimStatus.SkippedActivity);

            // The first pass makes unreachable wrapper graphs eligible for
            // finalization. Waiting here is deliberate: releasing the native
            // WinRT references is the reason this operation exists.
            GC.Collect(
                GC.MaxGeneration,
                GCCollectionMode.Forced,
                blocking: true,
                compacting: false);
            GC.WaitForPendingFinalizers();

            // An input event can arrive while the finalizers run. The first
            // pass already performed a collection, so account for its cooldown
            // even when the second blocking pass is no longer appropriate.
            bool compact = isCurrent?.Invoke() != false;
            if (compact)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                    System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(
                    GC.MaxGeneration,
                    GCCollectionMode.Aggressive,
                    blocking: true,
                    compacting: true);
                GC.WaitForPendingFinalizers();

                // WinUI peers release their native resources onto the NT
                // heaps. Offer the freed segments back only while still idle.
                if (isCurrent?.Invoke() != false)
                    _ = Platform.Win32Helper.OptimizeProcessHeaps();
            }

            if (updateCooldown)
            {
                Volatile.Write(
                    ref s_lastCompletedTimestamp,
                    Stopwatch.GetTimestamp());
            }
            int collectionsAfter = GC.CollectionCount(GC.MaxGeneration);
            long heapAfterBytes = GetHeapSizeBytes();
            long privateAfterBytes = GetPrivateBytes();
            Interlocked.Increment(ref s_completedReclaimEpoch);
            RaiseReclaimCompleted();
            return new MemoryReclaimResult(
                MemoryReclaimStatus.Completed,
                collectionsBefore,
                collectionsAfter,
                heapBeforeBytes,
                heapAfterBytes,
                privateBeforeBytes,
                privateAfterBytes,
                GetElapsedMilliseconds(startedTimestamp),
                compact ? reason : $"{reason}:resumed-before-compaction");
        }
        catch (Exception ex)
        {
            return new MemoryReclaimResult(
                MemoryReclaimStatus.Failed,
                0,
                0,
                0,
                0,
                0,
                0,
                GetElapsedMilliseconds(startedTimestamp),
                $"{reason}:{ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref s_collectionRunning, 0);
        }
    }

    private static void RaiseReclaimCompleted()
    {
        Action? handlers = ReclaimCompleted;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((Action)subscriber)();
            }
            catch (Exception ex)
            {
                App.LogVerbose($"[Memory] ReclaimCompleted listener failed: {ex.Message}");
            }
        }
    }

    private static MemoryReclaimResult CreateSkippedResult(
        MemoryReclaimStatus status,
        long startedTimestamp,
        string detail)
    {
        long heapSizeBytes = GetHeapSizeBytes();
        int collections = GC.CollectionCount(GC.MaxGeneration);
        return new MemoryReclaimResult(
            status,
            collections,
            collections,
            heapSizeBytes,
            heapSizeBytes,
            0,
            0,
            GetElapsedMilliseconds(startedTimestamp),
            detail);
    }

    private static long GetHeapSizeBytes()
    {
        try
        {
            return GC.GetGCMemoryInfo().HeapSizeBytes;
        }
        catch
        {
            return 0;
        }
    }

    private static long GetPrivateBytes() =>
        Platform.Win32Helper.TryGetCurrentProcessMemoryBytes(out _, out long bytes) ? bytes : 0;

    private static long GetElapsedMilliseconds(long startedTimestamp) =>
        (long)Math.Max(
            0,
            Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);
}
