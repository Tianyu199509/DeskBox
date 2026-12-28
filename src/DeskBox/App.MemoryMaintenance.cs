using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox;

public partial class App
{
    private static readonly MemoryMaintenanceGate s_memoryMaintenance = new();
    private static readonly TimeSpan MemoryIdleRecheckTimeout = TimeSpan.FromSeconds(2);

    internal static void NoteMemorySensitiveInput() => s_memoryMaintenance.NoteInput();

    // UI thread only. Do not inspect XAML from a finalizer or pool thread.
    private bool IsMemoryMaintenanceBlocked() =>
        IsShuttingDown || s_memoryMaintenance.HasRecentInput ||
        _displayTopologyTransitionCoordinator?.IsApplyingLayout == true ||
        ImeCompositionGuard.IsComposingOrWithinGrace() ||
        ActiveDeskBoxDragRegistry.HasActiveDrag ||
        WidgetManager?.HasActiveVisualWork == true;

    private bool CanStartMemoryMaintenance() =>
        !IsMemoryMaintenanceBlocked() &&
        !MemoryCleanupPolicy.IsUserBusy(CaptureMemoryCleanupActivity(), hasActiveVisualWork: false) &&
        WidgetManager?.HasProtectedMemoryInteraction != true;

    internal bool CanMaintainHiddenWindow() =>
        !s_memoryMaintenance.IsRunning && CanStartMemoryMaintenance();

    // The dispatcher can be blocked by input between the timer callback
    // and the pool picking up a job. A timeout/closed dispatcher is busy.
    private static async Task<bool> ConfirmIdleAsync(Func<bool> recheck)
    {
        try
        {
            return await UiDispatch.RunAsync<bool>(() => Task.FromResult(!IsShuttingDown && recheck()))
                .WaitAsync(MemoryIdleRecheckTimeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private Task<MemoryReclaimResult> CollectWhenIdleAsync(string reason, Func<bool>? stillNeeded = null)
    {
        return s_memoryMaintenance.RunAsync(
            () => ConfirmIdleAsync(() => CanStartMemoryMaintenance() && (stillNeeded?.Invoke() ?? true)),
            current => MemoryReclaimer.TryCollect(reason, isCurrent: current),
            MemoryReclaimResult.DeferredResult(MemoryReclaimStatus.SkippedInProgress),
            MemoryReclaimResult.DeferredResult(MemoryReclaimStatus.SkippedActivity));
    }

    private bool IsStartupCollectionWorthwhile()
    {
        _ = Win32Helper.TryGetCurrentProcessMemoryBytes(out _, out long privateBytes);
        GCMemoryInfo lastGc = GC.GetGCMemoryInfo();
        return MemoryCleanupPolicy.ShouldCollectStartup(
            privateBytes,
            lastGc.TotalCommittedBytes,
            GC.GetTotalMemory(forceFullCollection: false),
            PhysicalMemoryPressure.IsLow(),
            lastLiveBytes: lastGc.HeapSizeBytes - lastGc.FragmentedBytes,
            fullCollections: GC.CollectionCount(GC.MaxGeneration));
    }
}
