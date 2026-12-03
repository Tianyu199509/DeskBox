namespace DeskBox.Contracts;

using DeskBox.Models;

/// <summary>
/// Snapshot of the global activation hotkey's registration state so a
/// settings host without the live service (the settings UI running in its
/// own process) renders the same card. Null means the host has no hotkey
/// service at all.
/// </summary>
public sealed record GlobalHotkeyRuntimeState(
    bool IsRegistered,
    string? LastError,
    string CurrentGestureText,
    GlobalHotkeyActivation CurrentActivation,
    bool IsUIAccessActive = false);

/// <summary>
/// Outcome of the desktop double-click activation toggle. Applied=false
/// means the host refused the switch; ErrorCode carries the hook failure.
/// </summary>
public readonly record struct DesktopDoubleClickToggleResult(bool Applied, int ErrorCode);

/// <summary>
/// Settings-side surface for the global hotkey and the desktop double-click
/// activation service, which live in the main process once the settings UI
/// runs in its own process. Pure helpers (gesture normalization, formatting,
/// preset gestures) stay static on GlobalHotkeyService and are not mirrored.
/// </summary>
public interface ISettingsHotkeyActions
{
    /// <summary>Forwarded from the live service's RegistrationChanged.</summary>
    event Action? RegistrationChanged;

    /// <summary>Current registration snapshot, or null when no service exists.</summary>
    GlobalHotkeyRuntimeState? GetRuntimeState();

    bool TryApplyActivation(GlobalHotkeyActivation activation, out string? applyError);

    Task<(bool Applied, string? Error)> TryApplyActivationAsync(GlobalHotkeyActivation activation)
    {
        bool applied = TryApplyActivation(activation, out string? applyError);
        return Task.FromResult((applied, applyError));
    }

    bool ResetToDefault(out string? error);

    /// <summary>Re-runs registration against the persisted settings.</summary>
    void RefreshRegistration();

    /// <summary>Enables or disables the global hotkey host-side.</summary>
    void SetEnabled(bool enabled);

    // IsGestureOwnedBySearchHotkey / IsGestureOwnedByMainHotkey removed
    // (deep review R13-3, R14 hot-path pass): both predicates derive purely
    // from settings-mirror fields (the search hotkey gesture and the main
    // activation normalization), so the settings host computes them locally
    // — the per-keystroke synchronous round trips this interface used to
    // carry were the R10/R11 modal-loop wedge family.

    // ── Search hotkey (batch R9) ────────────────────────────────────
    // SearchSettingsCoordinator consumes ISearchHotkeyController, whose
    // live registration state lives only in the MAIN process. Without these
    // members the settings host's search section rendered the hotkey card
    // permanently unavailable — the toggle/capture/reset controls could
    // never reach the service at all.

    /// <summary>
    /// Live registration state of the search hotkey service. Async since
    /// deep review R13-3: the host's controller caches the answer off the
    /// registration-changed push instead of blocking callers.
    /// </summary>
    Task<bool> IsSearchHotkeyRegisteredAsync();

    /// <summary>Enables or disables the search hotkey registration.</summary>
    void SetSearchHotkeyEnabled(bool enabled);

    /// <summary>Applies a captured gesture through the live service.</summary>
    bool TryApplySearchHotkeyGesture(GlobalHotkeyGesture gesture, out string? error);

    /// <summary>Applies a captured activation (chord, double-tap, or reserved key) through the live search hotkey service.</summary>
    bool TryApplySearchHotkeyActivation(GlobalHotkeyActivation activation, out string? error) =>
        TryApplySearchHotkeyGesture(activation.Gesture, out error);

    /// <summary>Re-runs the search hotkey registration against persisted settings.</summary>
    void RefreshSearchHotkeyRegistration();

    // ── Clipboard quick-paste hotkey ────────────────────────────────

    Task<bool> IsClipboardHotkeyRegisteredAsync() => Task.FromResult(false);

    void SetClipboardHotkeyEnabled(bool enabled) { }

    bool TryApplyClipboardHotkeyActivation(GlobalHotkeyActivation activation, out string? error)
    {
        error = null;
        return false;
    }

    Task<(bool Applied, string? Error)> TryApplyClipboardHotkeyActivationAsync(GlobalHotkeyActivation activation)
    {
        bool applied = TryApplyClipboardHotkeyActivation(activation, out string? error);
        return Task.FromResult((applied, error));
    }

    void RefreshClipboardHotkeyRegistration() { }

    /// <summary>
    /// Applies the desktop double-click toggle through the live service,
    /// falling back to persisting the preference when no service exists.
    /// </summary>
    DesktopDoubleClickToggleResult TrySetDesktopDoubleClickEnabled(bool enabled);

    /// <summary>
    /// Suspends both live hotkey registrations while the recorder dialog
    /// captures keys, so neither hotkey fires nor its reserved hook eats the
    /// recorded chord.
    /// </summary>
    void SuspendHotkeysForRecording();

    /// <summary>Counterpart of <see cref="SuspendHotkeysForRecording"/>.</summary>
    void ResumeHotkeysAfterRecording();
}
