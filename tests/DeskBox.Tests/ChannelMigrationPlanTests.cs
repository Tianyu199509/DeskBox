using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class ChannelMigrationPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DB785plan-").FullName;
    private string Local => Path.Combine(_root, "Local");
    private string Direct => Path.Combine(Local, "DeskBox");
    private string Store => Path.Combine(_root, ".deskbox");
    private string Old => Path.Combine(_root, "DeskBox", ".appdata");
    private string Cache => Path.Combine(_root, "Packages", "Test", "LocalCache", "Local");
    private string Moved => Path.Combine(_root, "other", "DeskBoxData");
    private const string Settings = """{"schemaVersion":18}""";
    private const string Layout = """{"schemaVersion":3,"layout":{"widgets":[{"id":"clipA","widgetKind":"Clipboard"}]}}""";
    private const string Pending = ".store-cache-verified.v3.pending";

    private DeskBoxDataPathService Paths() => new(null, true, Local, _root, true, true, false);
    private static void Put(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
    private void PointAtMoved() => AppDataRootBootstrapStore.SaveCustomRoot(false, Local, _root, Moved, Direct, false);
    private void Probe() => ChannelMigrationService.PreflightStoreSwitch(Paths(), null, () => Cache);
    private ChannelMigrationOutcomeKind Run() => ChannelMigrationService.RunStartupChannelMigration(
        Paths(), AppDistributionChannel.MicrosoftStore, true, "zh-CN", (_, _) => false, () => true,
        p => p, infoNotice: (_, _) => { }, packageCacheProvider: () => Cache).Kind;

    [Theory]
    [InlineData("widget-layout.json", true)]
    [InlineData("widget-layout.json.bak", true)]
    [InlineData("quick-capture/attachments/pic", false)]
    [InlineData("widgets/a/attachments/old.txt", false)]
    public void IndependentDirectProfileIsLiveAndNotOnlyArchived(string name, bool layout)
    {
        string original = layout ? Layout : "content";
        Put(Direct, "data/" + name, original);
        Probe();
        Assert.False(Directory.Exists(Store));
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Run());
        Assert.Equal(original, File.ReadAllText(Path.Combine(Store, "data", layout ? "widget-layout.json" : name)));
        Assert.Equal(original, File.ReadAllText(Path.Combine(Direct, "data", name)));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run());
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("settings.json.bak")]
    [InlineData(null)]
    public void ExplicitLocationAlwaysWinsOverRetainedDefault(string? settings)
    {
        Put(Direct, "data/settings.json", """{"schemaVersion":12}""");
        Put(Moved, "data/widget-layout.json", Layout);
        if (settings != null) Put(Moved, "data/" + settings, Settings);
        PointAtMoved();
        Probe();
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Run());
        Assert.Equal(Layout, File.ReadAllText(Path.Combine(Store, "data/widget-layout.json")));
        if (settings != null) Assert.Equal(Settings, File.ReadAllText(Path.Combine(Store, "data/settings.json")));
        else Assert.False(File.Exists(Path.Combine(Store, "data/settings.json")));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run());
    }

    [Fact]
    public void OfflineDirectMustNotImportAnOlderCopyAndDoesNotBlockExistingStore()
    {
        Put(Direct, "data/settings.json", """{"schemaVersion":12}""");
        Put(Moved, "data/settings.json", Settings);
        PointAtMoved();
        Directory.Move(Moved, Moved + "-away");
        Assert.ThrowsAny<IOException>(Probe);
        Assert.ThrowsAny<IOException>(() => Run());
        Assert.False(Directory.Exists(Store));
        Put(Store, "data/settings.json", "{}");
        Probe();
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run());
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Store, "data/settings.json")));
    }

    [Fact]
    public void OfflineStoreRetryReopensTheConfiguredRootWithoutChangingThePointer()
    {
        Put(Moved, "data/settings.json", Settings);
        AppDataRootBootstrapStore.SaveCustomRoot(true, Local, _root, Moved, Store, false);
        Directory.Move(Moved, Moved + "-away");
        var stale = Paths();
        Assert.True(stale.IsConfiguredCustomRootUnavailable);
        Assert.ThrowsAny<IOException>(() => ChannelMigrationService.PreflightStoreSwitch(stale, null));
        Directory.Move(Moved + "-away", Moved);
        ChannelMigrationService.PreflightStoreSwitch(stale, null);
        Assert.Equal(Moved, Paths().RootPath);
        Assert.False(Directory.Exists(Path.Combine(Store, "data")));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("store")]
    [InlineData("cache")]
    [InlineData("inventory")]
    [InlineData("swap")]
    public void PreflightDoesNotGiveUpTheRunningInstanceOnBrokenRecovery(string kind)
    {
        if (kind != "direct") Put(Direct, "data/settings.json", Settings);
        if (kind == "store") Put(Store, ".store-profile-verified.v3.pending", Old);
        else if (kind == "swap") Put(Store, ".store-swap.v3", "invalid");
        else Put(Store, Pending, kind == "direct" ? Direct : Path.Combine(Cache, "DeskBox"));
        if (kind == "inventory")
        {
            Put(Cache, "DeskBox/data/settings.json", Settings);
            Put(Store, Pending + ".required", "settings.json\nmissing.txt");
        }
        string[] Before() => Directory.GetFiles(Store).Select(File.ReadAllText).ToArray();
        var initial = Before();
        if (kind == "swap") Assert.Throws<InvalidDataException>(Probe);
        else Assert.True(Assert.ThrowsAny<IOException>(Probe).Data.Contains("MissingSource"));
        Assert.Equal(initial, Before());
        if (kind == "swap") Assert.Throws<InvalidDataException>(() => Run());
        else Assert.True(Assert.ThrowsAny<IOException>(() => Run()).Data.Contains("MissingSource"));
        Assert.False(Directory.Exists(Path.Combine(Store, "data")));
    }

    [Fact]
    public void ConfirmedDirectResumeDoesNotRequirePackageCacheBroker()
    {
        Put(Direct, "data/settings.json", Settings);
        Put(Store, Pending, Direct);
        string? Offline() => throw new IOException("broker unavailable");
        ChannelMigrationService.PreflightStoreSwitch(Paths(), null, Offline);
        var result = ChannelMigrationService.RunStartupChannelMigration(Paths(), AppDistributionChannel.MicrosoftStore,
            true, "zh-CN", (_, _) => false, () => true, p => p, packageCacheProvider: Offline);
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, result.Kind);
        Assert.False(File.Exists(Path.Combine(Store, Pending)));
    }

    [Fact]
    public void FutureBackupIsNotPromotedByAnOlderDirectImporter()
    {
        Put(Direct, "data/settings.json.bak", """{"schemaVersion":99999}""");
        Assert.Equal(ChannelMigrationOutcomeKind.SkippedNewerSchema, Run());
        Assert.False(Directory.Exists(Path.Combine(Store, "data")));
    }

    [Fact]
    public void DamagedDirectProfileRequiresARecoverySourceBeforeHandoff()
    {
        Put(Direct, "data/settings.json", "{");
        Assert.Throws<InvalidDataException>(Probe);
        Assert.False(Directory.Exists(Store));
        Put(Direct, "data/settings.json.bak", Settings);
        Probe();
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Run());
        Assert.Equal(Settings, File.ReadAllText(Path.Combine(Store, "data/settings.json")));
    }

    [Fact]
    public void ChangedOwnerOrReplacedDataFolderIsRejectedAfterHandoff()
    {
        Put(Direct, "data/settings.json", Settings);
        var paths = Paths();
        var plan = ChannelMigrationService.PreflightStoreSwitch(paths, null, () => Cache);
        void Commit() => ChannelMigrationService.RunStartupChannelMigration(paths, AppDistributionChannel.MicrosoftStore,
            true, "zh-CN", (_, _) => false, () => true, p => p,
            infoNotice: (_, _) => { }, packageCacheProvider: () => Cache, expectedPlan: plan);
        Put(Cache, "DeskBox/data/settings.json", "{}");
        Assert.ThrowsAny<IOException>(Commit);
        Assert.False(Directory.Exists(Store));
        Directory.Move(Path.Combine(Cache, "DeskBox"), Path.Combine(Cache, "stash"));
        Directory.Move(Path.Combine(Direct, "data"), Path.Combine(Direct, "previous"));
        Put(Direct, "data/settings.json", Settings);
        Assert.ThrowsAny<IOException>(Commit);
        Assert.False(Directory.Exists(Store));
        Directory.Move(Path.Combine(Direct, "data"), Path.Combine(Direct, "new"));
        Directory.Move(Path.Combine(Direct, "previous"), Path.Combine(Direct, "data"));
        Put(Direct, "data/widget-layout.json", Layout);
        Commit();
        Assert.Equal(Layout, File.ReadAllText(Path.Combine(Store, "data/widget-layout.json")));
    }

    [Fact]
    public void ActiveProfileDoesNotDependOnOptionalArchiveOrDirectAvailability()
    {
        Put(Store, "data/settings.json", Settings);
        Put(Direct, "data/settings.json", "{}");
        PointAtMoved();
        string? Unavailable() => throw new IOException("No broker");
        var paths = Paths();
        var plan = ChannelMigrationService.PreflightStoreSwitch(paths, null, Unavailable);
        var result = ChannelMigrationService.RunStartupChannelMigration(paths, AppDistributionChannel.MicrosoftStore,
            true, "zh-CN", (_, _) => false, () => true, p => p, packageCacheProvider: Unavailable, expectedPlan: plan);
        Assert.Equal(ChannelMigrationOutcomeKind.None, result.Kind);
        Assert.Equal(Settings, File.ReadAllText(Path.Combine(Store, "data/settings.json")));
    }

    [Fact]
    public void PartialV1ImportFillsMissingLayoutAndPreservesNewerStoreSettings()
    {
        Put(Direct, "data/settings.json", Settings);
        Put(Direct, "data/widget-layout.json", Layout);
        Put(Store, "data/settings.json", "{}");
        Put(Store, StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName, "v1");
        Probe();
        Run();
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Store, "data/settings.json")));
        Assert.Equal(Layout, File.ReadAllText(Path.Combine(Store, "data/widget-layout.json")));
        Assert.False(File.Exists(Path.Combine(Store, StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName)));
    }

    [Fact]
    public void CorruptBootstrapDoesNotFallBackToRetainedSettings()
    {
        Put(Direct, "data/settings.json", Settings);
        Put(Direct, AppDataRootBootstrapStore.BootstrapFileName, "{");
        Assert.Throws<InvalidDataException>(Probe);
        Assert.Throws<InvalidDataException>(() => Run());
        Assert.False(Directory.Exists(Store));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
