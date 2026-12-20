using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Distribution;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class StoreUpgradeRegressionTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("DB164isolated");
    private string Old => Path.Combine(dir.FullName, "DeskBox", ".appdata");
    private string New => Path.Combine(dir.FullName, ".deskbox");
    private string Direct => Path.Combine(dir.FullName, "Local", "DeskBox");
    private string Cache => Path.Combine(dir.FullName, "Packages", "Store", "LocalCache", "Local");
    private string Data => Path.Combine(New, "data");
    private const string LegacySettings = """{"schemaVersion":19,"clipboardHotkeyEnabled":true}""";
    private const string LegacyLayout = """{"schemaVersion":3,"layout":{"featureWidgetEnabledStates":{"Clipboard":true},"widgets":[{"id":"clipA","widgetKind":"Clipboard"}]}}""";

    public void Dispose() => dir.Delete(true);

    private static string Write(string root, string key, string val)
    {
        var p = Path.Combine(root, key);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, val);
        return p;
    }

    private ChannelMigrationOutcome Run() => ChannelMigrationService.RunStoreStartupMigration(
        Direct, New, Direct + "-Recovery", New + "-recovery", true, "zh-CN", (_, _) => false,
        () => true, p => p, legacyStoreAppDataRoot: Old, legacyStoreRecoveryRoot: Old + "-recovery",
        packageLocalCache: Cache);

    [Fact]
    public async Task NormalUpgradeResumesAfterLock()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        string payload = Write(Old, "data/quick-capture/attachments/test.txt", "123");
        using (File.Open(payload, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.ThrowsAny<IOException>(() => Run());
        Assert.False(File.Exists(Path.Combine(Data, "settings.json")));
        Run();
        var settings = new SettingsService(Data);
        await settings.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, settings.Settings.SchemaVersion);
        Assert.True(FeatureWidgetSettings.IsEnabled(settings.Settings, WidgetKind.Clipboard));
        Assert.Equal("123", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/test.txt")));
        Assert.Equal(LegacySettings, File.ReadAllText(Path.Combine(Old, "data/settings.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingWidgetAfter162UpgradeWithoutManualPin(bool hotkey)
    {
        Write(Old, "data/settings.json", hotkey ? LegacySettings : LegacySettings.Replace("true", "false"));
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Run();
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, db.Settings.SchemaVersion);
        Assert.True(FeatureWidgetSettings.IsEnabled(db.Settings, WidgetKind.Clipboard));
        Assert.True(ClipboardRuntimePolicy.IsMonitoringActive(db.Settings));
        var reloaded = new SettingsService(Data);
        await reloaded.LoadAsync();
        FeatureWidgetSettings.SetEnabled(reloaded.Settings, WidgetKind.Clipboard, false);
        Assert.False(ClipboardRuntimePolicy.IsMonitoringActive(reloaded.Settings),
          "after disabling widget: pinned=" + reloaded.Settings.Clipboard.ClipboardRecordingPinnedByUser + " recording=" + reloaded.Settings.Clipboard.ClipboardRecordingEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LayoutWithoutSettingsMustNotBecomeBlankOrBeSilentlyReplacedByDirect(bool withDirect)
    {
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Write(Old, "data/quick-capture/attachments/test.txt", "important");
        if (withDirect) Write(Direct, "data/settings.json", LegacySettings);
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreAppData, Run().Kind);
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run().Kind);
        Assert.Equal(LegacyLayout, File.ReadAllText(Path.Combine(Data, "widget-layout.json")));
        Assert.Equal("important", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/test.txt")));
    }

    [Fact]
    public void OlderCacheLockShouldNotBlockActiveStoreProfile()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        var retained = Write(Cache, "DeskBox/data.migrated-to-appdata/obsolete.bin", "old");
        string saved = Path.Combine(New + "-recovery", "legacy-cache/data.migrated-to-appdata/obsolete.bin");
        using (File.Open(retained, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreAppData, Run().Kind);
            Assert.True(File.Exists(Path.Combine(Data, "settings.json")));
            Assert.False(File.Exists(saved));
        }
        Write(New, "data/widget-layout.json", LegacyLayout.Replace("clipA", "clipB"));
        Run();
        Assert.Equal("old", File.ReadAllText(saved));
        Assert.Contains("clipB", File.ReadAllText(Path.Combine(Data, "widget-layout.json")));
    }

    [Fact]
    public void BackupOnlyWithDirectShouldUseTheStoreBackup()
    {
        Write(New, "data/settings.json.bak", LegacySettings);
        Write(New, "data/widget-layout.json", LegacyLayout);
        Write(Direct, "data/settings.json", "{}");
        var first = Run();
        Assert.NotEqual(ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, first.Kind);
    }

    [Fact]
    public async Task FreshProfileMustNotRevertTo162WhenSettingsIsMissing()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Run();
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, db.Settings.SchemaVersion);
        Write(New, "data/settings.json.bak", "{");
        Write(New, "data/widget-layout.json", LegacyLayout.Replace("clipA", "clipB"));
        Write(New, "data/quick-capture/attachments/after-upgrade.txt", "new");
        File.Delete(Path.Combine(Data, "settings.json"));
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run().Kind);
        Assert.Contains("clipB", File.ReadAllText(Path.Combine(Data, "widget-layout.json")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/after-upgrade.txt")));
        Assert.Empty(Directory.GetDirectories(New, ".store-previous-*"));
    }

    [Fact]
    public async Task PreserveFreeTextInNotes()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        string original = "Old backup log referenced " + Path.Combine(Old, "data", "settings.json") + " in 1.6.2";
        var qc = new QuickCaptureStore(Path.Combine(Old, "data", "quick-capture"));
        await qc.SaveAsync(new QuickCaptureStoreData { Items = [new QuickCaptureItem { Body = original, Title = "note A" }] });
        Run();
        var loaded = await new QuickCaptureStore(Path.Combine(Data, "quick-capture")).LoadAsync();
        Assert.Equal(original, Assert.Single(loaded.Items).Body);
    }

    [Fact]
    public void MissingCustomFolderMustNotResurrectLegacy()
    {
        var user = Path.Combine(dir.FullName, "mock-user");
        var local = Path.Combine(user, "AppData", "Local");
        string custom = Path.Combine(dir.FullName, "disk2", "DeskBoxData");
        string original = Path.Combine(user, "DeskBox", ".appdata");
        Write(original, "data/settings.json", LegacySettings);
        Write(original, "data/widget-layout.json", LegacyLayout);
        var dp = new DeskBoxDataPathService(null, true, local, user, true, true, false);
        ChannelMigrationService.RunStartupChannelMigration(dp, AppDistributionChannel.MicrosoftStore, true, "zh-CN", (_, _) => false, () => false, p => p);
        Write(custom, "data/settings.json", "{}");
        Write(custom, "data/widget-layout.json", LegacyLayout.Replace("clipA", "clipB"));
        AppDataRootBootstrapStore.SaveCustomRoot(true, local, user, custom, dp.RootPath, false);
        Directory.Move(custom, custom + "-renamed");
        var after = new DeskBoxDataPathService(null, true, local, user, true, true, false);
        Assert.True(after.IsConfiguredCustomRootUnavailable);
        var res = ChannelMigrationService.RunStartupChannelMigration(after, AppDistributionChannel.MicrosoftStore, true, "zh-CN", (_, _) => false, () => false, p => p);
        Assert.False(File.Exists(Path.Combine(custom, "data", "settings.json")), "lost custom folder recreated from " + res.Kind);
    }

    [Fact]
    public async Task ControlOrdinary162To164WithDirectAndCache()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Write(Old, "data/quick-capture/attachments/important.txt", "payload");
        Write(Old + "-recovery", "automatic/old.zip", "fixture");
        Write(Direct, "data/settings.json", "{}");
        Write(Direct, "data/widget-layout.json", LegacyLayout.Replace("clipA", "direct"));
        Write(Cache, "DeskBox/data/settings.json", LegacySettings);
        Write(Cache, "DeskBox/data/widget-layout.json", LegacyLayout.Replace("clipA", "cache"));
        Assert.Equal(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreAppData, Run().Kind);
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, db.Settings.SchemaVersion);
        Assert.Contains(db.Settings.Widgets, w => w.Id == "clipA");
        Assert.Equal("payload", File.ReadAllText(Path.Combine(Data, "quick-capture/attachments/important.txt")));
        Assert.Equal("fixture", File.ReadAllText(Path.Combine(New + "-recovery", "automatic/old.zip")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Direct, "data/settings.json")));
        Assert.Equal(LegacySettings, File.ReadAllText(Path.Combine(Old, "data/settings.json")));
        Run();
        var after = new SettingsService(Data);
        await after.LoadAsync();
        Assert.Contains(after.Settings.Widgets, w => w.Id == "clipA");
    }

    [Fact]
    public async Task ControlIndependentLayoutSupportedByLoader()
    {
        Write(New, "data/widget-layout.json", LegacyLayout);
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Contains(db.Settings.Widgets, w => w.Id == "clipA");
    }

    [Fact]
    public async Task ControlDamagedPrimaryWithValidBackup()
    {
        Write(Old, "data/settings.json", "{");
        Write(Old, "data/settings.json.bak", LegacySettings);
        Write(Old, "data/widget-layout.json", "{");
        Write(Old, "data/widget-layout.json.bak", LegacyLayout);
        Run();
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, db.Settings.SchemaVersion);
        Assert.Contains(db.Settings.Widgets, w => w.Id == "clipA");
    }

    [Fact]
    public void ControlDefaultChannel()
    {
        Assert.Equal(AppDistributionService.Current.IsMicrosoftStore ? AppUpdateDeliveryKind.MicrosoftStore : AppUpdateDeliveryKind.DirectInstaller,
            AppUpdateServiceFactory.Create(AppDistributionService.Current).DeliveryKind);
    }

    [Theory]
    [InlineData(0, true, "")]
    [InlineData(80, false, "80%")]
    [InlineData(100, false, "100%")]
    public void StoreProgressHasNoFakeByteCount(int percent, bool indeterminate, string expected) =>
        Assert.Equal(expected, SettingsViewModel.FormatStoreUpdateProgress(percent, indeterminate));

    [Fact]
    public void LayoutAndAttachmentFieldsChangeButUserTextDoesNot()
    {
        const string input = """
            {"body":"D:\\Old\\data\\a.jpg","title":"D:/Old/data/a.jpg","nested":{"unknown":"D:/Old/data/a.jpg"},
             "filePath":"D:\\Old\\data\\a.jpg","imagePath":"D:/Old/data/a.jpg",
             "localImagePaths":["D:/Old/data/a.jpg","D:/unrelated/b.jpg"],"size":1.000}
            """;
        string output = StoreUserAssetMigrationFileOps.RewriteJsonPathPrefixesContent(
            input, [@"D:\Old\data\"], @"D:\New\data\");
        Assert.StartsWith(input[..input.IndexOf("\"filePath\"", StringComparison.Ordinal)], output);
        Assert.Contains(@"""filePath"":""D:\\New\\data\\a.jpg""", output);
        Assert.Contains(@"""imagePath"":""D:/New/data/a.jpg""", output);
        Assert.Contains("""["D:/New/data/a.jpg","D:/unrelated/b.jpg"]""", output);
        Assert.Contains("1.000", output);
        Assert.Equal(input + "{", StoreUserAssetMigrationFileOps.RewriteJsonPathPrefixesContent(
            input + "{", [@"D:\Old\data\"], @"D:\New\data\"));
    }

    [Fact]
    public async Task HotkeyOnlyAndExplicitPinsSurviveReload()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", """{"schemaVersion":3,"layout":{"featureWidgetEnabledStates":{"Clipboard":false}}}""");
        Run();
        var db = new SettingsService(Data);
        await db.LoadAsync();
        Assert.True(db.Settings.Clipboard.ClipboardRecordingPinnedByUser);
        Assert.True(ClipboardRuntimePolicy.IsMonitoringActive(db.Settings));
        FeatureWidgetSettings.SetEnabled(db.Settings, WidgetKind.Clipboard, true);
        ClipboardRecordingPolicy.SetRecordingByUser(db.Settings.Clipboard, false);
        await db.SaveAsync();
        var next = new SettingsService(Data);
        await next.LoadAsync();
        Assert.True(next.Settings.Clipboard.ClipboardRecordingPinnedByUser);
        Assert.False(ClipboardRuntimePolicy.IsMonitoringActive(next.Settings));
    }

    [Fact]
    public void PriorSelectionNeverFallsBackToDirectOrRetainedTreeWhenDataDisappears()
    {
        Write(Old, "data/settings.json", LegacySettings);
        Write(Old, "data/widget-layout.json", LegacyLayout);
        Write(Direct, "data/settings.json", "{}");
        Run();
        Directory.Move(Data, Data + "-offline");
        Assert.Equal(ChannelMigrationOutcomeKind.None, Run().Kind);
        Assert.False(Directory.Exists(Data));
    }
}
