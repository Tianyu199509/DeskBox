using DeskBox.Services;
using DeskBox.Models;
using Windows.ApplicationModel;

namespace DeskBox.Tests;

public sealed class DirectStartupServiceTests
{
    private const string ExecutablePath =
        @"C:\Program Files\DeskBox\DeskBox.exe";

    [Fact]
    public void TaskXml_UsesImmediateInteractiveLeastPrivilegeContract()
    {
        const string userSid = "S-1-5-21-1000-1001-1002-1003";

        string xml = DirectStartupTaskBackend.BuildTaskXml(
            ExecutablePath,
            userSid);
        DirectStartupTaskRegistration registration =
            DirectStartupTaskBackend.ParseTaskXml(xml);

        Assert.Equal(Path.GetFullPath(ExecutablePath), registration.ExecutablePath);
        Assert.Equal(
            DirectStartupTaskBackend.GetTaskName(userSid),
            registration.TaskName);
        Assert.Equal(
            DirectStartupTaskBackend.StartupArguments,
            registration.Arguments);
        Assert.Equal(userSid, registration.PrincipalUserId);
        Assert.Equal(userSid, registration.TriggerUserId);
        Assert.Equal("InteractiveToken", registration.LogonType);
        Assert.Equal("LeastPrivilege", registration.RunLevel);
        Assert.Equal(
            DirectStartupTaskBackend.InteractiveTaskPriority,
            registration.Priority);
        Assert.True(registration.Enabled);
        Assert.Equal("PT0S", registration.ExecutionTimeLimit);
        Assert.Equal("IgnoreNew", registration.MultipleInstancesPolicy);
        Assert.True(registration.StartWhenAvailable);
        Assert.False(registration.DisallowStartIfOnBatteries);
        Assert.False(registration.StopIfGoingOnBatteries);
        Assert.False(registration.RunOnlyIfIdle);
        Assert.Empty(registration.TriggerDelay);
        Assert.Equal("PT1M", registration.RestartOnFailureInterval);
        Assert.Equal(3, registration.RestartOnFailureCount);
        Assert.DoesNotContain("<Delay>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HighestAvailable", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ServiceAccount", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExportedTaskDefaults_AreNormalizedBeforePreferenceValidation()
    {
        using System.Security.Principal.WindowsIdentity identity =
            System.Security.Principal.WindowsIdentity.GetCurrent();
        string userSid = identity.User?.Value ?? string.Empty;
        var document = System.Xml.Linq.XDocument.Parse(
            DirectStartupTaskBackend.BuildTaskXml(ExecutablePath, userSid));
        System.Xml.Linq.XElement root = document.Root!;
        System.Xml.Linq.XNamespace ns = root.Name.Namespace;

        root.Descendants(ns + "LogonTrigger")
            .Single()
            .Element(ns + "UserId")!
            .Value = identity.Name;
        root.Descendants(ns + "Principal")
            .Single()
            .Element(ns + "RunLevel")!
            .Remove();
        root.Element(ns + "Settings")!
            .Element(ns + "Enabled")!
            .Remove();

        DirectStartupTaskRegistration registration =
            DirectStartupTaskBackend.ParseTaskXml(document.ToString());

        Assert.Equal("LeastPrivilege", registration.RunLevel);
        Assert.True(registration.Enabled);
        Assert.True(new DirectStartupTaskBackend().IsPreferred(
            registration,
            ExecutablePath));
    }

    [Theory]
    [InlineData("DisallowStartIfOnBatteries", null, false)]
    [InlineData("StopIfGoingOnBatteries", null, false)]
    [InlineData("RunOnlyIfNetworkAvailable", "true", false)]
    [InlineData("RunOnlyIfNetworkAvailable", "1", false)]
    [InlineData("RunOnlyIfNetworkAvailable", null, true)]
    [InlineData("DisallowStartIfOnBatteries", "0", true)]
    public void IsPreferred_UsesEffectivePowerAndNetworkConditions(
        string settingName, string? xmlValue, bool expectedPreferred)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var document = System.Xml.Linq.XDocument.Parse(
            DirectStartupTaskBackend.BuildTaskXml(ExecutablePath, identity.User!.Value));
        var root = document.Root!;
        var ns = root.Name.Namespace;
        root.Element(ns + "Settings")!.SetElementValue(ns + settingName, xmlValue);

        var registration = DirectStartupTaskBackend.ParseTaskXml(document.ToString());
        Assert.Equal(expectedPreferred, new DirectStartupTaskBackend().IsPreferred(registration, ExecutablePath));
    }

    [Fact]
    public void IsCurrentUserId_AcceptsSidDomainAccountAndResolvedAlias()
    {
        const string userSid = "S-1-5-21-1000-1001-1002-1003";
        const string accountName = @"CONTOSO\alice";
        const string upnAlias = "alice@contoso.com";

        Assert.True(DirectStartupTaskBackend.IsCurrentUserId(userSid, userSid, accountName));
        Assert.True(DirectStartupTaskBackend.IsCurrentUserId(accountName, userSid, accountName));
        Assert.True(DirectStartupTaskBackend.IsCurrentUserId(
            upnAlias,
            userSid,
            accountName,
            accountToSidResolver: name => string.Equals(name, upnAlias, StringComparison.OrdinalIgnoreCase) ? userSid : null));
        Assert.False(DirectStartupTaskBackend.IsCurrentUserId(
            "S-1-5-21-0-0-0-99999",
            userSid,
            accountName,
            accountToSidResolver: _ => null));
        Assert.False(DirectStartupTaskBackend.IsCurrentUserId(
            string.Empty,
            userSid,
            accountName,
            accountToSidResolver: _ => null));
    }

    [Fact]
    public void Migration_ExplicitFastUpgradesActiveStandardRunAndRemovesOldRun()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{ExecutablePath}\" --startup --startup-source=run",
            BeforeDelete = () => Assert.NotNull(backend.Registration)
        };
        var service = CreateService(backend, run, preference: StartupMode.Standard, choice: StartupPreference.Fast);
        service.TryMigrateLegacyRegistration();
        Assert.Equal(1, backend.RegisterCount);
        Assert.NotNull(backend.Registration);
        Assert.Null(run.Value);
        Assert.Equal(StartupMode.ScheduledTask, service.Mode);
        Assert.True(service.IsEnabled());
    }

    [Fact]
    public void Migration_FailedTaskRegistrationPreservesExistingRun()
    {
        var backend = new FakeTaskBackend { RegisterResult = false };
        string command = $"\"{ExecutablePath}\" --startup --startup-source=run";
        var run = new FakeRunEntryStore { Value = command };
        var service = CreateService(backend, run, preference: StartupMode.Standard, choice: StartupPreference.Fast);
        service.TryMigrateLegacyRegistration();
        Assert.True(DirectStartupService.IsCommandOwnedBy(run.Value, ExecutablePath));
        Assert.Equal(StartupMode.Standard, service.Mode);
        Assert.Null(backend.Registration);
        Assert.Equal(0, run.DeleteCount);
        Assert.Equal(0, run.WriteCount);
        Assert.True(service.IsEnabled());
    }

    [Theory]
    [InlineData("--startup")]
    [InlineData("--startup --startup-source=run")]
    public void Automatic_PreservesHealthyLegacyRunDespiteOldModeMirror(string arguments)
    {
        string command = $"\"{ExecutablePath}\" {arguments}";
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore { Value = command };
        var service = CreateService(backend, run);
        service.TryMigrateLegacyRegistration();
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, run.WriteCount);
        Assert.Equal(command, run.Value);
        Assert.Equal(StartupMode.Standard, service.GetStatus().EffectiveMode);
        Assert.False(service.GetStatus().UsedFallback);
    }

    [Fact]
    public void ChoiceWhileOff_PersistsWithoutEnabling_AndSurvivesReconciliation()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore();
        StartupPreference saved = StartupPreference.Automatic;
        var service = new DirectStartupService(backend, run, () => ExecutablePath,
            logger: _ => { }, runEntryApprovedProvider: () => true,
            preferenceProvider: () => saved, preferenceWriter: value => saved = value);
        Assert.Equal(StartupRegistrationState.NotRegistered, service.ChangePreference(StartupPreference.Compatible).State);
        Assert.Equal(StartupPreference.Compatible, saved);
        Assert.Null(run.Value);
        Assert.Null(backend.Registration);
        Assert.True(service.Enable().IsEnabled);
        CreateService(backend, run, choice: saved).TryMigrateLegacyRegistration();
        Assert.NotNull(run.Value);
        Assert.Equal(0, backend.RegisterCount);
        Assert.True(service.ChangePreference(StartupPreference.Fast).IsEnabled);
        Assert.Null(run.Value);
        Assert.NotNull(backend.Registration);
        Assert.Equal(StartupPreference.Fast, saved);
        Assert.True(service.ChangePreference(StartupPreference.Compatible).IsEnabled);
        Assert.Null(backend.Registration);
        Assert.NotNull(run.Value);
        Assert.False(service.GetStatus().UsedFallback);
    }

    [Fact]
    public void FastTaskDeniedAfterAutomaticFallback_DoesNotHideFailureOrRemoveWorkingRun()
    {
        var backend = new FakeTaskBackend { RegisterResult = false, LastDenial = StartupTaskDenial.Register };
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run, preference: null);
        Assert.True(service.Enable().UsedFallback);
        var previous = run.Value;

        var change = service.ChangePreference(StartupPreference.Fast);
        var actual = service.GetStatus();
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, change.State);
        Assert.Equal(StartupTaskDenial.Register, change.TaskDenial);
        Assert.Equal(previous, run.Value);
        Assert.Equal(1, run.WriteCount);
        Assert.Equal(StartupPreference.Automatic, actual.Preference);
        Assert.Equal(StartupMode.Standard, actual.EffectiveMode);
        Assert.True(actual.UsedFallback);
        Assert.Equal("Settings.AutoStart.TaskRegisterDenied", DeskBox.ViewModels.SettingsViewModel
            .ResolveAutoStartStatusKey(actual.State, actual.UsedFallback, true, true, change.TaskDenial));
        Assert.Equal("Settings.AutoStart.Fallback", DeskBox.ViewModels.SettingsViewModel
            .ResolveAutoStartStatusKey(actual.State, actual.UsedFallback, false, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompatibleTaskDeletionDenied_RollsBackOnlyTheEntryWrittenByThisOperation(bool replaced)
    {
        const string other = "another installation";
        var run = new FakeRunEntryStore();
        var existing = CreatePreferredRegistration(ExecutablePath);
        var backend = new FakeTaskBackend
        {
            Registration = existing,
            DeleteResult = false,
            LastDenial = StartupTaskDenial.Remove,
            BeforeDelete = () => { if (replaced) run.Value = other; }
        };
        var service = CreateService(backend, run);
        var change = service.ChangePreference(StartupPreference.Compatible);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, change.State);
        Assert.Equal(StartupTaskDenial.Remove, change.TaskDenial);
        Assert.Same(existing, backend.Registration);
        Assert.Equal(replaced ? other : null, run.Value);
        Assert.Equal(replaced ? 0 : 1, run.DeleteCount);
        Assert.Equal(StartupPreference.Automatic, service.GetStatus().Preference);
        Assert.Equal("Settings.AutoStart.TaskRemoveDenied", DeskBox.ViewModels.SettingsViewModel
            .ResolveAutoStartStatusKey(StartupRegistrationState.Enabled, false, true, true, change.TaskDenial));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("legacy")]
    [InlineData("changed")]
    [InlineData("replaced")]
    [InlineData("unavailable")]
    public void CompatibleSwitch_RevalidatesBothTaskDefinitionsAfterRunWrite(string action)
    {
        var previous = CreatePreferredRegistration(ExecutablePath) with { Xml = "saved" };
        var backend = new FakeTaskBackend { Registration = previous };
        var run = new FakeRunEntryStore
        {
            AfterWrite = () =>
            {
                if (action == "legacy") backend.Legacy = previous with
                    { Enabled = false, TaskName = DirectStartupTaskBackend.LegacyTaskName };
                if (action == "disabled") backend.Registration = previous with { Enabled = false };
                if (action == "changed") backend.Registration = previous with { Xml = "changed" };
                if (action == "replaced") backend.Registration = previous with { TaskName = "replacement" };
                if (action == "unavailable") backend.ReadFailed = true;
            }
        };
        var result = CreateService(backend, run).ChangePreference(StartupPreference.Compatible);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, result.State);
        Assert.Equal(0, backend.DeleteCount);
        Assert.Null(run.Value);
        Assert.NotNull(backend.Registration);
        if (action == "disabled") Assert.False(backend.Registration.Enabled);
        if (action == "legacy") Assert.False(backend.Legacy!.Enabled);
    }

    [Fact]
    public void CompatibleSwitch_FailedReinspectionPreservesTheOnlyLegacyStartupLink()
    {
        var directory = Directory.CreateTempSubdirectory("DeskBox-legacy-run-");
        try
        {
            string link = Path.Combine(directory.FullName, "DeskBox.lnk");
            File.WriteAllText(link, "existing startup link");
            var backend = new FakeTaskBackend();
            var run = new FakeRunEntryStore { AfterWrite = () => backend.ReadFailed = true };
            var service = new DirectStartupService(backend, run, () => ExecutablePath,
                legacyShortcutPath: link, shortcutTargetReader: path => path == link ? ExecutablePath : null,
                logger: _ => { }, runEntryApprovedProvider: () => true, shortcutApprovedProvider: () => true);
            Assert.Equal(StartupRegistrationState.BlockedOrFailed,
                service.ChangePreference(StartupPreference.Compatible).State);
            Assert.Equal(1, run.WriteCount);
            Assert.Null(run.Value);
            Assert.Equal("existing startup link", File.ReadAllText(link));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void CompatibleSwitch_AHistoryUpdateIsNotAnEditToTheTask()
    {
        var previous = CreatePreferredRegistration(ExecutablePath);
        var backend = new FakeTaskBackend { Registration = previous };
        var run = new FakeRunEntryStore
        {
            AfterWrite = () => backend.Registration = previous with { LastResult = 0, LastRunLocal = DateTime.Now }
        };
        Assert.True(CreateService(backend, run).ChangePreference(StartupPreference.Compatible).IsEnabled);
        Assert.Equal(1, backend.DeleteCount);
        Assert.NotNull(run.Value);
    }

    [Fact]
    public void AccessDeniedClassification_UsesHresultNotTheLanguageOfTheDiagnostic()
    {
        Assert.True(DirectStartupTaskBackend.IsAccessDenied(
            new System.Runtime.InteropServices.COMException("arbitrary", unchecked((int)0x80070005))));
        Assert.True(DirectStartupTaskBackend.IsAccessDenied(new UnauthorizedAccessException()));
        Assert.False(DirectStartupTaskBackend.IsAccessDenied(new IOException("0x80070005")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another startup entry")]
    public void FastSwitch_ConcurrentRunChangeIsNeverUndone(string? changed)
    {
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var backend = new FakeTaskBackend { AfterRegister = () => run.Value = changed };
        var result = CreateService(backend, run).ChangePreference(StartupPreference.Fast);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, result.State);
        Assert.Equal(changed, run.Value);
        Assert.Equal(0, run.WriteCount);
        Assert.Equal(0, run.DeleteCount);
        Assert.Null(backend.Registration);
    }

    [Fact]
    public void FastSwitch_AnExternalTaskChangeCannotBeDeletedDuringRollback()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{ExecutablePath}\" --startup",
            BeforeDelete = () => backend.Registration = backend.Registration! with { Enabled = false },
            FailDelete = true
        };
        var result = CreateService(backend, run).ChangePreference(StartupPreference.Fast);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, result.State);
        Assert.False(backend.Registration!.Enabled);
        Assert.Equal(0, backend.DeleteCount);
        Assert.False(DirectStartupTaskBackend.MatchesReceipt(null, null));
        Assert.False(DirectStartupTaskBackend.MatchesReceipt("<old/>", "<new/>"));
        Assert.True(DirectStartupTaskBackend.MatchesReceipt("<same/>", "<same/>"));
    }

    [Fact]
    public void Compatible_FailedSwitchLeavesPreferredTaskAndPreference()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath), DeleteResult = false };
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run);
        var result = service.ChangePreference(StartupPreference.Compatible);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, result.State);
        Assert.Equal(StartupPreference.Automatic, service.GetStatus().Preference);
        Assert.NotNull(backend.Registration);
        Assert.Null(run.Value);
    }

    [Fact]
    public void Fast_RegistrationFailureKeepsPreviousRunAndPreference()
    {
        var backend = new FakeTaskBackend { RegisterResult = false };
        string old = $"\"{ExecutablePath}\" --startup";
        var run = new FakeRunEntryStore { Value = old };
        var service = CreateService(backend, run);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, service.ChangePreference(StartupPreference.Fast).State);
        Assert.Equal(StartupPreference.Automatic, service.GetStatus().Preference);
        Assert.Equal(old, run.Value);
        Assert.Equal(0, run.WriteCount);
    }

    [Fact]
    public void PreferenceCannotBypassDisabledTaskOrRun()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) with { Enabled = false } };
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run);
        Assert.Equal(StartupRegistrationState.DisabledByTaskScheduler,
            service.ChangePreference(StartupPreference.Compatible).State);
        Assert.Null(run.Value);
        backend.Registration = null;
        run.Value = $"\"{ExecutablePath}\" --startup";
        Assert.Equal(StartupRegistrationState.DisabledByUser,
            CreateService(backend, run, runEntryApproved: false).ChangePreference(StartupPreference.Fast).State);
        Assert.Null(backend.Registration);
    }

    [Fact]
    public void Migration_DoesNotEnableStartupForAnUnregisteredUser()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore();
        CreateService(backend, run).TryMigrateLegacyRegistration();
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, run.WriteCount);
    }

    [Fact]
    public void Migration_PreferredTaskWithoutLegacyTwinIsIdempotent()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) };
        var logs = new List<string>();
        var service = CreateService(backend, new FakeRunEntryStore(), logger: logs.Add);
        service.TryMigrateLegacyRegistration();
        service.TryMigrateLegacyRegistration();
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, backend.DeleteCount);
        Assert.DoesNotContain(logs, entry => entry.Contains("reconciled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Migration_RemovesLegacyTwinTaskAlongsidePreferredSidTask()
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(ExecutablePath),
            LegacyTwinPresent = true
        };
        var service = CreateService(backend, new FakeRunEntryStore());
        service.TryMigrateLegacyRegistration();
        Assert.Equal(1, backend.RegisterCount);
        Assert.False(backend.LegacyTwinPresent);
        Assert.True(service.IsEnabled());
    }

    [Fact]
    public void Enable_PrefersScheduledTaskEvenOnFreshInstall()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run, preference: null);
        StartupOperationResult result = service.Enable();
        Assert.Equal(StartupRegistrationState.Enabled, result.State);
        Assert.Equal(StartupMode.ScheduledTask, result.EffectiveMode);
        Assert.False(result.UsedFallback);
        Assert.Equal(1, backend.RegisterCount);
        Assert.Null(run.Value);
        Assert.Equal(0, run.WriteCount);
        Assert.Contains("--startup-source=scheduled-task", service.GetRunValue());
    }

    [Fact]
    public void Enable_TaskRegistrationFailureFallsBackToVerifiedStandardStartup()
    {
        var backend = new FakeTaskBackend { RegisterResult = false };
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run, preference: null);
        StartupOperationResult result = service.Enable();
        Assert.Equal(StartupRegistrationState.Enabled, result.State);
        Assert.True(result.IsEnabled);
        Assert.True(result.UsedFallback);
        Assert.Equal(StartupMode.Standard, result.EffectiveMode);
        Assert.Equal(1, run.WriteCount);
        Assert.Contains("--startup-source=run", run.Value, StringComparison.Ordinal);

        StartupOperationResult status = service.GetStatus();
        Assert.Equal(StartupRegistrationState.Enabled, status.State);
        Assert.Equal(StartupMode.Standard, status.EffectiveMode);
        Assert.True(status.UsedFallback);
    }

    [Fact]
    public void FastSwitch_RemovesOwnedRunOnlyAfterTaskRegistration()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{ExecutablePath}\" --startup",
            BeforeDelete = () => Assert.NotNull(backend.Registration)
        };
        Assert.True(CreateService(backend, run).ChangePreference(StartupPreference.Fast).IsEnabled);
        Assert.Null(run.Value);
        Assert.Equal(0, backend.DeleteCount);
    }

    [Theory]
    [InlineData("disabled-run")]
    [InlineData("disabled-link")]
    [InlineData("new-run")]
    public void FastSwitch_HonorsAConcurrentOptOutOrNewRegistrationBeforeRemovingLegacyEntries(string change)
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-fast-switch-");
        try
        {
            string link = Path.Combine(dir.FullName, "DeskBox.lnk");
            string? originalRun = change == "disabled-run" ? $"\"{ExecutablePath}\" --startup" : null;
            if (originalRun is null) File.WriteAllText(link, "legacy startup");
            bool approved = true;
            var run = new FakeRunEntryStore { Value = originalRun };
            var backend = new FakeTaskBackend
            {
                AfterRegister = () =>
                {
                    if (change == "new-run") run.Value = "another installation";
                    else approved = false;
                }
            };
            var service = new DirectStartupService(backend, run, () => ExecutablePath,
                legacyShortcutPath: link, shortcutTargetReader: path => path == link ? ExecutablePath : null,
                shortcutDelete: File.Delete, logger: _ => { },
                runEntryApprovedProvider: () => change != "disabled-run" || approved,
                shortcutApprovedProvider: () => change != "disabled-link" || approved);
            var result = service.ChangePreference(StartupPreference.Fast);
            Assert.Equal(1, backend.RegisterCount);
            Assert.False(result.IsEnabled);
            Assert.Null(backend.Registration);
            Assert.Equal(change == "new-run" ? "another installation" : originalRun, run.Value);
            if (originalRun is null) Assert.Equal("legacy startup", File.ReadAllText(link));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("replaced")]
    [InlineData("removed")]
    public void FastSwitch_RechecksTheLegacyTwinBeforeRegisteringTheScopedTask(string change)
    {
        var scoped = CreatePreferredRegistration(ExecutablePath) with { TaskName = "per-user" };
        var twin = scoped with { TaskName = DirectStartupTaskBackend.LegacyTaskName, Xml = "original" };
        var backend = new FakeTaskBackend { Registration = scoped, Legacy = twin };
        backend.AfterLegacyRead = () =>
        {
            backend.Legacy = change switch
            {
                "disabled" => twin with { Enabled = false, Xml = "disabled" },
                "replaced" => twin with { Xml = "updated" },
                _ => null
            };
        };
        var result = CreateService(backend, new FakeRunEntryStore()).ChangePreference(StartupPreference.Fast);
        Assert.False(result.IsEnabled);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, backend.DeleteCount);
        Assert.Same(scoped, backend.Registration);
        if (change == "disabled") Assert.False(backend.Legacy!.Enabled);
    }

    [Fact]
    public void FastSwitch_RunCleanupFailureRollsBackTaskAndPreservesRun()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{ExecutablePath}\" --startup",
            FailDelete = true
        };
        StartupOperationResult result = CreateService(backend, run).ChangePreference(StartupPreference.Fast);
        Assert.Equal(StartupRegistrationState.BlockedOrFailed, result.State);
        Assert.NotNull(run.Value);
        Assert.Null(backend.Registration);
        Assert.Equal(1, backend.DeleteCount);
    }

    [Fact]
    public void FastSwitch_SilentlyIgnoredRunRemovalDoesNotReportSuccess()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{ExecutablePath}\" --startup",
            IgnoreDelete = true
        };
        Assert.Equal(StartupRegistrationState.BlockedOrFailed,
            CreateService(backend, run).ChangePreference(StartupPreference.Fast).State);
        Assert.NotNull(run.Value);
        Assert.Null(backend.Registration);
    }

    [Fact]
    public void Enable_DoesNotOverwriteAnotherLiveInstallationTask()
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        };
        var run = new FakeRunEntryStore();
        Assert.Equal(StartupRegistrationState.PathMismatch, CreateService(backend, run).Enable().State);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, backend.DeleteCount);
        Assert.Null(run.Value);
    }

    [Fact]
    public void Enable_DoesNotCreateSecondStartupBesideAnotherLiveRun()
    {
        var backend = new FakeTaskBackend();
        string command = $"\"{Environment.SystemDirectory}\\cmd.exe\" /c exit";
        var run = new FakeRunEntryStore { Value = command };
        Assert.Equal(StartupRegistrationState.PathMismatch, CreateService(backend, run).Enable().State);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(command, run.Value);
    }

    [Fact]
    public void Enable_ReplacesAnOrphanedRunWithoutLeavingASecondEntry()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore
        {
            Value = $"\"{Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "DeskBox.exe")}\" --startup"
        };
        Assert.True(CreateService(backend, run).Enable().IsEnabled);
        Assert.NotNull(backend.Registration);
        Assert.Null(run.Value);
    }

    private static string MissingDeskBox() =>
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "DeskBox.exe");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Migration_RebindsMissingDeskBoxOnly(bool useTask)
    {
        string old = MissingDeskBox();
        var backend = new FakeTaskBackend { Registration = useTask ? CreatePreferredRegistration(old) : null };
        var run = new FakeRunEntryStore { Value = useTask ? null : $"\"{old}\" --startup" };
        var service = CreateService(backend, run);
        service.TryMigrateLegacyRegistration();
        service.TryMigrateLegacyRegistration();
        Assert.Equal(ExecutablePath, backend.Registration?.ExecutablePath);
        Assert.Null(run.Value);
        Assert.Equal(1, backend.RegisterCount);
        Assert.Equal(StartupRegistrationState.Enabled, service.GetState());
    }

    [Fact]
    public void Migration_MissingTaskDoesNotOverrideSavedOptOut()
    {
        var previous = CreatePreferredRegistration(MissingDeskBox());
        var backend = new FakeTaskBackend { Registration = previous };
        var service = new DirectStartupService(backend, new FakeRunEntryStore(), () => ExecutablePath,
            logger: _ => { }, savedPreference: () => false);
        service.TryMigrateLegacyRegistration();
        Assert.Same(previous, backend.Registration);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Migration_OrphanedUserShortcutHonorsApproval(bool approved)
    {
        string link = Path.GetTempFileName();
        string old = MissingDeskBox();
        try
        {
            var backend = new FakeTaskBackend();
            var service = new DirectStartupService(backend, new FakeRunEntryStore(), () => ExecutablePath,
                legacyShortcutPath: link, shortcutTargetReader: _ => old, shortcutDelete: File.Delete,
                logger: _ => { }, runEntryApprovedProvider: () => true, shortcutApprovedProvider: () => approved);
            service.TryMigrateLegacyRegistration();
            Assert.Equal(!approved, File.Exists(link));
            Assert.Equal(approved ? StartupRegistrationState.Enabled : StartupRegistrationState.DisabledByUser,
                service.GetState());
        }
        finally { File.Delete(link); }
    }

    [Fact]
    public void Migration_CleanPreferredTaskStillRemovesDeadRun()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) };
        var run = new FakeRunEntryStore { Value = $"\"{MissingDeskBox()}\" --startup" };
        CreateService(backend, run).TryMigrateLegacyRegistration();
        Assert.Null(run.Value);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, backend.DeleteCount);
    }

    [Fact]
    public void Migration_DisabledOrphanedLegacyTaskNeverOptsIn()
    {
        var legacy = CreatePreferredRegistration(MissingDeskBox()) with
        {
            Enabled = false, TaskName = DirectStartupTaskBackend.LegacyTaskName
        };
        var backend = new FakeTaskBackend { Registration = legacy, LegacyTwinPresent = true };
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var service = CreateService(backend, run);
        service.TryMigrateLegacyRegistration();
        Assert.Equal(StartupRegistrationState.DisabledByTaskScheduler, service.GetState());
        Assert.Same(legacy, backend.Registration);
        Assert.Null(run.Value);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Migration_RemovesOnlyTheEnabledTwin(bool sidEnabled)
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(ExecutablePath) with { Enabled = sidEnabled },
            Legacy = CreatePreferredRegistration(ExecutablePath) with
            {
                TaskName = DirectStartupTaskBackend.LegacyTaskName, Enabled = !sidEnabled
            }
        };
        var service = CreateService(backend, new FakeRunEntryStore());
        service.TryMigrateLegacyRegistration();
        Assert.False(backend.Registration!.Enabled);
        Assert.NotEqual(true, backend.Legacy?.Enabled);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(StartupRegistrationState.DisabledByTaskScheduler, service.GetState());
    }

    [Fact]
    public void Migration_StaleDisabledRunPreservesWindowsDecision()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) };
        string oldRun = $"\"{MissingDeskBox()}\" --startup";
        var run = new FakeRunEntryStore { Value = oldRun };
        var service = CreateService(backend, run, runEntryApproved: false);
        service.TryMigrateLegacyRegistration();
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.GetState());
        Assert.Equal(oldRun, run.Value);
        Assert.Null(backend.Registration);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Theory]
    [InlineData(@"C:\missing-other-application\something.exe")]
    [InlineData(@"\\offline\share\DeskBox.exe")]
    [InlineData("DeskBox.exe")]
    public void Migration_DoesNotAdoptAmbiguousTargets(string target)
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(target) };
        var service = CreateService(backend, new FakeRunEntryStore());
        service.TryMigrateLegacyRegistration();
        Assert.False(service.GetStatus().CanSwitchInstallation);
        Assert.False(service.SwitchInstallation(target).IsEnabled);
        Assert.False(service.Enable().IsEnabled);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void LiveInstallationSwitch_RequiresExactConfirmation(bool oldTask, bool mixed)
    {
        string old = MissingDeskBox();
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        try
        {
            File.WriteAllText(old, "fixture");
            var backend = new FakeTaskBackend
            {
                Registration = oldTask ? CreatePreferredRegistration(old) : CreatePreferredRegistration(ExecutablePath)
            };
            string? command = !mixed ? null : $"\"{(oldTask ? ExecutablePath : old)}\" --startup";
            var run = new FakeRunEntryStore { Value = command };
            var service = CreateService(backend, run);
            service.TryMigrateLegacyRegistration();
            StartupOperationResult status = service.GetStatus();
            Assert.Equal(mixed, status.IsEnabled);
            Assert.Equal(old, status.ConflictingExecutable);
            Assert.True(status.CanSwitchInstallation);
            Assert.Equal(StartupRegistrationState.PathMismatch, service.Enable().State);
            Assert.False(service.SwitchInstallation(MissingDeskBox()).IsEnabled);
            Assert.Equal(command, run.Value);
            Assert.Equal(0, backend.RegisterCount);
            Assert.True(service.SwitchInstallation(old).IsEnabled);
            Assert.Null(run.Value);
            Assert.Equal(ExecutablePath, backend.Registration?.ExecutablePath);
            Assert.Null(service.GetStatus().ConflictingExecutable);
        }
        finally
        {
            File.Delete(old);
            Directory.Delete(Path.GetDirectoryName(old)!);
        }
    }

    [Fact]
    public void Migration_PreservesWindowsOptOutAndRemovesBypassingTask()
    {
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) };
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var service = CreateService(backend, run, runEntryApproved: false);
        service.TryMigrateLegacyRegistration();
        Assert.Null(backend.Registration);
        Assert.NotNull(run.Value);
        Assert.Equal(0, run.WriteCount);
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.GetState());
        Assert.True(service.Enable().RequiresSystemSettings);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Fact]
    public void Migration_PreservesWindowsStartupFolderOptOutAndRemovesBypassingTask()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "DeskBoxStartupTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string shortcutPath = Path.Combine(tempDir, "DeskBox.lnk");
        try
        {
            File.WriteAllText(shortcutPath, "stub");
            var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(ExecutablePath) };
            var run = new FakeRunEntryStore();
            var service = new DirectStartupService(
                backend,
                run,
                () => ExecutablePath,
                legacyShortcutPath: shortcutPath,
                shortcutTargetReader: path => string.Equals(path, shortcutPath, StringComparison.OrdinalIgnoreCase)
                    ? ExecutablePath
                    : null,
                logger: _ => { },
                runEntryApprovedProvider: () => true,
                shortcutApprovedProvider: () => false);

            service.TryMigrateLegacyRegistration();
            Assert.Null(backend.Registration);
            Assert.True(File.Exists(shortcutPath));
            Assert.Equal(StartupRegistrationState.DisabledByUser, service.GetState());
            Assert.True(service.Enable().RequiresSystemSettings);
            Assert.Equal(0, backend.RegisterCount);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Migration_PreservesDisabledTaskAndRemovesBypassingRun()
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(ExecutablePath) with { Enabled = false }
        };
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var service = CreateService(backend, run);
        service.TryMigrateLegacyRegistration();
        Assert.Equal(StartupRegistrationState.DisabledByTaskScheduler, service.GetState());
        Assert.False(backend.Registration!.Enabled);
        Assert.Null(run.Value);
        Assert.Equal(0, backend.RegisterCount);
    }

    [Fact]
    public void Enable_ExplicitToggleCanReenableDisabledTask()
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(ExecutablePath) with { Enabled = false }
        };
        var service = CreateService(backend, new FakeRunEntryStore());
        Assert.False(service.IsEnabled());
        Assert.True(service.Enable().IsEnabled);
        Assert.True(backend.Registration!.Enabled);
        Assert.Equal(1, backend.RegisterCount);
    }

    [Theory]
    [InlineData("Settings")]
    [InlineData("LogonTrigger")]
    public void DisabledTaskOrTrigger_IsReportedAsDisabled(string elementName)
    {
        var document = System.Xml.Linq.XDocument.Parse(
            DirectStartupTaskBackend.BuildTaskXml(ExecutablePath, "S-1-5-21-1000"));
        System.Xml.Linq.XNamespace ns = document.Root!.Name.Namespace;
        document.Descendants(ns + elementName).Single()
            .SetElementValue(ns + "Enabled", "false");
        Assert.False(DirectStartupTaskBackend.ParseTaskXml(document.ToString()).Enabled);
    }

    [Fact]
    public void Disable_CleansOwnedSidTaskLegacyTwinAndRun()
    {
        var backend = new FakeTaskBackend
        {
            Registration = CreatePreferredRegistration(ExecutablePath),
            LegacyTwinPresent = true
        };
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var service = CreateService(backend, run);
        Assert.Equal(StartupRegistrationState.NotRegistered, service.Disable().State);
        Assert.Null(backend.Registration);
        Assert.False(backend.LegacyTwinPresent);
        Assert.Null(run.Value);
    }

    [Fact]
    public void Disable_PreservesTaskAndRunEntryOwnedByAnotherInstallation()
    {
        string foreignPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var backend = new FakeTaskBackend { Registration = CreatePreferredRegistration(foreignPath) };
        var run = new FakeRunEntryStore { Value = $"\"{foreignPath}\" /c exit" };
        CreateService(backend, run).Disable();
        Assert.Equal(0, backend.DeleteCount);
        Assert.Equal(0, run.DeleteCount);
        Assert.NotNull(backend.Registration);
        Assert.NotNull(run.Value);
    }

    [Fact]
    public void Factory_KeepsStoreOnItsManagedStartupTask()
    {
        Assert.IsType<StoreStartupService>(StartupServiceFactory.Create(
            new AppDistributionService(AppDistributionChannel.MicrosoftStore)));
        Assert.IsType<DirectStartupService>(StartupServiceFactory.Create(
            new AppDistributionService(AppDistributionChannel.Direct)));
    }

    [Fact]
    public void Enable_FallbackRestoresMissingRunWhenOrphanedWindowsOptOutPersistsAfterDisable()
    {
        bool approved = false;
        var backend = new FakeTaskBackend { RegisterResult = false };
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup --startup-source=run" };
        StartupMode? preference = StartupMode.Standard;
        var service = new DirectStartupService(
            backend,
            run,
            () => ExecutablePath,
            logger: _ => { },
            runEntryApprovedProvider: () => approved,
            modeProvider: () => preference,
            modeWriter: mode => preference = mode);

        Assert.Equal(StartupRegistrationState.NotRegistered, service.Disable().State);
        Assert.Null(run.Value);

        StartupOperationResult reenable = service.Enable();
        Assert.Equal(StartupRegistrationState.DisabledByUser, reenable.State);
        Assert.True(reenable.RequiresSystemSettings);
        Assert.Equal(1, run.WriteCount);
        Assert.Contains("--startup-source=run", run.Value, StringComparison.Ordinal);
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.GetState());

        approved = true;
        Assert.Equal(StartupRegistrationState.Enabled, service.GetState());
    }

    [Fact]
    public void Enable_StaleWindowsOptOutCannotBeBypassedByAvailableTaskScheduler()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore();
        var service = CreateService(backend, run, runEntryApproved: false);
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.Enable().State);
        Assert.Equal(0, backend.RegisterCount);
        Assert.True(DirectStartupService.IsCommandOwnedBy(run.Value, ExecutablePath));
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.GetState());
    }

    [Fact]
    public void Enable_DoesNotBypassWindowsRunOptOut()
    {
        var backend = new FakeTaskBackend();
        var run = new FakeRunEntryStore { Value = $"\"{ExecutablePath}\" --startup" };
        var service = CreateService(backend, run, runEntryApproved: false, preference: StartupMode.Standard);
        Assert.Equal(StartupRegistrationState.DisabledByUser, service.Enable().State);
        Assert.Equal(0, backend.RegisterCount);
        Assert.Equal(0, run.WriteCount);
    }

    [Fact]
    public void UnknownTaskState_PreventsCreatingADuplicateFallback()
    {
        var backend = new FakeTaskBackend { ReadFailed = true, RegisterResult = false };
        var run = new FakeRunEntryStore();
        Assert.False(CreateService(backend, run).Enable().IsEnabled);
        Assert.Null(run.Value);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(new byte[0], true)]
    [InlineData(new byte[] { 0x02, 0x00, 0x00, 0x00 }, true)]
    [InlineData(new byte[] { 0x06, 0x00, 0x00, 0x00 }, true)]
    [InlineData(new byte[] { 0x03, 0x00, 0x00, 0x00 }, false)]
    [InlineData(new byte[] { 0x07, 0x00, 0x00, 0x00 }, false)]
    public void IsStartupApprovedByteEnabled_ParsesWindowsApprovalStates(byte[]? raw, bool expected)
    {
        Assert.Equal(expected, DirectStartupService.IsStartupApprovedByteEnabled(raw));
    }

    [Theory]
    [InlineData(StartupTaskState.Enabled, StartupRegistrationState.Enabled)]
    [InlineData(StartupTaskState.EnabledByPolicy, StartupRegistrationState.Enabled)]
    [InlineData(StartupTaskState.DisabledByUser, StartupRegistrationState.DisabledByUser)]
    [InlineData(StartupTaskState.Disabled, StartupRegistrationState.NotRegistered)]
    [InlineData(StartupTaskState.DisabledByPolicy, StartupRegistrationState.BlockedOrFailed)]
    public void StoreStartupService_MapRequestedEnableState_NeverMisclassifiesFinalStatesAsPending(
        StartupTaskState requested,
        StartupRegistrationState expected)
    {
        StartupOperationResult result = StoreStartupService.MapRequestedEnableState(requested);
        Assert.Equal(expected, result.State);
        Assert.NotEqual(StartupRegistrationState.Pending, result.State);
    }

    private static DirectStartupService CreateService(
        IDirectStartupTaskBackend taskBackend,
        IDirectStartupRunEntryStore runStore,
        bool runEntryApproved = true,
        Action<string>? logger = null,
        StartupMode? preference = StartupMode.ScheduledTask,
        StartupPreference choice = StartupPreference.Automatic) =>
        new(
            taskBackend,
            runStore,
            () => ExecutablePath,
            logger: logger ?? (_ => { }),
            runEntryApprovedProvider: () => runEntryApproved,
            modeProvider: () => preference,
            modeWriter: mode => preference = mode,
            preferenceProvider: () => choice);

    private static DirectStartupTaskRegistration CreatePreferredRegistration(
        string executablePath) =>
        new(
            executablePath,
            DirectStartupTaskBackend.StartupArguments,
            "S-1-5-21-test",
            "S-1-5-21-test",
            "InteractiveToken",
            "LeastPrivilege",
            DirectStartupTaskBackend.InteractiveTaskPriority,
            Enabled: true,
            ExecutionTimeLimit: "PT0S",
            MultipleInstancesPolicy: "IgnoreNew",
            StartWhenAvailable: true,
            DisallowStartIfOnBatteries: false,
            StopIfGoingOnBatteries: false,
            RunOnlyIfIdle: false,
            TriggerDelay: string.Empty,
            RestartOnFailureInterval: "PT1M",
            RestartOnFailureCount: 3);

    private sealed class FakeTaskBackend : IDirectStartupTaskBackend
    {
        public string Error { get; set; } = "registration failed";
        public StartupTaskDenial LastDenial { get; set; }
        public Action? BeforeDelete { get; set; }
        public Action? AfterRegister { get; set; }

        public string LastError => Error;

        public bool ReadFailed { get; set; }

        public bool RegisterResult { get; set; } = true;
        public bool DeleteResult { get; set; } = true;
        public bool LegacyTwinPresent { get; set; }

        public int RegisterCount { get; private set; }

        public int DeleteCount { get; private set; }

        public DirectStartupTaskRegistration? Registration { get; set; }

        public DirectStartupTaskRegistration? Read() => Registration;

        public bool HasCurrentUserLegacyTask(string executablePath) => LegacyTwinPresent;

        public DirectStartupTaskRegistration? Legacy { get; set; }
        public Action? AfterLegacyRead { get; set; }
        public DirectStartupTaskRegistration? ReadLegacy()
        {
            var observed = Legacy ?? (LegacyTwinPresent
                ? CreatePreferredRegistration(ExecutablePath) with { TaskName = DirectStartupTaskBackend.LegacyTaskName }
                : null);
            AfterLegacyRead?.Invoke();
            return observed;
        }

        public bool TryDeleteEnabledTwin(DirectStartupTaskRegistration active, DirectStartupTaskRegistration disabled)
        {
            if (active == Legacy) Legacy = null;
            else Registration = disabled;
            return true;
        }

        public bool IsPreferred(
            DirectStartupTaskRegistration registration,
            string executablePath) =>
            registration.IsOwnedBy(executablePath) &&
            registration.Enabled &&
            string.Equals(
                registration.RunLevel,
                "LeastPrivilege",
                StringComparison.OrdinalIgnoreCase);

        public bool TryRegister(string executablePath)
        {
            RegisterCount++;
            if (RegisterResult)
            {
                Registration = CreatePreferredRegistration(executablePath);
                LegacyTwinPresent = false;
                AfterRegister?.Invoke();
            }

            return RegisterResult;
        }

        public bool TryDelete(string? ownedExecutablePath = null)
        {
            DeleteCount++;
            BeforeDelete?.Invoke();
            if (!DeleteResult) return false;
            Registration = null;
            LegacyTwinPresent = false;
            return true;
        }

        public bool TryRestore(DirectStartupTaskRegistration registration)
        {
            Registration = registration;
            return true;
        }
    }

    private sealed class FakeRunEntryStore : IDirectStartupRunEntryStore
    {
        public string? Value { get; set; }
        public bool FailDelete { get; set; }
        public bool IgnoreDelete { get; set; }
        public bool FailWrite { get; set; }
        public bool IgnoreWrite { get; set; }
        public Action? AfterWrite { get; set; }
        public Action? BeforeDelete { get; set; }

        public int WriteCount { get; private set; }

        public int DeleteCount { get; private set; }

        public string? Read() => Value;

        public void Write(string commandLine)
        {
            WriteCount++;
            if (FailWrite) throw new IOException("Run entry is locked");
            if (IgnoreWrite) return;
            Value = commandLine;
            AfterWrite?.Invoke();
        }

        public void Delete()
        {
            BeforeDelete?.Invoke();
            if (FailDelete) throw new IOException("Run entry is locked");
            DeleteCount++;
            if (IgnoreDelete) return;
            Value = null;
        }
    }
}
