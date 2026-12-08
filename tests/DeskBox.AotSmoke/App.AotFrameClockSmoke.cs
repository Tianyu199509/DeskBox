#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
using DeskBox.Services;

namespace DeskBox;

public partial class App
{
    private static async Task CheckFrameFaultIsolationAsync(AotManagedUiSmokeResult result)
    {
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        int faults = 0;
        int healthyFramesAfterFault = 0;
        using var healthy = WidgetCompactAnimationCoordinator.Register(() =>
        {
            if (faults > 0 && ++healthyFramesAfterFault >= 3) continued.TrySetResult();
        });
        using var faulty = WidgetCompactAnimationCoordinator.Register(() =>
        {
            attempts++;
            // A successful third tick must reset the failure budget.
            if (attempts != 3) throw new InvalidOperationException("Frame smoke fault");
        }, onFault: () => faults++);
        await continued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RequireAotManagedUi(result, attempts == 6 && faults == 1 && healthyFramesAfterFault >= 3,
            "FrameFaultIsolated", $"attempts={attempts}, faults={faults}, healthyFramesAfterFault={healthyFramesAfterFault}");
    }
}
#endif
