using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Distribution;
using System.Text.Json;

namespace DeskBox.Tests;

public sealed class ReleaseChannelProfileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dbx-profile-").FullName;
    private string Direct => Path.Combine(_root, "direct");
    private string Store => Path.Combine(_root, "store");
    private ChannelRegistry Catalog => new(Path.Combine(_root, "control"));

    private static string Put(string root, string name, string value)
    {
        string file = Path.Combine(root, "data", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, value);
        return file;
    }

    private ChannelMigrationOutcome Import(bool approve = true, bool activate = true, int ceiling = SettingsMigrationPipeline.CurrentSchemaVersion) =>
        ChannelMigrationService.RunDirectStartupImportFromStore(Direct, Store, true, "en-US",
            (_, _) => approve, () => true, maxSupportedSchemaVersion: ceiling, awaitActivation: !activate);

    [Fact]
    public void DirectImport_DoesNotPublishOnLockedCriticalFile()
    {
        string original = Put(Direct, "settings.json", """{"schemaVersion":22,"marker":"original"}""");
        Put(Store, "settings.json", """{"schemaVersion":22,"marker":"other"}""");
        var file = Put(Store, "quick-capture/attachments/photo.jpg", "photo");
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Import());
        Assert.Contains("original", File.ReadAllText(original));
        Assert.False(File.Exists(Path.Combine(Direct, ProfileDocuments.PendingName)));
        var outcome = Import();
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, outcome.Kind);
        Assert.Contains("original", File.ReadAllText(Path.Combine(outcome.BackupDirectory!, "settings.json")));
        Assert.Contains("other", File.ReadAllText(original));
        Assert.Equal("photo", File.ReadAllText(Path.Combine(Direct, "data/quick-capture/attachments/photo.jpg")));
    }

    [Fact]
    public void ContentRevision_CatchesIndependentData_IgnoresAutomaticCheckAndMtimes()
    {
        string settings = Put(Store, "settings.json", """{"schemaVersion":22,"lastUpdateCheckAt":"2020-01-01T00:00:00Z"}""");
        string photo = Put(Store, "quick-capture/attachments/photo.jpg", "old");
        var result = Import();
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, result.Kind);
        var stamp = ProfileDocuments.Stamp(Direct)!;
        File.SetLastWriteTimeUtc(photo, DateTime.UtcNow.AddDays(7));
        File.WriteAllText(settings, """{"lastUpdateCheckAt":"2026-12-25T00:00:00Z","schemaVersion":22}""");
        Assert.Equal(ChannelMigrationOutcomeKind.None, Import().Kind);
        string local = Put(Direct, "quick-capture/attachments/photo.jpg", "edited here");
        File.WriteAllText(photo, "new");
        File.SetLastWriteTimeUtc(photo, DateTime.UtcNow.AddDays(-30));
        var relation = ProfileTransfer.Compare(ProfileFingerprint.Observe(Store), ProfileFingerprint.Observe(Direct));
        Assert.Equal(ProfileRelation.Diverged, relation);
        Assert.Equal(ChannelMigrationOutcomeKind.DeclinedByUser, Import(approve: false).Kind);
        Assert.Equal("edited here", File.ReadAllText(local));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Import().Kind);
        File.WriteAllText(photo, "updated again");
        result = Import();
        Assert.Equal("updated again", File.ReadAllText(local));
        Assert.Equal("edited here", File.ReadAllText(Path.Combine(result.BackupDirectory!, "quick-capture/attachments/photo.jpg")));
        Assert.True(ProfileDocuments.Stamp(Direct)!.Revision > stamp.Revision);
    }

    [Fact]
    public void FutureSource_WaitsWithoutSeeding_ThenResumesWhenReaderCatchesUp()
    {
        Put(Store, "settings.json", """{"schemaVersion":23}""");
        var skipped = Import(ceiling: 22);
        Assert.True(skipped.RequiresSource);
        Assert.Equal(ChannelMigrationOutcomeKind.SkippedNewerSchema, skipped.Kind);
        Assert.Equal(Store, ProfileDocuments.Stamp(Direct)!.WaitingFor);
        Assert.False(Directory.Exists(Path.Combine(Direct, "data")));
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, Import().Kind);
        Assert.Null(ProfileDocuments.Stamp(Direct)!.WaitingFor);
    }

    [Theory]
    [InlineData("settings.json", "schemaVersion", 999)]
    [InlineData("settings.json.bak", "schemaVersion", 999)]
    [InlineData("widget-layout.json", "schemaVersion", 999)]
    [InlineData("desktop-organization-history.json", "version", 999)]
    [InlineData("quick-capture/quick-capture.json", "version", 999)]
    [InlineData("widgets/t1/todo.json", "version", 999)]
    [InlineData("glance/widgets/g1.json", "version", 999)]
    [InlineData("clipboard/clipboard.json", "version", 999)]
    public void Compatibility_DoesNotLetImportedSettingsHideANewerDocument(string file, string key, int version)
    {
        var content = "{\"" + key + "\":" + version + "}";
        string path = Put(Direct, file, content);
        Put(Store, "settings.json", """{"schemaVersion":20}""");
        using var startup = new ProfileSession(Catalog, Direct, AppDistributionChannel.Direct, "test");
        Assert.Throws<ProfileVersionException>(() => startup.Prepare(Path.Combine(_root, "recovery")));
        Assert.Throws<ProfileVersionException>(() => Import());
        Assert.Equal(content, File.ReadAllText(path));
        Assert.False(startup.Ready);
    }

    [Fact]
    public void FailedActivation_RestoresPreviousProfileAndPreservesBothCopies()
    {
        string path = Put(Direct, "settings.json", """{"schemaVersion":19,"marker":"old"}""");
        string source = Put(Store, "settings.json", """{"schemaVersion":22,"marker":"source"}""");
        var receipt = Import(activate: false).Pending!;
        Assert.Contains("source", File.ReadAllText(path));
        Put(Direct, "post-load.txt", "unfinished");
        StoreProfileUpgrade.RecoverTransfer(Direct);
        StoreProfileUpgrade.RecoverTransfer(Direct);
        Assert.Contains("old", File.ReadAllText(path));
        Assert.Contains("source", File.ReadAllText(source));
        Assert.Single(Directory.GetFiles(Direct, "post-load.txt", SearchOption.AllDirectories));
        Assert.ThrowsAny<IOException>(() => ProfileTransfer.Confirm(Direct, receipt));
    }

    [Fact]
    public void InterruptedFirstImport_NeverPromotesAnUnconfirmedProfile()
    {
        Put(Store, "settings.json", """{"schemaVersion":22}""");
        Assert.NotNull(Import(activate: false).Pending);
        StoreProfileUpgrade.RecoverTransfer(Direct);
        Assert.False(Directory.Exists(Path.Combine(Direct, "data")));
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, Import().Kind);
    }

    [Fact]
    public void CommitReceiptWinsEvenIfCrashPreventsMarkerRemoval()
    {
        Put(Store, "settings.json", """{"schemaVersion":22}""");
        var pending = Import(activate: false).Pending!;
        ProfileDocuments.Save(Direct, pending.Proposed);
        StoreProfileUpgrade.RecoverTransfer(Direct);
        Assert.True(File.Exists(Path.Combine(Direct, "data/settings.json")));
        Assert.False(File.Exists(Path.Combine(Direct, ProfileDocuments.PendingName)));
    }

    [Fact]
    public async Task ExclusiveAcrossSessionsAndProfiles_AndBuildCheckpointRunsOnlyBeforeFirstLoad()
    {
        var settings = Put(Direct, "settings.json", """{"schemaVersion":19}""");
        var recovery = Path.Combine(_root, "recovery");
        using (var session = new ProfileSession(Catalog, Direct, AppDistributionChannel.Direct, "v23"))
        {
            Assert.ThrowsAny<IOException>(() => new ProfileSession(Catalog, Store, AppDistributionChannel.MicrosoftStore, "v23"));
            Assert.ThrowsAny<IOException>(() => new ProfileSession(new ChannelRegistry(Path.Combine(_root, "userB")),
                Direct, AppDistributionChannel.Direct, "v23"));
            session.Prepare(recovery);
            Assert.NotNull(session.SafetySnapshot);
            using var archive = System.IO.Compression.ZipFile.OpenRead(session.SafetySnapshot);
            using var stream = archive.GetEntry("data/settings.json")!.Open();
            Assert.Equal(19, JsonDocument.Parse(stream).RootElement.GetProperty("schemaVersion").GetInt32());
            var service = new SettingsService(Path.GetDirectoryName(settings)!);
            await service.LoadAsync();
            session.Complete(service, ChannelMigrationOutcome.None);
            Assert.True(session.Ready);
            using var document = JsonDocument.Parse(File.ReadAllText(settings));
            Assert.Equal(22, document.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion,
                document.RootElement.GetProperty("settingsWriterSchema").GetInt32());
        }
        using var again = new ProfileSession(Catalog, Direct, AppDistributionChannel.Direct, "v23");
        again.Prepare(recovery);
        Assert.Null(again.SafetySnapshot);
    }

    [Fact]
    public void OnlySelectedEditionCanStartInBackgroundAndMissingEditionDoesNotLockUserOut()
    {
        Catalog.Select(AppDistributionChannel.MicrosoftStore);
        Catalog.Acknowledge(AppDistributionChannel.Direct, Direct, "one");
        var state = Catalog.Read();
        Assert.Equal("Store", state.Preferred);
        Assert.False(ChannelRegistry.CanStartUnattended(state, AppDistributionChannel.Direct, _ => true));
        Assert.True(ChannelRegistry.CanStartUnattended(state, AppDistributionChannel.MicrosoftStore, _ => true));
        Assert.True(ChannelRegistry.CanStartUnattended(state, AppDistributionChannel.Direct, _ => false));
        Catalog.Select(null);
        Assert.True(ChannelRegistry.CanStartUnattended(Catalog.Read(), AppDistributionChannel.Direct, _ => true));
        Assert.Throws<NotSupportedException>(() => Catalog.Select(AppDistributionChannel.Steam));
        Assert.Equal(AppUpdateDeliveryKind.External, ReleaseChannels.Get(AppDistributionChannel.Steam).Updates);
        var reserved = new AppDistributionService(AppDistributionChannel.Steam, false, null);
        // A Store binary always binds its platform adapter even if a caller
        // supplies a different channel. Neither route may create a Direct updater.
        var expected = AppDistributionService.Current.IsMicrosoftStore
            ? AppUpdateDeliveryKind.MicrosoftStore : AppUpdateDeliveryKind.External;
        Assert.Equal(expected, AppUpdateServiceFactory.Create(reserved).DeliveryKind);
        var owner = new PrimaryInstanceOwnerInfo(AppDistributionChannel.Steam, 1, Store, "launcher", "exit");
        Assert.True(PrimaryInstanceOwnerInfo.TryParsePayload(owner.FormatPayload(), out var parsed));
        Assert.Equal(AppDistributionChannel.Steam, parsed!.Channel);
    }

    [Theory]
    [InlineData("Scoop", @"D:\Tools\DeskBox", "Scoop")]
    [InlineData("", @"D:\scoop\apps\deskbox\current", "Scoop")]
    [InlineData("WinGet", @"D:\Tools", "WinGet")]
    [InlineData("Direct", @"D:\SteamLibrary\steamapps\common\DeskBox", "Independent")]
    [InlineData("something-else", @"D:\fork", "Independent")]
    [InlineData("Rollback", @"D:\DeskBox", "Rollback")]
    public void ExternalOwnershipCannotBecomeAnInAppInstall(string owner, string root, string expected)
    {
        var parsed = InstallationIdentity.ParseOwner(owner, root);
        Assert.Equal(expected, parsed.ToString());
        Assert.False(new InstallationIdentity(parsed, InstallScope.CurrentUser, root, "x64", "test", true).CanSelfUpdate);
    }

    [Fact]
    public void CleanupRequiresUnmodifiedReceiptAndExcludesAllOtherChannelRoots()
    {
        var local = Path.Combine(_root, "local");
        var user = Path.Combine(_root, "user");
        string file = Put(Direct, "settings.json", "{}");
        ProfileOwnership.Retire(Direct, Store);
        Assert.True(ProfileOwnership.MayClean(Direct, Store, false, local, user, false));
        ChannelRegistry.ForUser(user).Acknowledge(AppDistributionChannel.MicrosoftStore, Direct, "active");
        Assert.False(ProfileOwnership.MayClean(Direct, Store, false, local, user, false));
        File.WriteAllText(file, """{"marker":"changed"}""");
        Assert.False(ProfileOwnership.MayClean(Direct, Store, false, local, Path.Combine(_root, "second"), false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoreRetainsRulesAndNeverReplaysMachineBoundCommands(bool portable)
    {
        var file = Put(Direct, "settings.json",
            """{"desktopAutoOrganizationEnabled":true,"desktopAutoOrganizationMasterEnabled":true,"desktopAutoOrganizePublicShortcuts":true,"desktopShortcutAutoUpdateEnabled":true,"desktopOrganizationRules":[{"targetWidgetId":"test"}]}""");
        var command = Put(Direct, "desktop-organization-recovery.json", "{}");
        string history = Put(Direct, "desktop-organization-history.json", "{}");
        var now = DateTimeOffset.UtcNow;
        ProfileConsent.PrepareRestore(Path.GetDirectoryName(file)!, portable, now);
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(!portable, doc.RootElement.GetProperty("desktopAutoOrganizationMasterEnabled").GetBoolean());
        Assert.Equal(!portable, doc.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
        Assert.Equal(!portable, doc.RootElement.GetProperty("desktopShortcutAutoUpdateEnabled").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("desktopOrganizationRules").GetArrayLength());
        Assert.False(File.Exists(command));
        Assert.Equal(!portable, File.Exists(history));
        if (!portable)
            Assert.Equal(now, doc.RootElement.GetProperty("desktopPublicShortcutsBaselineUtc").GetDateTimeOffset());
    }

    [Fact]
    public void DuringCopySourceEditsAbortTheTransfer()
    {
        string file = Put(Store, "settings.json", """{"schemaVersion":22,"marker":"before"}""");
        string old = Put(Direct, "settings.json", """{"schemaVersion":22,"marker":"local"}""");
        var source = ProfileFingerprint.Observe(Store);
        var target = ProfileFingerprint.Observe(Direct);
        File.WriteAllText(file, """{"schemaVersion":22,"marker":"changed"}""");
        Assert.ThrowsAny<IOException>(() => ProfileTransfer.Publish(Store, Direct, source, target, null, null));
        Assert.Contains("local", File.ReadAllText(old));
        Assert.Empty(Directory.GetDirectories(Direct, ".channel-stage-*"));
    }

    [Fact]
    public void OnlyFirstConfirmationAdoptsTheNewProfileAfterHandoff()
    {
        Put(Store, "settings.json", """{"schemaVersion":23,"marker":"store"}""");
        var receipt = Import(activate: false).Pending!;
        Assert.Null(ProfileDocuments.Stamp(Direct)?.CommittedTransfer);
        ProfileTransfer.Confirm(Direct, receipt);
        Assert.Equal(receipt.Token, ProfileDocuments.Stamp(Direct)!.CommittedTransfer);
        Assert.ThrowsAny<IOException>(() => ProfileTransfer.Confirm(Direct, receipt));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Import().Kind);
    }

    [Fact]
    public void SwitchingBackDoesNotOfferAnOlderSourceUntilItReallyChanges()
    {
        Put(Direct, "settings.json", """{"schemaVersion":23,"marker":"first"}""");
        var source = ProfileFingerprint.Observe(Direct);
        var receipt = ProfileTransfer.Publish(Direct, Store, source, null, null, null);
        ProfileTransfer.Confirm(Store, receipt);
        Put(Direct, "quick-capture/attachments/added.txt", "later");
        Assert.Equal(ProfileRelation.Identical, ProfileTransfer.Compare(
            ProfileFingerprint.Observe(Store), ProfileFingerprint.Observe(Direct)));
        Put(Store, "quick-capture/attachments/different.txt", "also edited");
        Assert.Equal(ProfileRelation.Diverged, ProfileTransfer.Compare(
            ProfileFingerprint.Observe(Store), ProfileFingerprint.Observe(Direct)));
    }

    [Fact]
    public void PendingDesktopRecoveryCannotBeCopiedIntoAnotherEdition()
    {
        Put(Store, "settings.json", "{}");
        Put(Store, "desktop-organization-recovery.json", "{}");
        Assert.ThrowsAny<IOException>(() => Import());
        Assert.False(Directory.Exists(Path.Combine(Direct, "data")));
    }

    [Fact]
    public void UnregisteredInstallationDoesNotGainUpgradeAuthorityByFileName()
    {
        var unregistered = new InstallationIdentity(InstallOwner.Direct, InstallScope.Unregistered, _root, "x64", "1", false);
        Assert.False(unregistered.CanSelfUpdate);
        Assert.True((unregistered with { Scope = InstallScope.AllUsers, Registered = true }).CanSelfUpdate);
        Assert.False((unregistered with { Scope = InstallScope.Platform, Registered = true }).CanSelfUpdate);
    }

    [Fact]
    public void IndependentStartMustBeExplicitAndReviewCanBeRequestedAgain()
    {
        Put(Store, "settings.json", """{"schemaVersion":23}""");
        Assert.True(Import(ceiling: 22).RequiresSource);
        ChannelMigrationService.AcceptIndependentProfile(Direct);
        Assert.Equal(ChannelMigrationOutcomeKind.None, Import().Kind);
        Assert.False(Directory.Exists(Path.Combine(Direct, "data")));
        Put(Direct, "settings.json", """{"schemaVersion":22}""");
        var reviewed = ChannelMigrationService.RunDirectStartupImportFromStore(
            Direct, Store, true, "zh-CN", (_, _) => true, () => true, review: true);
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, reviewed.Kind);
        Assert.True(File.Exists(Path.Combine(reviewed.BackupDirectory!, "settings.json")));
    }

    [Fact]
    public void DetectNewFilesEvenWhenCleanupReceiptAndDirectoryStillExist()
    {
        var user = Path.Combine(_root, "user");
        var local = Path.Combine(_root, "local");
        Put(Direct, "settings.json", "{}");
        ProfileOwnership.Retire(Direct, Store);
        File.WriteAllText(Path.Combine(Direct, "data", "new.txt"), "user added");
        Assert.False(ProfileOwnership.MayClean(Direct, Store, false, local, user, false));
        Assert.True(File.Exists(Path.Combine(Direct, "data", "new.txt")));
    }

    [Fact]
    public void InvalidActivePointerNeverAuthorizesDefaultProfileCreation()
    {
        string local = Directory.CreateDirectory(Path.Combine(_root, "local")).FullName;
        string user = Directory.CreateDirectory(Path.Combine(_root, "user")).FullName;
        string dir = Directory.CreateDirectory(Path.Combine(local, "DeskBox")).FullName;
        var pointer = Path.Combine(dir, AppDataRootBootstrapStore.BootstrapFileName);
        File.WriteAllText(pointer, "{");
        Assert.Equal(AppDataRootBootstrapState.CustomRootOfflineOrUnavailable,
            AppDataRootBootstrapStore.Resolve(false, local, user, false).State);
        Assert.False(Directory.Exists(Path.Combine(dir, "data")));
    }

    [Fact]
    public void SwitchingProfilesDoesNotReplayTheSameHandoffInReverse()
    {
        Put(Direct, "settings.json", """{"schemaVersion":23,"marker":"local"}""");
        Put(Store, "settings.json", """{"schemaVersion":23,"marker":"other"}""");
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, Import().Kind);
        Put(Direct, "settings.json", """{"schemaVersion":23,"marker":"changed-local"}""");
        var outcome = ChannelMigrationService.RunStoreStartupMigration(Direct, Store, Direct + "-recovery",
            Store + "-recovery", true, "en-US", (_, _) => true, () => true, p => p);
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer, outcome.Kind);
        Assert.Equal(ChannelMigrationOutcomeKind.None, Import().Kind);
        Assert.True(ProfileDocuments.Stamp(Store)!.Revision > ProfileDocuments.Stamp(Direct)!.Revision);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("WinGet", true)]
    [InlineData("Scoop", true)]
    [InlineData("Direct", true)]
    [InlineData("Rollback", false)]
    [InlineData("Independent", false)]
    [InlineData("Steam", false)]
    [InlineData("Future", false)]
    public void IsolatedRegistrationsCannotSuppressStoreStartup(string? marker, bool available)
    {
        bool eligible = InstallationIdentity.CanBePreferredDirect(marker, Direct);
        Assert.Equal(available, eligible);
        var preferences = new ChannelPreference { Preferred = "Direct" };
        Assert.Equal(!available, ChannelRegistry.CanStartUnattended(preferences,
            AppDistributionChannel.MicrosoftStore, _ => eligible));
    }

    [Theory]
    [InlineData("drawing.tmp")]
    [InlineData("config.json.bak")]
    public void AttachmentNamesAreNeverTreatedAsStoreSidecars(string leaf)
    {
        Put(Store, "settings.json", "{}");
        Put(Store, "quick-capture/attachments/config.json", "also a user file");
        string name = "quick-capture/attachments/" + leaf;
        Put(Store, name, "first");
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, Import().Kind);
        Put(Store, name, "second");
        Assert.Equal(ChannelMigrationOutcomeKind.ImportedFromStoreToDirect, Import().Kind);
        Assert.Equal("second", File.ReadAllText(Path.Combine(Direct, "data", name)));
    }

    [Fact]
    public async Task AValidLayoutCannotHideTheOnlyUsableSettingsBackupDuringUpgrade()
    {
        Put(Direct, "settings.json.bak", """{"schemaVersion":22}""");
        Put(Direct, "widget-layout.json", """{"schemaVersion":3,"layout":{"widgets":[]}}""");
        var storage = new DeskBoxDataBackupService(Direct, Direct + "-Recovery");
        string? snapshot = await storage.CreateUpgradeCheckpointAsync();
        Assert.NotNull(snapshot);
        Assert.True(Directory.Exists(snapshot));
        Assert.Equal("""{"schemaVersion":22}""", File.ReadAllText(Path.Combine(snapshot, "settings.json.bak")));
        Assert.True(File.Exists(Path.Combine(snapshot, "widget-layout.json")));
    }

    [Theory]
    [InlineData(22, true, false)]
    [InlineData(23, false, true)]
    [InlineData(24, false, true)]
    public async Task PublicOnlyAndPersonalLegacyOptionsSurviveIndependentSchemaUpgrades(int schema, bool personal, bool shared)
    {
        string settings = Put(Direct, "settings.json", schema == 22
            ? """{"schemaVersion":22,"desktopAutoOrganizationEnabled":true}"""
            : $$"""{"schemaVersion":{{schema}},"desktopAutoOrganizationEnabled":false,"desktopAutoOrganizationMasterEnabled":true,"desktopAutoOrganizePersonal":false,"desktopAutoOrganizePublicShortcuts":true}""");
        for (int i = 0; i < 2; i++)
        {
            var service = new SettingsService(Path.GetDirectoryName(settings)!);
            await service.LoadAsync();
            Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, service.Settings.SchemaVersion);
            Assert.True(service.Settings.DesktopAutoOrganizationEnabled);
            Assert.Equal(personal, service.Settings.DesktopAutoOrganizePersonal);
            Assert.Equal(shared, service.Settings.DesktopAutoOrganizePublicShortcuts);
            Assert.True(await service.SaveCheckedAsync());
            using var saved = JsonDocument.Parse(File.ReadAllText(settings));
            Assert.Equal(personal, saved.RootElement.GetProperty("desktopAutoOrganizationEnabled").GetBoolean());
        }
    }

    [Fact]
    public void BackgroundPreferenceIsResolvedBeforeTheCommonMutex()
    {
        string app = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.xaml.cs"));
        int gate = app.IndexOf("if (isUnattendedChannelLaunch) YieldToPreferredChannelBeforeMutex();", StringComparison.Ordinal);
        int mutex = app.IndexOf("SingleInstanceAndActivationInterop.CreateOrOpenSingleInstanceMutex(", StringComparison.Ordinal);
        Assert.True(gate >= 0 && mutex > gate);
        foreach (var chosen in new[] { AppDistributionChannel.MicrosoftStore, AppDistributionChannel.Direct })
        {
            var preference = new ChannelPreference { Preferred = ReleaseChannels.Get(chosen).Name };
            var competitors = ReleaseChannels.All.Where(c => c.Available &&
                ChannelRegistry.CanStartUnattended(preference, c.Id, _ => true));
            Assert.Equal(chosen, Assert.Single(competitors).Id);
        }
    }

    [Fact]
    public void ReservedEditionCannotPublishOrBeMisidentifiedAsDirect()
    {
        Put(Store, "settings.json", "{}");
        Assert.Null(ChannelCoexistenceService.ClassifyExecutableChannel(@"D:\SteamLibrary\steamapps\common\DeskBox\DeskBox.exe"));
        Assert.Null(ChannelCoexistenceService.ClassifyExecutableChannel(@"D:\WindowsApps\Other_Product\DeskBox.exe"));
        Assert.Throws<NotSupportedException>(() => ProfileTransfer.Publish(Store, Direct,
            ProfileFingerprint.Observe(Store), null, null, null, AppDistributionChannel.Steam));
        Assert.False(Directory.Exists(Direct));
    }

    [Fact]
    public void PreferredEditionDisplaysAValidatedPackageVersion()
    {
        const string prefix = AppDistributionService.StorePackageFamilyPrefix;
        Assert.Equal("1.6.5", ReleaseChannels.PackageVersion(prefix + "1.6.5.0_x64__9wrwyy7mdh7s8"));
        Assert.Equal("1.7.0.12", ReleaseChannels.PackageVersion(prefix + "1.7.0.12_arm64__9wrwyy7mdh7s8"));
        Assert.Null(ReleaseChannels.PackageVersion(prefix + "bad_x64__publisher"));
        Assert.Null(ReleaseChannels.PackageVersion("AnotherPackage_1.2.3.4_x64__publisher"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticArchiveInTrustedPathAlsoRequiresLocalDesktopConsent(bool sameMachine)
    {
        string settings = Put(Direct, "settings.json",
            """{"schemaVersion":23,"desktopAutoOrganizationEnabled":false,"desktopAutoOrganizationMasterEnabled":true,"desktopAutoOrganizePersonal":false,"desktopAutoOrganizePublicShortcuts":true}""");
        var backups = new DeskBoxDataBackupService(Direct, Direct + "-Recovery");
        var path = await backups.CreateAutomaticSnapshotNowAsync();
        Assert.NotNull(path);
        using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("manifest.json")!;
            System.Text.Json.Nodes.JsonObject manifest;
            using (var content = entry.Open())
                manifest = System.Text.Json.Nodes.JsonNode.Parse(content)!.AsObject();
            Assert.False(string.IsNullOrWhiteSpace(manifest["localDesktopApproval"]?.GetValue<string>()));
            if (!sameMachine)
            {
                manifest["localDesktopApproval"] = "invalid-machine-proof";
                entry.Delete();
                using var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open());
                writer.Write(manifest.ToJsonString());
            }
        }
        await backups.PrepareRestoreAsync(path);
        Assert.True(await backups.ConfirmPendingFullRestoreAsync());
        Assert.True((await backups.ApplyPendingRestoreAsync()).Succeeded);
        using var document = JsonDocument.Parse(File.ReadAllText(settings));
        Assert.Equal(sameMachine, document.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
        Assert.Equal(sameMachine, document.RootElement.GetProperty("desktopAutoOrganizationMasterEnabled").GetBoolean());
        Assert.Null(ProfileConsent.CreateLocalApproval("manual", "test"));
        Assert.Null(ProfileConsent.CreateLocalApproval("cloud", "test"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
