using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class DirectStartupService
{
    private readonly Func<StartupMode?>? _modeProvider;
    private readonly Action<StartupMode>? _modeWriter;
    private StartupMode? _selectedMode;
    private readonly Func<StartupPreference>? _preferenceProvider;
    private readonly Action<StartupPreference>? _preferenceWriter;
    private StartupPreference? _selectedPreference;
    private bool _usedFallback;

    private StartupPreference Preference =>
        _selectedPreference ?? _preferenceProvider?.Invoke() ?? StartupPreference.Automatic;

    // Changing a preference must never turn startup on for a signed-out,
    // unregistered or Windows-disabled user. Persist only after verification.
    internal StartupOperationResult ChangePreference(StartupPreference choice)
    {
        if (_readOnly || !Enum.IsDefined(choice)) return new(StartupRegistrationState.BlockedOrFailed);
        StartupMode? effective = null;
        bool accepted = false;
        var result = ExecuteSerialized(() =>
        {
            string? path = GetExecutablePath();
            if (path is null) return new StartupOperationResult(StartupRegistrationState.BlockedOrFailed);
            Inspection view = Inspect(path);
            StartupOperationResult status = view.Status();
            if (view.HasConflict || view.ReadFailed)
                return new StartupOperationResult(view.HasConflict
                    ? StartupRegistrationState.PathMismatch : StartupRegistrationState.BlockedOrFailed);

            if (status.IsEnabled)
            {
                status = EnableCore(out effective, inspected: view, requested: choice);
                if (!status.IsEnabled) return status;
            }
            else if (status.State != StartupRegistrationState.NotRegistered)
            {
                return status;
            }
            _selectedPreference = choice;
            accepted = true;
            return status with { Preference = choice };
        });
        if (accepted)
        {
            _preferenceWriter?.Invoke(choice);
            if (effective is { } mode) PersistModeOutsideLock(mode);
        }
        return result;
    }

    public StartupMode Mode =>
        ExecuteSerialized(() =>
        {
            string? executablePath = GetExecutablePath();
            return GetStatusCore().EffectiveMode ?? ResolveMode(executablePath);
        });

    private StartupMode ResolveMode(string? executablePath)
    {
        StartupMode? selected = _modeProvider?.Invoke() ?? _selectedMode;
        if (selected is StartupMode.Standard or StartupMode.ScheduledTask)
            return selected.Value;

        return executablePath is not null &&
               (IsCommandOwnedBy(_runEntryStore.Read(), executablePath) ||
                IsLegacyShortcutOwnedBy(_legacyShortcutPath, executablePath) ||
                IsLegacyShortcutOwnedBy(_legacyCommonShortcutPath, executablePath))
            ? StartupMode.Standard
            : StartupMode.ScheduledTask;
    }

    private void PersistModeOutsideLock(StartupMode mode)
    {
        if (_modeProvider?.Invoke() != mode)
            _modeWriter?.Invoke(mode);
    }

    private StartupOperationResult EnableStandardAndRemoveAlternatives(Inspection expected, string? confirmedPath = null)
    {
        string executablePath = expected.Executable;
        Inspection current = Inspect(executablePath);
        if (current.ReadFailed)
            return new(StartupRegistrationState.BlockedOrFailed, _taskBackend.LastError);
        if ((current.HasConflict || confirmedPath is not null) && !current.MaySwitch(confirmedPath))
            return new(StartupRegistrationState.PathMismatch, "Another installation owns the startup registration.");
        if (current.Run != expected.Run || !current.SameTasks(expected) ||
            current.RunBlocked || current.ShortcutBlocked)
            return new(StartupRegistrationState.BlockedOrFailed, "Startup changed before fallback.");
        string? previousRun = current.Run;
        DirectStartupTaskRegistration? previousTask = current.Task;
        bool runApproved = _runEntryApprovedProvider();
        if (!runApproved && current.Task?.Enabled == true)
            return new(StartupRegistrationState.BlockedOrFailed, "Windows has disabled the standard startup entry.");
        bool ownsPreviousRun = IsCommandOwnedBy(previousRun, executablePath);
        // Only short-circuit when our Run entry is ALREADY present for Windows
        // Startup Apps to show (and clean any bypassing task). When Run is absent
        // but a stale StartupApproved\Run opt-out persists, we still restore Run
        // and remove any superseded task before returning DisabledByUser so
        // Windows Startup Apps actually lists DeskBox and no stealth task survives.
        if (!runApproved && ownsPreviousRun)
        {
            string cleanupError = RemoveOwnedAlternativeRegistrations(executablePath, preserveRun: true);
            return new(StartupRegistrationState.DisabledByUser, cleanupError, EffectiveMode: StartupMode.Standard);
        }

        string command = $"\"{executablePath}\" --startup --startup-source=run";
        // Windows Run entries have a documented 260-character command limit.
        if (command.Length > 260)
            return new(StartupRegistrationState.BlockedOrFailed, "The standard startup command exceeds 260 characters.");

        try
        {
            if (!string.Equals(previousRun, command, StringComparison.Ordinal))
                _runEntryStore.Write(command);
            if (!string.Equals(_runEntryStore.Read(), command, StringComparison.Ordinal))
                throw new IOException("The standard startup entry did not match after writing.");
            // Startup Apps and Task Scheduler do not share our mutex. In
            // particular, never replace a newly disabled task with a live Run
            // or lose a user's only Startup link if this inspection fails.
            var beforeCleanup = Inspect(executablePath);
            if (beforeCleanup.ReadFailed || !current.SameTasks(beforeCleanup) ||
                beforeCleanup.Run != command || (runApproved && beforeCleanup.RunBlocked) ||
                beforeCleanup.ShortcutBlocked || !beforeCleanup.SameShortcuts(current))
                throw new IOException("Startup changed during the switch to standard mode.");
            if (!DeleteAllLegacyStartupShortcutsIfOwnedBy(executablePath, out string shortcutError))
                throw new IOException(shortcutError);
            // Delete any previous task (SID-scoped or legacy twin) last. Any
            // earlier failure leaves it intact.
            if ((previousTask is not null || current.LegacyTwin) &&
                !_taskBackend.TryDelete(current.TaskTarget == StartupTarget.OtherInstallation
                    ? confirmedPath! : executablePath))
            {
                string error = $"The previous startup task could not be removed: {_taskBackend.LastError}";
                return new(StartupRegistrationState.BlockedOrFailed,
                    CombineErrors(error, RestoreRunValue(previousRun, command))) { TaskDenial = _taskBackend.LastDenial };
            }
        }
        catch (Exception ex)
        {
            return new(StartupRegistrationState.BlockedOrFailed,
                CombineErrors(ex.Message, RestoreRunValue(previousRun, command)));
        }

        if (!runApproved)
        {
            Log("Restored standard Run entry so Windows Startup Apps can re-enable DeskBox");
            return new(StartupRegistrationState.DisabledByUser, EffectiveMode: StartupMode.Standard);
        }

        Log("Startup enabled through the standard Run entry");
        return new(StartupRegistrationState.Enabled, EffectiveMode: StartupMode.Standard);
    }

    private string RestoreRunValue(string? previous, string? expected)
    {
        try
        {
            // The mutex coordinates DeskBox processes, not the Windows
            // Startup Apps page, another installer or an external change.
            string? current = _runEntryStore.Read();
            if (string.Equals(current, previous, StringComparison.Ordinal)) return string.Empty;
            if (!string.Equals(current, expected, StringComparison.Ordinal))
                return "Startup entry changed during rollback. The new entry was left intact.";
            if (previous is null)
                _runEntryStore.Delete();
            else
                _runEntryStore.Write(previous);
            return string.Equals(_runEntryStore.Read(), previous, StringComparison.Ordinal)
                ? string.Empty : "The previous Run entry could not be restored.";
        }
        catch (Exception ex)
        {
            return $"Run rollback failed: {ex.Message}";
        }
    }

    // Only undo our own registered document. A user disabling it, a
    // different install taking it over, or an inaccessible scheduler
    // invalidates the operation's ownership of this rollback.
    private string RollbackRegisteredTask(string path, DirectStartupTaskRegistration? previous,
        DirectStartupTaskRegistration? installed)
    {
        var current = _taskBackend.Read();
        if (installed is null || current is null || _taskBackend.ReadFailed ||
            installed.TaskName != current.TaskName || !_taskBackend.IsPreferred(current, path) ||
            (installed.Xml is null ? installed != current :
                !DirectStartupTaskBackend.MatchesReceipt(installed.Xml, current.Xml)) ||
            _taskBackend.ReadLegacy() is not null || _taskBackend.ReadFailed)
            return "Startup task changed or unreadable. No rollback attempted.";
        bool restored = previous is null ? _taskBackend.TryDelete(path) : _taskBackend.TryRestore(previous);
        return restored ? string.Empty : _taskBackend.LastError;
    }
}
