using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.Win32;

namespace DeskBox.Services;

public sealed partial class DirectStartupService : IStartupService
{
    private const string AppName = "DeskBox";
    private const string LegacyShortcutFileName = AppName + ".lnk";
    private static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(15);

    private readonly object _registrationLock = new();
    private readonly string? _crossProcessMutexName;
    private readonly IDirectStartupTaskBackend _taskBackend;
    private readonly IDirectStartupRunEntryStore _runEntryStore;
    private readonly Func<string?> _executablePathProvider;
    private readonly string? _legacyShortcutPath;
    private readonly string? _legacyCommonShortcutPath;
    private readonly Func<string, string?> _shortcutTargetReader;
    private readonly Action<string> _shortcutDelete;
    private readonly Action<string> _log;
    private readonly bool _readOnly;
    private readonly Func<bool>? _savedPreference;
    private readonly Func<bool> _runEntryApprovedProvider;
    private readonly Func<bool> _shortcutApprovedProvider;

    public DirectStartupService(SettingsService? settingsService = null)
        : this(
            new DirectStartupTaskBackend(),
            new RegistryStartupRunEntryStore(),
            () => AppExecutablePath.ResolveMainExecutablePath(),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                LegacyShortcutFileName),
            path => ShortcutHelper.ReadStoredMetadata(path)?.TargetPath,
            File.Delete,
            null,
            null,
            settingsService is null ? null : () => settingsService.Settings.Core.AutoStartMode,
            settingsService is null ? null : mode =>
            {
                DeskBox.Platform.UiDispatch.RunOrDefer(() =>
                {
                    if (settingsService.Settings.Core.AutoStartMode == mode)
                    {
                        return;
                    }

                    settingsService.Settings.Core.AutoStartMode = mode;
                    settingsService.SaveDebounced();
                });
            },
            ResolveDistinctCommonStartupShortcutPath(),
            IsStartupFolderShortcutApproved,
            $"DeskBox_StartupReg_Mutex_{DeskBoxDataPathService.Current.InstanceScope}")
    {
        _savedPreference = settingsService is null ? null : () => settingsService.Settings.Core.AutoStart;
        if (settingsService is not null)
        {
            _preferenceProvider = () => settingsService.Settings.Core.AutoStartPreference;
            _preferenceWriter = preference => DeskBox.Platform.UiDispatch.RunOrDefer(() =>
            {
                settingsService.Settings.Core.AutoStartPreference = preference;
                settingsService.SaveDebounced();
            });
        }
        _readOnly = DeskBoxDataPathService.Current.IsDevelopmentRoot;
#if DEBUG || DESKBOX_AOT_SMOKE_HARNESS || DESKBOX_PGO_INSTRUMENTATION
        _readOnly = true;
#endif
    }

    internal bool IsReadOnly => _readOnly;

    // Per-user -> all-users migration may invoke an old uninstaller that
    // removes both Run and its opt-out. The new installer records this decision
    // separately, scoped to the destination directory.
    internal bool HasMigratedOptOut(bool clear = false)
    {
        if (_readOnly || _crossProcessMutexName is null) return false;
        try
        {
            using RegistryKey? key = RegistryStartupRunEntryStore.OpenCurrentUserKey(
                @"Software\DeskBox\DirectInstall", writable: clear);
            if (key?.GetValue("StartupOptOutDir") is not string dir ||
                !DirectStartupTaskBackend.PathsEqual(dir, Path.GetDirectoryName(GetExecutablePath())))
                return false;
            if (clear) key.DeleteValue("StartupOptOutDir", throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Log($"Cannot inspect migrated startup preference: {ex.Message}");
            return !clear;
        }
    }

    internal DirectStartupService(
        IDirectStartupTaskBackend taskBackend,
        IDirectStartupRunEntryStore runEntryStore,
        Func<string?> executablePathProvider,
        string? legacyShortcutPath = null,
        Func<string, string?>? shortcutTargetReader = null,
        Action<string>? shortcutDelete = null,
        Action<string>? logger = null,
        Func<bool>? runEntryApprovedProvider = null,
        Func<StartupMode?>? modeProvider = null,
        Action<StartupMode>? modeWriter = null,
        string? legacyCommonShortcutPath = null,
        Func<bool>? shortcutApprovedProvider = null,
        string? crossProcessMutexName = null,
        Func<bool>? savedPreference = null,
        Func<StartupPreference>? preferenceProvider = null,
        Action<StartupPreference>? preferenceWriter = null)
    {
        _taskBackend = taskBackend;
        _runEntryStore = runEntryStore;
        _executablePathProvider = executablePathProvider;
        _legacyShortcutPath = legacyShortcutPath;
        _legacyCommonShortcutPath =
            !string.IsNullOrWhiteSpace(legacyCommonShortcutPath) &&
            !DirectStartupTaskBackend.PathsEqual(legacyCommonShortcutPath, legacyShortcutPath)
                ? legacyCommonShortcutPath
                : null;
        _shortcutTargetReader = shortcutTargetReader ?? (_ => null);
        _shortcutDelete = shortcutDelete ?? (_ => { });
        _log = logger ?? (message =>
            global::DeskBox.App.Log($"[DirectStartupService] {message}"));
        _runEntryApprovedProvider = runEntryApprovedProvider ?? IsRunEntryApproved;
        _shortcutApprovedProvider = shortcutApprovedProvider ?? (() => true);
        _modeProvider = modeProvider;
        _modeWriter = modeWriter;
        _crossProcessMutexName = crossProcessMutexName;
        _savedPreference = savedPreference;
        _preferenceProvider = preferenceProvider;
        _preferenceWriter = preferenceWriter;
    }

    private T ExecuteSerialized<T>(Func<T> action)
    {
        lock (_registrationLock)
        {
            if (string.IsNullOrWhiteSpace(_crossProcessMutexName))
            {
                return action();
            }

            Mutex? mutex = null;
            bool acquired = false;
            try
            {
                mutex = new Mutex(initiallyOwned: false, _crossProcessMutexName);
                try
                {
                    acquired = mutex.WaitOne(CrossProcessLockTimeout);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new TimeoutException("Another instance is updating startup registration.");
                }

                return action();
            }
            finally
            {
                if (mutex is not null)
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (ApplicationException) { }
                    }

                    mutex.Dispose();
                }
            }
        }
    }

    public StartupRegistrationState GetState() =>
        ExecuteSerialized(GetStateCore);

    public StartupOperationResult GetStatus() =>
        ExecuteSerialized(GetStatusCore);

    private StartupRegistrationState GetStateCore() => GetStatusCore().State;

    private StartupOperationResult GetStatusCore()
    {
        try
        {
            string? path = GetExecutablePath();
            if (_readOnly || path is null) return new(StartupRegistrationState.BlockedOrFailed);
            Inspection view = Inspect(path);
            StartupOperationResult status = view.Status();
            return status with
            {
                Preference = Preference,
                RegisteredExecutable = status.IsEnabled ? path : null,
                LastTaskResult = view.Task?.LastResult,
                LastTaskRunLocal = view.Task?.LastRunLocal,
                UsedFallback = _usedFallback && status.EffectiveMode == StartupMode.Standard
            };
        }
        catch (Exception ex)
        {
            Log($"Startup inspection failed: {ex.Message}");
            return new(StartupRegistrationState.BlockedOrFailed, ex.Message);
        }
    }

    public bool IsEnabled() => GetState() == StartupRegistrationState.Enabled;

    public string? GetRunValue() =>
        ExecuteSerialized(GetRunValueCore);

    private string? GetRunValueCore()
    {
        try
        {
            string? executablePath = GetExecutablePath();
            DirectStartupTaskRegistration? task = _taskBackend.Read();
            if (executablePath is not null && task?.IsOwnedBy(executablePath) == true)
                return task.CommandLine;
            return _runEntryStore.Read() ?? task?.CommandLine;
        }
        catch
        {
            return null;
        }
    }

    public StartupOperationResult Enable() => EnableForPath(null);

    private StartupOperationResult EnableCore(out StartupMode? modeToPersist, string? confirmedPath = null,
        Inspection? inspected = null, StartupPreference? requested = null)
    {
        modeToPersist = null;
        try
        {
            string? executablePath = inspected?.Executable ?? GetExecutablePath();
            if (_readOnly || executablePath is null)
                return new(StartupRegistrationState.BlockedOrFailed);

            Inspection view = inspected ?? Inspect(executablePath);
            if (confirmedPath is not null && !view.MaySwitch(confirmedPath))
                return new(StartupRegistrationState.PathMismatch, "The confirmed startup target is no longer eligible.");
            if (view.RunBlocked || view.ShortcutBlocked)
            {
                if (view.RunTarget == StartupTarget.OtherInstallation)
                    return new(StartupRegistrationState.DisabledByUser);
                string cleanupError = RemoveOwnedAlternativeRegistrations(
                    executablePath, preserveRun: view.RunBlocked, preserveUserShortcut: view.ShortcutBlocked);
                return new(StartupRegistrationState.DisabledByUser, cleanupError);
            }
            if (view.ReadFailed)
                return new(StartupRegistrationState.BlockedOrFailed, _taskBackend.LastError);
            if (view.HasConflict && confirmedPath is null)
                return new(StartupRegistrationState.PathMismatch, "The startup target differs from this installation.");

            // Windows can retain an opt-out after the old Run value is removed.
            // Re-create a visible disabled Run for the user to approve in Windows
            // instead of silently bypassing that choice with a fresh task.
            bool orphanedOptOut = view.RunTarget == StartupTarget.None && view.Task is null &&
                !view.AnyShortcut && !_runEntryApprovedProvider();
            StartupPreference choice = requested ?? Preference;
            bool useRun = choice == StartupPreference.Compatible ||
                (choice == StartupPreference.Automatic && view.HasSingleStandardEntry);
            StartupOperationResult result = orphanedOptOut || useRun
                ? EnableStandardAndRemoveAlternatives(view, confirmedPath)
                : EnableTaskAndRemoveLegacyEntries(view, allowFallback: choice == StartupPreference.Automatic);
            if (result.IsEnabled)
            {
                StartupMode effectiveMode = result.EffectiveMode ?? StartupMode.ScheduledTask;
                _usedFallback = result.UsedFallback;
                _selectedMode = effectiveMode;
                modeToPersist = effectiveMode;
            }

            return result;
        }
        catch (Exception ex)
        {
            Log($"Failed to enable startup: {ex.Message}");
            return new(StartupRegistrationState.BlockedOrFailed, ex.Message);
        }
    }

    private StartupOperationResult EnableTaskAndRemoveLegacyEntries(Inspection view, bool allowFallback)
    {
        string executablePath = view.Executable;
        string? existingRun = view.Run;
        DirectStartupTaskRegistration? existingTask = view.Task;
        bool alreadyPreferred = existingTask is not null &&
            _taskBackend.IsPreferred(existingTask, executablePath) && !view.LegacyTwin;

        DirectStartupTaskRegistration? installed = null;
        if (!alreadyPreferred && !_taskBackend.TryRegisterChecked(executablePath, existingTask, view.Legacy, out installed))
        {
            string taskError = _taskBackend.LastError;
            Log($"Failed to register the preferred startup task: {taskError}");
            // Do not replace the other installation's Run if switching its task failed.
            if (!allowFallback || view.HasConflict)
                return new(StartupRegistrationState.BlockedOrFailed, taskError) { TaskDenial = _taskBackend.LastDenial };
            StartupOperationResult fallback = EnableStandardAndRemoveAlternatives(view);
            return fallback with
            {
                ErrorMessage = CombineErrors(taskError, fallback.ErrorMessage),
                UsedFallback = fallback.IsEnabled
            };
        }

        bool attemptedRunRemoval = false;
        try
        {
            // Task registration can outlive the user's decision in Startup
            // Apps. Recheck both the task and all previous entries, including
            // an initially absent Run, before retiring the old launch path.
            var beforeCleanup = Inspect(executablePath);
            if (beforeCleanup.ReadFailed || !beforeCleanup.HasOnlyTask(alreadyPreferred ? existingTask : installed) ||
                beforeCleanup.Run != existingRun || beforeCleanup.RunBlocked ||
                beforeCleanup.ShortcutBlocked || !beforeCleanup.SameShortcuts(view))
                throw new IOException("Startup changed during the switch to fast mode.");

            // Remove shortcuts before Run, so a failed shortcut cleanup leaves
            // the previous standard registration available for rollback.
            if (!DeleteAllLegacyStartupShortcutsIfOwnedBy(executablePath, out string shortcutError))
                throw new IOException(shortcutError);

            if (!string.IsNullOrWhiteSpace(existingRun))
            {
                if (!string.Equals(_runEntryStore.Read(), existingRun, StringComparison.Ordinal))
                    throw new IOException("The Run entry changed during registration.");
                attemptedRunRemoval = true;
                _runEntryStore.Delete();
                if (_runEntryStore.Read() is not null)
                    throw new IOException("The Run entry still exists after removal.");
                Log("Removed and verified the previous Run entry");
            }
        }
        catch (Exception ex)
        {
            // If an old launch path cannot be removed, roll back the new task
            // instead of deliberately leaving two active registrations.
            string rollbackError = alreadyPreferred
                ? string.Empty : RollbackRegisteredTask(executablePath, existingTask, installed);
            if (attemptedRunRemoval)
                rollbackError = CombineErrors(rollbackError, RestoreRunValue(existingRun, expected: null));
            return new(StartupRegistrationState.BlockedOrFailed,
                CombineErrors(ex.Message, rollbackError));
        }

        Log("Startup enabled through the least-privilege logon task");
        return new(StartupRegistrationState.Enabled, EffectiveMode: StartupMode.ScheduledTask);
    }

    public StartupOperationResult Disable() =>
        ExecuteSerialized(DisableCore);

    private StartupOperationResult DisableCore()
    {
        if (_readOnly) return new(StartupRegistrationState.BlockedOrFailed);
        try
        {
            string? executablePath = GetExecutablePath();
            if (executablePath is null)
            {
                const string message =
                    "Cannot disable startup: the executable path is unavailable.";
                Log(message);
                return new StartupOperationResult(
                    StartupRegistrationState.BlockedOrFailed,
                    message);
            }

            List<string> failures = [];
            StartupTaskDenial denial = StartupTaskDenial.None;
            DirectStartupTaskRegistration? task = _taskBackend.Read();
            bool hasOwnedOrCompanionTask =
                (task is not null && (task.IsOwnedBy(executablePath) || IsSameInstallCompanionTask(task, executablePath))) ||
                _taskBackend.HasCurrentUserLegacyTask(executablePath);
            if (hasOwnedOrCompanionTask && !_taskBackend.TryDelete(executablePath))
            {
                denial = _taskBackend.LastDenial;
                string failure =
                    $"Failed to delete the owned startup task: {_taskBackend.LastError}";
                failures.Add(failure);
                Log(failure);
            }

            try
            {
                DeleteLegacyRunEntryIfOwnedBy(executablePath);
            }
            catch (Exception ex)
            {
                failures.Add($"Failed to delete the owned Run entry: {ex.Message}");
            }

            if (!DeleteAllLegacyStartupShortcutsIfOwnedBy(executablePath, out string shortcutError))
            {
                failures.Add(shortcutError);
            }

            StartupRegistrationState state = GetStateCore();
            Log($"Startup disable completed state={state} failures={failures.Count}");
            return new StartupOperationResult(state, string.Join("; ", failures)) { TaskDenial = denial };
        }
        catch (Exception ex)
        {
            Log($"Failed to disable startup: {ex.Message}");
            return new StartupOperationResult(
                StartupRegistrationState.BlockedOrFailed,
                ex.Message);
        }
    }

    /// <summary>
    /// Reconciles existing enabled startup registrations to the single preferred
    /// fast logon task (or preserves verified standard fallback when tasks are
    /// blocked). Never creates an entry for a user who has not enabled startup,
    /// and never bypasses a user/Windows disable decision.
    /// </summary>
    internal void TryMigrateLegacyRegistration()
    {
        if (_readOnly) return;
        try
        {
            StartupMode? mode = ExecuteSerialized(TryMigrateLegacyRegistrationCore);
            if (mode.HasValue) PersistModeOutsideLock(mode.Value);
        }
        catch (Exception ex)
        {
            Log($"Startup migration failed: {ex.Message}");
        }
    }

    private StartupMode? TryMigrateLegacyRegistrationCore()
    {
        string? path = GetExecutablePath();
        if (path is null) return null;
        Inspection view = Inspect(path);
        Log($"Startup migration inspection: task={view.TaskTarget} taskEnabled={view.Task?.Enabled} " +
            $"runLevel={view.Task?.RunLevel} lastTaskResult={view.Task?.LastResult:X8} lastTaskRunLocal={view.Task?.LastRunLocal:yyyy-MM-ddTHH:mm:ss} " +
            $"legacy={view.LegacyTarget} run={view.RunTarget} shortcut={view.AnyShortcut} " +
            $"state={view.Status().State} readFailed={view.ReadFailed}");
        if (view.ReadFailed)
        {
            Log($"Startup scheduler inspection failed: {_taskBackend.LastError}");
            return null;
        }

        if (view.RunBlocked || view.ShortcutBlocked)
        {
            if (view.RunTarget == StartupTarget.OtherInstallation) return null;
            string error = RemoveOwnedAlternativeRegistrations(path, view.RunBlocked, view.ShortcutBlocked);
            Log(CombineErrors("Preserved Windows-disabled startup registration.", error));
            return null;
        }
        if (view.DisabledTask)
        {
            if (view.Task is { } sid && view.Legacy is { } legacy && sid.Enabled != legacy.Enabled &&
                !view.TaskTarget.IsConflict() && !view.LegacyTarget.IsConflict() &&
                !_taskBackend.TryDeleteEnabledTwin(sid.Enabled ? sid : legacy, sid.Enabled ? legacy : sid))
                Log("Could not remove the enabled twin of a disabled startup task.");
            DeleteLegacyRunEntryIfOwnedBy(path);
            DeleteAllLegacyStartupShortcutsIfOwnedBy(path);
            Log("Preserved task disabled by the user.");
            return null;
        }
        if (view.HasConflict || (view.HasMissingTarget && HasMigratedOptOut())) return null;

        // Only a known DeskBox registration can carry an upgrade intent. A
        // completely absent entry may be an external opt-out. Leave it absent.
        bool owned = view.TaskTarget.IsOwned() || view.RunTarget.IsOwned() ||
            view.LegacyTarget.IsOwned() || view.AnyShortcut;
        if (!owned && (!view.HasMissingTarget || _savedPreference?.Invoke() == false))
            return null;

        if (Preference != StartupPreference.Fast && view.HasSingleStandardEntry &&
            view.IsHealthyRun)
        {
            _selectedMode = StartupMode.Standard;
            return StartupMode.Standard;
        }
        if (Preference != StartupPreference.Compatible &&
            view.Task is not null && _taskBackend.IsPreferred(view.Task, path) &&
            !view.LegacyTwin && view.RunTarget == StartupTarget.None && !view.AnyShortcut &&
            !view.HasMissingTarget)
        {
            _selectedMode = StartupMode.ScheduledTask;
            return StartupMode.ScheduledTask;
        }

        StartupOperationResult result = EnableCore(out StartupMode? selected, inspected: view);
        Log(result.IsEnabled
            ? $"Startup registration reconciled using {result.EffectiveMode} (fallback={result.UsedFallback})"
            : $"Startup migration deferred: {result.State} {result.ErrorMessage}");
        return selected;
    }

    /// <summary>
    /// Windows' Startup apps page disables entries by flipping bit 0 under
    /// Explorer\StartupApproved\Run instead of deleting the Run value; the entry
    /// counts as enabled unless that state explicitly disables it.
    /// </summary>
    private static bool IsRunEntryApproved() =>
        IsStartupApprovedEntryEnabled(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
            AppName);

    private static bool IsStartupFolderShortcutApproved() =>
        IsStartupApprovedEntryEnabled(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
            LegacyShortcutFileName);

    internal static bool IsStartupApprovedByteEnabled(byte[]? state) =>
        state is null || state.Length == 0 || (state[0] & 1) == 0;

    private static bool IsStartupApprovedEntryEnabled(string registryPath, string valueName)
    {
        try
        {
            using RegistryKey? key = RegistryStartupRunEntryStore.OpenCurrentUserKey(
                registryPath,
                writable: false);
            return IsStartupApprovedByteEnabled(key?.GetValue(valueName) as byte[]);
        }
        catch (Exception ex)
        {
            throw new IOException("Unable to verify Windows startup approval.", ex);
        }
    }

    private static string? ResolveDistinctCommonStartupShortcutPath()
    {
        try
        {
            string commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
            if (string.IsNullOrWhiteSpace(commonStartup))
            {
                return null;
            }

            return Path.Combine(commonStartup, LegacyShortcutFileName);
        }
        catch
        {
            return null;
        }
    }

    private string RemoveOwnedAlternativeRegistrations(
        string executablePath,
        bool preserveRun = true,
        bool preserveUserShortcut = false)
    {
        List<string> failures = [];
        DirectStartupTaskRegistration? task = _taskBackend.Read();
        bool hasOwnedOrCompanionTask =
            (task is not null && (task.IsOwnedBy(executablePath) || IsSameInstallCompanionTask(task, executablePath))) ||
            _taskBackend.HasCurrentUserLegacyTask(executablePath);
        if (hasOwnedOrCompanionTask && !_taskBackend.TryDelete(executablePath))
        {
            string failure =
                $"Failed to remove the superseded startup task: {_taskBackend.LastError}";
            failures.Add(failure);
            Log(failure);
        }

        if (!preserveRun)
        {
            try
            {
                DeleteLegacyRunEntryIfOwnedBy(executablePath);
            }
            catch (Exception ex)
            {
                failures.Add($"Failed to remove the superseded Run entry: {ex.Message}");
            }
        }

        if (!preserveUserShortcut &&
            !DeleteLegacyStartupShortcutIfOwnedBy(_legacyShortcutPath, executablePath, out string userShortcutError))
        {
            failures.Add(userShortcutError);
        }

        if (!DeleteLegacyStartupShortcutIfOwnedBy(_legacyCommonShortcutPath, executablePath, out string commonShortcutError))
        {
            failures.Add(commonShortcutError);
        }

        return string.Join("; ", failures);
    }

    private static string CombineErrors(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return second;
        }

        if (string.IsNullOrWhiteSpace(second))
        {
            return first;
        }

        return $"{first}; {second}";
    }

    private void DeleteLegacyRunEntryIfOwnedBy(string executablePath)
    {
        string? current = _runEntryStore.Read();
        if (IsCommandOwnedBy(current, executablePath) ||
            IsSameInstallCompanionCommand(current, executablePath))
        {
            _runEntryStore.Delete();
            string? afterDelete = _runEntryStore.Read();
            if (IsCommandOwnedBy(afterDelete, executablePath) ||
                IsSameInstallCompanionCommand(afterDelete, executablePath))
            {
                throw new IOException("The owned Run entry still exists after removal.");
            }
            Log("Removed and verified the owned legacy Run entry");
        }
    }

    private StartupTarget ReadShortcutTarget(string? shortcutPath, string executablePath) =>
        ReadShortcutTarget(shortcutPath, executablePath, out _);

    private StartupTarget ReadShortcutTarget(string? shortcutPath, string executablePath, out string? storedPath)
    {
        storedPath = null;
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath))
            return StartupTarget.None;
        try
        {
            storedPath = _shortcutTargetReader(shortcutPath);
            return ClassifyEntry(storedPath, executablePath);
        }
        catch
        {
            return StartupTarget.Unknown;
        }
    }

    private bool IsLegacyShortcutOwnedBy(string? shortcutPath, string executablePath) =>
        ReadShortcutTarget(shortcutPath, executablePath).IsOwned();

    private void DeleteAllLegacyStartupShortcutsIfOwnedBy(string executablePath) =>
        _ = DeleteAllLegacyStartupShortcutsIfOwnedBy(executablePath, out _);

    private bool DeleteAllLegacyStartupShortcutsIfOwnedBy(
        string executablePath,
        out string error)
    {
        List<string> failures = [];
        if (!DeleteLegacyStartupShortcutIfOwnedBy(_legacyShortcutPath, executablePath, out string userError))
        {
            failures.Add(userError);
        }

        if (!DeleteLegacyStartupShortcutIfOwnedBy(_legacyCommonShortcutPath, executablePath, out string commonError))
        {
            failures.Add(commonError);
        }

        error = string.Join("; ", failures);
        return failures.Count == 0;
    }

    private bool DeleteLegacyStartupShortcutIfOwnedBy(
        string? shortcutPath,
        string executablePath,
        out string error)
    {
        error = string.Empty;
        StartupTarget target = ReadShortcutTarget(shortcutPath, executablePath);
        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            !(target.IsOwned() || (target == StartupTarget.Missing && shortcutPath == _legacyShortcutPath)))
        {
            return true;
        }

        try
        {
            _shortcutDelete(shortcutPath);
            return true;
        }
        catch (Exception ex)
        {
            error =
                $"Failed to delete the owned legacy startup shortcut: {ex.Message}";
            Log(error);
            return false;
        }
    }

    private string? GetExecutablePath()
    {
        string? executablePath = _executablePathProvider();
        return string.IsNullOrWhiteSpace(executablePath)
            ? null
            : Path.GetFullPath(executablePath);
    }

    internal static bool IsCommandOwnedBy(
        string? commandLine,
        string executablePath)
    {
        string? commandExecutablePath = ExtractExecutablePath(commandLine);
        return DirectStartupTaskBackend.PathsEqual(
            commandExecutablePath,
            executablePath);
    }

    private static bool IsSameInstallCompanionCommand(
        string? commandLine,
        string executablePath) =>
        AppExecutablePath.IsSameInstallCompanionExecutable(
            ExtractExecutablePath(commandLine),
            executablePath);

    private static bool IsSameInstallCompanionTask(
        DirectStartupTaskRegistration task,
        string executablePath) =>
        AppExecutablePath.IsSameInstallCompanionExecutable(
            task.ExecutablePath,
            executablePath);

    private static string? ExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            return closingQuote > 1 ? trimmed[1..closingQuote] : null;
        }

        int extension = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (extension >= 0 && (extension + 4 == trimmed.Length || char.IsWhiteSpace(trimmed[extension + 4])))
            return trimmed[..(extension + 4)];

        int separator = trimmed.IndexOfAny([' ', '\t']);
        return separator < 0 ? trimmed : trimmed[..separator];
    }

    private void Log(string message) => _log(message);

    public StartupOperationResult SetEnabled(bool enabled)
    {
        if (enabled)
        {
            return Enable();
        }

        return Disable();
    }
}

