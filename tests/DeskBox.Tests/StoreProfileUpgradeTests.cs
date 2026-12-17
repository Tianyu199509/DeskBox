using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class StoreProfileUpgradeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-upgrade-").FullName;
    private string Old => Path.Combine(_root, "DeskBox", ".appdata");
    private string OldRecovery => Old + "-recovery";
    private string New => Path.Combine(_root, ".deskbox");
    private string Recovery => New + "-recovery";

    private static string Seed(string dir, string name, string content)
    {
        string file = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private bool Upgrade() => StoreUserAssetMigrationFileOps.TryMigrateLegacyStoreSubfolderRoot(
        Old, OldRecovery, New, Recovery);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllHistoricalSchemas_KeepContentAndBackupsAcrossRestart(bool split)
    {
        for (int version = 0; version <= SettingsMigrationPipeline.CurrentSchemaVersion; version++)
        {
            string root = Path.Combine(_root, version.ToString());
            string old = Path.Combine(root, split ? @"DeskBox\.appdata" : @"Packages\DeskBox\LocalCache\Local\DeskBox");
            string target = Path.Combine(root, ".deskbox");
            string source = Seed(old, "data/settings.json", version == 0 ? "{}" : $"{{\"schemaVersion\":{version}}}");
            string before = File.ReadAllText(source);
            Seed(old, "backups/pre-restore/DeskBox-PreRestore-1.zip", "safe");
            Seed(old, "backups/automatic/old.zip", "older");
            Seed(old + "-recovery", "automatic/snap.zip", "auto");
            Seed(old, "data/自定义/📌.txt", "payload");
            Assert.True(StoreProfileUpgrade.Import(old, old + "-recovery", target, target + "-recovery", split));
            Assert.Equal("safe", File.ReadAllText(Path.Combine(target, "backups/pre-restore/DeskBox-PreRestore-1.zip")));
            Assert.Equal("older", File.ReadAllText(Path.Combine(target, "backups/automatic/old.zip")));
            Assert.Equal("auto", File.ReadAllText(Path.Combine(target + "-recovery", "automatic/snap.zip")));
            Assert.Equal("payload", File.ReadAllText(Path.Combine(target, "data/自定义/📌.txt")));
            Assert.Equal(before, File.ReadAllText(source));
            var settings = new SettingsService(Path.Combine(target, "data"));
            await settings.LoadAsync();
            Assert.Equal(SettingsLoadRecoveryState.Primary, settings.LastLoadRecoveryState);
            Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, settings.Settings.SchemaVersion);
            Assert.False(StoreProfileUpgrade.Import(old, old + "-recovery", target, target + "-recovery", split));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldCompletionMarkerNeverDeletesOrOverwritesAnotherProfile(bool staleMarker)
    {
        Seed(Old, "data/settings.json", "{\"schemaVersion\":19}");
        string file = Seed(Old, "data/widgets/old/unique.txt", "keep");
        Seed(OldRecovery, "automatic/same.zip", "first");
        Seed(Recovery, "automatic/same.zip", "second");
        string current = Seed(New, "data/settings.json", "{\"schemaVersion\":22}");
        if (staleMarker) Seed(New, ".store-root-migrated.v2", "v2");
        Assert.False(Upgrade());
        Assert.False(Upgrade());
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Recovery, "legacy-store/data/widgets/old/unique.txt")));
        Assert.Equal("{\"schemaVersion\":22}", File.ReadAllText(current));
        Assert.False(File.Exists(Path.Combine(New, "data/widgets/old/unique.txt")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Recovery, "automatic")).Length);
        Assert.Equal("second", File.ReadAllText(Path.Combine(Recovery, "automatic/same.zip")));
    }

    [Fact]
    public void InterruptedCopyKeepsBothVersionsAndFillsMissingFiles()
    {
        Seed(Old, "data/settings.json", "{}");
        Seed(New, "data/settings.json", "{}");
        Seed(New, ".store-root-migrating.v2", "v2");
        string old = Seed(Old, "data/collision.txt", "old");
        string active = Seed(New, "data/collision.txt", "new");
        Seed(Old, "data/missing.txt", "resume");
        Upgrade();
        Assert.Equal("old", File.ReadAllText(old));
        Assert.Equal("new", File.ReadAllText(active));
        Assert.Equal("resume", File.ReadAllText(Path.Combine(New, "data/missing.txt")));
        Assert.False(File.Exists(Path.Combine(New, ".store-root-migrating.v2")));
    }

    [Fact]
    public void InvalidDestinationAndDamagedSourceRecoverFromBakWithoutDiscardingEither()
    {
        Seed(New, "data/settings.json", "");
        Seed(New, "data/previous.txt", "previous");
        string corrupt = Seed(Old, "data/settings.json", "{");
        Seed(Old, "data/settings.json.bak", "{\"schemaVersion\":19}");
        Seed(Old, "data/widget-layout.json", "{}");
        Seed(Old, "data/widget-layout.json.bak", "{\"schemaVersion\":1,\"layout\":{}}");
        Assert.True(Upgrade());
        Assert.Equal("{", File.ReadAllText(corrupt));
        Assert.Equal("{\"schemaVersion\":19}", File.ReadAllText(Path.Combine(New, "data/settings.json")));
        Assert.Contains("layout", File.ReadAllText(Path.Combine(New, "data/widget-layout.json")));
        Assert.Equal("previous", File.ReadAllText(Assert.Single(Directory.GetFiles(New, "previous.txt", SearchOption.AllDirectories))));
    }

    [Fact]
    public void LockedOrInvalidProfileIsRetryableWithoutAPartialCommit()
    {
        string settings = Seed(Old, "data/settings.json", "null");
        Assert.Throws<InvalidDataException>(() => Upgrade());
        File.WriteAllText(settings, "{}");
        string locked = Seed(Old, "data/attachments/locked", "value");
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Upgrade());
        Assert.False(File.Exists(Path.Combine(New, "data/settings.json")));
        Assert.False(File.Exists(Path.Combine(New, ".store-root-migrated.v2")));
        Assert.True(Upgrade());
        Assert.Equal("value", File.ReadAllText(Path.Combine(New, "data/attachments/locked")));
    }

    [Fact]
    public void OverlappingRecoveryPathsFailWithoutRecursion()
    {
        Seed(Old, "data/settings.json", "{}");
        Seed(OldRecovery, "automatic/test.zip", "kept");
        Assert.ThrowsAny<IOException>(() => StoreProfileUpgrade.Import(Old, OldRecovery, New,
            Path.Combine(OldRecovery, "same"), true));
        Assert.False(File.Exists(Path.Combine(New, "data/settings.json")));
    }

    [Fact]
    public void InterruptedSwapRestoresPriorDirectoryAndNeverOverwritesLiveSettings()
    {
        string token = Guid.NewGuid().ToString("N");
        string prior = Path.Combine(New, ".store-previous-" + token);
        Seed(prior, "settings.json", "original");
        Seed(New, ".store-swap.v3", token);
        StoreProfileUpgrade.RecoverInterruptedSwap(New);
        string live = Path.Combine(New, "data/settings.json");
        Assert.Equal("original", File.ReadAllText(live));
        Seed(prior, "settings.json", "older");
        Seed(New, ".store-swap.v3", token);
        StoreProfileUpgrade.RecoverInterruptedSwap(New);
        Assert.Equal("original", File.ReadAllText(live));
        Assert.Equal("older", File.ReadAllText(Path.Combine(prior, "settings.json")));
        Seed(New, ".store-swap.v3", "../other");
        Assert.Throws<InvalidDataException>(() => StoreProfileUpgrade.RecoverInterruptedSwap(New));
    }

    [Fact]
    public void FutureSettingsArePreservedAndNoStoreMarkerAltersDirectFiles()
    {
        string json = """{"schemaVersion":999,"future":{"secret":"retain"}}""";
        string source = Seed(Old, "data/settings.json", json);
        string other = Seed(Path.Combine(_root, "Direct"), "data/settings.json", "{}");
        Assert.True(Upgrade());
        Assert.Equal(json, File.ReadAllText(source));
        Assert.Equal(json, File.ReadAllText(Path.Combine(New, "data/settings.json")));
        Assert.Equal("{}", File.ReadAllText(other));
    }

    [Fact]
    public void PhysicalLocalCacheWinsOverDirectAndRetiredProfilesStayOffline()
    {
        string local = Path.Combine(_root, "Store", "LocalCache", "Local");
        string cache = Path.Combine(local, "DeskBox");
        string direct = Path.Combine(_root, "Direct");
        string logical = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskBox", "data", "file.png");
        string json = """{"schemaVersion":17,"path":""" + "\"" + logical.Replace("\\", "\\\\") + "\"}";
        Seed(cache, "data/settings.json", json);
        Seed(cache, "data.migrated-to-appdata/item", "retired");
        Seed(cache, "backups/pre-restore/a.zip", "zip");
        Seed(direct, "data/settings.json", """{"schemaVersion":18}""");
        var result = ChannelMigrationService.RunStoreStartupMigration(direct, New,
            direct + "-recovery", Recovery, true, "en-US", (_, _) => throw new InvalidOperationException(),
            () => true, p => p, packageLocalCache: local);
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache, result.Kind);
        Assert.Contains(Path.Combine(New, "data/file.png").Replace("/", "\\").Replace("\\", "\\\\"),
            File.ReadAllText(Path.Combine(New, "data/settings.json")), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("zip", File.ReadAllText(Path.Combine(New, "backups/pre-restore/a.zip")));
        Assert.Equal("retired", File.ReadAllText(Path.Combine(Recovery, "legacy-cache/data.migrated-to-appdata/item")));
        Assert.False(File.Exists(Path.Combine(New, "data/item")));
        Assert.Equal(json, File.ReadAllText(Path.Combine(cache, "data/settings.json")));
        Assert.Equal("""{"schemaVersion":18}""", File.ReadAllText(Path.Combine(direct, "data/settings.json")));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
