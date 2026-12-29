using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _tempRoot;
    private readonly string _settingsRoot;

    public SettingsServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        _settingsRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "settings")).FullName;
    }

    [Theory]
    [InlineData("Up")]
    [InlineData("Down")]
    [InlineData("Auto")]
    public async Task CapsuleDirectionOnly_IsListedAndCanBeResetAfterReopen(string direction)
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        var widget = new WidgetConfig { Id = "one", Name = "One", WidgetKind = WidgetKind.Todo };
        WidgetCompactExpansionDirectionPolicy.SetOverride(widget, direction);
        service.Settings.Widgets.Add(widget);
        await service.SaveAsync();

        var reopened = new SettingsService(_settingsRoot);
        await reopened.LoadAsync();
        var state = Assert.Single(CapsuleOverrideState.Enumerate(reopened.Settings));
        Assert.Equal("Settings.Capsule.ExpansionDirection." + direction, state.DirectionLabelKey);
        var reset = new CapsuleOverrideReset(CapsuleOverrideResetScope.WidgetAndGroup, state.Widget.Id);
        Assert.True(CapsuleOverrideResetter.Run(reopened.Settings, reset));
        Assert.False(CapsuleOverrideResetter.Run(reopened.Settings, reset));
        await reopened.SaveAsync();

        var final = new SettingsService(_settingsRoot);
        await final.LoadAsync();
        Assert.Contains(final.Settings.Widgets, w => w.Id == state.Widget.Id);
        Assert.Empty(CapsuleOverrideState.Enumerate(final.Settings));
    }

    [Fact]
    public void GroupOnlyOverrides_ShowOnMembersAndRespectPartialResets()
    {
        var other = new WidgetConfig { Id = "other" };
        WidgetCompactExpansionDirectionPolicy.SetOverride(other, "Down");
        var settings = new AppSettings
        {
            Widgets = [new() { Id = "a" }, new() { Id = "b" }, other],
            WidgetGroups = [new() { MemberIds = ["a", "b"], CollapseBehavior = "Smart",
                CompactExpansionDirection = "Up", CompactWidth = 180, CompactPlacement = new() }]
        };
        var states = CapsuleOverrideState.Enumerate(settings).ToArray();
        Assert.Equal(3, states.Length);
        Assert.All(states.Take(2), state =>
        {
            Assert.Equal("Settings.Capsule.ExpansionDirection.Up", state.DirectionLabelKey);
            Assert.Equal(WidgetCollapseBehavior.Smart, state.Behavior);
            Assert.Equal(180d, state.Width);
            Assert.True(state.HasPlacement);
        });
        Assert.True(CapsuleOverrideResetter.Run(settings, new(CapsuleOverrideResetScope.WidthsOnly)));
        Assert.True(CapsuleOverrideResetter.Run(settings, new(CapsuleOverrideResetScope.BehaviorOnly)));
        var member = CapsuleOverrideState.Enumerate(settings).First();
        Assert.Null(member.Width);
        Assert.Equal(WidgetCollapseBehavior.System, member.Behavior);
        Assert.True(member.HasPlacement);
        Assert.NotNull(member.DirectionLabelKey);
        Assert.True(CapsuleOverrideResetter.Run(settings, new(CapsuleOverrideResetScope.WidgetAndGroup, "b")));
        Assert.Same(other, Assert.Single(CapsuleOverrideState.Enumerate(settings)).Widget);
        Assert.True(CapsuleOverrideResetter.Run(settings, new(CapsuleOverrideResetScope.All)));
        Assert.Empty(CapsuleOverrideState.Enumerate(settings));
    }

    [Fact]
    public async Task LoadAsync_MissingSettingsKeepsInitialFileWidgetSetupPending()
    {
        var service = new SettingsService(_settingsRoot);

        await service.LoadAsync();

        Assert.Equal(SettingsLoadRecoveryState.DefaultsForMissingFile, service.LastLoadRecoveryState);
        Assert.False(service.Settings.HasResolvedInitialFileWidgetSetup);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, service.Settings.SchemaVersion);
        Assert.True(service.Settings.FileStacksEnabled);
        Assert.False(service.Settings.FileStackAutoStacking);
        Assert.Equal(
            SettingsService.NormalizeManagedStorageRootPath(
                SettingsService.GetRecommendedManagedStorageRootPath()),
            service.Settings.DefaultManagedStorageRootPath);
    }

    [Fact]
    public async Task ExplicitClipboardPreferencesSurviveRestartIndependentlyOfWidgetAndHotkey()
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        FeatureWidgetSettings.SetEnabled(service.Settings, WidgetKind.Clipboard, false);
        service.Settings.ClipboardHotkeyEnabled = false;
        ClipboardRecordingPolicy.SetRecordingByUser(service.Settings.Clipboard, true);
        service.Settings.ClipboardIncludeInAutomaticBackup = true;
        await service.SaveAsync();

        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.True(ClipboardRuntimePolicy.IsMonitoringActive(reloaded.Settings));
        Assert.False(reloaded.Settings.ClipboardHotkeyEnabled);
        Assert.True(DataBackupSettingsPolicy.GetOptions(reloaded.Settings).IncludeClipboard);
        ClipboardRecordingPolicy.SetRecordingByUser(reloaded.Settings.Clipboard, false);
        Assert.False(ClipboardRuntimePolicy.IsMonitoringActive(reloaded.Settings));
        Assert.True(DataBackupSettingsPolicy.GetOptions(reloaded.Settings).IncludeClipboard);
    }

    [Fact]
    public async Task SaveAsync_StreamsLockedSnapshotAndStaysReloadable()
    {
        // The streamed persistence path (serialize straight into the store
        // temp file under _lock) must round-trip exactly like the buffered
        // path it replaced: save, reload in a fresh service, same values.
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        service.Settings.SearchMaxResults = 100;

        await service.SaveAsync();

        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.Equal(
            SettingsLoadRecoveryState.Primary,
            reloaded.LastLoadRecoveryState);
        Assert.Equal(100, reloaded.Settings.SearchMaxResults);
    }

    [Fact]
    public async Task SaveCheckedAsync_FailureDuringSaveReportsFailureAndKeepsLastGoodStoreUsable()
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        service.Settings.SearchMaxResults = 100;
        await service.SaveAsync();

        // Sabotage: replace the settings directory with a file so the next
        // save cannot even stage its temp file.
        string movedAside = _settingsRoot + "-moved";
        Directory.Move(_settingsRoot, movedAside);
        File.WriteAllText(_settingsRoot, "not a directory");

        bool saved = await service.SaveCheckedAsync();

        Assert.False(saved);
        Assert.NotNull(service.LastPersistenceFailure);
        Assert.Equal("save", service.LastPersistenceFailure!.Operation);

        // The last good store is untouched and fully recoverable: restore
        // the directory and a fresh service must load it from primary.
        File.Delete(_settingsRoot);
        Directory.Move(movedAside, _settingsRoot);
        var recovered = new SettingsService(_settingsRoot);
        await recovered.LoadAsync();
        Assert.Equal(
            SettingsLoadRecoveryState.Primary,
            recovered.LastLoadRecoveryState);
        Assert.Equal(100, recovered.Settings.SearchMaxResults);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(200)]
    public async Task SaveAsync_PreservesSupportedSearchResultLimits(int limit)
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        service.Settings.SearchMaxResults = limit;

        await service.SaveAsync();

        Assert.Equal(limit, service.Settings.SearchMaxResults);
        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.Equal(limit, reloaded.Settings.SearchMaxResults);
    }

    [Fact]
    public async Task LoadAsync_CurrentSchemaRepairsRetiredNeverCleanupValues()
    {
        string settingsPath = Path.Combine(_settingsRoot, "settings.json");
        var settings = new AppSettings
        {
            SchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion,
            PerformanceMode = PerformanceSettingsPolicy.ModeCustom,
            HiddenCacheCleanupDelaySeconds = PerformanceSettingsPolicy.CleanupNever,
            VisibleIdleCacheCleanupDelaySeconds = PerformanceSettingsPolicy.CleanupNever,
            TransientWindowReleaseDelaySeconds = PerformanceSettingsPolicy.CleanupNever
        };
        await File.WriteAllTextAsync(
            settingsPath,
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(5 * 60, service.Settings.HiddenCacheCleanupDelaySeconds);
        // -1 is the visible-idle cleanup's explicit Off choice at the current schema.
        Assert.Equal(PerformanceSettingsPolicy.CleanupNever, service.Settings.VisibleIdleCacheCleanupDelaySeconds);
        Assert.Equal(10 * 60, service.Settings.TransientWindowReleaseDelaySeconds);
        using JsonDocument persisted = JsonDocument.Parse(
            await File.ReadAllTextAsync(settingsPath));
        Assert.Equal(
            5 * 60,
            persisted.RootElement
                .GetProperty("hiddenCacheCleanupDelaySeconds")
                .GetInt32());
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacySchemaFiveProfileThroughTheFullChainToFourteen()
    {
        // A realistic settings.json as an older DeskBox build would have left
        // it on disk: widgets with geometry, Everything consent captured under
        // the retired local-index model, the all-or-nothing decorative
        // animation switch, and the legacy stack master switch turned off.
        // Loading it must run the real 5→9 chain and rewrite the store.
        string settingsPath = Path.Combine(_settingsRoot, "settings.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "schemaVersion": 5,
              "language": "en-US",
              "searchMaxResults": 100,
              "searchEverythingEnabled": true,
              "searchEverythingExecutablePath": "C:\\Portable\\Everything.exe",
              "searchEverythingAdvancedSyntaxEnabled": true,
              "enableContinuousDecorativeAnimations": true,
              "fileStacksEnabled": false,
              "fileStackGroupBy": "Custom",
              "fileStackThreshold": 5,
              "fileStackCustomRules": [
                {
                  "id": "stack-rule-media",
                  "name": "Media",
                  "extensions": [".png", ".mp4"]
                }
              ],
              "widgets": [
                {
                  "id": "desktop-files",
                  "name": "Desktop Files",
                  "widgetKind": "File",
                  "x": 120,
                  "y": 80,
                  "width": 420,
                  "height": 360,
                  "mappedFolderPath": "C:\\Users\\user\\Desktop"
                },
                {
                  "id": "tasks",
                  "name": "Tasks",
                  "widgetKind": "Todo",
                  "x": 200,
                  "y": 300,
                  "width": 320,
                  "height": 240
                }
              ]
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsLoadRecoveryState.Primary, service.LastLoadRecoveryState);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, service.Settings.SchemaVersion);
        Assert.Equal(22, service.Settings.SchemaVersion);

        // Widgets survive the chain (and the layout-store adoption): both
        // instances keep their identity, kind, and legacy geometry — the 5→6
        // hop must not move a window while capturing the first topology.
        WidgetConfig fileWidget = Assert.Single(
            service.Settings.Widgets,
            widget => widget.Id == "desktop-files");
        WidgetConfig todoWidget = Assert.Single(
            service.Settings.Widgets,
            widget => widget.Id == "tasks");
        Assert.Equal(WidgetKind.File, fileWidget.WidgetKind);
        Assert.Equal(WidgetKind.Todo, todoWidget.WidgetKind);
        Assert.Equal(120, fileWidget.X);
        Assert.Equal(80, fileWidget.Y);
        Assert.Equal(420, fileWidget.Width);
        Assert.Equal(360, fileWidget.Height);

        // 11→12 (screen-home model): the legacy widgets keep their geometry
        // and gain Unbound homes — no profiles exist yet to infer from, and
        // the legacy entries carry no stable monitor ids.
        Assert.Equal(WidgetScreenBindingMode.Unbound, fileWidget.ScreenBindingMode);
        Assert.Equal(WidgetScreenBindingMode.Unbound, todoWidget.ScreenBindingMode);
        Assert.Equal(
            SettingsService.WidgetNewPlacementCursorDisplay,
            service.Settings.WidgetNewPlacementTarget);

        // 5→6: bounded topology layouts start empty; legacy geometry stays
        // the active truth until the first stable startup captures it.
        Assert.NotNull(service.Settings.WidgetTopologyLayouts);
        Assert.Empty(service.Settings.WidgetTopologyLayouts);
        Assert.Null(service.Settings.ActiveWidgetTopologyKey);

        // 6→7: the retired local filename index needs fresh consent, so all
        // three Everything settings reset regardless of the stored values.
        Assert.False(service.Settings.SearchEverythingEnabled);
        Assert.Equal(string.Empty, service.Settings.SearchEverythingExecutablePath);
        Assert.False(service.Settings.SearchEverythingAdvancedSyntaxEnabled);

        // 7→8: the all-or-nothing decorative switch fans out to the
        // individual effects; glance rotation becomes independent and on.
        Assert.True(service.Settings.EnableTextMarqueeAnimations);
        Assert.True(service.Settings.EnableVinylRotationAnimations);
        Assert.True(service.Settings.EnableCompactAmbientAnimations);
        Assert.True(service.Settings.EnableGlanceImageAutoRotation);

        // 8→9: legacy stacks off becomes (master on, auto off) so manual
        // stacks stay visible, and the stack details ride along untouched.
        Assert.True(service.Settings.FileStacksEnabled);
        Assert.False(service.Settings.FileStackAutoStacking);
        Assert.Equal(SettingsService.FileStackGroupByCustom, service.Settings.FileStackGroupBy);
        Assert.Equal(5, service.Settings.FileStackThreshold);
        FileStackCustomRule rule = Assert.Single(service.Settings.FileStackCustomRules);
        Assert.Equal("stack-rule-media", rule.Id);
        Assert.Equal([".png", ".mp4"], rule.Extensions);
        Assert.Equal(SettingsService.LanguageEnglish, service.Settings.Language);
        Assert.Equal(100, service.Settings.SearchMaxResults);

        // The migrated profile is persisted back at the current schema.
        using JsonDocument persisted = JsonDocument.Parse(
            await File.ReadAllTextAsync(settingsPath));
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, persisted.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(persisted.RootElement.GetProperty("fileStacksEnabled").GetBoolean());
        Assert.False(persisted.RootElement.GetProperty("fileStackAutoStacking").GetBoolean());

        // A fresh load of the rewritten store re-migrates nothing and still
        // has both widgets: the migration write is durable and complete.
        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.Equal(SettingsLoadRecoveryState.Primary, reloaded.LastLoadRecoveryState);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, reloaded.Settings.SchemaVersion);
        Assert.True(reloaded.Settings.FileStacksEnabled);
        Assert.False(reloaded.Settings.FileStackAutoStacking);
        Assert.Equal(2, reloaded.Settings.Widgets.Count);
    }

    [Fact]
    public async Task SaveAsync_PreservesDisabledStateForIndividualGlanceWidgets()
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        service.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Photo",
            WidgetKind = WidgetKind.Glance,
            IsVisible = false,
            IsDisabled = true
        });

        await service.SaveAsync();

        Assert.True(Assert.Single(service.Settings.Widgets).IsDisabled);
        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.True(Assert.Single(reloaded.Settings.Widgets).IsDisabled);
    }

    [Fact]
    public async Task SaveAsync_PreservesDisabledStateForIndividualCustomWidgets()
    {
        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        service.Settings.WidgetLayout.Widgets.Add(new WidgetConfig
        {
            Name = "Agent Status",
            WidgetKind = WidgetKind.Custom,
            IsVisible = false,
            IsDisabled = true
        });

        await service.SaveAsync();

        Assert.True(Assert.Single(service.Settings.WidgetLayout.Widgets).IsDisabled);
        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.True(Assert.Single(reloaded.Settings.WidgetLayout.Widgets).IsDisabled);
    }

    [Fact]
    public async Task LoadAsync_ExistingProfilePreservesManagedStoragePath()
    {
        const string existingPath = @"C:\DeskBox\Existing";
        var settings = new AppSettings
        {
            DefaultManagedStorageRootPath = existingPath
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(existingPath, service.Settings.DefaultManagedStorageRootPath);
    }

    [Fact]
    public async Task LoadAsync_RecoversCorruptPrimaryFromLastValidBackup()
    {
        var service = new SettingsService(_settingsRoot);
        service.Settings.Language = "en-US";
        await service.SaveAsync();
        service.Settings.Language = "ja-JP";
        await service.SaveAsync();

        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            "{ invalid json");

        var recovered = new SettingsService(_settingsRoot);
        await recovered.LoadAsync();

        Assert.Equal(SettingsLoadRecoveryState.RecoveredFromBackup, recovered.LastLoadRecoveryState);
        Assert.Equal("en-US", recovered.Settings.Language);
        Assert.NotEmpty(Directory.EnumerateFiles(_settingsRoot, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task LoadAsync_UsesDefaultsWhenPrimaryAndBackupAreInvalid()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            "{ invalid primary");
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json.bak"),
            "{ invalid backup");

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsLoadRecoveryState.DefaultsAfterFailure, service.LastLoadRecoveryState);
        Assert.Equal("System", service.Settings.Theme);
        Assert.True(service.Settings.HasResolvedInitialFileWidgetSetup);
    }

    [Fact]
    public async Task FlushPendingSaveAsync_WritesDebouncedChangesImmediately()
    {
        var service = new SettingsService(_settingsRoot);
        service.Settings.Language = "de-DE";
        service.SaveDebounced(notifySubscribers: false);
        Assert.True(service.HasPendingSave);

        Assert.True(await service.FlushPendingSaveAsync());
        Assert.False(service.HasPendingSave);

        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.Equal("de-DE", reloaded.Settings.Language);
    }

    [Fact]
    public async Task SaveDebounced_PersistsEvenWhenASettingsObserverFails()
    {
        var service = new SettingsService(_settingsRoot);
        service.SettingsChanged += () => throw new InvalidOperationException("observer failed");
        service.Settings.Language = "pt-BR";

        service.SaveDebounced();
        Assert.True(await service.FlushPendingSaveAsync());

        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();
        Assert.Equal("pt-BR", reloaded.Settings.Language);
    }

    [Fact]
    public async Task LoadAsync_PreservesQuickCaptureWidgetsAndRemovesLegacyProductivityWidgets()
    {
        var settings = new AppSettings
        {
            QuickCaptureEnabled = true,
            Widgets =
            [
                new WidgetConfig
                {
                    Id = "quick-capture",
                    Name = "Quick Capture",
                    WidgetKind = WidgetKind.QuickCapture,
                    IsVisible = true
                },
                new WidgetConfig
                {
                    Id = "legacy-productivity",
                    Name = "Legacy",
                    WidgetKind = WidgetKind.Productivity,
                    IsVisible = true
                }
            ]
        };

        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(service.Settings.QuickCaptureEnabled);
        var widget = Assert.Single(service.Settings.Widgets);
        Assert.Equal("quick-capture", widget.Id);
        Assert.Equal(WidgetKind.QuickCapture, widget.WidgetKind);
    }

    [Fact]
    public async Task LoadAsync_PreservesFutureWidgetKindsAndMetadata()
    {
        var settings = new AppSettings
        {
            Widgets =
            [
                new WidgetConfig
                {
                    Id = "weather",
                    Name = "Weather",
                    WidgetKind = WidgetKind.Weather,
                    Metadata =
                    {
                        ["city"] = "Shanghai",
                        ["unit"] = "metric"
                    }
                }
            ]
        };

        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        var widget = Assert.Single(service.Settings.Widgets);
        Assert.Equal(WidgetKind.Weather, widget.WidgetKind);
        Assert.Equal("Shanghai", widget.Metadata["city"]);
        Assert.Equal("metric", widget.Metadata["unit"]);
    }

    [Fact]
    public async Task SaveAndReload_PreservesWidgetGroupSurfaceOrderActiveMemberAndStyle()
    {
        var service = new SettingsService(_settingsRoot);
        service.Settings.Widgets =
        [
            new WidgetConfig { Id = "a", Name = "A" },
            new WidgetConfig { Id = "b", Name = "B" }
        ];
        service.Settings.WidgetGroups =
        [
            new WidgetGroupConfig
            {
                Id = "group",
                SurfaceId = "stable-surface",
                MemberIds = ["b", "a"],
                ActiveMemberId = "a",
                NavigationStyle = WidgetGroupNavigationStyles.Tabs,
                HoverSwitchEnabled = true
            }
        ];
        service.Settings.WidgetGroupsEnabled = true;
        await service.SaveAsync();

        var reloaded = new SettingsService(_settingsRoot);
        await reloaded.LoadAsync();

        WidgetGroupConfig group = Assert.Single(
            reloaded.Settings.WidgetGroups);
        Assert.Equal("stable-surface", group.SurfaceId);
        Assert.Equal(["b", "a"], group.MemberIds);
        Assert.Equal("a", group.ActiveMemberId);
        Assert.Equal(WidgetGroupNavigationStyles.Tabs, group.NavigationStyle);
        Assert.True(group.HoverSwitchEnabled);
        Assert.True(reloaded.Settings.WidgetGroupsEnabled);
    }

    [Fact]
    public async Task LoadAsync_LegacyGroupsEnableGroupingCapability()
    {
        var settings = new AppSettings
        {
            WidgetGroupsEnabled = false,
            Widgets =
            [
                new WidgetConfig { Id = "a", Name = "A" },
                new WidgetConfig { Id = "b", Name = "B" }
            ],
            WidgetGroups =
            [
                new WidgetGroupConfig
                {
                    Id = "legacy-group",
                    MemberIds = ["a", "b"],
                    ActiveMemberId = "a"
                }
            ]
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(service.Settings.WidgetGroupsEnabled);
        Assert.Single(service.Settings.WidgetGroups);
    }

    [Fact]
    public async Task LoadAsync_LegacyDisabledGroupingBecomesAlwaysAvailable()
    {
        var settings = new AppSettings
        {
            WidgetGroupsEnabled = false
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(service.Settings.WidgetGroupsEnabled);
        Assert.Empty(service.Settings.WidgetGroups);
    }

    [Fact]
    public async Task LoadAsync_SafelyDowngradesUnknownWidgetKind()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "widgets": [
                {
                  "id": "unknown-kind",
                  "name": "Unknown",
                  "widgetKind": "FutureExperimentalWidget",
                  "isVisible": true
                }
              ]
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        var widget = Assert.Single(service.Settings.Widgets);
        Assert.Equal("unknown-kind", widget.Id);
        Assert.True(WidgetKindJsonConverter.IsUnknownFutureKind(widget.WidgetKind));

        await service.SaveAsync();
        string savedLayoutJson = await File.ReadAllTextAsync(Path.Combine(_settingsRoot, "widget-layout.json"));
        Assert.Contains("\"FutureExperimentalWidget\"", savedLayoutJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceGeneratedStore_ReadsLegacyNumericEnumsAndWritesNames()
    {
        string settingsPath = Path.Combine(_settingsRoot, "settings.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "widgets": [
                {
                  "id": "legacy-enums",
                  "name": "Legacy",
                  "widgetKind": 0,
                  "viewMode": 1,
                  "sortMode": 4,
                  "futureWidgetField": "ignored"
                }
              ],
              "futureRootField": true
            }
            """);
        var service = new SettingsService(_settingsRoot);

        await service.LoadAsync();

        WidgetConfig widget = Assert.Single(service.Settings.Widgets);
        Assert.Equal(WidgetKind.File, widget.WidgetKind);
        Assert.Equal(ViewMode.List, widget.ViewMode);
        Assert.Equal(WidgetSortMode.Manual, widget.SortMode);

        await service.SaveAsync(notifySubscribers: false);
        using JsonDocument saved = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
        Assert.False(saved.RootElement.TryGetProperty("Widgets", out _));

        // The adopted layout store is authoritative for the widgets key; its
        // string-enum profile must round-trip the same names settings.json
        // used to write.
        using JsonDocument layout = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(_settingsRoot, "widget-layout.json")));
        JsonElement savedWidget = Assert.Single(
            layout.RootElement.GetProperty("layout").GetProperty("widgets").EnumerateArray());
        Assert.Equal("File", savedWidget.GetProperty("widgetKind").GetString());
        Assert.Equal("List", savedWidget.GetProperty("viewMode").GetString());
        Assert.Equal("Manual", savedWidget.GetProperty("sortMode").GetString());
    }

    [Fact]
    public async Task LoadAsync_NormalizesQuickCaptureRecentLimit()
    {
        var settings = new AppSettings
        {
            QuickCaptureRecentLimit = 2
        };

        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(QuickCaptureService.DefaultRecentLimit, service.Settings.QuickCaptureRecentLimit);
    }

    [Fact]
    public async Task LoadAsync_DefaultsQuickCaptureClipboardRecordingToDisabled()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            "{}");

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.False(service.Settings.QuickCaptureClipboardEnabled);
        Assert.False(service.Settings.QuickCaptureImageClipboardEnabled);
    }

    [Theory]
    [InlineData("file", "file")]
    [InlineData(" APP ", "app")]
    [InlineData("not-a-tab", "all")]
    public async Task LoadAsync_NormalizesSearchDefaultTab(string storedValue, string expected)
    {
        var settings = new AppSettings { SearchDefaultTab = storedValue };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(expected, service.Settings.SearchDefaultTab);
    }

    [Fact]
    public async Task LoadAsync_DisabledQuickCaptureDisablesClipboardRecording()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureEnabled": false,
              "quickCaptureClipboardEnabled": true,
              "quickCaptureImageClipboardEnabled": true
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.False(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.QuickCapture));
        Assert.False(service.Settings.QuickCaptureClipboardEnabled);
        Assert.False(service.Settings.QuickCaptureImageClipboardEnabled);
    }

    [Fact]
    public async Task LoadAsync_DisabledClipboardRecordingDisablesImageRecording()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureEnabled": true,
              "quickCaptureClipboardEnabled": false,
              "quickCaptureImageClipboardEnabled": true
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.QuickCapture));
        Assert.False(service.Settings.QuickCaptureClipboardEnabled);
        Assert.False(service.Settings.QuickCaptureImageClipboardEnabled);
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyFeatureWidgetEnabledStates()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureEnabled": false,
              "todoEnabled": true
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.False(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.QuickCapture));
        Assert.True(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.Todo));
        Assert.False(service.Settings.QuickCaptureEnabled);
        Assert.True(service.Settings.TodoEnabled);
    }

    [Fact]
    public async Task LoadAsync_FeatureWidgetEnabledStatesSynchronizeLegacyMirrors()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureEnabled": true,
              "todoEnabled": true,
              "featureWidgetEnabledStates": {
                "QuickCapture": false,
                "Todo": false
              }
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.False(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.QuickCapture));
        Assert.False(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.Todo));
        Assert.False(service.Settings.QuickCaptureEnabled);
        Assert.False(service.Settings.TodoEnabled);
    }

    [Fact]
    public async Task LoadAsync_ClampsQuickCaptureRecentLimitToMaximum()
    {
        var settings = new AppSettings
        {
            QuickCaptureRecentLimit = 500
        };

        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(QuickCaptureService.MaxRecentLimit, service.Settings.QuickCaptureRecentLimit);
    }

    [Fact]
    public async Task LoadAsync_NormalizesQuickCaptureEditorSettings()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureItemPreviewLineCount": 40,
              "quickCaptureEditorEnterBehavior": "unexpected"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(
            SettingsService.MaxItemPreviewLineCount,
            service.Settings.QuickCaptureItemPreviewLineCount);
        Assert.Equal(
            SettingsService.EditorEnterBehaviorCtrlEnterSaves,
            service.Settings.QuickCaptureEditorEnterBehavior);
    }

    [Fact]
    public async Task LoadAsync_NormalizesTodoSettings()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "todoNewTaskPosition": "Middle",
              "todoDefaultFilter": "Someday",
              "todoShowCompletedTasks": false,
              "todoShowFooterStats": false,
              "todoShowClearCompletedButton": false,
              "todoConfirmBeforeDelete": true,
              "todoReminderEnabled": false,
              "todoDefaultReminderOffsetMinutes": 999,
              "todoItemPreviewLineCount": -4,
              "todoEditorEnterBehavior": "unexpected",
              "managedDropAction": "Copy"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.TodoNewTaskPositionTop, service.Settings.TodoNewTaskPosition);
        Assert.Equal(SettingsService.TodoDefaultFilterAll, service.Settings.TodoDefaultFilter);
        Assert.False(service.Settings.TodoShowCompletedTasks);
        Assert.False(service.Settings.TodoShowFooterStats);
        Assert.False(service.Settings.TodoShowClearCompletedButton);
        Assert.False(service.Settings.TodoReminderEnabled);
        Assert.Equal(SettingsService.DefaultTodoReminderOffsetMinutes, service.Settings.TodoDefaultReminderOffsetMinutes);
        Assert.Equal(SettingsService.MinItemPreviewLineCount, service.Settings.TodoItemPreviewLineCount);
        Assert.Equal(
            SettingsService.EditorEnterBehaviorCtrlEnterSaves,
            service.Settings.TodoEditorEnterBehavior);
        Assert.Equal(SettingsService.ManagedDropActionCopy, service.Settings.ManagedDropAction);
        Assert.Equal(SettingsService.TodoLayoutModeAuto, service.Settings.TodoLayoutMode);
    }

    [Fact]
    public async Task LoadAsync_PreservesFollowWindowsDropAction()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            "{\"managedDropAction\":\"FollowWindows\"}");

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(
            SettingsService.ManagedDropActionFollowWindows,
            service.Settings.ManagedDropAction);
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyDisabledWideDetailToSinglePane()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "todoUseWideDetailPane": false
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.TodoLayoutModeSinglePane, service.Settings.TodoLayoutMode);
        Assert.False(service.Settings.TodoUseWideDetailPane);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    [InlineData(7, 7)]
    [InlineData(8, 8)]
    [InlineData(9, 9)]
    [InlineData(10, 10)]
    [InlineData(0, SettingsService.MinItemPreviewLineCount)]
    [InlineData(100, SettingsService.MaxItemPreviewLineCount)]
    public void NormalizeItemPreviewLineCount_ClampsToSupportedRange(int value, int expected)
    {
        Assert.Equal(expected, SettingsService.NormalizeItemPreviewLineCount(value));
    }

    [Theory]
    [InlineData(SettingsService.EditorEnterBehaviorCtrlEnterSaves, false, false)]
    [InlineData(SettingsService.EditorEnterBehaviorCtrlEnterSaves, true, true)]
    [InlineData(SettingsService.EditorEnterBehaviorEnterSaves, false, true)]
    [InlineData(SettingsService.EditorEnterBehaviorEnterSaves, true, false)]
    public void ShouldSubmitEditorOnEnter_UsesConfiguredModifier(
        string behavior,
        bool controlPressed,
        bool expected)
    {
        Assert.Equal(
            expected,
            SettingsService.ShouldSubmitEditorOnEnter(behavior, controlPressed));
    }

    [Fact]
    public async Task LoadAsync_NormalizesWidgetChromeSettingsAndMetadata()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "displayWidgetChromeMode": "Floaty",
              "interactiveWidgetChromeMode": "hidden",
              "widgets": [
                {
                  "id": "music",
                  "name": "Music",
                  "widgetKind": "Music",
                  "metadata": {
                    "ChromeMode": "compact"
                  }
                },
                {
                  "id": "todo",
                  "name": "Todo",
                  "widgetKind": "Todo",
                  "metadata": {
                    "ChromeMode": "System"
                  }
                }
              ]
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.WidgetChromeModeOverlay, service.Settings.DisplayWidgetChromeMode);
        Assert.Equal(SettingsService.WidgetChromeModeHidden, service.Settings.InteractiveWidgetChromeMode);
        Assert.Equal(SettingsService.WidgetChromeModeCompact, service.Settings.Widgets[0].Metadata[WidgetChromeModeNames.MetadataKey]);
        Assert.False(service.Settings.Widgets[1].Metadata.ContainsKey(WidgetChromeModeNames.MetadataKey));
    }

    [Fact]
    public async Task LoadAsync_NormalizesWidgetTitleIconMode()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "widgetTitleIconMode": "Badge"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.WidgetTitleIconModeColor, service.Settings.WidgetTitleIconMode);
    }

    [Theory]
    [InlineData(SettingsService.WidgetMaterialTypeMicaAlt)]
    [InlineData(SettingsService.WidgetMaterialTypeAcrylicBase)]
    [InlineData(SettingsService.WidgetMaterialTypeLiquidGlass)]
    public async Task LoadAsync_PreservesNewNativeWidgetMaterials(string materialType)
    {
        var settings = new AppSettings
        {
            WidgetMaterialType = materialType,
            WidgetMaterialIntensity = 0.72,
            WidgetLiquidGlassBlur = 0,
            WidgetBorderColorMode = SettingsService.WidgetBorderColorModeAccent
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(materialType, service.Settings.WidgetMaterialType);
        Assert.Equal(0d, service.Settings.WidgetShell.WidgetLiquidGlassBlur);
        Assert.Equal(0.72, service.Settings.WidgetMaterialIntensity, precision: 3);
        Assert.Equal(SettingsService.WidgetBorderColorModeAccent, service.Settings.WidgetBorderColorMode);
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyNoBorderAndClampsMaterialIntensity()
    {
        var settings = new AppSettings
        {
            WidgetBorderStyle = SettingsService.WidgetBorderStyleNone,
            WidgetMaterialIntensity = 2.0
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.WidgetBorderColorModeNone, service.Settings.WidgetBorderColorMode);
        Assert.Equal(SettingsService.WidgetBorderStyleThin, service.Settings.WidgetBorderStyle);
        Assert.Equal(SettingsService.MaxWidgetMaterialIntensity, service.Settings.WidgetMaterialIntensity);
    }

    [Theory]
    [InlineData(
        SettingsService.WidgetCollapsedStylePill,
        SettingsService.WidgetCompactContentModeSummary)]
    [InlineData(
        SettingsService.WidgetCollapsedStyleSmart,
        SettingsService.WidgetCompactContentModeSmart)]
    [InlineData(
        SettingsService.WidgetCollapsedStyleSummary,
        SettingsService.WidgetCompactContentModeSummary)]
    [InlineData(
        SettingsService.WidgetCollapsedStyleMinimal,
        SettingsService.WidgetCompactContentModeMinimal)]
    public async Task LoadAsync_MigratesLegacyCompactStyleIntoContentMode(
        string legacyStyle,
        string expectedContentMode)
    {
        var settings = new AppSettings
        {
            WidgetCollapsedStyle = legacyStyle,
            WidgetCompactSettingsVersion = 0
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(expectedContentMode, service.Settings.WidgetCompactContentMode);
        Assert.Equal(
            SettingsService.CurrentWidgetCompactSettingsVersion,
            service.Settings.WidgetCompactSettingsVersion);
    }

    [Theory]
    [InlineData(false, SettingsService.WidgetCollapseBehaviorExpanded)]
    [InlineData(true, SettingsService.WidgetCollapseBehaviorSmart)]
    public async Task LoadAsync_MigratesLegacyCapsuleGateIntoThreeStateDefault(
        bool legacyEnabled,
        string expectedBehavior)
    {
        var settings = new AppSettings
        {
            LegacyWidgetCapsuleModeEnabled = legacyEnabled,
            WidgetCollapseBehavior = SettingsService.WidgetCollapseBehaviorSmart,
            WidgetCompactSettingsVersion = 1
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(expectedBehavior, service.Settings.WidgetCollapseBehavior);
        Assert.Null(service.Settings.LegacyWidgetCapsuleModeEnabled);
        Assert.Equal(
            SettingsService.CurrentWidgetCompactSettingsVersion,
            service.Settings.WidgetCompactSettingsVersion);
    }

    [Fact]
    public async Task LoadAsync_CurrentProfileDropsLegacyCapsuleGateWithoutChangingBehavior()
    {
        var settings = new AppSettings
        {
            LegacyWidgetCapsuleModeEnabled = false,
            WidgetCollapseBehavior = SettingsService.WidgetCollapseBehaviorSmart,
            WidgetCompactSettingsVersion = SettingsService.CurrentWidgetCompactSettingsVersion
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(
            SettingsService.WidgetCollapseBehaviorSmart,
            service.Settings.WidgetCollapseBehavior);
        Assert.Null(service.Settings.LegacyWidgetCapsuleModeEnabled);
    }

    [Fact]
    public async Task LoadAsync_VersionTwoProfileDropsLegacyCapsuleGate()
    {
        var settings = new AppSettings
        {
            LegacyWidgetCapsuleModeEnabled = false,
            WidgetCollapseBehavior = SettingsService.WidgetCollapseBehaviorExpanded,
            WidgetCompactSettingsVersion = 2
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Null(service.Settings.LegacyWidgetCapsuleModeEnabled);
        Assert.Equal(
            SettingsService.WidgetCollapseBehaviorExpanded,
            service.Settings.WidgetCollapseBehavior);
        Assert.Equal(
            SettingsService.CurrentWidgetCompactSettingsVersion,
            service.Settings.WidgetCompactSettingsVersion);
    }

    [Theory]
    [InlineData(
        SettingsService.SensitiveWidgetCompactExpandDelayMs,
        SettingsService.SensitiveWidgetCompactCollapseDelayMs,
        SettingsService.WidgetCompactHoverResponseSensitive)]
    [InlineData(
        SettingsService.DefaultWidgetCompactExpandDelayMs,
        SettingsService.DefaultWidgetCompactCollapseDelayMs,
        SettingsService.WidgetCompactHoverResponseBalanced)]
    [InlineData(
        SettingsService.PreventAccidentalWidgetCompactExpandDelayMs,
        SettingsService.PreventAccidentalWidgetCompactCollapseDelayMs,
        SettingsService.WidgetCompactHoverResponsePreventAccidental)]
    [InlineData(275, 735, SettingsService.WidgetCompactHoverResponseCustom)]
    public void ResolveWidgetCompactHoverResponse_MapsStoredDelaysToPreset(
        int expandDelayMs,
        int collapseDelayMs,
        string expected)
    {
        Assert.Equal(
            expected,
            SettingsService.ResolveWidgetCompactHoverResponse(expandDelayMs, collapseDelayMs));
    }

    [Theory]
    [InlineData(SettingsService.WidgetCompactHoverResponseSensitive)]
    [InlineData(SettingsService.WidgetCompactHoverResponseBalanced)]
    [InlineData(SettingsService.WidgetCompactHoverResponsePreventAccidental)]
    [InlineData(SettingsService.WidgetCompactHoverResponseCustom)]
    public void NormalizeWidgetCompactHoverResponse_PreservesKnownPreset(string value)
    {
        Assert.Equal(value, SettingsService.NormalizeWidgetCompactHoverResponse(value));
    }

    [Theory]
    [InlineData(
        SettingsService.WidgetAnimationEffectSlideLeftFade,
        SettingsService.WidgetAnimationEffectSlideFade,
        SettingsService.WidgetAnimationSlideDirectionLeft)]
    [InlineData(
        SettingsService.WidgetAnimationEffectSlideRight,
        SettingsService.WidgetAnimationEffectScreenEdgeSlide,
        SettingsService.WidgetAnimationSlideDirectionRight)]
    [InlineData(
        SettingsService.WidgetAnimationEffectSlideUpFade,
        SettingsService.WidgetAnimationEffectSlideFade,
        SettingsService.WidgetAnimationSlideDirectionUp)]
    [InlineData(
        SettingsService.WidgetAnimationEffectSlideDown,
        SettingsService.WidgetAnimationEffectScreenEdgeSlide,
        SettingsService.WidgetAnimationSlideDirectionDown)]
    public async Task LoadAsync_MigratesLegacyDirectionalAnimation(
        string legacyEffect,
        string expectedEffect,
        string expectedDirection)
    {
        var settings = new AppSettings
        {
            WidgetAnimationEffect = legacyEffect,
            WidgetAnimationSlideDirection = SettingsService.WidgetAnimationSlideDirectionNone
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(expectedEffect, service.Settings.WidgetAnimationEffect);
        Assert.Equal(expectedDirection, service.Settings.WidgetAnimationSlideDirection);
    }

    [Fact]
    public async Task LoadAsync_SlideAnimationWithoutDirectionDefaultsToDown()
    {
        var settings = new AppSettings
        {
            WidgetAnimationEffect = SettingsService.WidgetAnimationEffectSlideFade,
            WidgetAnimationSlideDirection = SettingsService.WidgetAnimationSlideDirectionNone
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(
            SettingsService.WidgetAnimationSlideDirectionDown,
            service.Settings.WidgetAnimationSlideDirection);
    }

    [Theory]
    [InlineData(SettingsService.WidgetAnimationEffectEdgeScale, SettingsService.WidgetAnimationEffectWipe, SettingsService.WidgetAnimationSlideDirectionUp)]
    [InlineData(SettingsService.WidgetAnimationEffectTilt, SettingsService.WidgetAnimationEffectScaleFade, SettingsService.WidgetAnimationSlideDirectionNone)]
    [InlineData(SettingsService.WidgetAnimationEffectZoom, SettingsService.WidgetAnimationEffectScaleFade, SettingsService.WidgetAnimationSlideDirectionNone)]
    [InlineData(SettingsService.WidgetAnimationEffectWipe, SettingsService.WidgetAnimationEffectWipe, SettingsService.WidgetAnimationSlideDirectionUp)]
    [InlineData(SettingsService.WidgetAnimationEffectScreenEdgeSlide, SettingsService.WidgetAnimationEffectScreenEdgeSlide, SettingsService.WidgetAnimationSlideDirectionUp)]
    public async Task LoadAsync_NormalizesAndMigratesStoredEffects(
        string storedEffect,
        string expectedEffect,
        string expectedDirection)
    {
        var settings = new AppSettings
        {
            WidgetAnimationEffect = storedEffect,
            WidgetAnimationSlideDirection = SettingsService.WidgetAnimationSlideDirectionUp
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(expectedEffect, service.Settings.WidgetAnimationEffect);
        Assert.Equal(expectedDirection, service.Settings.WidgetAnimationSlideDirection);
    }

    [Fact]
    public async Task LoadAsync_PreservesSpringEasingIntensity()
    {
        var settings = new AppSettings
        {
            WidgetAnimationEffect = SettingsService.WidgetAnimationEffectFade,
            WidgetAnimationEasingIntensity = SettingsService.WidgetAnimationEasingSpring
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(
            SettingsService.WidgetAnimationEasingSpring,
            service.Settings.WidgetAnimationEasingIntensity);
    }

    [Fact]
    public async Task LoadAsync_PreservesExplicitNoAnimationSelectionAndNormalizesRemovedTiers()
    {
        var settings = new AppSettings
        {
            WidgetAnimationEffect = SettingsService.WidgetAnimationEffectNone,
            WidgetAnimationSpeed = SettingsService.WidgetAnimationSpeedSlow,
            WidgetAnimationSlideDirection = SettingsService.WidgetAnimationSlideDirectionNone,
            WidgetAnimationEasingIntensity = SettingsService.WidgetAnimationEasingNone
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.WidgetAnimationEffectNone, service.Settings.WidgetAnimationEffect);
        Assert.Equal(SettingsService.WidgetAnimationSpeedRelaxed, service.Settings.WidgetAnimationSpeed);
        Assert.Equal(SettingsService.WidgetAnimationSlideDirectionNone, service.Settings.WidgetAnimationSlideDirection);
        Assert.Equal(SettingsService.WidgetAnimationEasingStandard, service.Settings.WidgetAnimationEasingIntensity);
    }

    [Fact]
    public async Task LoadAsync_RepairsEmptyTabSelectionsAndHiddenDefaults()
    {
        var settings = new AppSettings
        {
            QuickCaptureDefaultView = SettingsService.QuickCaptureDefaultViewPinned,
            QuickCaptureShowRecordsTab = false,
            QuickCaptureShowPinnedTab = false,
            QuickCaptureShowRecentTab = false,
            TodoDefaultFilter = SettingsService.TodoDefaultFilterCompleted,
            TodoShowAllTab = false,
            TodoShowActiveTab = false,
            TodoShowTodayTab = false,
            TodoShowOverdueTab = false,
            TodoShowThisWeekTab = false,
            TodoShowThisMonthTab = false,
            TodoShowImportantTab = false,
            TodoShowCompletedTab = false
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(service.Settings.QuickCaptureShowRecordsTab);
        Assert.Equal(SettingsService.QuickCaptureDefaultViewRecords, service.Settings.QuickCaptureDefaultView);
        Assert.True(service.Settings.TodoShowAllTab);
        Assert.Equal(SettingsService.TodoDefaultFilterAll, service.Settings.TodoDefaultFilter);
    }

    [Theory]
    [InlineData(SettingsService.TodoDefaultFilterThisWeek)]
    [InlineData(SettingsService.TodoDefaultFilterThisMonth)]
    public async Task LoadAsync_PreservesEnabledCalendarTabAsDefault(string filter)
    {
        var settings = new AppSettings
        {
            TodoDefaultFilter = filter,
            TodoShowAllTab = false,
            TodoShowTodayTab = false,
            TodoShowOverdueTab = false,
            TodoShowImportantTab = false,
            TodoShowCompletedTab = false,
            TodoShowThisWeekTab = filter == SettingsService.TodoDefaultFilterThisWeek,
            TodoShowThisMonthTab = filter == SettingsService.TodoDefaultFilterThisMonth
        };
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            JsonSerializer.Serialize(settings, s_jsonOptions));

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(filter, service.Settings.TodoDefaultFilter);
    }

    [Fact]
    public void ApplyDefaultPreferences_MatchesNewUserAppearanceDefaults()
    {
        var newUserDefaults = new AppSettings();
        var restoredDefaults = new AppSettings
        {
            WidgetAnimationEffect = SettingsService.WidgetAnimationEffectFade,
            LegacyWidgetCapsuleModeEnabled = true,
            WidgetCompactWidthMode = SettingsService.WidgetCompactWidthModeIndependent,
            WidgetCompactExpansionDirection = SettingsService.WidgetCompactExpansionDirectionUp,
            WidgetCompactAnimationEffect = SettingsService.WidgetCompactAnimationSnappy,
            FileStackThreshold = 5,
            FileStackOrderBy = SettingsService.FileStackOrderByDateModified,
            WidgetTitleIconMode = SettingsService.WidgetTitleIconModeHidden,
            WidgetBorderStyle = SettingsService.WidgetBorderStyleThick,
            WidgetBorderColorMode = SettingsService.WidgetBorderColorModeNone,
            WidgetMaterialIntensity = 0.1,
            LayoutDensity = "Compact",
            Language = SettingsService.LanguageChinese,
            AutoStart = false,
            QuickCaptureEnabled = true,
            TodoEnabled = true,
            FeatureWidgetEnabledStates = new Dictionary<string, bool>
            {
                [WidgetKind.Music.ToString()] = true
            },
            QuickCaptureShowCreatedTime = false,
            QuickCaptureItemPreviewLineCount = 1,
            QuickCaptureEditorEnterBehavior = SettingsService.EditorEnterBehaviorEnterSaves,
            ResizeSnapEnabled = false,
            WidgetSnapSpacing = 27,
            KeepWidgetsVisibleOnShowDesktop = false,
            QuickCaptureTabStyle = SettingsService.WidgetTabStylePivot,
            TodoTabStyle = SettingsService.WidgetTabStylePivot,
            TodoShowFooterStats = true,
            TodoItemPreviewLineCount = 1,
            TodoEditorEnterBehavior = SettingsService.EditorEnterBehaviorEnterSaves,
            TodoReminderEnabled = false,
            TodoDefaultReminderOffsetMinutes = 999,
            ManagedDropAction = SettingsService.ManagedDropActionCopy,
            GlobalHotkeyEnabled = false,
            GlobalHotkeyModifiers = (int)HotkeyModifierKeys.Control,
            GlobalHotkeyKey = (int)Windows.System.VirtualKey.A,
            ShowFileItemPathTooltips = false,
            ShowFileWidgetScrollBar = false,
            WidgetHoverButtonActions = SettingsService.WidgetHoverActionAdd
        };

        SettingsService.ApplyDefaultPreferences(restoredDefaults);

        Assert.Equal(SettingsService.WidgetAnimationEffectScreenEdgeSlide, newUserDefaults.WidgetAnimationEffect);
        Assert.Equal(newUserDefaults.WidgetAnimationEffect, restoredDefaults.WidgetAnimationEffect);
        Assert.Null(newUserDefaults.LegacyWidgetCapsuleModeEnabled);
        Assert.Null(restoredDefaults.LegacyWidgetCapsuleModeEnabled);
        Assert.True(newUserDefaults.WidgetGroupsEnabled);
        Assert.True(newUserDefaults.SearchHotkeyEnabled);
        Assert.Equal(newUserDefaults.SearchHotkeyEnabled, restoredDefaults.SearchHotkeyEnabled);
        Assert.Equal(SettingsService.WidgetCompactWidthModeAligned, newUserDefaults.WidgetCompactWidthMode);
        Assert.Equal(newUserDefaults.WidgetCompactWidthMode, restoredDefaults.WidgetCompactWidthMode);
        Assert.Equal(
            SettingsService.WidgetCompactExpansionDirectionDown,
            newUserDefaults.WidgetCompactExpansionDirection);
        Assert.Equal(
            newUserDefaults.WidgetCompactExpansionDirection,
            restoredDefaults.WidgetCompactExpansionDirection);
        Assert.Equal(SettingsService.WidgetCompactAnimationSlow, newUserDefaults.WidgetCompactAnimationEffect);
        Assert.Equal(newUserDefaults.WidgetCompactAnimationEffect, restoredDefaults.WidgetCompactAnimationEffect);
        Assert.Equal(
            SettingsService.SlowWidgetCompactAnimationDurationMs,
            newUserDefaults.WidgetCompactAnimationDurationMs);
        Assert.Equal(
            newUserDefaults.WidgetCompactAnimationDurationMs,
            restoredDefaults.WidgetCompactAnimationDurationMs);
        Assert.Equal(SettingsService.WidgetCollapseBehaviorExpanded, newUserDefaults.WidgetCollapseBehavior);
        Assert.Equal(newUserDefaults.WidgetCollapseBehavior, restoredDefaults.WidgetCollapseBehavior);
        Assert.Equal(SettingsService.SensitiveWidgetCompactExpandDelayMs, newUserDefaults.WidgetCompactExpandDelayMs);
        Assert.Equal(newUserDefaults.WidgetCompactExpandDelayMs, restoredDefaults.WidgetCompactExpandDelayMs);
        Assert.Equal(SettingsService.SensitiveWidgetCompactCollapseDelayMs, newUserDefaults.WidgetCompactCollapseDelayMs);
        Assert.Equal(newUserDefaults.WidgetCompactCollapseDelayMs, restoredDefaults.WidgetCompactCollapseDelayMs);
        Assert.Equal(SettingsService.DefaultFileStackThreshold, restoredDefaults.FileStackThreshold);
        Assert.Equal(SettingsService.FileStackOrderByWidget, restoredDefaults.FileStackOrderBy);
        Assert.Equal(SettingsService.WidgetCompactContentModeSmart, restoredDefaults.WidgetCompactContentMode);
        Assert.Equal(SettingsService.WidgetTitleIconModeColor, newUserDefaults.WidgetTitleIconMode);
        Assert.Equal(newUserDefaults.WidgetTitleIconMode, restoredDefaults.WidgetTitleIconMode);
        Assert.Equal(SettingsService.WidgetBorderStyleThin, newUserDefaults.WidgetBorderStyle);
        Assert.Equal(newUserDefaults.WidgetBorderStyle, restoredDefaults.WidgetBorderStyle);
        Assert.Equal(SettingsService.WidgetBorderColorModeNeutral, newUserDefaults.WidgetBorderColorMode);
        Assert.Equal(newUserDefaults.WidgetBorderColorMode, restoredDefaults.WidgetBorderColorMode);
        Assert.Equal(SettingsService.DefaultWidgetMaterialIntensity, newUserDefaults.WidgetMaterialIntensity);
        Assert.Equal(newUserDefaults.WidgetMaterialIntensity, restoredDefaults.WidgetMaterialIntensity);
        Assert.True(newUserDefaults.AutoCheckForUpdates);
        Assert.Equal(newUserDefaults.AutoCheckForUpdates, restoredDefaults.AutoCheckForUpdates);
        Assert.False(newUserDefaults.QuickCaptureClipboardEnabled);
        Assert.False(newUserDefaults.QuickCaptureImageClipboardEnabled);
        Assert.Equal(newUserDefaults.QuickCaptureClipboardEnabled, restoredDefaults.QuickCaptureClipboardEnabled);
        Assert.Equal(newUserDefaults.QuickCaptureImageClipboardEnabled, restoredDefaults.QuickCaptureImageClipboardEnabled);
        Assert.True(newUserDefaults.TodoReminderEnabled);
        Assert.Equal(SettingsService.DefaultTodoReminderOffsetMinutes, newUserDefaults.TodoDefaultReminderOffsetMinutes);
        Assert.Equal(newUserDefaults.TodoReminderEnabled, restoredDefaults.TodoReminderEnabled);
        Assert.Equal(newUserDefaults.TodoDefaultReminderOffsetMinutes, restoredDefaults.TodoDefaultReminderOffsetMinutes);
        Assert.Equal(newUserDefaults.QuickCaptureTabStyle, restoredDefaults.QuickCaptureTabStyle);
        Assert.Equal(newUserDefaults.TodoTabStyle, restoredDefaults.TodoTabStyle);
        Assert.Equal(SettingsService.WidgetTabStyleButton, restoredDefaults.QuickCaptureTabStyle);
        Assert.Equal(SettingsService.WidgetTabStyleButton, restoredDefaults.TodoTabStyle);
        Assert.Equal(SettingsService.LayoutDensityStandard, restoredDefaults.LayoutDensity);
        Assert.True(restoredDefaults.QuickCaptureShowCreatedTime);
        Assert.Equal(newUserDefaults.QuickCaptureItemPreviewLineCount, restoredDefaults.QuickCaptureItemPreviewLineCount);
        Assert.Equal(SettingsService.DefaultQuickCaptureItemPreviewLineCount, newUserDefaults.QuickCaptureItemPreviewLineCount);
        Assert.Equal(newUserDefaults.QuickCaptureEditorEnterBehavior, restoredDefaults.QuickCaptureEditorEnterBehavior);
        Assert.True(restoredDefaults.ResizeSnapEnabled);
        Assert.Equal(SettingsService.DefaultWidgetSnapSpacing, newUserDefaults.WidgetSnapSpacing);
        Assert.Equal(newUserDefaults.WidgetSnapSpacing, restoredDefaults.WidgetSnapSpacing);
        Assert.True(newUserDefaults.KeepWidgetsVisibleOnShowDesktop);
        Assert.Equal(
            newUserDefaults.KeepWidgetsVisibleOnShowDesktop,
            restoredDefaults.KeepWidgetsVisibleOnShowDesktop);
        Assert.False(restoredDefaults.TodoShowFooterStats);
        Assert.Equal(newUserDefaults.TodoItemPreviewLineCount, restoredDefaults.TodoItemPreviewLineCount);
        Assert.Equal(SettingsService.DefaultTodoItemPreviewLineCount, newUserDefaults.TodoItemPreviewLineCount);
        Assert.False(newUserDefaults.TodoShowCompletedTasks);
        Assert.Equal(newUserDefaults.TodoEditorEnterBehavior, restoredDefaults.TodoEditorEnterBehavior);
        Assert.Equal(SettingsService.LanguageChinese, restoredDefaults.Language);
        Assert.False(restoredDefaults.AutoStart);
        Assert.True(restoredDefaults.QuickCaptureEnabled);
        Assert.True(restoredDefaults.TodoEnabled);
        Assert.True(restoredDefaults.FeatureWidgetEnabledStates[WidgetKind.Music.ToString()]);
        Assert.Equal(newUserDefaults.ManagedDropAction, restoredDefaults.ManagedDropAction);
        Assert.Equal(newUserDefaults.GlobalHotkeyEnabled, restoredDefaults.GlobalHotkeyEnabled);
        Assert.Equal(newUserDefaults.GlobalHotkeyModifiers, restoredDefaults.GlobalHotkeyModifiers);
        Assert.Equal(newUserDefaults.GlobalHotkeyKey, restoredDefaults.GlobalHotkeyKey);
        Assert.Equal(newUserDefaults.ShowFileItemPathTooltips, restoredDefaults.ShowFileItemPathTooltips);
        Assert.Equal(newUserDefaults.ShowFileWidgetScrollBar, restoredDefaults.ShowFileWidgetScrollBar);
        Assert.Equal(SettingsService.DefaultWidgetHoverButtonActions, newUserDefaults.WidgetHoverButtonActions);
        Assert.Equal(newUserDefaults.WidgetHoverButtonActions, restoredDefaults.WidgetHoverButtonActions);
        Assert.Equal(SettingsService.WeatherSkinStandard, newUserDefaults.WeatherSkin);
        Assert.Equal(newUserDefaults.WeatherSkin, restoredDefaults.WeatherSkin);
        Assert.Equal(SettingsService.DefaultSearchMaxResults, newUserDefaults.SearchMaxResults);
        Assert.Equal(newUserDefaults.SearchMaxResults, restoredDefaults.SearchMaxResults);
    }

    [Fact]
    public void NormalizeWidgetSnapSpacing_UsesFiniteDefaultAndConfiguredRange()
    {
        Assert.Equal(
            SettingsService.DefaultWidgetSnapSpacing,
            SettingsService.NormalizeWidgetSnapSpacing(double.NaN));
        Assert.Equal(
            SettingsService.DefaultWidgetSnapSpacing,
            SettingsService.NormalizeWidgetSnapSpacing(double.PositiveInfinity));
        Assert.Equal(
            SettingsService.MinWidgetSnapSpacing,
            SettingsService.NormalizeWidgetSnapSpacing(-1));
        Assert.Equal(
            SettingsService.MaxWidgetSnapSpacing,
            SettingsService.NormalizeWidgetSnapSpacing(100));
        Assert.Equal(7.5, SettingsService.NormalizeWidgetSnapSpacing(7.5));
    }

    [Fact]
    public void ApplyDefaultPreferences_CoversEveryAppSettingAccordingToPreservationPolicy()
    {
        var defaults = new AppSettings();
        SettingsService.ApplyDefaultPreferences(defaults);
        var settings = new AppSettings();
        var changedValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var properties = typeof(AppSettings).GetProperties()
            .Where(property => property.CanRead && property.CanWrite)
            .ToArray();

        Assert.All(
            SettingsService.DefaultPreferencePreservationPolicy.Keys,
            propertyName => Assert.Contains(properties, property => property.Name == propertyName));

        foreach (var property in properties)
        {
            object? changedValue = CreateNonDefaultSettingValue(
                property.PropertyType,
                property.GetValue(defaults));
            property.SetValue(settings, changedValue);
            changedValues[property.Name] = SerializeSettingValue(changedValue, property.PropertyType);
        }

        SettingsService.ApplyDefaultPreferences(settings);

        foreach (var property in properties)
        {
            string actual = SerializeSettingValue(property.GetValue(settings), property.PropertyType);
            if (SettingsService.DefaultPreferencePreservationPolicy.ContainsKey(property.Name))
            {
                Assert.True(
                    string.Equals(changedValues[property.Name], actual, StringComparison.Ordinal),
                    $"{property.Name} should be preserved by the default preference reset policy.");
            }
            else
            {
                string expected = SerializeSettingValue(
                    property.GetValue(defaults),
                    property.PropertyType);
                Assert.True(
                    string.Equals(expected, actual, StringComparison.Ordinal),
                    $"{property.Name} should reset to {expected}, but was {actual}.");
            }
        }
    }

    [Fact]
    public void ApplyDefaultPreferences_PreservesWidgetInstancesAndPerWidgetOverrides()
    {
        var widget = new WidgetConfig
        {
            Id = "widget",
            CompactWidth = 212,
            CompactPlacement = new WidgetCompactPlacement { X = 40, Y = 72 },
            Metadata = new Dictionary<string, string>
            {
                [WidgetChromeModeNames.MetadataKey] = "Hidden",
                [WidgetCollapseBehaviorNames.MetadataKey] = "Smart",
                [WidgetFileStackSettings.GroupByOverrideMetadataKey] =
                    SettingsService.FileStackGroupByCustom
            }
        };
        var settings = new AppSettings { Widgets = [widget] };

        SettingsService.ApplyDefaultPreferences(settings);

        WidgetConfig preserved = Assert.Single(settings.Widgets);
        Assert.Same(widget, preserved);
        Assert.Equal(212, preserved.CompactWidth);
        Assert.Equal(40, preserved.CompactPlacement?.X);
        Assert.Equal("Hidden", preserved.Metadata[WidgetChromeModeNames.MetadataKey]);
        Assert.Equal("Smart", preserved.Metadata[WidgetCollapseBehaviorNames.MetadataKey]);
        Assert.Equal(
            SettingsService.FileStackGroupByCustom,
            preserved.Metadata[WidgetFileStackSettings.GroupByOverrideMetadataKey]);
    }

    [Theory]
    [InlineData(SettingsService.LayoutDensityCompact)]
    [InlineData(SettingsService.LayoutDensityStandard)]
    [InlineData(SettingsService.LayoutDensityRelaxed)]
    public void LayoutDensityPreset_AppliesAndResolvesUnderlyingMetrics(string preset)
    {
        var settings = new AppSettings();

        SettingsService.ApplyLayoutDensityPreset(settings, preset);

        Assert.True(SettingsService.TryGetLayoutDensityPresetValues(preset, out LayoutDensityPresetValues expected));
        Assert.Equal(expected.IconSize, settings.IconSize);
        Assert.Equal(expected.TextSize, settings.TextSize);
        Assert.Equal(expected.DensityScale, settings.LayoutDensityScale);
        Assert.Equal(expected.HorizontalSpacingScale, settings.HorizontalSpacingScale);
        Assert.Equal(expected.VerticalSpacingScale, settings.VerticalSpacingScale);
        Assert.Equal(expected.FileNameWidthScale, settings.FileNameWidthScale);
        Assert.Equal(preset, SettingsService.ResolveLayoutDensityPreset(settings));
    }

    [Fact]
    public void ResolveLayoutDensityPreset_ReturnsCustomWhenOneMetricChanges()
    {
        var settings = new AppSettings();
        SettingsService.ApplyLayoutDensityPreset(settings, SettingsService.LayoutDensityStandard);
        settings.VerticalSpacingScale += 0.02;

        Assert.Equal(SettingsService.LayoutDensityCustom, SettingsService.ResolveLayoutDensityPreset(settings));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    public void NormalizeFileNameLineCount_AllowsHiddenOneOrTwoAndDefaultsToTwo(int value, int expected)
    {
        Assert.Equal(expected, SettingsService.NormalizeFileNameLineCount(value));
    }

    [Fact]
    public void AppSettings_FileNameLineCount_DefaultsToTwo()
    {
        Assert.Equal(SettingsService.DefaultFileNameLineCount, new AppSettings().FileNameLineCount);
        Assert.Equal(2, SettingsService.DefaultFileNameLineCount);
    }

    [Fact]
    public void WidgetResizeMinimum_IsTwentyFiveByTwentyFive()
    {
        // Halved from 50 so expanded widgets resize smaller; must stay
        // above WidgetElasticLayout.AbsoluteMinWidgetSizeDips (20) so the
        // elastic projection never fights the gates.
        Assert.Equal(25, SettingsService.MinWidgetWidth);
        Assert.Equal(25, SettingsService.MinWidgetHeight);
    }

    [Theory]
    [InlineData(null, "Add,More")]
    [InlineData("", "Add,More")]
    [InlineData("Unknown", "Add,More")]
    [InlineData("add,More,delete,LockSize", "Add,More,Delete")]
    [InlineData("Add,Add,LockSize", "Add,LockSize")]
    public void NormalizeWidgetHoverButtonActions_ConstrainsSelection(string? value, string expected)
    {
        Assert.Equal(expected, SettingsService.NormalizeWidgetHoverButtonActions(value));
    }

    [Fact]
    public void TryUpdateWidgetHoverButtonAction_EnforcesOneToThreeSelections()
    {
        Assert.True(SettingsService.TryUpdateWidgetHoverButtonAction(
            "Add,More",
            SettingsService.WidgetHoverActionLockSize,
            isSelected: true,
            out string withThree));
        Assert.Equal("LockSize,Add,More", withThree);

        Assert.False(SettingsService.TryUpdateWidgetHoverButtonAction(
            withThree,
            SettingsService.WidgetHoverActionDelete,
            isSelected: true,
            out string stillThree));
        Assert.Equal(withThree, stillThree);

        Assert.False(SettingsService.TryUpdateWidgetHoverButtonAction(
            "More",
            SettingsService.WidgetHoverActionMore,
            isSelected: false,
            out string stillOne));
        Assert.Equal("More", stillOne);
    }

    [Fact]
    public async Task LoadAsync_NormalizesQuickCaptureDefaultView()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureDefaultView": "Timeline"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.QuickCaptureDefaultViewRecords, service.Settings.QuickCaptureDefaultView);
    }

    [Theory]
    [InlineData(null, SettingsService.AttachmentStorageModeLink)]
    [InlineData("", SettingsService.AttachmentStorageModeLink)]
    [InlineData("unknown", SettingsService.AttachmentStorageModeLink)]
    [InlineData("link", SettingsService.AttachmentStorageModeLink)]
    [InlineData("copy", SettingsService.AttachmentStorageModeCopy)]
    public void NormalizeAttachmentStorageMode_UsesLinkAsSafeDefault(
        string? value,
        string expected)
    {
        Assert.Equal(expected, SettingsService.NormalizeAttachmentStorageMode(value));
    }

    [Theory]
    [InlineData("DateAdded")]
    [InlineData("DateCreated")]
    public async Task LoadAsync_MigratesRemovedDateAddedStackGroupingToKind(string legacyValue)
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            $$"""
            {
              "fileStackGroupBy": "{{legacyValue}}"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.FileStackGroupByKind, service.Settings.FileStackGroupBy);
    }

    [Theory]
    [InlineData(null, SettingsService.MusicDisplayModeAuto)]
    [InlineData("", SettingsService.MusicDisplayModeAuto)]
    [InlineData("Unknown", SettingsService.MusicDisplayModeAuto)]
    [InlineData(SettingsService.MusicDisplayModeAuto, SettingsService.MusicDisplayModeAuto)]
    [InlineData(SettingsService.MusicDisplayModeCover, SettingsService.MusicDisplayModeCover)]
    [InlineData(SettingsService.MusicDisplayModeControls, SettingsService.MusicDisplayModeControls)]
    public void NormalizeMusicDisplayMode_UsesAutoAsSafeDefault(string? value, string expected)
    {
        Assert.Equal(expected, SettingsService.NormalizeMusicDisplayMode(value));
    }

    [Fact]
    public async Task SaveAsync_PreservesExplicitCustomDensityWhenMetricsMatchPreset()
    {
        var service = new SettingsService(_settingsRoot);
        SettingsService.ApplyLayoutDensityPreset(service.Settings, SettingsService.LayoutDensityStandard);
        service.Settings.LayoutDensity = SettingsService.LayoutDensityCustom;

        await service.SaveAsync(notifySubscribers: false);

        Assert.Equal(SettingsService.LayoutDensityCustom, service.Settings.LayoutDensity);
    }

    [Fact]
    public async Task SaveAsync_SolidMaterialPreservesConfiguredOpacity()
    {
        var service = new SettingsService(_settingsRoot);
        service.Settings.WidgetMaterialType = SettingsService.WidgetMaterialTypeSolid;
        service.Settings.WidgetOpacity = 0.24;

        await service.SaveAsync(notifySubscribers: false);

        Assert.Equal(0.24, service.Settings.WidgetOpacity);
    }

    [Fact]
    public async Task LoadAsync_MigratesRemovedSystemCornerPreferenceToLarge()
    {
        string settingsPath = Path.Combine(_settingsRoot, "settings.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "widgetCornerPreference": "Default"
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(SettingsService.WidgetCornerPreferenceRound, service.Settings.WidgetCornerPreference);
        using JsonDocument persisted = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
        Assert.Equal(
            SettingsService.WidgetCornerPreferenceRound,
            persisted.RootElement.GetProperty("widgetCornerPreference").GetString());
    }

    [Theory]
    [InlineData(SettingsService.WidgetMaterialTypeAcrylic, true)]
    [InlineData(SettingsService.WidgetMaterialTypeAcrylicBase, true)]
    [InlineData(SettingsService.WidgetMaterialTypeLiquidGlass, true)]
    [InlineData(SettingsService.WidgetMaterialTypeSolid, true)]
    [InlineData(SettingsService.WidgetMaterialTypeMica, false)]
    [InlineData(SettingsService.WidgetMaterialTypeMicaAlt, false)]
    public void SupportsWidgetOpacity_ExposesTransparencyForSupportedMaterials(
        string materialType,
        bool expected)
    {
        Assert.Equal(expected, SettingsService.SupportsWidgetOpacity(materialType));
    }

    [Theory]
    [InlineData(StartupMode.Standard)]
    [InlineData(StartupMode.ScheduledTask)]
    public async Task StartupMode_RoundTripsWithoutEnablingStartup(StartupMode mode)
    {
        var service = new SettingsService(_settingsRoot);
        service.Settings.AutoStart = false;
        service.Settings.AutoStartDefaultApplied = true;
        service.Settings.AutoStartMode = mode;
        await service.SaveAsync(notifySubscribers: false);
        var restored = new SettingsService(_settingsRoot);
        await restored.LoadAsync();
        Assert.Equal(mode, restored.Settings.AutoStartMode);
        Assert.False(restored.Settings.AutoStart);
        Assert.True(restored.Settings.AutoStartDefaultApplied);
    }

    [Fact]
    public void NormalizeScreenBindings_DowngradesWidgetPinsWithBlankBoundScreenId()
    {
        var pinnedBlank = new WidgetConfig
        {
            Id = "pinned-blank",
            ScreenBindingMode = WidgetScreenBindingMode.Pinned,
            BoundScreenId = ""
        };
        var pinnedWhitespace = new WidgetConfig
        {
            Id = "pinned-whitespace",
            ScreenBindingMode = WidgetScreenBindingMode.Pinned,
            BoundScreenId = "   "
        };
        var pinnedValid = new WidgetConfig
        {
            Id = "pinned-valid",
            ScreenBindingMode = WidgetScreenBindingMode.Pinned,
            BoundScreenId = "external-panel"
        };
        var followPrimary = new WidgetConfig
        {
            Id = "follow-primary",
            ScreenBindingMode = WidgetScreenBindingMode.FollowPrimary,
            BoundScreenId = null
        };
        var unboundWithId = new WidgetConfig
        {
            Id = "unbound-with-id",
            ScreenBindingMode = WidgetScreenBindingMode.Unbound,
            BoundScreenId = "external-panel"
        };
        var settings = new AppSettings
        {
            Widgets = [pinnedBlank, pinnedWhitespace, pinnedValid, followPrimary, unboundWithId]
        };

        SettingsService.NormalizeScreenBindings(settings);

        Assert.Equal(WidgetScreenBindingMode.Unbound, pinnedBlank.ScreenBindingMode);
        Assert.Null(pinnedBlank.BoundScreenId);
        Assert.Equal(WidgetScreenBindingMode.Unbound, pinnedWhitespace.ScreenBindingMode);
        Assert.Null(pinnedWhitespace.BoundScreenId);
        Assert.Equal(WidgetScreenBindingMode.Pinned, pinnedValid.ScreenBindingMode);
        Assert.Equal("external-panel", pinnedValid.BoundScreenId);
        Assert.Equal(WidgetScreenBindingMode.FollowPrimary, followPrimary.ScreenBindingMode);
        // Unbound entries keep a leftover id: normalization only repairs pins
        // whose resolution would dead-end on the empty reference.
        Assert.Equal(WidgetScreenBindingMode.Unbound, unboundWithId.ScreenBindingMode);
        Assert.Equal("external-panel", unboundWithId.BoundScreenId);
    }

    [Fact]
    public void NormalizeScreenBindings_DowngradesGroupPinsWithBlankBoundScreenId()
    {
        var pinnedBlank = new WidgetGroupConfig
        {
            Id = "group-blank",
            ScreenBindingMode = WidgetScreenBindingMode.Pinned,
            BoundScreenId = " "
        };
        var pinnedValid = new WidgetGroupConfig
        {
            Id = "group-valid",
            ScreenBindingMode = WidgetScreenBindingMode.Pinned,
            BoundScreenId = "panel"
        };
        var unbound = new WidgetGroupConfig
        {
            Id = "group-unbound",
            ScreenBindingMode = WidgetScreenBindingMode.Unbound,
            BoundScreenId = null
        };
        var settings = new AppSettings
        {
            WidgetGroups = [pinnedBlank, pinnedValid, unbound]
        };

        SettingsService.NormalizeScreenBindings(settings);

        Assert.Equal(WidgetScreenBindingMode.Unbound, pinnedBlank.ScreenBindingMode);
        Assert.Null(pinnedBlank.BoundScreenId);
        Assert.Equal(WidgetScreenBindingMode.Pinned, pinnedValid.ScreenBindingMode);
        Assert.Equal("panel", pinnedValid.BoundScreenId);
        Assert.Equal(WidgetScreenBindingMode.Unbound, unbound.ScreenBindingMode);
        Assert.Null(unbound.BoundScreenId);
    }

    private static object? CreateNonDefaultSettingValue(Type type, object? defaultValue)
    {
        if (type == typeof(DeskBox.Contracts.FileIconProfile))
            return DeskBox.Contracts.FileIconProfile.FromPreset(DeskBox.Contracts.LayoutDensityKinds.DesktopMedium);
        if (Nullable.GetUnderlyingType(type) is { IsEnum: true } enumType)
            return Enum.GetValues(enumType).Cast<object>().First(value => !Equals(value, defaultValue));
        if (type == typeof(string))
        {
            return $"{defaultValue}-changed";
        }

        if (type == typeof(WidgetStackOptions))
        {
            return new WidgetStackOptions(true, true, true);
        }

        if (type == typeof(bool))
        {
            return !(bool)(defaultValue ?? false);
        }

        if (type == typeof(bool?))
        {
            return defaultValue is null ? true : !(bool)defaultValue;
        }

        if (type == typeof(int))
        {
            return (int)(defaultValue ?? 0) + 17;
        }

        if (type == typeof(int?))
        {
            return (int)(defaultValue ?? 0) + 17;
        }

        if (type == typeof(double))
        {
            return (double)(defaultValue ?? 0d) + 0.137;
        }

        if (type == typeof(double?))
        {
            return (defaultValue as double? ?? 0d) + 0.137;
        }

        if (type == typeof(long))
        {
            return (long)(defaultValue ?? 0L) + 123456789012345L;
        }

        if (type == typeof(long?))
        {
            return (defaultValue as long? ?? 0L) + 123456789012345L;
        }

        if (type == typeof(DateTimeOffset?))
        {
            return new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        }

        if (type.IsEnum)
        {
            Array values = Enum.GetValues(type);
            return values.Cast<object>().First(value => !Equals(value, defaultValue));
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var list = (System.Collections.IList)Activator.CreateInstance(type)!;
            Type itemType = type.GetGenericArguments()[0];
            list.Add(itemType == typeof(string)
                ? "changed"
                : Activator.CreateInstance(itemType)!);
            return list;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            var dictionary = (System.Collections.IDictionary)Activator.CreateInstance(type)!;
            Type[] arguments = type.GetGenericArguments();
            object key = arguments[0] == typeof(string)
                ? "changed"
                : Activator.CreateInstance(arguments[0])!;
            object value = arguments[1] == typeof(bool)
                ? true
                : Activator.CreateInstance(arguments[1])!;
            dictionary.Add(key, value);
            return dictionary;
        }

        throw new NotSupportedException($"No AppSettings test value factory for {type}.");
    }

    private static string SerializeSettingValue(object? value, Type type)
    {
        return JsonSerializer.Serialize(value, type, s_jsonOptions);
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyQuickCaptureClipboardEnabledToClipboardFeatureWidget()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "quickCaptureEnabled": true,
              "quickCaptureClipboardEnabled": true,
              "quickCaptureImageClipboardEnabled": true
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.True(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.QuickCapture));
        Assert.True(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.Clipboard));
        Assert.False(service.Settings.QuickCaptureClipboardEnabled);
        Assert.False(service.Settings.QuickCaptureImageClipboardEnabled);
    }

    [Fact]
    public async Task LoadAsync_PreservesDesktopSearchWidgetWhileRetiringLegacyProductivityWidget()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "schemaVersion": 18,
              "featureWidgetEnabledStates": {
                "Search": true,
                "Todo": true
              },
              "widgetCapsuleBarOrder": ["file-1", "search-1", "prod-1", "todo-1"],
              "widgets": [
                {
                  "id": "file-1",
                  "name": "Files",
                  "widgetKind": "File"
                },
                {
                  "id": "search-1",
                  "name": "Search",
                  "widgetKind": "Search"
                },
                {
                  "id": "prod-1",
                  "name": "Productivity",
                  "widgetKind": "Productivity"
                },
                {
                  "id": "todo-1",
                  "name": "Todo",
                  "widgetKind": "Todo"
                }
              ]
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Equal(["file-1", "search-1", "todo-1"], service.Settings.Widgets.Select(w => w.Id));
        Assert.Contains(service.Settings.Widgets, w => w.WidgetKind == WidgetKind.Search);
        Assert.DoesNotContain(service.Settings.Widgets, w => w.WidgetKind == WidgetKind.Productivity);
        Assert.Equal(["file-1", "search-1", "todo-1"], service.Settings.WidgetCapsuleBarOrder);
        Assert.True(service.Settings.FeatureWidgetEnabledStates["Search"]);
    }

    [Fact]
    public async Task LoadAsync_DissolvesTwoMemberGroupWithProductivityAndTransfersSurfaceStateToSurvivor()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "schemaVersion": 10,
              "widgetCapsuleBarOrder": ["prod-1"],
              "widgets": [
                {
                  "id": "file-1",
                  "name": "Files",
                  "widgetKind": "File",
                  "x": 10,
                  "y": 20,
                  "width": 240,
                  "height": 260,
                  "isVisible": false
                },
                {
                  "id": "prod-1",
                  "name": "Productivity",
                  "widgetKind": "Productivity",
                  "isVisible": true
                }
              ],
              "widgetGroups": [
                {
                  "id": "grp-1",
                  "surfaceId": "surf-grp-1",
                  "memberIds": ["file-1", "prod-1"],
                  "activeMemberId": "prod-1",
                  "x": 420,
                  "y": 180,
                  "width": 520,
                  "height": 460,
                  "boundsCoordinateVersion": 1,
                  "isVisible": true,
                  "collapseBehavior": "Smart"
                }
              ],
              "widgetTopologyLayouts": {
                "single-primary": {
                  "monitors": [
                    {
                      "stableId": "stable-1",
                      "deviceName": "\\\\.\\DISPLAY1",
                      "isPrimary": true,
                      "monitorWidth": 1920,
                      "monitorHeight": 1080,
                      "workAreaWidth": 1920,
                      "workAreaHeight": 1040,
                      "dpiScale": 1.0
                    }
                  ],
                  "surfaces": {
                    "surf-grp-1": {
                      "x": 420,
                      "y": 180,
                      "width": 520,
                      "height": 460,
                      "boundsCoordinateVersion": 1,
                      "positionMonitorStableId": "stable-1"
                    }
                  }
                }
              }
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.Empty(service.Settings.WidgetGroups);
        WidgetConfig survivor = Assert.Single(service.Settings.Widgets);
        Assert.Equal("file-1", survivor.Id);
        Assert.Equal(WidgetKind.File, survivor.WidgetKind);
        Assert.True(survivor.IsVisible);
        Assert.Equal(420, survivor.X);
        Assert.Equal(180, survivor.Y);
        Assert.Equal(520, survivor.Width);
        Assert.Equal(460, survivor.Height);
        Assert.Equal(WidgetCollapseBehaviorNames.Smart, survivor.Metadata[WidgetCollapseBehaviorNames.MetadataKey]);
        Assert.Equal(["file-1"], service.Settings.WidgetCapsuleBarOrder);
        WidgetTopologyLayoutProfile topologyProfile = Assert.Single(service.Settings.WidgetTopologyLayouts.Values);
        KeyValuePair<string, WidgetSurfaceLayoutProfile> surface = Assert.Single(topologyProfile.Surfaces);
        Assert.Equal("file-1", surface.Key);
        Assert.Equal(420, surface.Value.X);
        Assert.Equal(180, surface.Value.Y);
    }

    [Fact]
    public async Task LoadAsync_DisablingDesktopSearchWidgetDoesNotDisableGlobalHotkey()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "schemaVersion": 18,
              "searchHotkeyEnabled": true,
              "featureWidgetEnabledStates": {
                "Search": false
              }
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();
        Assert.True(service.Settings.Search.SearchHotkeyEnabled);
        Assert.False(service.Settings.FeatureWidgetEnabledStates["Search"]);
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyV10SearchWidgetAndDisabledHotkeyState()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_settingsRoot, "settings.json"),
            """
            {
              "schemaVersion": 10,
              "searchHotkeyEnabled": true,
              "featureWidgetEnabledStates": {
                "Search": false,
                "Todo": true
              },
              "widgetCapsuleBarOrder": ["file-1", "search-1", "todo-1"],
              "widgets": [
                {
                  "id": "file-1",
                  "name": "Files",
                  "widgetKind": "File"
                },
                {
                  "id": "search-1",
                  "name": "Search",
                  "widgetKind": "Search"
                },
                {
                  "id": "todo-1",
                  "name": "Todo",
                  "widgetKind": "Todo"
                }
              ]
            }
            """);

        var service = new SettingsService(_settingsRoot);
        await service.LoadAsync();

        Assert.False(service.Settings.Search.SearchHotkeyEnabled);
        Assert.False(service.Settings.FeatureWidgetEnabledStates["Search"]);
        Assert.False(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.Search));
        Assert.DoesNotContain(service.Settings.Widgets, w => w.WidgetKind == WidgetKind.Search);
        Assert.Equal(["file-1", "todo-1"], service.Settings.Widgets.Select(w => w.Id));
        Assert.Equal(["file-1", "todo-1"], service.Settings.WidgetCapsuleBarOrder);
    }

    [Fact]
    public async Task LoadAsync_SplitFileV159Upgrade_PreservesClipboardEnablementFromQuickCapture()
    {
        string splitRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "split-v159-clipboard")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(splitRoot, "settings.json"),
            """
            {
              "schemaVersion": 16,
              "quickCaptureClipboardEnabled": true,
              "featureWidgetEnabledStates": {
                "QuickCapture": true
              }
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(splitRoot, "widget-layout.json"),
            """
            {
              "schemaVersion": 1,
              "layout": {
                "featureWidgetEnabledStates": {
                  "QuickCapture": true,
                  "Todo": true
                }
              }
            }
            """);

        var service = new SettingsService(splitRoot);
        await service.LoadAsync();

        Assert.True(FeatureWidgetSettings.IsEnabled(service.Settings, WidgetKind.Clipboard));
        Assert.False(service.Settings.QuickCapture.QuickCaptureClipboardEnabled);
        Assert.False(service.Settings.QuickCaptureClipboardEnabled);

        await service.SaveAsync();

        var reloaded = new SettingsService(splitRoot);
        await reloaded.LoadAsync();
        Assert.True(FeatureWidgetSettings.IsEnabled(reloaded.Settings, WidgetKind.Clipboard));
        Assert.False(reloaded.Settings.QuickCapture.QuickCaptureClipboardEnabled);
    }

    [Fact]
    public async Task Migration16To17_DisablesDefaultClipboardHotkey_WhenAltVConflictsWithGlobalOrSearchHotkey()
    {
        const int altModifier = (int)HotkeyModifierKeys.Alt;
        const int vkV = 0x56;
        const int vkSpace = 0x20;

        string globalConflictRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "mig16-global-altv")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(globalConflictRoot, "settings.json"),
            $$"""
            {
              "schemaVersion": 16,
              "globalHotkeyEnabled": true,
              "globalHotkeyActivationKind": "Chord",
              "globalHotkeyModifiers": {{altModifier}},
              "globalHotkeyKey": {{vkV}},
              "searchHotkeyEnabled": false
            }
            """);

        var globalConflict = new SettingsService(globalConflictRoot);
        await globalConflict.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, globalConflict.Settings.SchemaVersion);
        Assert.False(globalConflict.Settings.ClipboardHotkeyEnabled);

        string searchConflictRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "mig16-search-altv")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(searchConflictRoot, "settings.json"),
            $$"""
            {
              "schemaVersion": 16,
              "globalHotkeyEnabled": false,
              "searchHotkeyEnabled": true,
              "searchHotkeyActivationKind": "Chord",
              "searchHotkeyModifiers": {{altModifier}},
              "searchHotkeyKey": {{vkV}}
            }
            """);

        var searchConflict = new SettingsService(searchConflictRoot);
        await searchConflict.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, searchConflict.Settings.SchemaVersion);
        Assert.False(searchConflict.Settings.ClipboardHotkeyEnabled);

        string controlRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "mig16-control-altspace")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(controlRoot, "settings.json"),
            $$"""
            {
              "schemaVersion": 16,
              "globalHotkeyEnabled": true,
              "globalHotkeyActivationKind": "Chord",
              "globalHotkeyModifiers": {{altModifier}},
              "globalHotkeyKey": {{vkSpace}},
              "searchHotkeyEnabled": false
            }
            """);

        var control = new SettingsService(controlRoot);
        await control.LoadAsync();
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, control.Settings.SchemaVersion);
        Assert.True(control.Settings.ClipboardHotkeyEnabled);
    }

    [Fact]
    public async Task ApplyDefaultPreferences_PreservesClipboardExcludedAppsAndMachineLocalPaths()
    {
        string prefsRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "apply-default-prefs")).FullName;
        var service = new SettingsService(prefsRoot);
        await service.LoadAsync();

        service.Settings.ClipboardExcludedApps = ["KeePass.exe", "1Password.exe"];
        service.Settings.MusicLocalLyricsFolder = @"D:\Lyrics";
        service.Settings.SearchEverythingExecutablePath = @"C:\Tools\Everything\Everything.exe";
        service.Settings.ClipboardRetentionDays = 7;
        service.Settings.SearchDefaultWebEngine = "invalid-engine";

        SettingsService.ApplyDefaultPreferences(service.Settings);

        Assert.Equal(["KeePass.exe", "1Password.exe"], service.Settings.ClipboardExcludedApps);
        Assert.Equal(@"D:\Lyrics", service.Settings.MusicLocalLyricsFolder);
        Assert.Equal(@"C:\Tools\Everything\Everything.exe", service.Settings.SearchEverythingExecutablePath);
        Assert.Equal(new AppSettings().ClipboardRetentionDays, service.Settings.ClipboardRetentionDays);
        Assert.Equal("bing", service.Settings.SearchDefaultWebEngine);

        // Also verify unknown SearchDefaultWebEngine normalizes to "bing" during SettingsService normalization.
        service.Settings.SearchDefaultWebEngine = "invalid-engine";
        await service.SaveAsync();
        Assert.Equal("bing", service.Settings.SearchDefaultWebEngine);

        var reloaded = new SettingsService(prefsRoot);
        await reloaded.LoadAsync();
        Assert.Equal(["KeePass.exe", "1Password.exe"], reloaded.Settings.ClipboardExcludedApps);
        Assert.Equal(@"D:\Lyrics", reloaded.Settings.MusicLocalLyricsFolder);
        Assert.Equal(@"C:\Tools\Everything\Everything.exe", reloaded.Settings.SearchEverythingExecutablePath);
        Assert.Equal("bing", reloaded.Settings.SearchDefaultWebEngine);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
