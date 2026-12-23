using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Distribution;
using DeskBox.Platform;

namespace DeskBox.Tests;

public sealed class StoreUpgradeResilienceTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("DB164isolated");
    private string Old => Path.Combine(dir.FullName, "DeskBox", ".appdata");
    private string New => Path.Combine(dir.FullName, ".deskbox");
    private string Direct => Path.Combine(dir.FullName, "Local", "DeskBox");
    private string Cache => Path.Combine(dir.FullName, "Packages", "Store", "LocalCache", "Local");
    private string Data => Path.Combine(New, "data");
    private const string LegacySettings = """{"schemaVersion":19,"hasResolvedInitialFileWidgetSetup":true,"clipboardHotkeyEnabled":true}""";
    private const string LegacyLayout = """{"schemaVersion":3,"layout":{"featureWidgetEnabledStates":{"Clipboard":true},"widgets":[{"id":"clipA","widgetKind":"Clipboard"}]}}""";

    public void Dispose() => dir.Delete(true);

    private static string Write(string root, string key, string val)
    {
        var p = Path.Combine(root, key);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, val);
        return p;
    }

    private ChannelMigrationOutcome Run(Func<string, string, bool>? prompt = null, bool interactive = true) => ChannelMigrationService.RunStoreStartupMigration(
        Direct, New, Direct + "-Recovery", New + "-recovery", interactive, "zh-CN", prompt ?? ((_, _) => false),
        () => true, p => p, legacyStoreAppDataRoot: Old, legacyStoreRecoveryRoot: Old + "-recovery",
        packageLocalCache: Cache);

    private void Seed()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Write(Old, ".store-localcache-migrated.v1", "v1\n");
    }
    private void Verify()
    {
        Assert.Equal(LegacySettings, File.ReadAllText(Path.Combine(Old, "data/settings.json")));
        Assert.Equal(LegacyLayout, File.ReadAllText(Path.Combine(Data, "widget-layout.json")));
    }
    [Theory]
    [InlineData("backups/automatic/backup.zip")]
    [InlineData("-recovery/automatic/backup.zip")]
    [InlineData("cache:DeskBox/data.migrated-to-appdata/obsolete.bin")]
    [InlineData("cache:DeskBox/data/file.txt")]
    public void ArchiveLocksDeferred(string file)
    {
        Seed();
        var (root, key) = file.StartsWith("cache:") ? (Cache, file.Substring(6)) : file.StartsWith("-") ? (Old + "-recovery", file.Substring(10)) : (Old, file);
        string locked = Write(root, key, "archived");
        string receipt = Path.Combine(New, file.StartsWith("cache:") ? ".store-cache-verified.v3" : ".store-profile-verified.v3");
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Run(); Verify(); Assert.False(File.Exists(receipt));
        }
        Run(); Verify(); Assert.True(File.Exists(receipt));
        Assert.Contains(Directory.GetFiles(dir.FullName, Path.GetFileName(locked), SearchOption.AllDirectories), p => p.StartsWith(New) && File.ReadAllText(p) == "archived");
    }
    [Theory]
    [InlineData("data/cache/widget-catalog/old.tmp")]
    [InlineData("data/cache/glance/catalog.json")]
    [InlineData("data/settings.json.bak")]
    [InlineData("data/widget-layout.json.bak")]
    [InlineData(".store-localcache-migrated.v1")]
    [InlineData(".direct-sync-watermark.v1")]
    public void OptionalLocksLeaveOriginalAndAllowStartup(string key)
    {
        Seed();
        var file = Write(Old, key, "{}");
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Run(); Verify();
        }
        Run(); Verify();
        Assert.Equal("{}", File.ReadAllText(file));
    }
    [Theory]
    [InlineData("data/quick-capture/attachments/photo.jpg")]
    [InlineData("data/clipboard/clipboard.json")]
    [InlineData("data/widgets/todo/todo.json")]
    public void BlockedUntilUnlocked(string key)
    {
        Seed();
        var file = Write(Old, key, "{}");
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            for (int i = 0; i < 2; i++)
            {
                var ex = Assert.ThrowsAny<IOException>(() => Run());
                Assert.Equal(32, ex.HResult & 65535);
                Assert.False(File.Exists(Path.Combine(Data, "settings.json")));
            }
        }
        Run(); Verify();
    }
    [Fact]
    public async Task InvalidLayoutRequiresApprovalAndRestoresOnlyDamagedDocument()
    {
        Seed();
        var backup = new DeskBoxDataBackupService(Old, Old + "-recovery");
        var path = await backup.CreateAutomaticSnapshotNowAsync();
        Assert.NotNull(path);
        Assert.NotNull(await backup.GetLatestValidRecoverySnapshotAsync(DateTimeOffset.UtcNow.AddMinutes(1)));
        Write(Old, "data/widget-layout.json", "{");
        Write(Old, "data/widget-layout.json.bak", "{}");
        Write(Old, "data/quick-capture/note", "newer");
        int prompts = 0;
        bool Decline(string title, string body) { prompts++; return false; }
        Assert.Throws<InvalidDataException>(() => Run(Decline, false));
        Assert.Equal(0, prompts);
        Assert.Throws<InvalidDataException>(() => Run(Decline));
        Assert.Equal(1, prompts);
        Assert.False(Directory.Exists(Data));
        Run((_, _) => true); Verify();
        Assert.Equal("{", File.ReadAllText(Path.Combine(Old, "data/widget-layout.json")));
        Assert.Equal("newer", File.ReadAllText(Path.Combine(Data, "quick-capture/note")));
        Assert.Single(Directory.GetFiles(Data, "widget-layout.json.invalid-*"));
        Assert.True(File.Exists(Path.Combine(New + "-recovery", "automatic", Path.GetFileName(path))));
    }
    [Fact]
    public void DamagedSettingsWithoutIndependentDataBlocks()
    {
        Write(Old, "data/settings.json", "null");
        Write(Old, "data/settings.json.bak", "{");
        Assert.Contains("Neither the old settings", Assert.Throws<InvalidDataException>(() => Run()).Message);
    }
    [Fact]
    public async Task ValidLayoutSurvivesInvalidSettings()
    {
        Seed(); Write(Old, "data/settings.json", "{"); Run();
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Contains(db.Settings.Widgets, w => w.Id == "clipA");
        Assert.Equal(LegacyLayout, File.ReadAllText(Path.Combine(Old, "data/widget-layout.json")));
    }
    [Theory]
    [InlineData(218)]
    [InlineData(219)]
    [InlineData(255)]
    public async Task LegalAttachmentNamesMigrateIntact(int length)
    {
        Seed();
        var leaf = new string('q', length - 4) + ".txt";
        var input = Write(dir.FullName, "outside/" + leaf, "unique");
        var folder = Path.Combine(Old, "data/quick-capture/attachments/item");
        Assert.NotNull(await AttachmentStorageService.ImportPathAsync(input, folder, true));
        var path = Path.Combine(folder, leaf);
        Assert.True(File.Exists(path));
        Run(); Run(); Verify();
        Assert.Equal("unique", File.ReadAllText(Path.Combine(Data, Path.GetRelativePath(Path.Combine(Old, "data"), path))));
        Assert.True(File.Exists(path));
    }
    [Fact]
    public void InterruptedThenSourceDataDisappearsButRecoveryRemains()
    {
        Seed();
        Write(Old + "-recovery", "automatic/snap.zip", "fixture");
        using (File.Open(Write(Old, "data/file.bin", "hi"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Run());
        Assert.True(File.Exists(Path.Combine(New, ".store-profile-verified.v3.pending")));
        Directory.Move(Path.Combine(Old, "data"), Path.Combine(Old, "unavailable"));
        Write(Direct, "data/settings.json", "{}");
        Write(Direct, "data/widget-layout.json", LegacyLayout.Replace("clipA", "other"));
        Assert.ThrowsAny<IOException>(() => Run());
        Assert.True(File.Exists(Path.Combine(New, ".store-profile-verified.v3.pending")));
        Assert.False(Directory.Exists(Data));
        Directory.Move(Path.Combine(Old, "unavailable"), Path.Combine(Old, "data"));
        Run(); Verify();
    }
    [Fact]
    public void InterruptedWhenRootEntirelyMissingIsBlocked()
    {
        Seed();
        using (File.Open(Write(Old, "data/file.bin", "hi"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Run());
        Directory.Move(Old, Old + "-offline");
        Assert.Contains("previous profile is unavailable", Assert.ThrowsAny<IOException>(() => Run()).Message);
        Directory.Move(Old + "-offline", Old); Run(); Verify();
    }
    [Fact]
    public void ReadonlyLegacyReceiptDoesNotBlock()
    {
        Seed(); var marker = Write(New, ".store-root-migrated.v2", "v2");
        File.SetAttributes(marker, FileAttributes.ReadOnly);
        try
        {
            Run(); Verify();
            Run(); Verify();
        }
        finally { File.SetAttributes(marker, FileAttributes.Normal); }
        Run(); Verify();
    }
    [Fact]
    public void UnreferencedOldCacheFileOnlyArchived()
    {
        Seed();
        Write(Old, ".store-localcache-migrating.v1", "v1");
        Write(Cache, "DeskBox/data/quick-capture/attachments/missing.jpg", "preserve");
        Run(); Run(); Verify();
        Assert.False(File.Exists(Path.Combine(Data, "quick-capture/attachments/missing.jpg")));
        Assert.True(File.Exists(Path.Combine(New + "-recovery", "legacy-cache/data/quick-capture/attachments/missing.jpg")));
    }
    [Theory]
    [InlineData("recovery")]
    [InlineData("cache")]
    [InlineData("backup")]
    [InlineData("alternate")]
    [InlineData("backupchild")]
    public void JunctionAtOptionalPaths(string which)
    {
        Seed();
        string link = which switch
        {
            "recovery" => Old + "-recovery",
            "cache" => Path.Combine(Old, "data/cache"),
            "backup" => Path.Combine(Old, "backups"),
            "alternate" => Path.Combine(Cache, "DeskBox/data"),
            _ => Path.Combine(Old, "backups/automatic")
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var destination = Directory.CreateDirectory(Path.Combine(dir.FullName, "local-target")).FullName;
        Write(destination, "retain.txt", "fixture");
        Assert.True(TestJunction.TryCreate(link, destination));
        try
        {
            Run(); Verify(); Run(); Verify();
            Assert.Empty(Directory.GetFiles(New, "retain.txt", SearchOption.AllDirectories));
            if (Directory.Exists(New + "-recovery")) Assert.Empty(Directory.GetFiles(New + "-recovery", "retain.txt", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(link); }
        Run(); Verify();
    }
    [Fact]
    public void HiddenProfileAndLongFullPathStillWorks()
    {
        Seed();
        File.SetAttributes(Old, File.GetAttributes(Old) | FileAttributes.Hidden);
        var relative = "quick-capture/attachments/" + new string('a', 125) + "/" + new string('b', 125) + ".txt";
        Write(Old, "data/" + relative, "valid");
        Run(); Run(); Verify();
        Assert.Equal("valid", File.ReadAllText(Path.Combine(Data, relative)));
    }
    [Fact]
    public void LockedAlternateCacheSettingsDoNotBlock()
    {
        Seed();
        using (File.Open(Write(Cache, "DeskBox/data/settings.json", "{}"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Run(); Verify();
        }
        Run(); Verify();
    }
    [Fact]
    public void AmbiguousCorruptJournalRequiresIntervention()
    {
        Write(New, ".store-previous-" + Guid.NewGuid().ToString("N") + "/settings.json", "{}");
        Seed(); Write(New, ".store-swap.v3", "truncated");
        for (int i = 0; i < 2; i++) Assert.Contains("Unknown Store migration journal", Assert.Throws<InvalidDataException>(() => Run()).Message);
        Assert.Equal(LegacyLayout, File.ReadAllText(Path.Combine(Old, "data/widget-layout.json")));
    }
    [Fact]
    public void EmptyCacheInNewDataDoesNotBlock()
    {
        Seed(); Write(New, "data/cache/glance/stale.json", "{}");
        Run(); Verify();
    }
    [Fact]
    public void EstablishedTargetWithUnreadableOldBackupRootFile()
    {
        Seed(); Write(Old, "backups", "file-instead-of-folder");
        Run(); Verify(); Run(); Verify();
    }
    [Fact]
    public void ReadonlyOldSettingsIsSupported()
    {
        Seed(); var file = Path.Combine(Old, "data/settings.json");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try { Run(); Verify(); }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Interrupted162RepairsOnlyMissingManagedReferences(bool interrupted)
    {
        Seed();
        if (interrupted) Write(Old, ".store-localcache-migrating.v1", "v1");
        const string quick = "quick-capture/attachments/note/keep.txt";
        const string todo = "widgets/t1/attachments/doc.txt";
        Write(Old, "data/quick-capture/quick-capture.json",
            """{"items":[{"attachments":[{"storageMode":"managed","managedRelativePath":"quick-capture/attachments/note/keep.txt"},{"storageMode":"linked","managedRelativePath":"quick-capture/attachments/external.txt"},{"storageMode":"managed","managedRelativePath":"quick-capture/attachments/../../unsafe.txt"}]}]}""");
        string reference = Path.Combine(Old, "data", todo).Replace("\\", "\\\\");
        Write(Old, "data/widgets/t1/todo.json",
            $$$"""{"items":[{"attachments":[{"filePath":"{{{reference}}}","storageMode":"managed"}]}]}""");
        Write(Cache, "DeskBox/data/" + quick, "quick");
        var locked = Write(Cache, "DeskBox/data/" + todo, "todo");
        Write(Cache, "DeskBox/data/quick-capture/attachments/external.txt", "not ours");
        Write(Cache, "DeskBox/data/unsafe.txt", "no");
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Run(); Verify();
            Assert.False(File.Exists(Path.Combine(Data, todo)));
        }
        Run(); Verify();
        Assert.False(File.Exists(Path.Combine(Data, "unsafe.txt")));
        Assert.False(File.Exists(Path.Combine(Data, "quick-capture/attachments/external.txt")));
        Assert.Equal(interrupted, File.Exists(Path.Combine(Data, quick)));
        Assert.Equal(interrupted, File.Exists(Path.Combine(Data, todo)));
        if (interrupted)
        {
            Assert.Equal("todo", File.ReadAllText(Path.Combine(Data, todo)));
            Write(Data, quick, "newer");
            Run();
            Assert.Equal("newer", File.ReadAllText(Path.Combine(Data, quick)));
        }
    }

    [Fact]
    public void InvalidPrimaryCannotTurnLockedBackupIntoEmptySettings()
    {
        Seed();
        Write(Old, "data/settings.json", "{");
        string backup = Write(Old, "data/settings.json.bak", LegacySettings);
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Run());
        Assert.False(Directory.Exists(Data));
        Run();
        Assert.Equal(LegacySettings, File.ReadAllText(Path.Combine(Data, "settings.json")));
    }

    [Fact]
    public void CacheJunctionCannotMasqueradeAsMainData()
    {
        Seed();
        string source = Path.Combine(Old, "data", "quick-capture");
        string external = Directory.CreateDirectory(Path.Combine(dir.FullName, "unrelated")).FullName;
        Write(external, "important.txt", "outside");
        Assert.True(TestJunction.TryCreate(source, external));
        try
        {
            var ex = Assert.ThrowsAny<IOException>(() => Run());
            Assert.True(ex.Data.Contains("StoreRedirect"));
            Assert.False(Directory.Exists(Data));
            Assert.Equal("outside", File.ReadAllText(Path.Combine(external, "important.txt")));
            Assert.DoesNotContain(dir.FullName, StoreProfileUpgrade.DescribeFailure(ex, "zh-CN"));
        }
        finally { Directory.Delete(source); }
        Run(); Verify();
    }

    [Fact]
    public void RecoveryConflictWithMaxLengthNameKeepsBothFiles()
    {
        Seed();
        string leaf = new string('a', 251) + ".zip";
        Write(Old + "-recovery", "automatic/" + leaf, "original");
        Write(New + "-recovery", "automatic/" + leaf, "current");
        Run(); Run(); Verify();
        string folder = Path.Combine(New + "-recovery", "automatic");
        Assert.Equal("current", File.ReadAllText(Path.Combine(folder, leaf)));
        Assert.Equal("original", File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "legacy-*"))));
    }

    [Fact]
    public async Task InvalidNewestArchiveFallsBackToOlderVerifiedSnapshot()
    {
        Seed();
        var service = new DeskBoxDataBackupService(Old, Old + "-recovery");
        string valid = (await service.CreateAutomaticSnapshotNowAsync())!;
        string broken = (await service.CreateAutomaticSnapshotNowAsync())!;
        using (var zip = System.IO.Compression.ZipFile.Open(broken, System.IO.Compression.ZipArchiveMode.Update))
        {
            zip.GetEntry("data/widget-layout.json")!.Delete();
            var entry = zip.CreateEntry("data/widget-layout.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(LegacyLayout.Replace("clipA", "clipB"));
        }
        File.SetLastWriteTimeUtc(valid, DateTime.UtcNow.AddDays(-1));
        Write(Old, "data/widget-layout.json", "{}");
        int offers = 0;
        Run((_, _) => { offers++; return true; });
        Assert.Equal(1, offers); Verify();
        Assert.False(File.Exists(Path.Combine(New, "restore-pending.json")));
        Assert.Empty(Directory.GetDirectories(New, ".store-restore-*"));
    }

    [Theory]
    [InlineData("data/quick-capture/attachments/sent.bin")]
    [InlineData("data/widget-layout.json")]
    public void InterruptedProfileCannotShrinkOrSwitchToCacheOnRetry(string missing)
    {
        Seed();
        Write(Old, "data/quick-capture/attachments/sent.bin", "payload");
        Write(Cache, "DeskBox/data/settings.json", "{}");
        using (File.Open(Write(Old, "data/blocked.bin", "block"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Run());
        string file = Path.Combine(Old, missing);
        File.Move(file, file + ".offline");
        Assert.ThrowsAny<IOException>(() => Run());
        Assert.False(Directory.Exists(Data));
        File.Move(file + ".offline", file);
        Run(); Verify();
        Assert.Equal("payload", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/sent.bin")));
        Assert.Empty(Directory.GetFiles(New, "*.pending*"));
    }

    [Fact]
    public void InterruptedDirectInitialImportIsNotBlockedByEmptyPackageCache()
    {
        Write(Direct, "data/settings.json", LegacySettings);
        Write(Direct, "data/widget-layout.json", LegacyLayout);
        string locked = Write(Direct, "data/payload", "data");
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Run());
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, Run().Kind);
        Assert.Equal("data", File.ReadAllText(Path.Combine(Data, "payload")));
    }

    [Theory]
    [InlineData("widgets/t1/attachments/todo.json")]
    [InlineData("custom-widgets/t1/attachments/store.json.bak")]
    [InlineData("widgets/t1/attachments/todo.json.tmp")]
    public void UserAttachmentsNamedLikeInternalStoresRemainByteIdentical(string name)
    {
        Seed();
        var json = """{"filePath":"OLD"}""".Replace("OLD", Path.Combine(Old, "data", "photo.jpg").Replace("\\", "\\\\"));
        string original = Write(Old, "data/" + name, json);
        Run(); Verify();
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(Path.Combine(Data, name)));
    }

    [Fact]
    public void OldV3PendingStillPinsOriginalSource()
    {
        Write(New, ".store-profile-verified.v3.pending", Old);
        Write(Old, "backups/automatic/a.zip", "fixture");
        Write(Cache, "DeskBox/data/settings.json", "{}");
        Write(Direct, "data/settings.json", "{}");
        Assert.ThrowsAny<IOException>(() => Run());
        Assert.False(Directory.Exists(Data));
        Seed(); Run(); Verify();
    }

    [Fact]
    public void DiagnosticsContainOnlySafeCategoryAndCode()
    {
        Seed();
        string path = Write(Old, "data/quick-capture/attachments/private-name.jpg", "photo");
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var error = Assert.ThrowsAny<IOException>(() => Run());
        var message = StoreProfileUpgrade.DescribeFailure(error, "zh-CN");
        Assert.Contains("quick-capture", message);
        Assert.Contains("0x80070020", message);
        Assert.DoesNotContain("private-name", message);
        Assert.DoesNotContain(dir.FullName, message);
    }

    [Fact]
    public void TruncatedJournalWithIntactUnopposedStoreKeepsOriginalAndQuarantinesJournal()
    {
        Seed();
        Write(New, ".store-swap.v3", "truncated");
        Run(); Verify();
        Assert.Equal("truncated", File.ReadAllText(Assert.Single(Directory.GetFiles(New, ".store-swap.v3.invalid-*"))));
    }
}
