using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Core.Persistence;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Device-layer domain contract for <see cref="WidgetLayoutStore"/> and the
/// 2B migration: widget layout lives in its own file under
/// DeskBox.Core.Persistence, migrates out of settings.json fail-closed, and
/// stays out of every sync projection.
/// </summary>
public sealed class WidgetLayoutStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(), "deskbox-layout-store-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string LayoutPath => Path.Combine(_tempRoot, "widget-layout.json");
    private string SettingsPath => Path.Combine(_tempRoot, "settings.json");

    [Theory]
    [InlineData("legacy", true)]
    [InlineData("edited", false)]
    [InlineData("explicit-off", false)]
    [InlineData("damaged", false)]
    [InlineData("future", false)]
    public async Task OnlyAnUnchangedLegacyRewriteCanRecoverLayering(string scenario, bool shouldRestore)
    {
        Directory.CreateDirectory(_tempRoot);
        var layout = new WidgetLayoutSettingsSlice
        {
            AdaptiveDisplayLayout = true, ActiveWidgetTopologyKey = "home",
            Widgets = [new() { Id = "one", Name = "Excluded from backup" }, new() { Id = "two" }]
        };
        var profile = new WidgetTopologyLayoutProfile
        {
            Monitors = [new() { StableId = "panel" }],
            Surfaces = new() { ["one"] = new() { AuthoredAtUtc = DateTimeOffset.UtcNow }, ["two"] = new() },
            Arrangements = [new("panel", "mode", 1920, 1040, 5, new()
            {
                ["one"] = new(100,100,280,400,false,0),
                ["two"] = new(160,120,280,400,false,0)
            })]
        };
        layout.WidgetTopologyLayouts["home"] = profile;
        var store = new WidgetLayoutStore(LayoutPath);
        store.StageLayeredPlacements(layout);
        Assert.False(File.Exists(LayoutPath + ".placements"));
        await store.CommitLayeredPlacementsAsync();
        Assert.DoesNotContain("Excluded from backup", await File.ReadAllTextAsync(LayoutPath + ".placements"));
        profile.Arrangements = null;
        layout.AdaptiveDisplayLayout = false;
        if (scenario == "edited") profile.Surfaces["one"].AuthoredAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        if (scenario == "damaged") await File.WriteAllTextAsync(LayoutPath + ".placements","{");
        await WriterFor(layout)(LayoutPath);
        var document = await ReadObjectAsync(LayoutPath);
        if (scenario != "explicit-off") document["layout"]!.AsObject().Remove("adaptiveDisplayLayout");
        if (scenario == "future") document["schemaVersion"] = WidgetLayoutStore.CurrentSchemaVersion + 1;
        await File.WriteAllTextAsync(LayoutPath, document.ToJsonString());
        var loaded = await new WidgetLayoutStore(LayoutPath).LoadAsync(new());
        Assert.Equal(shouldRestore, loaded.Data.AdaptiveDisplayLayout);
        Assert.Equal(shouldRestore, loaded.Data.WidgetTopologyLayouts["home"].Arrangements?.Count == 1);
        Assert.Equal(2, loaded.Data.Widgets.Count);
    }

    private static WidgetLayoutSettingsSlice CreateSeed(string widgetId, int groupCount = 0) =>
        new()
        {
            Widgets = [new WidgetConfig { Id = widgetId, WidgetKind = WidgetKind.Todo }],
            WidgetGroups = Enumerable
                .Range(0, groupCount)
                .Select(_ => new WidgetGroupConfig())
                .ToList(),
            FeatureWidgetEnabledStates = new Dictionary<string, bool> { ["Todo"] = true },
            DeletedWidgetIds = [$"tomb-{widgetId}"],
        };

    private static Func<string, Task> WriterFor(WidgetLayoutSettingsSlice slice) =>
        async tempPath =>
        {
            await using var stream = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(
                stream,
                new WidgetLayoutDocument { Layout = slice },
                WidgetLayoutJsonContext.Default.WidgetLayoutDocument);
            stream.Flush(flushToDisk: true);
        };

    private static async Task<JsonObject> ReadObjectAsync(string path)
    {
        byte[] json = await File.ReadAllBytesAsync(path);
        return JsonNode.Parse(json)!.AsObject();
    }

    // ── Three-domain ownership contract ────────────────────────────────

    [Fact]
    public void SettingsWireKeys_AreExactlyTheDeviceLayoutMembers()
    {
        // The strip set IS the migration surface: a member added to the slice
        // without a conscious ownership decision fails here, and a facade key
        // renamed without updating the slice fails here too.
        // Stack navigation settings belong to this device, just like the other group defaults.
        string[] expected =
        [
            "featureWidgetEnabledStates",
            "widgets",
            "widgetDefaultBoundScreenId",
            "widgetNewPlacementTarget",
            "widgetDisplayDisconnectBehavior",
            "widgetDisplayScalingMode",
            "adaptiveDisplayLayout",
            "widgetGroups",
            "widgetTopologyLayouts",
            "activeWidgetTopologyKey",
            "widgetGroupsEnabled",
            "widgetGroupDefaultNavigationStyle",
            "widgetGroupDefaultTitleDisplayMode",
            "widgetGroupWheelSwitchEnabled",
            "widgetGroupHoverSwitchEnabled",
            "widgetGroupSwitchAnimationStyle",
            "widgetGroupStackOptions",
            "deletedWidgetIds",
        ];

        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            WidgetLayoutStore.SettingsWireKeys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LayoutFile_IsNeverInAnyCloudBackupDomain()
    {
        foreach (CloudBackupDomain scope in Enum.GetValues<CloudBackupDomain>())
        {
            Assert.False(
                CloudBackupDomains.IsInScope(scope, "widget-layout.json"),
                $"widget-layout.json must stay device-local (scope {scope})");
        }
    }

    [Fact]
    public void SliceHasExactlyTheExpectedMembers()
    {
        // Adaptive layout is device-local, like the per-screen scaling mode.
        // Each additional member is a device-vs-user-data decision:
        // it lands in the file AND the settings strip set automatically, so
        // this pins the count.
        Assert.Equal(
            18,
            typeof(WidgetLayoutSettingsSlice).GetProperties(
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public).Length);
    }

    // ── Store behavior ─────────────────────────────────────────────────

    [Fact]
    public async Task ReEnumeratedMonitor_UpgradesFiveWidgetLayoutAndPersistsBindingsAcrossRestart()
    {
        const string previous = @"\\?\DISPLAY#TCL2702#old-port#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        const string current = @"\\?\DISPLAY#TCL2702#new-port#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        const string oldKey = "v4-000000000000000000000001";
        var layout = new WidgetLayoutSettingsSlice { ActiveWidgetTopologyKey = oldKey };
        var monitor = new WidgetTopologyMonitorProfile
        {
            StableId = previous, DeviceName = @"\\.\DISPLAY1", IsPrimary = true,
            MonitorWidth = 3840, MonitorHeight = 2160, WorkAreaWidth = 3840, WorkAreaHeight = 2052,
            DpiScale = 2.25
        };
        layout.WidgetTopologyLayouts[oldKey] = new() { Monitors = [monitor] };
        for (int i = 0; i < 5; i++)
        {
            layout.Widgets.Add(new WidgetConfig
            {
                Id = $"widget-{i}", X = 90 + i * 720, Y = 90, Width = 250 + i, Height = 300 + i,
                BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
                PositionMonitorStableId = previous, PositionAnchor = WidgetPositionAnchors.LeftTop,
                PositionMarginX = 40 + i * 320, PositionMarginY = 40,
                ScreenBindingMode = WidgetScreenBindingMode.Pinned, BoundScreenId = previous,
                LastUserPlacementTopologyKey = oldKey
            });
        }

        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(layout);
        var settings = new AppSettings();
        settings.WidgetLayout.CopyFrom((await store.LoadAsync(new())).Data);
        monitor.StableId = current;
        monitor.HardwareId = "verified-serial";
        var snapshot = WidgetTopologyLayoutService.CreateSnapshotForTest(monitor);
        var service = new WidgetTopologyLayoutService();
        Assert.True(service.Activate(settings, snapshot));
        Assert.True(await store.SaveCheckedAsync(WriterFor(settings.WidgetLayout)));

        var restored = new AppSettings();
        restored.WidgetLayout.CopyFrom((await new WidgetLayoutStore(LayoutPath).LoadAsync(new())).Data);
        new WidgetTopologyLayoutService().Activate(restored, snapshot);
        Assert.Equal(snapshot.Key, Assert.Single(restored.WidgetTopologyLayouts).Key);
        Assert.Equal("verified-serial", restored.WidgetTopologyLayouts[snapshot.Key].Monitors.Single().HardwareId);
        Assert.Equal(5, restored.Widgets.Count);
        for (int i = 0; i < 5; i++)
        {
            var widget = restored.Widgets[i];
            Assert.Equal((90d + i * 720, 90d, 250d + i, 300d + i), (widget.X, widget.Y, widget.Width, widget.Height));
            Assert.Equal(current, widget.BoundScreenId);
            Assert.Equal(current, widget.PositionMonitorStableId);
            Assert.Equal(snapshot.Key, widget.LastUserPlacementTopologyKey);
        }
    }

    [Fact]
    public async Task LoadAsync_AdoptsSeed_WritesFile_ThenAuthoritative()
    {
        var store = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutSettingsSlice seed = CreateSeed("w1", groupCount: 1);

        WidgetLayoutLoadResult result = await store.LoadAsync(seed);

        Assert.True(result.Authoritative);
        Assert.True(store.IsAuthoritative);
        Assert.True(File.Exists(LayoutPath));
        Assert.Same(seed, result.Data);

        JsonObject doc = await ReadObjectAsync(LayoutPath);
        Assert.Equal(WidgetLayoutStore.CurrentSchemaVersion, doc["schemaVersion"]!.GetValue<int>());
        JsonObject layout = doc["layout"]!.AsObject();
        Assert.Single(layout["widgets"]!.AsArray());
        Assert.Single(layout["widgetGroups"]!.AsArray());
        Assert.True(layout["featureWidgetEnabledStates"]!["Todo"]!.GetValue<bool>());

        // The file — not the seed — is now the authority.
        seed.Widgets.Clear();
        var reloaded = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult second = await reloaded.LoadAsync(CreateSeed("other"));
        Assert.True(second.Authoritative);
        Assert.Equal("w1", Assert.Single(second.Data.Widgets).Id);
    }

    [Fact]
    public async Task LoadAsync_FileWinsOverStaleLegacySeed()
    {
        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(CreateSeed("durable"));
        Assert.True(File.Exists(LayoutPath));

        var reloaded = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await reloaded.LoadAsync(CreateSeed("stale"));

        Assert.True(result.Authoritative);
        Assert.Equal("durable", Assert.Single(result.Data.Widgets).Id);
    }

    [Fact]
    public async Task LoadAsync_UnwritableAdoption_StaysPending_KeepsSeed()
    {
        // A directory where the layout FILE should be makes every write fail.
        Directory.CreateDirectory(LayoutPath);
        var store = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutSettingsSlice seed = CreateSeed("legacy");

        WidgetLayoutLoadResult result = await store.LoadAsync(seed);

        Assert.False(result.Authoritative);
        Assert.False(store.IsAuthoritative);
        Assert.Same(seed, result.Data);
        Assert.Single(result.Data.Widgets);
    }

    [Fact]
    public async Task LoadAsync_CorruptFile_StaysPending_PreservesQuarantine()
    {
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(LayoutPath, "{ not json");

        var store = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await store.LoadAsync(CreateSeed("rescued"));

        // Fail-closed: the corrupt primary was quarantined for forensics, and
        // the store must NOT stamp a fresh file over the only surviving copy.
        Assert.False(result.Authoritative);
        Assert.Single(result.Data.Widgets);
        Assert.NotEmpty(Directory.GetFiles(_tempRoot, "*.corrupt-*"));
        Assert.False(File.Exists(LayoutPath));
    }

    [Fact]
    public async Task LoadAsync_CorruptFile_RecoversFromBackup()
    {
        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(CreateSeed("durable"));
        Assert.True(await store.SaveCheckedAsync(WriterFor(CreateSeed("durable"))));
        Assert.True(File.Exists($"{LayoutPath}.bak"));

        await File.WriteAllTextAsync(LayoutPath, "{ not json");

        var reloaded = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await reloaded.LoadAsync(CreateSeed("stale"));

        // .bak restores the last-good layout; the corrupt primary is
        // preserved for forensics.
        Assert.True(result.Authoritative);
        Assert.Equal("durable", Assert.Single(result.Data.Widgets).Id);
        Assert.NotEmpty(Directory.GetFiles(_tempRoot, "*.corrupt-*"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task LockedLayout_FallbackIsReadOnlyUntilFullReload(bool hasPrimary, bool lockBackup)
    {
        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(CreateSeed("previous"));
        Assert.True(await store.SaveCheckedAsync(WriterFor(CreateSeed("latest"))));
        string backup = ResilientJsonStore.GetBackupPath(LayoutPath);
        if (!hasPrimary) File.Delete(LayoutPath);
        string? primaryBytes = hasPrimary ? await File.ReadAllTextAsync(LayoutPath) : null;
        string backupBytes = await File.ReadAllTextAsync(backup);
        WidgetLayoutLoadResult result;
        using (hasPrimary ? File.Open(LayoutPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
        using (lockBackup ? File.Open(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            result = await store.LoadAsync(CreateSeed("seed"));

        Assert.True(result.ReadIncomplete);
        Assert.False(result.Authoritative);
        Assert.False(result.NeedsPersist);
        Assert.False(store.IsAuthoritative);
        Assert.False(store.CanWrite);
        Assert.Equal(lockBackup ? "seed" : "previous", Assert.Single(result.Data.Widgets).Id);
        Assert.False(await store.SaveCheckedAsync(WriterFor(result.Data)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(WriterFor(result.Data)));
        Assert.Equal(hasPrimary, File.Exists(LayoutPath));
        if (hasPrimary) Assert.Equal(primaryBytes, await File.ReadAllTextAsync(LayoutPath));
        Assert.Equal(backupBytes, await File.ReadAllTextAsync(backup));

        var retried = await store.LoadAsync(CreateSeed("seed"));
        Assert.False(retried.ReadIncomplete);
        Assert.True(retried.Authoritative);
        Assert.True(store.CanWrite);
        Assert.Equal(hasPrimary ? "latest" : "previous", Assert.Single(retried.Data.Widgets).Id);
        Assert.True(await store.SaveCheckedAsync(WriterFor(retried.Data)));
    }

    [Fact]
    public async Task LockedLayout_V1BackupCannotAdoptAQuarantinedLayout()
    {
        Directory.CreateDirectory(_tempRoot);
        await WriterFor(CreateSeed("latest"))(LayoutPath);
        string quarantine = LayoutPath + ".corrupt-20261228-120000";
        await WriterFor(CreateSeed("unrelated"))(quarantine);
        await File.WriteAllTextAsync(ResilientJsonStore.GetBackupPath(LayoutPath),
            """{"schemaVersion":1,"layout":{"widgets":null}}""");
        var store = new WidgetLayoutStore(LayoutPath);
        using (File.Open(LayoutPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await store.LoadAsync(new(), allowRollbackQuarantineRecovery: true);
            Assert.True(result.ReadIncomplete);
            Assert.Empty(result.Data.Widgets);
            Assert.False(result.NeedsPersist);
        }
        Assert.True(File.Exists(quarantine));
        Assert.Equal("latest", Assert.Single((await store.LoadAsync(new())).Data.Widgets).Id);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":1,"layout":null}""")]
    public async Task LoadAsync_StructurallyEmptyFile_StaysPending_KeepsSeed(string content)
    {
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(LayoutPath, content);

        var store = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await store.LoadAsync(CreateSeed("rescued"));

        // Same fail-closed contract as torn JSON: a parseable-but-empty
        // document must never become an authoritative empty layout — the
        // next save would strip the real keys out of settings.json too.
        Assert.False(result.Authoritative);
        Assert.False(store.IsAuthoritative);
        Assert.Single(result.Data.Widgets);
        Assert.NotEmpty(Directory.GetFiles(_tempRoot, "*.corrupt-*"));
    }

    [Fact]
    public async Task LoadAsync_StructurallyEmptyPrimary_RecoversFromBackup()
    {
        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(CreateSeed("durable"));
        Assert.True(await store.SaveCheckedAsync(WriterFor(CreateSeed("durable"))));

        await File.WriteAllTextAsync(LayoutPath, "null");

        var reloaded = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await reloaded.LoadAsync(CreateSeed("stale"));

        Assert.True(result.Authoritative);
        Assert.Equal("durable", Assert.Single(result.Data.Widgets).Id);
        Assert.NotEmpty(Directory.GetFiles(_tempRoot, "*.corrupt-*"));
    }

    [Fact]
    public async Task LoadAsync_NullCollections_FlaggedForPersist()
    {
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            LayoutPath,
            """{"schemaVersion":1,"layout":{"widgets":null,"widgetGroups":null}}""");

        var store = new WidgetLayoutStore(LayoutPath);
        WidgetLayoutLoadResult result = await store.LoadAsync(CreateSeed("x"));

        Assert.True(result.Authoritative);
        Assert.True(result.NeedsPersist);
        Assert.NotNull(result.Data.Widgets);
        Assert.NotNull(result.Data.WidgetGroups);
    }

    // ── SettingsService integration ────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedLayout_DefersSettingsMigrationAndRuleChanges(bool hasPrimary)
    {
        Directory.CreateDirectory(_tempRoot);
        string backup = ResilientJsonStore.GetBackupPath(LayoutPath);
        var latest = CreateSeed("target");
        latest.Widgets[0].WidgetKind = WidgetKind.File;
        await WriterFor(latest)(hasPrimary ? LayoutPath : backup);
        if (hasPrimary) await WriterFor(CreateSeed("previous"))(backup);
        const string settings = """
            {"schemaVersion":22,"desktopAutoOrganizationEnabled":true,
             "desktopOrganizationRules":[{"targetWidgetId":"target","extensions":[".txt"]}]}
            """;
        await File.WriteAllTextAsync(SettingsPath, settings);
        var service = new SettingsService(_tempRoot);
        using (File.Open(hasPrimary ? LayoutPath : backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await service.LoadAsync();

        Assert.True(service.LoadCommitFailed);
        Assert.False(service.CanMutateProfile);
        Assert.False(await service.TryReloadFromDiskAsync());
        Assert.False(await service.SaveCheckedAsync());
        Assert.Equal(0, service.LayoutFileWriteCountForTesting);
        Assert.Equal(0, service.SettingsFileWriteCountForTesting);
        Assert.Equal(settings, await File.ReadAllTextAsync(SettingsPath));
        Assert.False(File.Exists(Path.Combine(_tempRoot, SettingsFileCompatibility.Companion)));
        Assert.Equal(hasPrimary, File.Exists(LayoutPath));

        await service.LoadAsync();
        Assert.False(service.LoadCommitFailed);
        Assert.True(service.CanMutateProfile);
        Assert.Equal("target", Assert.Single(service.Settings.Widgets).Id);
        Assert.True(service.Settings.DesktopAutoOrganizationEnabled);
        Assert.True(Assert.Single(service.Settings.DesktopOrganizationRules).IsEnabled);
        Assert.True(await service.SaveCheckedAsync());
    }

    [Fact]
    public async Task SettingsService_AdoptsLayout_ThenStripsKeysOnSave()
    {
        var settings = new AppSettings();
        settings.Widgets.Add(new WidgetConfig { Id = "w1", WidgetKind = WidgetKind.Todo });
        settings.FeatureWidgetEnabledStates["Todo"] = true;
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            SettingsPath,
            JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));

        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();

        Assert.True(service.Layout.IsAuthoritative);
        Assert.True(File.Exists(LayoutPath));
        Assert.Equal("w1", Assert.Single(service.Settings.Widgets).Id);

        await service.SaveAsync();

        JsonObject saved = await ReadObjectAsync(SettingsPath);
        foreach (string key in WidgetLayoutStore.SettingsWireKeys)
        {
            Assert.False(saved.ContainsKey(key), $"settings.json still carries '{key}'");
        }
        Assert.True(saved.ContainsKey("theme"));
        Assert.True(saved.ContainsKey("schemaVersion"));

        JsonObject layout = await ReadObjectAsync(LayoutPath);
        Assert.Equal("w1",
            layout["layout"]!["widgets"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("Todo",
            layout["layout"]!["widgets"]![0]!["widgetKind"]!.GetValue<string>());
    }

    [Fact]
    public async Task SettingsService_LayoutRoundTrip_SurvivesReload()
    {
        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();
        service.Settings.Widgets.Add(new WidgetConfig { Id = "persisted", WidgetKind = WidgetKind.File });
        await service.SaveAsync();

        var reloaded = new SettingsService(_tempRoot);
        await reloaded.LoadAsync();

        Assert.Equal("persisted", Assert.Single(reloaded.Settings.Widgets).Id);
    }

    [Fact]
    public async Task SettingsService_PendingAdoption_KeepsKeysInSettingsJson()
    {
        // The layout path is a directory → the adoption write always fails.
        Directory.CreateDirectory(LayoutPath);
        var settings = new AppSettings();
        settings.Widgets.Add(new WidgetConfig { Id = "w1", WidgetKind = WidgetKind.Todo });
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            SettingsPath,
            JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));

        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();
        Assert.False(service.Layout.IsAuthoritative);
        Assert.Single(service.Settings.Widgets);

        await service.SaveAsync();

        // Fail-closed: layout data still lives (and round-trips) through
        // settings.json until the adoption write can succeed.
        JsonObject saved = await ReadObjectAsync(SettingsPath);
        Assert.Single(saved["widgets"]!.AsArray());
        Assert.Equal("w1", saved["widgets"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task SettingsService_FileWinsOverStaleSettingsKeys()
    {
        // Layout file exists with real data while settings.json still carries
        // different legacy keys (the crash-window state) — the file must win.
        var store = new WidgetLayoutStore(LayoutPath);
        await store.LoadAsync(CreateSeed("durable"));

        var settings = new AppSettings();
        settings.Widgets.Add(new WidgetConfig { Id = "stale", WidgetKind = WidgetKind.File });
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            SettingsPath,
            JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));

        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();

        Assert.Equal("durable", Assert.Single(service.Settings.Widgets).Id);
    }

    [Fact]
    public async Task SettingsService_LayoutWriteFailure_KeepsKeysInSettingsJson()
    {
        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();
        Assert.True(service.Layout.IsAuthoritative);
        Assert.True(File.Exists(LayoutPath));

        // Break the layout path: the next layout commit cannot land, so the
        // slice exists only in memory — settings.json must keep carrying the
        // keys (fail-closed) rather than strip them into the void.
        File.Delete(LayoutPath);
        Directory.CreateDirectory(LayoutPath);

        service.Settings.Widgets.Add(new WidgetConfig { Id = "survivor", WidgetKind = WidgetKind.Todo });
        bool saved = await service.SaveCheckedAsync(notifySubscribers: false);

        Assert.False(saved);
        JsonObject settings = await ReadObjectAsync(SettingsPath);
        Assert.Equal("survivor", settings["widgets"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task SettingsService_FailedAdoption_RetriesOnNextLaunch()
    {
        // First launch: the layout path is a directory, so adoption cannot
        // commit — pending, data stays in settings.json.
        Directory.CreateDirectory(LayoutPath);
        var settings = new AppSettings();
        settings.Widgets.Add(new WidgetConfig { Id = "retry", WidgetKind = WidgetKind.Todo });
        await File.WriteAllTextAsync(
            SettingsPath,
            JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));

        var first = new SettingsService(_tempRoot);
        await first.LoadAsync();
        Assert.False(first.Layout.IsAuthoritative);

        // Next launch: the obstruction is gone; DefaultMissing adopts again.
        Directory.Delete(LayoutPath);
        var second = new SettingsService(_tempRoot);
        await second.LoadAsync();

        Assert.True(second.Layout.IsAuthoritative);
        Assert.Equal("retry", Assert.Single(second.Settings.Widgets).Id);
        JsonObject doc = await ReadObjectAsync(LayoutPath);
        Assert.Equal("retry", doc["layout"]!["widgets"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task SettingsService_NewerSchemaLayout_IsNeverOverwritten()
    {
        // A file stamped by a future build still loads (its known fields are
        // authoritative) but must stay pristine: the typed slice cannot
        // represent "futureField", so writing it back would silently destroy
        // data the next build expects.
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            LayoutPath,
            """
            {"schemaVersion":99,"futureField":42,"layout":{"widgets":[{"id":"future","widgetKind":"Todo"}]}}
            """);

        var service = new SettingsService(_tempRoot);
        await service.LoadAsync();

        Assert.True(service.Layout.IsAuthoritative);
        Assert.False(service.Layout.CanWrite);
        Assert.Equal("future", Assert.Single(service.Settings.Widgets).Id);

        // Layout mutations cannot persist anywhere while the file is
        // read-only — the save must report failure (and keep the redundant
        // settings keys) instead of a false success that discards them.
        Assert.False(await service.SaveCheckedAsync(notifySubscribers: false));
        Assert.NotNull(service.LastPersistenceFailure);

        string layout = await File.ReadAllTextAsync(LayoutPath);
        Assert.Contains("\"schemaVersion\":99", layout);
        Assert.Contains("\"futureField\":42", layout);

        JsonObject saved = await ReadObjectAsync(SettingsPath);
        Assert.True(saved.ContainsKey("widgets"));
    }

    // ── 第 30 批 real-data drill ────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdaptiveLayout_IsLocalAndNewInstallOnly_AndKeepsLegacyAndPhysicalTunings(bool fresh)
    {
        Directory.CreateDirectory(_tempRoot);
        if (!fresh)
        {
            var old = JsonNode.Parse(JsonSerializer.Serialize(new AppSettings(),
                SettingsJsonContext.Default.AppSettings))!.AsObject();
            old.Remove("adaptiveDisplayLayout");
            await File.WriteAllTextAsync(SettingsPath, old.ToJsonString());
        }
        var first = new SettingsService(_tempRoot);
        await first.LoadAsync();
        Assert.Equal(fresh, first.Settings.WidgetLayout.AdaptiveDisplayLayout);
        var layout = first.Settings.WidgetLayout;
        layout.AdaptiveDisplayLayout = true;
        var widget = new WidgetConfig
        {
            Id = "test-file", WidgetKind = WidgetKind.File, Width = 450, Height = 300,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
            PositionAnchor = WidgetPositionAnchors.LeftTop, PositionMarginX = 20, PositionMarginY = 40,
            PositionMonitorStableId = "primary", PositionMonitorDeviceName = "TEST"
        };
        layout.Widgets.Add(widget);
        var service = new WidgetTopologyLayoutService();
        WidgetDisplayTopologySnapshot Frame(int w, int h, double dpi) =>
            WidgetTopologyLayoutService.CreateSnapshotForTest(new WidgetTopologyMonitorProfile
            {
                StableId = "primary", DeviceName = "TEST", IsPrimary = true,
                MonitorWidth = w, MonitorHeight = h, WorkAreaWidth = w, WorkAreaHeight = h, DpiScale = dpi
            });
        var original = Frame(1920,1080,1);
        var high = Frame(3840,2160,2);
        service.Activate(first.Settings, original);
        var entry = layout.WidgetTopologyLayouts[original.Key].Surfaces[widget.Id];
        entry.FrameReferences = new() { ["1440x860"] = new WidgetSurfaceLayoutReference
        {
            FrameWidth = 1440, FrameHeight = 860, PositionAnchor = WidgetPositionAnchors.LeftTop,
            Width = 307, Height = 220
        }};
        service.Activate(first.Settings, high);
        widget.Width = 375;
        service.CaptureSurface(first.Settings, widget, high, 1);
        await first.SaveAsync();
        Assert.False((await ReadObjectAsync(SettingsPath)).ContainsKey("adaptiveDisplayLayout"));
        Assert.True((await ReadObjectAsync(LayoutPath))["layout"]!["adaptiveDisplayLayout"]!.GetValue<bool>());
        var second = new SettingsService(_tempRoot);
        await second.LoadAsync();
        Assert.True(second.Settings.WidgetLayout.AdaptiveDisplayLayout);
        var stored = second.Settings.WidgetLayout.WidgetTopologyLayouts[original.Key].Surfaces[widget.Id];
        Assert.Equal(450, stored.Reference!.Width);
        Assert.Equal(307, stored.FrameReferences!["1440x860"].Width);
        var exact = stored.FrameReferences[WidgetTopologyLayoutService.AdaptiveMode(high.Monitors[0])];
        Assert.Equal(375, exact.Width);
        Assert.Equal(1, exact.SnappedEdges);
        Assert.Equal(5, exact.InitialSnapSpacing);
    }

    [Fact]
    public async Task SettingsService_RealDataDrill_AdoptsGroupsMembersTopology_AndIsStableAcrossRestart()
    {
        // The full device-domain shape a legacy profile can carry: 2 groups
        // with 2 members each plus a standalone widget, per-topology layout
        // memory for two monitor arrangements, an active-topology key, and a
        // deletion tombstone. New-version startup must adopt it all into
        // widget-layout.json, strip the eleven keys from settings.json on the
        // first durable save, and reload identically on the next launch.
        // (Rolling an OLD build over the migrated profile reads a
        // settings.json without layout keys and falls back to the default
        // layout — the recorded downgrade trade-off, same stance as 2B-2.)
        var legacy = new AppSettings();
        WidgetConfig CreateMember(string id, bool visible = true) => new()
        {
            Id = id,
            WidgetKind = WidgetKind.File,
            Name = $"widget-{id}",
            IsVisible = visible,
            X = 100,
            Y = 100,
            Width = 300,
            Height = 400,
        };

        legacy.Widgets.AddRange(
        [
            CreateMember("m1"), CreateMember("m2"),
            CreateMember("m3"), CreateMember("m4"),
            CreateMember("s1"),
        ]);
        legacy.WidgetGroups.AddRange(
        [
            new WidgetGroupConfig
            {
                Id = "group-a",
                SurfaceId = "surface-a",
                Name = "Files and notes",
                MemberIds = ["m1", "m2"],
                ActiveMemberId = "m2",
                IsVisible = true,
                X = 40, Y = 80, Width = 320, Height = 480,
                PositionMonitorKey = "mon-a",
                PositionMonitorDeviceName = @"\\.\DISPLAY1",
                PositionMonitorWasPrimary = true,
            },
            new WidgetGroupConfig
            {
                Id = "group-b",
                SurfaceId = "surface-b",
                Name = "Second desk",
                MemberIds = ["m3", "m4"],
                ActiveMemberId = "m3",
                IsVisible = false,
                X = 700, Y = 90, Width = 300, Height = 400,
            },
        ]);
        WidgetTopologyLayoutProfile Profile(double x, params string[] surfaceIds)
        {
            var profile = new WidgetTopologyLayoutProfile
            {
                Monitors =
                [
                    new WidgetTopologyMonitorProfile
                    {
                        StableId = "stable-1",
                        DeviceName = @"\\.\DISPLAY1",
                        IsPrimary = true,
                        MonitorWidth = 1920,
                        MonitorHeight = 1080,
                        WorkAreaWidth = 1920,
                        WorkAreaHeight = 1040,
                        DpiScale = 1.25,
                    },
                ],
            };
            foreach (string surfaceId in surfaceIds)
            {
                profile.Surfaces[surfaceId] = new WidgetSurfaceLayoutProfile
                {
                    X = x,
                    Y = 50,
                    Width = 320,
                    Height = 480,
                    PositionMonitorStableId = "stable-1",
                };
            }

            return profile;
        }

        legacy.WidgetTopologyLayouts["v3-single"] = Profile(10, "surface-a", "surface-b", "s1");
        legacy.WidgetTopologyLayouts["v3-dual"] = Profile(2200, "surface-a", "s1");
        legacy.ActiveWidgetTopologyKey = "v3-dual";
        legacy.DeletedWidgetIds = ["tomb-removed"];
        legacy.FeatureWidgetEnabledStates["Music"] = true;

        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            SettingsPath,
            JsonSerializer.Serialize(legacy, SettingsJsonContext.Default.AppSettings));

        // New-version startup: adopt, then the first durable save strips the
        // legacy keys (the startup restore path saves immediately in a real
        // launch, SaveAsync stands in for it here).
        var first = new SettingsService(_tempRoot);
        await first.LoadAsync();

        Assert.True(first.Layout.IsAuthoritative);
        Assert.True(File.Exists(LayoutPath));

        await first.SaveAsync();

        JsonObject stripped = await ReadObjectAsync(SettingsPath);
        foreach (string key in WidgetLayoutStore.SettingsWireKeys)
        {
            Assert.False(stripped.ContainsKey(key), $"settings.json still carries '{key}'");
        }

        // The store file is the single owner and carries the whole shape.
        JsonObject layoutDoc = await ReadObjectAsync(LayoutPath);
        JsonObject layout = layoutDoc["layout"]!.AsObject();
        Assert.Equal(5, layout["widgets"]!.AsArray().Count);
        JsonArray groups = layout["widgetGroups"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Equal(
            ["m1", "m2"],
            groups[0]!["memberIds"]!.AsArray()
                .Select(id => id!.GetValue<string>())
                .ToArray());
        Assert.Equal("m2", groups[0]!["activeMemberId"]!.GetValue<string>());
        Assert.Equal("mon-a", groups[0]!["positionMonitorKey"]!.GetValue<string>());
        JsonObject topologies = layout["widgetTopologyLayouts"]!.AsObject();
        // Schema v13: both legacy profiles carry the same monitor identity
        // set (stable-1), so they merge onto ONE v4 profile — surfaces union
        // (3), newest-usage base, active key rewritten to the v4 form.
        Assert.Single(topologies);
        string mergedKey = topologies.Select(pair => pair.Key).Single();
        Assert.StartsWith("v4-", mergedKey, StringComparison.Ordinal);
        Assert.Equal(3, topologies[mergedKey]!["surfaces"]!.AsObject().Count);
        Assert.Equal(mergedKey, layout["activeWidgetTopologyKey"]!.GetValue<string>());
        Assert.Equal(
            "tomb-removed",
            layout["deletedWidgetIds"]!.AsArray().Single()!.GetValue<string>());

        // Restart: the file loads back as the authority with the identical
        // device-domain state, and settings.json stays stripped.
        var second = new SettingsService(_tempRoot);
        await second.LoadAsync();
        await second.SaveAsync();

        Assert.True(second.Layout.IsAuthoritative);
        WidgetGroupConfig groupA = Assert.Single(
            second.Settings.WidgetGroups, g => g.Id == "group-a");
        WidgetGroupConfig groupB = Assert.Single(
            second.Settings.WidgetGroups, g => g.Id == "group-b");
        Assert.Equal(["m1", "m2"], groupA.MemberIds);
        Assert.Equal("m2", groupA.ActiveMemberId);
        Assert.Equal("surface-a", groupA.SurfaceId);
        Assert.Equal("mon-a", groupA.PositionMonitorKey);
        Assert.Equal(@"\\.\DISPLAY1", groupA.PositionMonitorDeviceName);
        Assert.True(groupA.PositionMonitorWasPrimary);
        Assert.Equal(["m3", "m4"], groupB.MemberIds);
        Assert.Equal(5, second.Settings.Widgets.Count);
        // v13 merged profile survives the restart identically: one profile,
        // unioned surfaces, the dual-era entry as the merged base for
        // surface-a (newest LastUsedAtUtc).
        Assert.Single(second.Settings.WidgetTopologyLayouts);
        WidgetTopologyLayoutProfile mergedProfile =
            second.Settings.WidgetTopologyLayouts.Values.Single();
        Assert.StartsWith("v4-", second.Settings.ActiveWidgetTopologyKey, StringComparison.Ordinal);
        Assert.Equal(3, mergedProfile.Surfaces.Count);
        Assert.Equal(
            2200,
            mergedProfile.Surfaces["surface-a"].X);
        Assert.Equal(["tomb-removed"], second.Settings.DeletedWidgetIds);
        Assert.True(second.Settings.FeatureWidgetEnabledStates["Music"]);

        JsonObject restripped = await ReadObjectAsync(SettingsPath);
        foreach (string key in WidgetLayoutStore.SettingsWireKeys)
        {
            Assert.False(restripped.ContainsKey(key), $"settings.json re-emitted '{key}'");
        }
    }

    [Fact]
    public void StyleWhitelist_IsDisjointFromDeviceLayoutWireKeys()
    {
        // 三域归属 boundary: cloud style sync ("样式同步") and the
        // device-domain layout keys ("布局不同步") must never overlap — a
        // key drifting into both whitelists would carry machine-local layout
        // state across devices inside a widget-style backup.
        string[] overlap = WidgetStyleBackupProjection.ShellKeys
            .Intersect(WidgetLayoutStore.SettingsWireKeys, StringComparer.Ordinal)
            .ToArray();
        Assert.Empty(overlap);
    }
}
