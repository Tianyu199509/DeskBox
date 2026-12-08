using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Display;

namespace DeskBox;

public partial class App
{
    private readonly TransientDisplayModeHold _transientDisplayModeHold = new();

    /// <summary>
    /// Synchronizes the fullscreen and transient-display-mode topology gate
    /// reasons from one fullscreen probe. The transient reason is applied
    /// first so a fullscreen exit that leaves the game's low mode in place
    /// never opens the gate for a single restore pass in between.
    /// </summary>
    private void SyncFullscreenAndTransientDisplayModeGates(DisplayTopologyGate gate)
    {
        ShellFullscreenActivity activity = Win32Helper.GetFullscreenActivity();
        SyncTransientDisplayModeGate(gate, activity != ShellFullscreenActivity.None);
        gate.ObserveFullscreenActivity(activity);
    }

    private void SyncTransientDisplayModeGate(DisplayTopologyGate gate, bool isFullscreenActive)
    {
        bool hold;
        try
        {
            bool hasDowngrade = TransientDisplayModePolicy.HasTransientDowngrade(
                Win32Helper.GetDisplayModeSamples());
            hold = _transientDisplayModeHold.Observe(hasDowngrade, isFullscreenActive);
        }
        catch (Exception ex)
        {
            Log($"[DisplayTopology] Transient display mode probe failed: {ex.Message}");
            hold = false;
        }

        bool wasHolding = gate.ClosedReasons.Contains(DisplayTopologyGateReason.TransientDisplayMode);
        if (hold)
        {
            if (!wasHolding)
            {
                Log("[DisplayTopology] Transient display mode downgrade detected; holding topology restore");
            }

            gate.Close(DisplayTopologyGateReason.TransientDisplayMode);
        }
        else
        {
            if (wasHolding)
            {
                Log("[DisplayTopology] Transient display mode released; resuming topology restore");
            }

            gate.Open(DisplayTopologyGateReason.TransientDisplayMode);
        }
    }
}