internal interface IDirectStartupRunEntryStore
{
    string? Read();

    void Write(string commandLine);

    void Delete();
}

internal sealed class RegistryStartupRunEntryStore : IDirectStartupRunEntryStore
{
    private const string RegistryKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _registryKeyPath;
    private readonly string _valueName;

    internal RegistryStartupRunEntryStore(
        string registryKeyPath = RegistryKeyPath,
        string valueName = "DeskBox")
    {
        _registryKeyPath = registryKeyPath;
        _valueName = valueName;
    }

    internal static RegistryKey? OpenCurrentUserKey(string path, bool writable)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        // Use the same explicit user identity as the logon task. In particular,
        // deferred work must not depend on a previously cached HKCU handle.
        using RegistryKey users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default);
        return users.OpenSubKey($"{sid}\\{path}", writable);
    }

    public string? Read()
    {
        using RegistryKey? key = OpenCurrentUserKey(
            _registryKeyPath,
            writable: false);
        return key?.GetValue(_valueName) as string;
    }

    public void Delete()
    {
        using RegistryKey? key = OpenCurrentUserKey(
            _registryKeyPath,
            writable: true);
        key?.DeleteValue(_valueName, throwOnMissingValue: false);
    }

    public void Write(string commandLine)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        using RegistryKey users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Default);
        using RegistryKey key = users.CreateSubKey($"{sid}\\{_registryKeyPath}", writable: true)
            ?? throw new IOException("The current user's Run key could not be opened.");
        key.SetValue(_valueName, commandLine, RegistryValueKind.String);
    }
}
