using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class DirectStartupService
{
    // One view for Settings, migration and explicit changes. In particular, finding
    // one working entry doesn't mean there isn't a competing installation.
    private sealed record Inspection(
        string Executable,
        DirectStartupTaskRegistration? Task,
        StartupTarget TaskTarget,
        DirectStartupTaskRegistration? Legacy,
        StartupTarget LegacyTarget,
        string? Run,
        StartupTarget RunTarget,
        StartupTarget UserShortcut,
        string? UserShortcutPath,
        bool CommonShortcut,
        bool RunBlocked,
        bool ShortcutBlocked,
        bool ReadFailed)
    {
        internal bool LegacyTwin => Legacy is not null;
        internal bool SameTasks(Inspection other) =>
            DirectStartupTaskRegistration.SameDefinition(Task, other.Task) &&
            DirectStartupTaskRegistration.SameDefinition(Legacy, other.Legacy);

        internal bool HasOnlyTask(DirectStartupTaskRegistration? installed) =>
            installed is { Enabled: true } && Legacy is null && DirectStartupTaskRegistration.SameDefinition(Task, installed);

        internal bool SameShortcuts(Inspection other) =>
            UserShortcut == other.UserShortcut && CommonShortcut == other.CommonShortcut &&
            string.Equals(UserShortcutPath, other.UserShortcutPath, StringComparison.OrdinalIgnoreCase);

        internal bool HasSingleStandardEntry => RunTarget == StartupTarget.Current &&
            Task is null && !LegacyTwin && !AnyShortcut && !HasMissingTarget && !HasConflict;
        internal bool IsHealthyRun =>
            string.Equals(Run, $"\"{Executable}\" --startup", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Run, $"\"{Executable}\" --startup --startup-source=run", StringComparison.OrdinalIgnoreCase);
        internal bool AnyShortcut => UserShortcut.IsOwned() || CommonShortcut;
        internal bool DisabledTask =>
            (TaskTarget.IsOwned() || TaskTarget == StartupTarget.Missing) && Task?.Enabled == false ||
            (LegacyTarget.IsOwned() || LegacyTarget == StartupTarget.Missing) && Legacy?.Enabled == false;
        internal bool HasMissingTarget =>
            TaskTarget == StartupTarget.Missing || RunTarget == StartupTarget.Missing ||
            LegacyTarget == StartupTarget.Missing || UserShortcut == StartupTarget.Missing;
        internal bool HasConflict =>
            TaskTarget.IsConflict() || RunTarget.IsConflict() || LegacyTarget.IsConflict() ||
            UserShortcut == StartupTarget.OtherInstallation;

        private string? OtherPath => TaskTarget.IsConflict() ? Task?.ExecutablePath :
            RunTarget.IsConflict() ? ExtractExecutablePath(Run) :
            LegacyTarget.IsConflict() ? Legacy?.ExecutablePath :
            UserShortcut == StartupTarget.OtherInstallation ? UserShortcutPath : null;

        internal bool MaySwitch(string? confirmedPath)
        {
            if (ReadFailed || string.IsNullOrWhiteSpace(confirmedPath) || !HasConflict ||
                RunBlocked || ShortcutBlocked || DisabledTask || LegacyTarget.IsConflict() ||
                UserShortcut == StartupTarget.OtherInstallation ||
                Task?.TaskName == DirectStartupTaskBackend.LegacyTaskName)
                return false;
            return (!TaskTarget.IsConflict() ||
                    TaskTarget == StartupTarget.OtherInstallation && Task!.Enabled &&
                    DirectStartupTaskBackend.PathsEqual(Task.ExecutablePath, confirmedPath)) &&
                   (!RunTarget.IsConflict() ||
                    RunTarget == StartupTarget.OtherInstallation &&
                    DirectStartupTaskBackend.PathsEqual(ExtractExecutablePath(Run), confirmedPath));
        }

        internal StartupOperationResult Status()
        {
            if (RunBlocked || ShortcutBlocked) return new(StartupRegistrationState.DisabledByUser);
            if (DisabledTask) return new(StartupRegistrationState.DisabledByTaskScheduler);

            StartupMode? mode = TaskTarget == StartupTarget.Current || LegacyTarget == StartupTarget.Current
                ? StartupMode.ScheduledTask
                : RunTarget == StartupTarget.Current || AnyShortcut ? StartupMode.Standard : null;
            StartupRegistrationState state = mode.HasValue ? StartupRegistrationState.Enabled :
                ReadFailed ? StartupRegistrationState.BlockedOrFailed :
                HasConflict || HasMissingTarget ? StartupRegistrationState.PathMismatch :
                StartupRegistrationState.NotRegistered;

            return new StartupOperationResult(state, EffectiveMode: mode)
            {
                ConflictingExecutable = OtherPath,
                CanSwitchInstallation = MaySwitch(OtherPath)
            };
        }
    }

    private Inspection Inspect(string executable)
    {
        DirectStartupTaskRegistration? task = _taskBackend.Read();
        bool failed = _taskBackend.ReadFailed;
        DirectStartupTaskRegistration? legacy = task is not null &&
            task.TaskName != DirectStartupTaskBackend.LegacyTaskName ? _taskBackend.ReadLegacy() : null;
        string? run = _runEntryStore.Read();
        StartupTarget runTarget = !string.IsNullOrWhiteSpace(run)
            ? ClassifyEntry(ExtractExecutablePath(run), executable) : StartupTarget.None;
        StartupTarget userShortcut = ReadShortcutTarget(_legacyShortcutPath, executable, out string? userTarget);
        bool commonShortcut = IsLegacyShortcutOwnedBy(_legacyCommonShortcutPath, executable);
        return new Inspection(executable, task,
            task is null ? StartupTarget.None : ClassifyEntry(task.ExecutablePath, executable),
            legacy, legacy is null ? StartupTarget.None : ClassifyEntry(legacy.ExecutablePath, executable),
            run, runTarget, userShortcut, userTarget, commonShortcut,
            runTarget is not (StartupTarget.None or StartupTarget.Unknown) && !_runEntryApprovedProvider(),
            (userShortcut.IsOwned() || userShortcut == StartupTarget.Missing) && !_shortcutApprovedProvider(),
            failed || _taskBackend.ReadFailed);
    }

    private static StartupTarget ClassifyEntry(string? path, string executable)
    {
        StartupTarget target = StartupTargetPolicy.Classify(path, executable);
        return target == StartupTarget.None ? StartupTarget.Unknown : target;
    }

    internal StartupOperationResult SwitchInstallation(string confirmedPath) => EnableForPath(confirmedPath);

    private StartupOperationResult EnableForPath(string? confirmedPath)
    {
        var (result, mode) = ExecuteSerialized(() =>
        {
            StartupOperationResult operation = EnableCore(out StartupMode? selected, confirmedPath);
            return (operation, selected);
        });
        if (mode.HasValue) PersistModeOutsideLock(mode.Value);
        return result;
    }
}
