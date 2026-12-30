namespace DeskBox.Services;

/// <summary>
/// RegisterPowerSettingNotification reports the current display state at
/// registration. Forward every signal to the topology gate, but a baseline
/// "on" has no earlier off state to recover from. Any real transition wins.
/// </summary>
internal sealed class DisplayRecoveryState
{
    internal static bool RequiresShellArtworkRefresh(string reason) =>
        reason.Contains("explorer-restart", StringComparison.OrdinalIgnoreCase) ||
        reason.Contains(Platform.ShellChangeNotificationService.AssociationsChangedReason, StringComparison.OrdinalIgnoreCase);

    private bool _expectInitial = true;

    internal void FinishRegistration() => _expectInitial = false;

    internal bool RequiresRecovery(string reason)
    {
        if (reason == "time-change") return true;
        bool baseline = _expectInitial && reason == "display-power-on";
        _expectInitial = false;
        return !baseline && reason != "display-power-off";
    }
}

[Flags]
internal enum RecoveryScope
{
    None = 0, Calendar = 1, Files = 2, Widgets = 4, All = Calendar | Files | Widgets,
    // Explicit opt-in. Wake, unlock and ordinary content refresh keep their warm artwork.
    ShellArtwork = 8
}

/// <summary>
/// Owned by the application dispatcher. Fold requests arriving during
/// debounce into one pass. Changes arriving during an awaited refresh
/// form the next pass, including an explicit diagnostics refresh.
/// </summary>
internal sealed class LifecycleRecovery(Func<RecoveryScope, Task> apply, TimeSpan debounce)
{
    private RecoveryScope _pending;
    private TaskCompletionSource? _drain;
    private TaskCompletionSource? _wake;

    internal Task Request(RecoveryScope scope, bool immediate = false)
    {
        _pending |= scope;
        if (_drain is { } active)
        {
            if (immediate) _wake?.TrySetResult();
            return active.Task;
        }

        var completion = _drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = DrainAsync(completion, immediate);
        return completion.Task;
    }

    private async Task DrainAsync(TaskCompletionSource completion, bool immediate)
    {
        try
        {
            if (!immediate)
            {
                _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.WhenAny(_wake.Task, Task.Delay(debounce));
                _wake = null;
            }
            while (_pending != RecoveryScope.None)
            {
                var requested = _pending;
                _pending = RecoveryScope.None;
                await apply(requested);
            }
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { _drain = null; _wake = null; }
    }
}
