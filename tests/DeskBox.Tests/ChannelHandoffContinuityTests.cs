using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class ChannelHandoffContinuityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-Handoff-").FullName;
    private string Local => Path.Combine(_root, "Local");
    private string Direct => Path.Combine(Local, "DeskBox");
    private string Store => Path.Combine(_root, ".deskbox");
    private string Old => Path.Combine(_root, "DeskBox", ".appdata");
    private const string Source = """{"schemaVersion":22,"name":"direct"}""";
    private const string LocalData = """{"schemaVersion":22,"name":"store"}""";

    private DeskBoxDataPathService Paths(bool store = true) => new(null, store, Local, _root, true, true, false);

    private static string Put(string root, string text, string file = "data/settings.json")
    {
        var path = Path.GetFullPath(Path.Combine(root, file));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Read(string root) => File.ReadAllText(Path.Combine(root, "data/settings.json"));

    private ChannelMigrationService.StoreMigrationPlan Preflight() =>
        ChannelMigrationService.PreflightStoreSwitch(Paths(), null, () => null);

    private ChannelMigrationOutcome Switch(ChannelMigrationService.StoreMigrationPlan? plan = null, bool activate = true) =>
        ChannelMigrationService.RunStartupChannelMigration(Paths(), AppDistributionChannel.MicrosoftStore,
            true, "en-US", (_, _) => true, () => true, p => p, packageCacheProvider: () => null,
            expectedPlan: plan, awaitActivation: !activate);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void BothDirectionsPinBothExistingDirectoriesIncludingOptionalComparisons(bool toStore, bool replaceSource)
    {
        Put(Direct, Source);
        Put(Store, LocalData);
        var storePlan = toStore ? Preflight() : null;
        var directPlan = !toStore ? ChannelMigrationService.PreflightDirectSwitch(Paths(false)) : null;
        var changed = toStore == replaceSource ? Direct : Store;
        string previous = Read(changed);
        Directory.Move(Path.Combine(changed, "data"), Path.Combine(changed, "previous"));
        Put(changed, previous);
        Assert.ThrowsAny<IOException>(() => ChannelMigrationService.RunStartupChannelMigration(
            Paths(toStore), toStore ? AppDistributionChannel.MicrosoftStore : AppDistributionChannel.Direct,
            true, "en-US", (_, _) => throw new InvalidOperationException("Unverified source was offered."),
            () => true, p => p, packageCacheProvider: () => null, expectedPlan: storePlan, directSource: directPlan));
        Assert.Equal(LocalData, Read(Store));
        Assert.Equal(Source, Read(Direct));
    }

    [Fact]
    public void ExitFlushInSameDirectoryIsAcceptedAndLastSavedContentIsUsed()
    {
        Put(Direct, Source);
        Put(Store, LocalData);
        var plan = Preflight();
        Put(Direct, """{"schemaVersion":23,"name":"flushed"}""");
        var result = Switch(plan);
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer, result.Kind);
        Assert.Contains("flushed", Read(Store));
        Assert.Equal(LocalData, File.ReadAllText(Path.Combine(result.BackupDirectory!, "settings.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOnlyPlanPredictsRecoveryAfterInterruptedActivation(bool previousStore)
    {
        Put(Direct, Source);
        if (previousStore) Put(Store, LocalData);
        var transaction = Switch(Preflight(), activate: false).Pending!;
        var plan = Preflight();
        Assert.Equal(previousStore, plan.Existing);
        Assert.Equal(Source, Read(Store));
        Assert.True(File.Exists(Path.Combine(Store, ProfileDocuments.PendingName)));
        var result = Switch(plan);
        Assert.Equal(previousStore ? ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer :
            ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, result.Kind);
        Assert.Equal(Source, Read(Store));
        Assert.NotEqual(transaction.Token, ProfileDocuments.Stamp(Store)!.CommittedTransfer);
        Assert.Single(Directory.GetDirectories(Store, ".channel-incomplete-*"));
    }

    [Fact]
    public void ReplacementAfterDirectoryPublicationCannotBeConfirmedOrMovedByStaleReceipt()
    {
        Put(Direct, Source);
        Put(Store, LocalData);
        var receipt = Switch(Preflight(), activate: false).Pending!;
        Directory.Move(Path.Combine(Store, "data"), Path.Combine(Store, "saved"));
        Put(Store, """{"schemaVersion":22,"name":"replacement"}""");
        Assert.ThrowsAny<IOException>(() => ProfileTransfer.Confirm(Store, receipt));
        Assert.ThrowsAny<IOException>(() => Preflight());
        Assert.ThrowsAny<IOException>(() => StoreProfileUpgrade.RecoverTransfer(Store));
        Assert.Contains("replacement", Read(Store));
        Assert.Equal(LocalData, File.ReadAllText(Path.Combine(receipt.BackupDirectory!, "settings.json")));
    }

    [Fact]
    public void ReplacingSourceDuringConfirmationStopsImportEvenForIdenticalBytes()
    {
        Put(Store, LocalData);
        Put(Direct, Source);
        Assert.ThrowsAny<IOException>(() => ChannelMigrationService.RunDirectStartupImportFromStore(
            Direct, Store, true, "en-US", (_, _) =>
            {
                Directory.Move(Path.Combine(Store, "data"), Path.Combine(Store, "previous"));
                Put(Store, LocalData);
                return true;
            }, () => true));
        Assert.Equal(Source, Read(Direct));
        Assert.False(File.Exists(Path.Combine(Direct, ProfileDocuments.PendingName)));
    }

    [Fact]
    public void KnownStoreWipeDoesNotSelectObsoleteSplitOrAnotherEdition()
    {
        Put(Direct, Source);
        Put(Old, LocalData);
        ProfileDocuments.Save(Store, new ProfileRevision { Build = "legacy" });
        Assert.Equal(Store, ChannelMigrationService.ResolveStore(Paths(false)));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Switch().Kind);
        Assert.False(Directory.Exists(Path.Combine(Store, "data")));
    }

    [Fact]
    public void SourceArchivesAreDeduplicatedAndNeverBecomeAutomaticRecoveryOfAnotherEdition()
    {
        Put(Direct, Source);
        Put(Direct, "old", "backups/automatic/DeskBox-Auto-a.zip");
        Put(Direct + "-Recovery", "current", "automatic/DeskBox-Auto-a.zip");
        Put(Direct, "omitted", "backups/channel-archive/Store/automatic/other.zip");
        Put(Direct, "pre", "backups/pre-restore/DeskBox-PreRestore-test.zip");
        Put(Direct, "foreign", "backups/automatic/private.txt");
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Switch().Kind);
        StoreProfileUpgrade.ArchiveTransfer(Direct, Store, Direct + "-Recovery", "Direct");
        var dir = Path.Combine(Store, "backups/channel-archive/Direct");
        var saved = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order().ToArray();
        Assert.Equal(new[] { "current", "old", "pre" }, saved);
        Assert.False(Directory.Exists(Path.Combine(Store, "backups/automatic")));
        Assert.False(Directory.Exists(Path.Combine(Paths().RecoveryDirectory, "automatic")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconnectedVolumeMustHaveTheProfileNamedByTheBootstrapPointer(bool store)
    {
        string custom = Path.Combine(_root, "private", "DeskBoxData");
        Put(custom, Source);
        var state = new ProfileRevision { Build = "current" };
        ProfileDocuments.Save(custom, state);
        AppDataRootBootstrapStore.SaveCustomRoot(store, Local, _root, custom, null, false);
        Assert.Equal(custom, Paths(store).RootPath);
        Directory.Move(custom, custom + "-offline");
        Put(custom, Source);
        ProfileDocuments.Save(custom, new ProfileRevision { Build = "current" });
        var offline = Paths(store);
        Assert.True(offline.IsConfiguredCustomRootUnavailable);
        Assert.ThrowsAny<IOException>(() => AppDataRootBootstrapStore.MigrationRoot(store, Local, _root, false));
        Directory.Move(custom, custom + "-other");
        Directory.Move(custom + "-offline", custom);
        Assert.Equal(custom, offline.RefreshOfflineRoot().RootPath);
        Assert.Equal(state.ProfileId, ProfileDocuments.Stamp(custom)!.ProfileId);
    }

    [Fact]
    public void AFileExchangedAfterTheCleanupInventoryStaysIntact()
    {
        var path = Put(Direct, Source);
        ProfileOwnership.Retire(Direct, Store);
        Assert.True(ProfileOwnership.TryGetVerifiedFiles(Direct, Store, false, Local, _root, false, out var files));
        File.Move(path, path + ".saved");
        Put(Direct, Source);
        Assert.False(FileService.TryDeleteFileByIdentity(path, files[path]));
        Assert.Equal(Source, Read(Direct));
        Assert.False(ProfileOwnership.MayClean(Direct, Store, false, Local, _root, false));
    }

    [Fact]
    public void InvalidSettingsDoNotHideAnIntactLayoutWhenSwitchingEditions()
    {
        Put(Direct, "{");
        const string layout = """{"schemaVersion":3,"layout":{"widgets":[{"id":"clipA","widgetKind":"Clipboard"}]}}""";
        Put(Direct, layout, "data/widget-layout.json");
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Switch(Preflight()).Kind);
        Assert.Equal(layout, File.ReadAllText(Path.Combine(Store, "data/widget-layout.json")));
        Assert.Equal("{", Read(Direct));
        Assert.Single(Directory.GetFiles(Path.Combine(Store, "data"), "settings.json.invalid-*"));
    }

    [Theory]
    [InlineData("quick-capture/quick-capture.json")]
    [InlineData("widgets/a/todo.json")]
    [InlineData("clipboard/clipboard.json")]
    public void InvalidFeatureStoreIsDetectedBeforeHandoffAndRecoveredOnlyInStaging(string relative)
    {
        Put(Direct, Source);
        string corrupt = Put(Direct, "{", "data/" + relative);
        Assert.Throws<InvalidDataException>(() => Preflight());
        Assert.False(Directory.Exists(Store));
        Put(Direct, "{}", "data/" + relative + ".bak");
        Put(Direct, "user attachment", "data/widgets/a/attachments/todo.json");
        var plan = Preflight();
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Switch(plan).Kind);
        Assert.Equal("{", File.ReadAllText(corrupt));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Store, "data", relative)));
        Assert.Equal("user attachment", File.ReadAllText(Path.Combine(Store, "data/widgets/a/attachments/todo.json")));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
