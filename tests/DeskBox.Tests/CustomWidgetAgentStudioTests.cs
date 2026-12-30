using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DeskBox.Core.Persistence;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class CustomWidgetAgentStudioTests
{
    [Fact]
    public void StudioStarters_And_ManifestJsonSchema_AreAllValidWithoutDiagnostics()
    {
        Assert.Equal(14, CustomWidgetTemplates.Presets.Count);
        Assert.Contains(CustomWidgetTemplates.Presets, p => p.Id == CustomWidgetTemplates.AiInboxStarterId);
        Assert.Contains(CustomWidgetTemplates.Presets, p => p.Id == CustomWidgetTemplates.HydrationStarterId);
        Assert.Contains(CustomWidgetTemplates.Presets, p => p.Id == CustomWidgetTemplates.NewsRssStarterId);
        Assert.Contains(CustomWidgetTemplates.Presets, p => p.Id == CustomWidgetTemplates.AgentHudTemplateId);
        foreach (string retiredId in new[]
                 {
                     "release-checklist", "file-basket", "mini-hardware",
                     "work-logger", "milestone-tracker", "quick-snippets"
                 })
        {
            Assert.False(CustomWidgetTemplates.IsKnownBuiltInTemplate(retiredId));
            Assert.DoesNotContain(CustomWidgetTemplates.Presets, p => p.Id == retiredId);
        }

        foreach (CustomWidgetPresetInfo preset in CustomWidgetTemplates.Presets)
        {
            CustomWidgetTemplateBundle bundle = CustomWidgetTemplates.GetTemplateBundle(preset.Id);
            Assert.NotNull(bundle.Locales);
            Assert.False(bundle.Locales!.IsEmpty);
            CustomWidgetManifest rawStarter = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!;
            Assert.Empty(rawStarter.I18n);

            CustomWidgetParseResult result = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
                bundle.ManifestJson,
                bundle.LogicJs,
                bundle.Locales);
            Assert.NotNull(result.Manifest);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(14, result.Manifest!.I18n.Count);
            Assert.NotEmpty(result.Manifest.Settings);
        }

        using JsonDocument schemaDoc = JsonDocument.Parse(CustomWidgetTemplates.ManifestJsonSchema);
        Assert.Equal(
            "https://json-schema.org/draft/2020-12/schema",
            schemaDoc.RootElement.GetProperty("$schema").GetString());
        Assert.True(schemaDoc.RootElement.TryGetProperty("properties", out JsonElement rootProps));
        Assert.False(rootProps.TryGetProperty("i18n", out _));
        Assert.True(schemaDoc.RootElement.TryGetProperty("$defs", out JsonElement defs));
        Assert.True(defs.TryGetProperty("nodeSpec", out _));
        Assert.True(defs.TryGetProperty("actionSpec", out _));
    }

    [Fact]
    public void ValidateWithRuntimeHints_SupportsNewControlsAliasesAndDetectsUndeclaredBindings()
    {
        const string tolerantManifest = """
        {
          "schemaVersion": 1,
          "id": "custom.test-tolerant",
          "name": "Tolerant Test",
          "state": { "enabled": "true" },
          "collections": [
            { "name": "tasks", "fields": [ { "name": "title" }, { "name": "done" } ] }
          ],
          "onDrop": { "accept": "files", "storage": "copy", "action": { "type": "collection.prepend", "collection": "tasks", "fields": { "title": "{$drop.name}" } } },
          "root": "main",
          "elements": {
            "main": {
              "type": "Stack",
              "children": ["controls_wrap", "mark_btn", "tasks_list"]
            },
            "controls_wrap": {
              "type": "Wrap",
              "spacing": 6,
              "children": ["auto_sync_toggle", "wrap_spacer", "progress_ring"]
            },
            "auto_sync_toggle": { "type": "Toggle", "label": "Auto Sync", "checked": "{state.enabled}", "visible": "{state.enabled == 'true'}" },
            "wrap_spacer": { "type": "Spacer" },
            "progress_ring": { "type": "ProgressRing", "size": 18, "indeterminate": false, "value": "{state.undeclaredProgress}" },
            "mark_btn": {
              "type": "Button",
              "text": "Mark First ({$settings.missingOpt})",
              "actions": [
                { "type": "collection.update", "collection": "tasks", "id": "1", "record": { "done": "true" } },
                { "type": "collection.clear", "collection": "ghostCollection" }
              ]
            },
            "tasks_list": {
              "type": "List",
              "itemsSource": "tasks",
              "itemTemplate": "task_row_tpl"
            },
            "task_row_tpl": { "type": "Text", "text": "{$item.title}" }
          }
        }
        """;

        CustomWidgetParseResult result = CustomWidgetManifestParser.ValidateWithRuntimeHints(tolerantManifest);
        Assert.NotNull(result.Manifest);
        Assert.DoesNotContain(result.Diagnostics, d => d.IsError);

        Assert.Equal("copy", result.Manifest!.OnDrop?.Mode);
        CustomWidgetNodeSpec wrapNode = result.Manifest.View.Children[0];
        Assert.Equal("Wrap", wrapNode.Type);
        Assert.Equal("Auto Sync", wrapNode.Children[0].Title);
        Assert.Equal("{state.enabled}", wrapNode.Children[0].Value);
        Assert.Equal("{state.enabled == 'true'}", wrapNode.Children[0].When);
        Assert.Equal(18, wrapNode.Children[2].Size);
        Assert.Equal("false", wrapNode.Children[2].Indeterminate);

        string[] warningMessages = result.Diagnostics.Where(d => !d.IsError).Select(d => d.Message).ToArray();
        Assert.Contains(warningMessages, m => m.Contains("state.undeclaredProgress", StringComparison.Ordinal));
        Assert.Contains(warningMessages, m => m.Contains("$settings.missingOpt", StringComparison.Ordinal));
        Assert.Contains(warningMessages, m => m.Contains("ghostCollection", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtractJsonFromClipboardText_StripsReasoningThinkBlocksCleanly()
    {
        const string replyWithThink = """
        <think>
        Let me consider a schema example {"fake": 123} before writing the real manifest.
        </think>
        Here is your DeskBox widget manifest:
        ```json
        {
          "schemaVersion": 1,
          "id": "custom.hydration",
          "name": "Hydration",
          "root": "main",
          "elements": {
            "main": { "type": "Text", "text": "Hello" }
          }
        }
        ```
        """;

        string extracted = CustomWidgetTemplates.ExtractJsonFromClipboardText(replyWithThink);
        CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(extracted);
        Assert.NotNull(parsed.Manifest);
        Assert.Equal("custom.hydration", parsed.Manifest!.Id);
    }

    [Fact]
    public async Task PreviewViewModel_SupportsCollectionUpdateAndExternalAgentDataPush()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var localization = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("agent-hud-test", tempDir);

            var cfg = new WidgetConfig
            {
                Id = "agent-hud-test",
                Name = "Agent HUD",
                WidgetKind = WidgetKind.Custom
            };

            using var vm = new CustomWidgetViewModel(
                cfg,
                localization,
                store: store,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false);

            CustomWidgetTemplateBundle hudBundle =
                CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.AgentHudTemplateId);
            await store.WriteWorkspaceBundleAsync(hudBundle.ManifestJson, hudBundle.LogicJs, locales: hudBundle.Locales);
            await vm.InitializeAsync();

            var stateUpdates = new Dictionary<string, string>
            {
                ["status"] = "构建中",
                ["currentTask"] = "正在编译 x64 测试",
                ["progress"] = "75"
            };
            var pushedItems = new List<Dictionary<string, string>>
            {
                new() { ["id"] = "evt-1", ["title"] = "启动流水线", ["time"] = "02:30", ["badge"] = "INFO" },
                new() { ["id"] = "evt-2", ["title"] = "单元测试通过", ["time"] = "02:31", ["badge"] = "OK" }
            };

            await vm.ApplyExternalDataPushAsync(
                stateUpdates,
                collectionName: "events",
                collectionMode: "prepend",
                records: pushedItems);

            Assert.Equal("构建中", vm.State["status"]);
            Assert.Equal("75", vm.State["progress"]);
            Assert.Equal(2, vm.Collections["events"].Count);

            // Verify upsert mutates an existing item in place
            await vm.ApplyExternalDataPushAsync(
                stateUpdates: null,
                collectionName: "events",
                collectionMode: "upsert",
                records:
                [
                    new Dictionary<string, string>
                    {
                        ["id"] = "evt-1",
                        ["title"] = "启动流水线（已完成）",
                        ["time"] = "02:32",
                        ["badge"] = "DONE"
                    }
                ]);

            Assert.Equal(2, vm.Collections["events"].Count);
            CustomWidgetRecord updatedRecord = vm.Collections["events"].Single(r => r.Id == "evt-1");
            Assert.Equal("DONE", updatedRecord.Fields["badge"]);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentBridgePipe_And_McpStdioProtocol_RoundTripCleanly()
    {
        string pipeName = $"DeskBox_Agent_Test_{Guid.NewGuid():N}";
        await using var bridge = new DeskBoxAgentBridgeServer(pipeName, static () => null);
        bridge.Start();

        // 1. Direct Named Pipe round-trip
        string? pingResponse = await DeskBoxAgentBridgeClient.TrySendAsync(
            w => w.WriteString("op", "ping"),
            pipeName: pipeName,
            connectTimeoutMs: 2000);
        Assert.NotNull(pingResponse);
        using (JsonDocument pingDoc = JsonDocument.Parse(pingResponse!))
        {
            Assert.True(pingDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        // 2. MCP JSON-RPC 2.0 stdio loop (newline-delimited)
        string rpcRequests = string.Join(
            "\n",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"deskbox_validate_manifest","arguments":{"manifestJson":"{\"schemaVersion\":1,\"id\":\"custom.ok\",\"name\":\"OK\",\"root\":\"main\",\"elements\":{\"main\":{\"type\":\"Text\",\"text\":\"Hi\"}}}"}}}""") + "\n";

        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(rpcRequests));
        using var outputStream = new MemoryStream();

        int exitCode = await DeskBoxAgentCliEntry.RunMcpStdioLoopAsync(
            inputOverride: inputStream,
            outputOverride: outputStream,
            pipeNameOverride: pipeName);
        Assert.Equal(0, exitCode);

        string[] responseLines = Encoding.UTF8.GetString(outputStream.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, responseLines.Length);

        using JsonDocument toolsListDoc = JsonDocument.Parse(responseLines[1]);
        string[] toolNames = toolsListDoc.RootElement
            .GetProperty("result")
            .GetProperty("tools")
            .EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()!)
            .ToArray();

        Assert.Equal(
            [
                "deskbox_get_widget_spec",
                "deskbox_get_capability_spec",
                "deskbox_get_studio_context",
                "deskbox_list_widgets",
                "deskbox_validate_manifest",
                "deskbox_upsert_widget",
                "deskbox_capture_widget_preview",
                "deskbox_push_widget_data",
                "deskbox_todo_list",
                "deskbox_todo_add",
                "deskbox_todo_update",
                "deskbox_todo_remove",
                "deskbox_todo_get",
                "deskbox_todo_restore",
                "deskbox_note_search",
                "deskbox_note_get",
                "deskbox_note_create",
                "deskbox_note_update",
                "deskbox_note_remove",
                "deskbox_note_restore",
                "deskbox_note_open",
                "deskbox_note_merge",
                "deskbox_note_split",
                "deskbox_todo_note_link",
                "deskbox_todo_note_attachment",
                "deskbox_todo_note_batch",
                "deskbox_test_widget"
            ],
            toolNames);

        using JsonDocument validateCallDoc = JsonDocument.Parse(responseLines[2]);
        Assert.False(validateCallDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task AgentConnector_MergesMcpConfigNonDestructively_And_PreparesWorkspace()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-agent-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string cursorLink = CustomWidgetAgentConnectorService.BuildCursorMcpDeepLink(@"C:\DeskBox\DeskBox.exe");
            Assert.StartsWith("cursor://anysphere.cursor-deeplink/mcp/install?name=deskbox&config=", cursorLink, StringComparison.Ordinal);

            string vscodeLink = CustomWidgetAgentConnectorService.BuildVsCodeMcpDeepLink(@"C:\DeskBox\DeskBox.exe");
            Assert.StartsWith("vscode:mcp/install?", vscodeLink, StringComparison.Ordinal);

            string widgetDir = Path.Combine(tempDir, "widget-sample");
            await CustomWidgetTemplates.EnsureAgentWorkspacePreparedAsync(widgetDir);
            Assert.True(File.Exists(Path.Combine(widgetDir, "manifest.schema.json")));
            Assert.True(File.Exists(Path.Combine(widgetDir, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(widgetDir, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(widgetDir, "CLAUDE.md")));
            string instructions = await File.ReadAllTextAsync(Path.Combine(widgetDir, "AGENTS.md"));
            Assert.Contains("live desktop widget", instructions, StringComparison.Ordinal);
            Assert.Contains("deskbox_upsert_widget", instructions, StringComparison.Ordinal);
            Assert.DoesNotContain("200ms", instructions, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OpenWorkspace_ReadsLatestWorkshopChoiceAndFallsBackWithoutChangingIt()
    {
        var temp = Directory.CreateTempSubdirectory("DeskBox editor ");
        try
        {
            string workspace = temp.CreateSubdirectory("my widget").FullName;
            string manifest = Path.Combine(workspace, "manifest.json");
            File.WriteAllText(manifest, "{}");
            string path = Path.Combine(temp.FullName, "studio-prefs.json");
            using var workshop = new CustomWidgetStudioPreferencesStore(path);
            DetectedCodeEditorInfo cursor = new("cursor", "Cursor", "Cursor.exe");
            DetectedCodeEditorInfo code = new("vscode", "VS Code", "Code.exe");
            var attempts = new List<ProcessStartInfo>();
            bool Open(IReadOnlyList<DetectedCodeEditorInfo> detected, string? broken = null)
            {
                attempts.Clear();
                return CustomWidgetAgentConnectorService.TryOpenWorkspaceInEditor(workspace, path, detected, start =>
                {
                    attempts.Add(start);
                    if (start.FileName == broken) throw new System.ComponentModel.Win32Exception(2);
                    return true;
                });
            }

            Assert.True(Open([cursor, code]));
            Assert.Equal("Cursor.exe", Assert.Single(attempts).FileName);
            workshop.SetPreferredCodeEditor(CustomWidgetStudioPreferencesStore.EditorVsCode);
            Assert.True(Open([cursor, code]));
            var preferred = Assert.Single(attempts);
            Assert.Equal("Code.exe", preferred.FileName);
            Assert.Equal(workspace, preferred.WorkingDirectory);
            Assert.Equal(new[] { workspace, manifest }, preferred.ArgumentList);
            Assert.False(preferred.UseShellExecute);

            Assert.True(Open([cursor]));
            Assert.Equal("Cursor.exe", Assert.Single(attempts).FileName);
            Assert.True(Open([cursor, code], "Code.exe"));
            Assert.Equal(new[] { "Code.exe", "Cursor.exe" }, attempts.Select(item => item.FileName));
            Assert.True(Open([]));
            Assert.Equal("explorer.exe", Assert.Single(attempts).FileName);
            Assert.Equal(workspace, Assert.Single(attempts[0].ArgumentList));
            Assert.False(CustomWidgetAgentConnectorService.TryOpenWorkspaceInEditor(workspace, path, [], _ => false));
            using var reloaded = new CustomWidgetStudioPreferencesStore(path);
            Assert.Equal(CustomWidgetStudioPreferencesStore.EditorVsCode, reloaded.PreferredCodeEditor);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void TrayMenu_OmitsWorkshopEntry_SoStudioOpensFromFeatureWidgetsSettings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-tray-ai-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var localization = new LocalizationService(settingsService);

            IReadOnlyList<DeskBox.Platform.NativeTrayMenuEntry> entries = DeskBox.App.BuildTrayMenuEntriesCore(
                localization,
                canCreateWidget: true,
                hasUpdateAvailable: false,
                availableUpdateVersion: null,
                () => Task.CompletedTask,
                _ => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask);

            Assert.DoesNotContain(
                entries,
                e => !e.IsSeparator && e.Text == localization.T("Common.CreateAiWidget"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StudioPreferencesStore_PersistsOnboardingAndStudioChannelChoicesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-studio-prefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string prefsPath = Path.Combine(tempDir, "studio-prefs.json");
            var store = new CustomWidgetStudioPreferencesStore(prefsPath);

            Assert.False(store.HasSeenAgentMcpGuide);
            Assert.Equal(string.Empty, store.PreferredAiProviderId);
            Assert.Equal(CustomWidgetStudioPreferencesStore.ChannelAuto, store.PreferredStudioChannel);
            Assert.Equal(CustomWidgetStudioPreferencesStore.EditorAuto, store.PreferredCodeEditor);
            Assert.Equal(CustomWidgetStudioPreferencesStore.StageThemeAuto, store.StageWidgetTheme);
            Assert.True(store.LocateOnDesktopAfterCommit);

            store.MarkAgentMcpGuideSeen();
            store.SetPreferredAiProviderId("provider-deepseek");
            store.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelDirect);
            Assert.Equal(CustomWidgetStudioPreferencesStore.ChannelDirect, store.PreferredStudioChannel);
            store.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelAgentMcp);
            store.SetPreferredCodeEditor(CustomWidgetStudioPreferencesStore.EditorCursor);
            store.SetStageWidgetTheme(CustomWidgetStudioPreferencesStore.StageThemeDark);
            store.SetLocateOnDesktopAfterCommit(false);

            var reloaded = new CustomWidgetStudioPreferencesStore(prefsPath);
            Assert.True(reloaded.HasSeenAgentMcpGuide);
            Assert.Equal("provider-deepseek", reloaded.PreferredAiProviderId);
            Assert.Equal(CustomWidgetStudioPreferencesStore.ChannelAgentMcp, reloaded.PreferredStudioChannel);
            Assert.Equal(CustomWidgetStudioPreferencesStore.EditorCursor, reloaded.PreferredCodeEditor);
            Assert.Equal(CustomWidgetStudioPreferencesStore.StageThemeDark, reloaded.StageWidgetTheme);
            Assert.False(reloaded.LocateOnDesktopAfterCommit);

            using (var fresh = JsonDocument.Parse(File.ReadAllText(prefsPath)))
            {
                Assert.False(fresh.RootElement.TryGetProperty("hasSeenPickElementTip", out _));
                Assert.False(fresh.RootElement.TryGetProperty("hasSeenDirectStepTour", out _));
                Assert.False(fresh.RootElement.TryGetProperty("hasSeenAgentStepTour", out _));
            }

            File.WriteAllText(prefsPath, """
                {
                  "preferredStudioChannel": "web", "preferredWebAiTarget": "legacy", "hasSeenWebStepTour": true,
                  "hasSeenStudioChannelOnboardingV1": true, "preferredAiProviderId": "existing",
                  "hasSeenPickElementTip": true, "hasSeenDirectStepTour": false, "hasSeenAgentStepTour": true
                }
                """);
            using var legacyNormalized = new CustomWidgetStudioPreferencesStore(prefsPath);
            Assert.Equal(CustomWidgetStudioPreferencesStore.ChannelAuto, legacyNormalized.PreferredStudioChannel);
            Assert.True(legacyNormalized.HasSeenAgentMcpGuide);
            legacyNormalized.SetPreferredCodeEditor(CustomWidgetStudioPreferencesStore.EditorTrae);
            using var saved = JsonDocument.Parse(File.ReadAllText(prefsPath));
            Assert.Equal("existing", saved.RootElement.GetProperty("preferredAiProviderId").GetString());
            Assert.True(saved.RootElement.GetProperty("hasSeenStudioChannelOnboardingV1").GetBoolean());
            Assert.True(saved.RootElement.GetProperty("hasSeenPickElementTip").GetBoolean());
            Assert.False(saved.RootElement.GetProperty("hasSeenDirectStepTour").GetBoolean());
            Assert.True(saved.RootElement.GetProperty("hasSeenAgentStepTour").GetBoolean());
            Assert.False(saved.RootElement.TryGetProperty("preferredWebAiTarget", out _));
            Assert.False(saved.RootElement.TryGetProperty("hasSeenWebStepTour", out _));

            const string v1Manifest = """{"schemaVersion":1,"id":"custom.v1","name":"V1","root":"main","elements":{"main":{"type":"Text","text":"Initial"}}}""";
            string refinementPrompt = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(
                "把字号调大一点",
                currentManifestJson: v1Manifest,
                uiLanguage: "zh-CN");
            Assert.Contains("custom.v1", refinementPrompt, StringComparison.Ordinal);
            Assert.Contains("把字号调大一点", refinementPrompt, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WorkshopFlow_ResolvesDirectProvider_FiltersClipboard_And_SummarizesPrompt()
    {
        CustomWidgetAiProviderPreset p1 = CustomWidgetAiGeneratorService.SupportedProviders[0];
        CustomWidgetAiProviderPreset p2 = CustomWidgetAiGeneratorService.SupportedProviders[1];

        Assert.Null(CustomWidgetWorkshopFlow.ResolveDirectProvider([], p1.Id));
        Assert.Equal(p2.Id, CustomWidgetWorkshopFlow.ResolveDirectProvider([p1, p2], p2.Id));
        Assert.Equal(p1.Id, CustomWidgetWorkshopFlow.ResolveDirectProvider([p1, p2], "missing"));
        Assert.Equal(p1.Id, CustomWidgetWorkshopFlow.ResolveDirectProvider([p1, p2], null));

        const string validReply = """
            好的，这是为你生成的格子：
            ```deskbox-meta
            {"kind":"edit","reply":"已生成喝水打卡格子","changeSummary":"新建喝水打卡"}
            ```
            ```deskbox-manifest
            {"schemaVersion":1,"id":"custom.water","name":"喝水打卡","icon":"💧","root":"main","elements":{"main":{"type":"Stack","padding":"12,10,12,12","children":["water_text"]},"water_text":{"type":"Text","text":"今天喝水"}}}
            ```
            """;

        StudioTurnResult plainNoJson = StudioTurnResponseParser.ParseStudioTurnResponse(
            "今天天气不错，没有 JSON",
            isInitialCreation: true,
            fallbackCulture: "zh-CN");
        Assert.True(plainNoJson.Success);
        Assert.Equal("answer", plainNoJson.Kind);
        Assert.Equal(string.Empty, plainNoJson.ManifestJson);

        StudioTurnResult brokenJson = StudioTurnResponseParser.ParseStudioTurnResponse(
            """{"schemaVersion":1,"root":"main""",
            isInitialCreation: true,
            fallbackCulture: "zh-CN");
        Assert.False(brokenJson.Success);

        StudioTurnResult nonManifestObj = StudioTurnResponseParser.ParseStudioTurnResponse(
            """{"foo":"bar"}""",
            isInitialCreation: true,
            fallbackCulture: "zh-CN");
        Assert.Null(nonManifestObj.ParseResult);
        Assert.Equal(string.Empty, nonManifestObj.ManifestJson);

        StudioTurnResult parsedTurn = StudioTurnResponseParser.ParseStudioTurnResponse(
            validReply,
            isInitialCreation: true,
            fallbackCulture: "zh-CN");
        Assert.True(parsedTurn.Success, parsedTurn.ErrorMessage);
        Assert.Equal("edit", parsedTurn.Kind);
        Assert.Contains("custom.water", parsedTurn.ManifestJson, StringComparison.Ordinal);
        Assert.NotNull(parsedTurn.ParseResult?.Manifest);
        Assert.Equal("custom.water", parsedTurn.ParseResult!.Manifest!.Id);

        Assert.Equal(string.Empty, CustomWidgetWorkshopFlow.SummarizePrompt("   \r\n  "));
        Assert.Equal("把字号改大 一点", CustomWidgetWorkshopFlow.SummarizePrompt("  把字号改大\r\n  一点  "));
        string truncated = CustomWidgetWorkshopFlow.SummarizePrompt(new string('好', 50), maxLength: 10);
        Assert.Equal(new string('好', 10) + "…", truncated);

        Assert.Equal(2, CustomWidgetWorkshopFlow.ResolveGalleryColumnCount(720));
        Assert.Equal(3, CustomWidgetWorkshopFlow.ResolveGalleryColumnCount(960));
        Assert.Equal(300, CustomWidgetWorkshopFlow.ResolvePreviewStageWidth(800, 320));
        Assert.Equal(385, CustomWidgetWorkshopFlow.ResolvePreviewStageWidth(1100, 320));
        Assert.Equal(385, CustomWidgetWorkshopFlow.ResolvePreviewStageWidth(1100, 260));
        Assert.Equal(385, CustomWidgetWorkshopFlow.ResolvePreviewStageWidth(1100, 420));
        Assert.Equal(476, CustomWidgetWorkshopFlow.ResolvePreviewStageWidth(1360, 400));
    }

    [Fact]
    public void RemoteSettingsWidgetActions_EncodesAndDecodesStudioRequestsLosslessly()
    {
        (string? WidgetId, string? InitialIdea)[] cases =
        [
            (null, null),
            ("widget-123", null),
            (null, "喝水打卡"),
            ("widget-456", "字号调大一点\n并且使用深色背景")
        ];

        foreach ((string? expectedWidgetId, string? expectedIdea) in cases)
        {
            string encoded = RemoteSettingsWidgetActions.EncodeStudioRequest(expectedWidgetId, expectedIdea);
            (string? actualWidgetId, string? actualIdea) = RemoteSettingsWidgetActions.DecodeStudioRequest(encoded);
            Assert.Equal(expectedWidgetId, actualWidgetId);
            Assert.Equal(expectedIdea, actualIdea);
        }
    }

    [Fact]
    public void CustomWidgetSettings_IsTopLevelNavigationTabWithMultilineComposer()
    {
        string windowXaml = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        string routesSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml.cs"));
        string sectionXaml = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.xaml"));

        int menuStart = windowXaml.IndexOf("<NavigationView.MenuItems>", StringComparison.Ordinal);
        int menuEnd = windowXaml.IndexOf("</NavigationView.MenuItems>", menuStart, StringComparison.Ordinal);
        Assert.True(menuStart >= 0 && menuEnd > menuStart);
        string primaryMenu = windowXaml[menuStart..menuEnd];

        int generalIndex = primaryMenu.IndexOf("Tag=\"General\"", StringComparison.Ordinal);
        int interactionIndex = primaryMenu.IndexOf("Tag=\"Interaction\"", StringComparison.Ordinal);
        int featureIndex = primaryMenu.IndexOf("Tag=\"FeatureWidgets\"", StringComparison.Ordinal);
        Assert.True(generalIndex >= 0 && interactionIndex > generalIndex && featureIndex > interactionIndex);
        Assert.DoesNotContain("Tag=\"CustomWidgetSettings\"", primaryMenu, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag=\"AiSettings\"", primaryMenu, StringComparison.Ordinal);

        Assert.Contains(
            "[\"CustomWidgetSettings\"] = new(\"CustomWidgetSettings\", \"CustomWidget.Settings.Title\", null, \"FeatureWidgets\")",
            routesSource,
            StringComparison.Ordinal);

        Assert.Contains(
            "[\"AiSettings\"] = new(\"AiSettings\", \"Settings.Nav.AiSettings\", \"FeatureWidgets\", \"FeatureWidgets\")",
            routesSource,
            StringComparison.Ordinal);

        Assert.DoesNotContain("x:Name=\"AiSettingsEntryCard\"", windowXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"AiSettingsSectionTemplate\"", windowXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AiSettingsSection\"", windowXaml, StringComparison.Ordinal);

        // Unified 2-tab hub header & toolbar live in FeatureWidgetsSectionTemplate (Pattern A)
        Assert.Contains("x:Name=\"FeatureWidgetsHubSelectorBar\"", windowXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CustomWidgetsToolbarPanel\"", windowXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"FeatureWidgetListHost\"", windowXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CustomWidgetHostPanel\"", windowXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Click=\"CustomWidgetsApiDocsButton_Click\"", windowXaml, StringComparison.Ordinal);
        int importBtnIndex = windowXaml.IndexOf("Click=\"CustomWidgetsImportButton_Click\"", StringComparison.Ordinal);
        int quickCreateBtnIndex = windowXaml.IndexOf("Click=\"CustomWidgetsQuickCreateButton_Click\"", StringComparison.Ordinal);
        int apiConfigIndex = windowXaml.IndexOf("Click=\"CustomWidgetsApiConfigButton_Click\"", StringComparison.Ordinal);
        Assert.True(apiConfigIndex > 0 && importBtnIndex > apiConfigIndex && quickCreateBtnIndex > importBtnIndex);

        // The count belongs to the tab. Both galleries share one page heading and no extra list heading.
        Assert.DoesNotContain("x:Name=\"StudioTabSegmented\"", sectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Style=\"{StaticResource SectionTitleTextStyle}\"", sectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"QuickCreateHeroCard\"", sectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"QuickCreateComposerBorder\"", sectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"AiKeyExpander\"", sectionXaml, StringComparison.Ordinal);
        int statusInfoIndex = sectionXaml.IndexOf("x:Name=\"StudioStatusInfoBar\"", StringComparison.Ordinal);
        int studioPanelIndex = sectionXaml.IndexOf("x:Name=\"StudioViewPanel\"", StringComparison.Ordinal);
        Assert.DoesNotContain("MyWidgetsSectionHeaderText", sectionXaml);
        Assert.Contains("InstanceCountUpdated?.Invoke(instances.Count)", File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.xaml.cs")));
        Assert.DoesNotContain("SetKey(FeatureWidgetsHubTitleText,", File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.Navigation.cs")));
        int emptyCardIndex = sectionXaml.IndexOf("x:Name=\"EmptyMyWidgetsCard\"", StringComparison.Ordinal);
        int myWidgetsListIndex = sectionXaml.IndexOf("x:Name=\"MyWidgetsListPanel\"", StringComparison.Ordinal);
        int detailPanelIndex = sectionXaml.IndexOf("x:Name=\"DetailViewPanel\"", StringComparison.Ordinal);
        Assert.True(
            statusInfoIndex > 0 &&
            studioPanelIndex > statusInfoIndex &&
            emptyCardIndex > studioPanelIndex &&
            myWidgetsListIndex > emptyCardIndex &&
            detailPanelIndex > myWidgetsListIndex);

        string aiSectionXaml = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/AiSettingsSection.xaml"));
        Assert.DoesNotContain("x:Name=\"WebAiTargetComboBox\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AiKeyExpander\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AiInlineModelComboBox\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AiInlineThinkingComboBox\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AgentHubHostPanel\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CopyMcpSetupPromptButton", aiSectionXaml, StringComparison.Ordinal);
        string quickConnect = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Helpers/McpQuickConnectPanelBuilder.cs"));
        Assert.Contains("BuildMcpSetupPrompt", quickConnect, StringComparison.Ordinal);
        Assert.Contains("OpenGuideAsync", quickConnect, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ManualMcpConfigCard\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AgentHubDynamicContentPanel\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"PlaybookCreateCard\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"PlaybookModifyCard\"", aiSectionXaml, StringComparison.Ordinal);
        Assert.True(FeatureWidgetSettings.IsFeatureWidget(WidgetKind.Custom));
    }
    [Fact]
    public async Task AiGeneratorService_StreamsSseWithReasoning_TestsConnection_FetchesModels_And_FallsBackOnUnsupportedThinkingParam()
    {
        // 1. Endpoint normalization & /models derivation across major domestic & global API formats
        Assert.Equal(
            "https://api.myproxy.example/v1/chat/completions",
            CustomWidgetAiGeneratorService.NormalizeChatCompletionsEndpoint("https://api.myproxy.example/"));
        Assert.Equal(
            "https://ark.cn-beijing.volces.com/api/v3/chat/completions",
            CustomWidgetAiGeneratorService.NormalizeChatCompletionsEndpoint("https://ark.cn-beijing.volces.com/api/v3"));
        Assert.Equal(
            "https://open.bigmodel.cn/api/paas/v4/chat/completions",
            CustomWidgetAiGeneratorService.NormalizeChatCompletionsEndpoint("https://open.bigmodel.cn/api/paas/v4"));
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            CustomWidgetAiGeneratorService.NormalizeChatCompletionsEndpoint("https://generativelanguage.googleapis.com/v1beta/openai"));
        Assert.Equal(
            "https://dashscope.aliyuncs.com/compatible-mode/v1/models",
            CustomWidgetAiGeneratorService.DeriveModelsEndpoint("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"));

        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-ai-stream-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "deepseek",
                ApiKey: "sk-test-deepseek-123456",
                CustomEndpoint: "https://relay.example/v1",
                CustomModel: "deepseek-chat",
                ThinkingMode: "enabled"));

            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "qwen",
                ApiKey: "sk-test-qwen-123456",
                CustomEndpoint: "https://relay.example/v1",
                CustomModel: "qwen3-coder-plus",
                ThinkingMode: "disabled"));

            int qwenPostCount = 0;
            using var httpClient = new HttpClient(new StubAiHttpMessageHandler(async (req, ct) =>
            {
                string url = req.RequestUri!.ToString();
                if (req.Method == HttpMethod.Get && url.EndsWith("/models", StringComparison.Ordinal))
                {
                    const string modelsJson = """
                    {
                      "data": [
                        { "id": "text-embedding-3-small" },
                        { "id": "whisper-1" },
                        { "id": "deepseek-reasoner" },
                        { "id": "deepseek-chat" },
                        { "id": "custom-pro-model" }
                      ]
                    }
                    """;
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(modelsJson, Encoding.UTF8, "application/json")
                    };
                }

                string reqBody = await req.Content!.ReadAsStringAsync(ct);
                using JsonDocument reqDoc = JsonDocument.Parse(reqBody);
                JsonElement root = reqDoc.RootElement;

                // Simulate a strict third-party relay that rejects vendor-specific enable_thinking with HTTP 400
                if (root.TryGetProperty("enable_thinking", out _))
                {
                    qwenPostCount++;
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                    {
                        Content = new System.Net.Http.StringContent(
                            """{"error":{"message":"Unknown parameter: enable_thinking"}}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                bool isStream = root.TryGetProperty("stream", out JsonElement sEl) && sEl.GetBoolean();
                if (!isStream)
                {
                    qwenPostCount++;
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(
                            """{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                // Reasoning-only model must NOT include temperature
                string model = root.GetProperty("model").GetString()!;
                if (model == "deepseek-reasoner")
                {
                    Assert.False(root.TryGetProperty("temperature", out _));
                }

                string ssePayload = string.Join(
                    "\n\n",
                    """data: {"choices":[{"delta":{"reasoning_content":"先规划喝水打卡布局，"}}]}""",
                    """data: {"choices":[{"delta":{"reasoning_content":"包含进度条与按钮。"}}]}""",
                    """data: {"choices":[{"delta":{"content":"```deskbox-meta\n{\"kind\":\"edit\",\"reply\":\"已生成流式饮水打卡\",\"changeSummary\":\"新建饮水打卡\"}\n```\n```deskbox-manifest\n{\"schemaVersion\":1,\"id\":\"custom.water.stream\","}}]}""",
                    """data: {"choices":[{"delta":{"content":"\"name\":\"流式饮水打卡\",\"icon\":\"💧\",\"defaultSize\":{\"width\":280,\"height\":180},\"root\":\"main\",\"elements\":{\"main\":{\"type\":\"Stack\",\"padding\":\"12,10,12,12\",\"children\":[\"cups_text\"]},\"cups_text\":{\"type\":\"Text\",\"text\":\"今日 8 杯\"}}}\n```"}}]}""",
                    "data: [DONE]") + "\n\n";

                var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(ssePayload, Encoding.UTF8)
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return resp;
            }));

            var service = new CustomWidgetAiGeneratorService(credStore, httpClient);

            // 2. DeepSeek thinking=enabled automatically promotes deepseek-chat -> deepseek-reasoner
            ResolvedAiInvocation dsResolved = service.ResolveEffectiveSettings("deepseek");
            Assert.Equal("deepseek-reasoner", dsResolved.Model);
            Assert.Equal("https://relay.example/v1/chat/completions", dsResolved.Endpoint);
            Assert.True(dsResolved.UsesCustomEndpoint);

            // 3. FetchAvailableModelsAsync filters non-chat models and keeps recommended models first
            AiModelListResult modelList = await service.FetchAvailableModelsAsync("deepseek");
            Assert.True(modelList.Success);
            Assert.Equal(["deepseek-chat", "deepseek-reasoner", "custom-pro-model"], modelList.Models);

            // 4. TestConnectionAsync falls back cleanly when relay rejects enable_thinking with HTTP 400
            AiConnectionTestResult probe = await service.TestConnectionAsync("qwen");
            Assert.True(probe.Success);
            Assert.Equal(2, qwenPostCount);

            // 5. SSE Streaming emits Thinking -> GeneratingJson -> Validating with DetectedWidgetName
            var stages = new List<AiGenerationStage>();
            string? detectedName = null;
            int maxReasoningChars = 0;

            StudioTurnResult gen = await service.RunStudioTurnAsync(
                "deepseek",
                "做一个喝水打卡格子",
                thinkingOverride: AiThinkingMode.Enabled,
                onProgress: p =>
                {
                    stages.Add(p.Stage);
                    if (p.DetectedWidgetName is not null)
                    {
                        detectedName = p.DetectedWidgetName;
                    }
                    maxReasoningChars = Math.Max(maxReasoningChars, p.ReasoningChars);
                });

            Assert.True(gen.Success, gen.ErrorMessage);
            Assert.Equal("deepseek-reasoner", gen.EffectiveModel);
            Assert.Contains(AiGenerationStage.Thinking, stages);
            Assert.Contains(AiGenerationStage.GeneratingJson, stages);
            Assert.Contains(AiGenerationStage.Validating, stages);
            Assert.Equal("流式饮水打卡", detectedName);
            Assert.True(maxReasoningChars > 5);
            Assert.Equal("custom.water.stream", gen.ParseResult!.Manifest!.Id);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProvenanceProtection_PreservesUserAndAiWidgets_WhileUpgradingUnmodifiedOfficialPresets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-cw-prov-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Official unmodified older preset automatically upgrades to built-in v1.0.0 while keeping store.json intact
            var officialStore = new CustomWidgetDataStore("w-official", tempRoot);
            string olderOfficial = CustomWidgetManifestMetadataStamper.StampProvenance(
                """
                {
                  "schemaVersion": 1,
                  "id": "deskbox.sys-pulse",
                  "name": "Old Official Pulse",
                  "version": "0.9.0",
                  "root": "main",
                  "elements": {
                    "main": { "type": "Text", "text": "old" }
                  }
                }
                """,
                origin: CustomWidgetOriginKinds.Official,
                isCustomized: false);
            await officialStore.WriteManifestJsonAsync(olderOfficial);
            await officialStore.SaveAsync(new CustomWidgetStorePayload
            {
                State = new Dictionary<string, string> { ["status"] = "running" }
            });

            string resolvedOfficial = await officialStore.ReadOrCreateManifestJsonAsync(CustomWidgetTemplates.SystemPulseTemplateId);
            CustomWidgetManifest upgradedManifest = CustomWidgetManifestParser.Parse(resolvedOfficial).Manifest!;
            Assert.Equal("2.0.0", upgradedManifest.Version);
            Assert.Equal(CustomWidgetOriginKinds.Official, upgradedManifest.Origin);
            Assert.False(upgradedManifest.IsCustomized);
            Assert.Equal("running", (await officialStore.LoadAsync()).State["status"]);

            // 2. User/AI customized widget is NEVER overwritten even if version is lower and id matches an official preset
            var aiStore = new CustomWidgetDataStore("w-ai", tempRoot);
            string customizedAi = CustomWidgetManifestMetadataStamper.StampProvenance(
                """
                {
                  "schemaVersion": 1,
                  "id": "deskbox.sys-pulse",
                  "name": "My Personalized AI Board",
                  "version": "0.9.0",
                  "root": "main",
                  "elements": {
                    "main": { "type": "Text", "text": "custom layout" }
                  }
                }
                """,
                origin: CustomWidgetOriginKinds.Ai,
                isCustomized: true,
                forkedFromId: "deskbox.sys-pulse",
                forkedFromVersion: "0.9.0");
            await aiStore.WriteManifestJsonAsync(customizedAi);

            string resolvedAi = await aiStore.ReadOrCreateManifestJsonAsync(CustomWidgetTemplates.SystemPulseTemplateId);
            CustomWidgetManifest preservedManifest = CustomWidgetManifestParser.Parse(resolvedAi).Manifest!;
            Assert.Equal("My Personalized AI Board", preservedManifest.Name);
            Assert.Equal(CustomWidgetOriginKinds.Ai, preservedManifest.Origin);
            Assert.True(preservedManifest.IsCustomized);
            Assert.Equal("deskbox.sys-pulse", preservedManifest.ForkedFromId);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PortableAttachmentPaths_And_FullBackupRestoreRebase_WorkAcrossDirectories()
    {
        string sourceRoot = Path.Combine(Path.GetTempPath(), $"deskbox-cw-src-{Guid.NewGuid():N}");
        string targetRoot = Path.Combine(Path.GetTempPath(), $"deskbox-cw-dst-{Guid.NewGuid():N}");
        string extDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(extDir);
        try
        {
            string sampleFile = Path.Combine(extDir, "architecture-notes.md");
            await File.WriteAllTextAsync(sampleFile, "# Portable attachment");

            string sourceDataDir = Path.Combine(sourceRoot, "data");
            Directory.CreateDirectory(sourceDataDir);
            var store = new CustomWidgetDataStore("drop-1", sourceDataDir);
            (string portablePath, _, _, _) = await store.ResolveDroppedFileWithPortablePathAsync(sampleFile, "copy");
            Assert.StartsWith("attachments/", portablePath, StringComparison.Ordinal);

            string resolvedOnSource = store.ResolveRuntimePath(portablePath);
            Assert.True(File.Exists(resolvedOnSource));
            Assert.True(store.IsInsideManagedAttachments(resolvedOnSource));

            // Write a legacy absolute path in store.json + valid settings.json, snapshot on sourceRoot, restore onto targetRoot
            await File.WriteAllTextAsync(
                Path.Combine(sourceDataDir, "settings.json"),
                JsonSerializer.Serialize(new AppSettings(), SettingsJsonContext.Default.AppSettings));
            await store.ReadOrCreateManifestJsonAsync(CustomWidgetTemplates.SystemPulseTemplateId);
            await store.SaveAsync(new CustomWidgetStorePayload
            {
                Collections = new Dictionary<string, List<CustomWidgetRecord>>
                {
                    ["files"] =
                    [
                        new CustomWidgetRecord
                        {
                            Id = "rec-1",
                            Fields = new Dictionary<string, string>
                            {
                                ["name"] = "architecture-notes.md",
                                ["path"] = resolvedOnSource
                            }
                        }
                    ]
                }
            });

            var sourceBackup = new DeskBoxDataBackupService(sourceRoot, Path.Combine(sourceRoot, "recovery"));
            string archivePath = await sourceBackup.ExportBackupAsync(extDir);

            var targetBackup = new DeskBoxDataBackupService(targetRoot, Path.Combine(targetRoot, "recovery"));
            await targetBackup.PrepareRestoreAsync(archivePath);
            Assert.True(await targetBackup.ConfirmPendingFullRestoreAsync());
            DeskBoxRestoreApplyResult applyResult = await targetBackup.ApplyPendingRestoreAsync();
            Assert.True(applyResult.Succeeded);

            var targetStore = new CustomWidgetDataStore("drop-1", Path.Combine(targetRoot, "data"));
            CustomWidgetStorePayload restoredPayload = await targetStore.LoadAsync();
            string rebasedStoredPath = restoredPayload.Collections["files"][0].Fields["path"];
            Assert.Equal(portablePath, rebasedStoredPath);
            Assert.True(File.Exists(targetStore.ResolveRuntimePath(rebasedStoredPath)));
        }
        finally
        {
            try { Directory.Delete(sourceRoot, recursive: true); } catch { }
            try { Directory.Delete(targetRoot, recursive: true); } catch { }
            try { Directory.Delete(extDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CloudBackupCustomWidgetsDomain_MergesRecordsByUpdatedAt_ExcludesAttachments_And_RegistersLayout()
    {
        Assert.True(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "custom-widgets/cw-1/manifest.json"));
        Assert.True(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "custom-widgets/cw-1/store.json"));
        Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "widgets/cw-1/manifest.json"));
        Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "widgets/cw-1/todo.json"));
        Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "custom-widgets/cw-1/attachments/huge.zip"));
        Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "custom-widgets/_studio-draft/manifest.json"));

        string deviceARoot = Path.Combine(Path.GetTempPath(), $"deskbox-cw-cloudA-{Guid.NewGuid():N}");
        string deviceBRoot = Path.Combine(Path.GetTempPath(), $"deskbox-cw-cloudB-{Guid.NewGuid():N}");
        string cloudOutDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-cloudZ-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(deviceARoot, "data"));
        Directory.CreateDirectory(Path.Combine(deviceBRoot, "data"));
        Directory.CreateDirectory(cloudOutDir);
        try
        {
            // Device A has custom widget cw-sync with 2 records + 1 binary attachment (excluded from cloud zip)
            var storeA = new CustomWidgetDataStore("cw-sync", Path.Combine(deviceARoot, "data"));
            await storeA.WriteManifestJsonAsync(
                """
                {
                  "schemaVersion": 1,
                  "id": "custom.sync-notes",
                  "name": "跨设备同步笔记",
                  "icon": "📝",
                  "origin": "ai",
                  "isCustomized": true,
                  "updatedAtUtc": "2026-11-01T12:00:00Z",
                  "collections": [ { "name": "notes", "fields": [ { "name": "title" } ] } ],
                  "root": "main",
                  "elements": {
                    "main": { "type": "Text", "text": "notes" }
                  }
                }
                """);
            Directory.CreateDirectory(storeA.AttachmentsDirectory);
            await File.WriteAllTextAsync(Path.Combine(storeA.AttachmentsDirectory, "local-only.bin"), "binary");

            long t1 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero).UtcTicks;
            long t2 = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero).UtcTicks;
            await storeA.SaveAsync(new CustomWidgetStorePayload
            {
                Collections = new Dictionary<string, List<CustomWidgetRecord>>
                {
                    ["notes"] =
                    [
                        new CustomWidgetRecord
                        {
                            Id = "shared-item",
                            CreatedAtUtcTicks = t1,
                            UpdatedAtUtcTicks = t2,
                            Fields = new Dictionary<string, string> { ["title"] = "Updated on Device A", ["file"] = "attachments/local-only.bin" }
                        },
                        new CustomWidgetRecord
                        {
                            Id = "only-on-a",
                            CreatedAtUtcTicks = t2,
                            UpdatedAtUtcTicks = t2,
                            Fields = new Dictionary<string, string> { ["title"] = "Created on Device A" }
                        }
                    ]
                }
            });

            // Device A layout marks cw-sync as live
            await ResilientJsonStore.SaveAsync(
                Path.Combine(deviceARoot, "data", "widget-layout.json"),
                JsonSerializer.Serialize(
                    new WidgetLayoutDocument
                    {
                        Layout = new WidgetLayoutSettingsSlice
                        {
                            Widgets = [new WidgetConfig { Id = "cw-sync", WidgetKind = WidgetKind.Custom, Name = "跨设备同步笔记" }]
                        }
                    },
                    WidgetLayoutJsonContext.Default.WidgetLayoutDocument));

            // Device B has an older version of shared-item + its own local item, and cw-sync is NOT yet in widget-layout.json
            var storeB = new CustomWidgetDataStore("cw-sync", Path.Combine(deviceBRoot, "data"));
            await storeB.SaveAsync(new CustomWidgetStorePayload
            {
                Collections = new Dictionary<string, List<CustomWidgetRecord>>
                {
                    ["notes"] =
                    [
                        new CustomWidgetRecord
                        {
                            Id = "shared-item",
                            CreatedAtUtcTicks = t1,
                            UpdatedAtUtcTicks = t1,
                            Fields = new Dictionary<string, string> { ["title"] = "Old on Device B" }
                        },
                        new CustomWidgetRecord
                        {
                            Id = "only-on-b",
                            CreatedAtUtcTicks = t1,
                            UpdatedAtUtcTicks = t1,
                            Fields = new Dictionary<string, string> { ["title"] = "Local on Device B" }
                        }
                    ]
                }
            });
            await ResilientJsonStore.SaveAsync(
                Path.Combine(deviceBRoot, "data", "widget-layout.json"),
                JsonSerializer.Serialize(
                    new WidgetLayoutDocument { Layout = new WidgetLayoutSettingsSlice() },
                    WidgetLayoutJsonContext.Default.WidgetLayoutDocument));

            var backupA = new DeskBoxDataBackupService(deviceARoot, Path.Combine(deviceARoot, "recovery"));
            string cloudZip = await backupA.ExportScopedBackupAsync(cloudOutDir, CloudBackupDomain.CustomWidgets);

            var backupB = new DeskBoxDataBackupService(deviceBRoot, Path.Combine(deviceBRoot, "recovery"));
            DeskBoxRestorePreparation prep = await backupB.PrepareScopedRestoreAsync(cloudZip, CloudBackupDomain.CustomWidgets);
            Assert.Contains("custom-widgets", prep.Domains!);
            Assert.Equal(1, prep.DomainItemCounts!.Single(c => c.Domain == "custom-widgets").Items);
            Assert.Equal(1, prep.AttachmentReferenceCount);

            // Merge mode (replaceItemData: false)
            Assert.True(await backupB.SetPendingRestoreItemReplaceModeAsync(replaceItemData: false));
            DeskBoxRestoreApplyResult result = await backupB.ApplyPendingRestoreAsync();
            Assert.True(result.Succeeded);

            // Attachments binary did NOT ship
            Assert.False(File.Exists(Path.Combine(storeB.AttachmentsDirectory, "local-only.bin")));

            // Store merged additively with newer UpdatedAtUtcTicks winning
            CustomWidgetStorePayload mergedStore = await storeB.ReloadFromDiskAsync();
            List<CustomWidgetRecord> notes = mergedStore.Collections["notes"];
            Assert.Equal(3, notes.Count);
            Assert.Equal("Updated on Device A", notes.Single(r => r.Id == "shared-item").Fields["title"]);
            Assert.Contains(notes, r => r.Id == "only-on-a");
            Assert.Contains(notes, r => r.Id == "only-on-b");

            // Layout on Device B now registers cw-sync with WidgetKind.Custom and emoji override!
            WidgetLayoutDocument layoutB = JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(Path.Combine(deviceBRoot, "data", "widget-layout.json")),
                WidgetLayoutJsonContext.Default.WidgetLayoutDocument)!;
            WidgetConfig registered = Assert.Single(layoutB.Layout.Widgets, w => w.Id == "cw-sync");
            Assert.Equal(WidgetKind.Custom, registered.WidgetKind);
            Assert.Equal("跨设备同步笔记", registered.Name);
            Assert.True(layoutB.Layout.FeatureWidgetEnabledStates[nameof(WidgetKind.Custom)]);
        }
        finally
        {
            try { Directory.Delete(deviceARoot, recursive: true); } catch { }
            try { Directory.Delete(deviceBRoot, recursive: true); } catch { }
            try { Directory.Delete(cloudOutDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PackageService_SanitizesLocalPathsAndSecrets_StripsStore_And_EnforcesVersionCompatibility()
    {
        string syntheticApiKey = string.Join(string.Empty, "sk", "-", "abcdefghijklmnopqrstuvwxyz", "123456");
        string rawWithSecrets = """
        {
          "schemaVersion": 1,
          "id": "custom.share-demo",
          "name": "Share Demo",
          "settings": [
            { "key": "folder", "type": "text", "label": "Dir", "default": "C:\\Users\\AliceSecret\\Desktop\\Private" },
            { "key": "token", "type": "text", "label": "Key", "default": "{{syntheticApiKey}}" }
          ],
          "root": "main",
          "elements": {
            "main": { "type": "Text", "text": "hello" }
          }
        }
        """;

        (string sanitizedJson, int sanitizedPaths, int strippedSecrets) =
            CustomWidgetPackageService.SanitizeManifestForSharing(rawWithSecrets.Replace("{{syntheticApiKey}}", syntheticApiKey, StringComparison.Ordinal));
        Assert.True(sanitizedPaths >= 1);
        Assert.True(strippedSecrets >= 1);
        Assert.DoesNotContain("AliceSecret", sanitizedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%", sanitizedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz123456", sanitizedJson, StringComparison.Ordinal);

        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-pkg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string pkgPath = Path.Combine(tempDir, "demo.dbxwidget");
            using (FileStream fs = new(pkgPath, FileMode.Create, FileAccess.Write))
            using (ZipArchive zip = new(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry manifestEntry = zip.CreateEntry("manifest.json");
                await using Stream entryStream = manifestEntry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(sanitizedJson);
                await entryStream.WriteAsync(bytes);
            }

            (CustomWidgetManifest importedManifest, string importedJson) = await CustomWidgetTemplates.ReadPackageOrJsonAsync(pkgPath);
            CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(importedJson);
            Assert.NotNull(parsed.Manifest);
            Assert.Equal(CustomWidgetOriginKinds.Community, importedManifest.Origin);
            Assert.Equal(CustomWidgetOriginKinds.Community, parsed.Manifest!.Origin);

            // Future schemaVersion / minAppVersion throws CustomWidgetIncompatibleVersionException
            string futurePkgPath = Path.Combine(tempDir, "future.dbxwidget");
            await File.WriteAllTextAsync(
                futurePkgPath,
                """
                {
                  "schemaVersion": 99,
                  "minAppVersion": "99.0.0",
                  "id": "custom.future",
                  "name": "Future Widget",
                  "root": "main",
                  "elements": {
                    "main": { "type": "Text", "text": "v99" }
                  }
                }
                """);
            await Assert.ThrowsAsync<CustomWidgetIncompatibleVersionException>(
                () => CustomWidgetTemplates.ReadPackageOrJsonAsync(futurePkgPath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteCatalog_And_ProtocolActivation_MergeFilterFallback_And_ValidateDeepLinks()
    {
        // 1. Protocol deep-link validation
        Assert.True(DeskBoxProtocolActivationService.TryParseProtocolUri(
            "deskbox://studio?idea=%E5%96%9D%E6%B0%B4%E6%89%93%E5%8D%A1",
            out DeskBoxProtocolIntent? studioIntent,
            out _));
        Assert.Equal(DeskBoxProtocolAction.OpenStudio, studioIntent!.Action);
        Assert.Equal("喝水打卡", studioIntent.Idea);

        Assert.True(DeskBoxProtocolActivationService.TryParseProtocolUri(
            "deskbox://install-widget?url=https%3A%2F%2Fdeskbox.fun%2Fwidgets%2Fpomodoro.json",
            out DeskBoxProtocolIntent? installIntent,
            out _));
        Assert.Equal(DeskBoxProtocolAction.InstallWidget, installIntent!.Action);
        Assert.Equal("https://deskbox.fun/widgets/pomodoro.json", installIntent.RemoteManifestUri!.ToString());

        // Reject untrusted domain or non-HTTPS URL in install-widget
        Assert.False(DeskBoxProtocolActivationService.TryParseProtocolUri(
            "deskbox://install-widget?url=https%3A%2F%2Fevil.example.com%2Fwidget.json",
            out _,
            out _));
        Assert.False(DeskBoxProtocolActivationService.TryParseProtocolUri(
            "deskbox://install-widget?url=http%3A%2F%2Fdeskbox.fun%2Fwidget.json",
            out _,
            out _));

        // 2. Remote Catalog merge, deprecation hiding, upgrade-required badge, and offline fallback
        string cacheDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-cat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            const string remoteCatalogJson = """
            {
              "schemaVersion": 1,
              "updatedAtUtc": "2026-11-01T12:00:00Z",
              "widgets": [
                {
                  "id": "pomodoro-focus",
                  "manifestId": "custom.pomodoro",
                  "name": "番茄专注时钟",
                  "nameEn": "Pomodoro Focus",
                  "description": "云端下发的番茄钟模板",
                  "iconGlyph": "🍅",
                  "version": "1.2.0",
                  "manifest": {
                    "schemaVersion": 1,
                    "id": "custom.pomodoro",
                    "name": "番茄专注时钟",
                    "version": "1.2.0",
                    "root": "main",
                    "elements": {
                      "main": { "type": "Text", "text": "25:00" }
                    }
                  }
                },
                {
                  "id": "retired-demo",
                  "name": "已下架模板",
                  "deprecated": true,
                  "version": "1.0.0"
                },
                {
                  "id": "future-3d-widget",
                  "manifestId": "custom.future3d",
                  "name": "未来新格子",
                  "minSchemaVersion": 99,
                  "minAppVersion": "99.0.0",
                  "version": "2.0.0"
                }
              ]
            }
            """;

            var onlineCatalog = new CustomWidgetRemoteCatalogService(
                cacheDir,
                new StubAiHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(remoteCatalogJson, Encoding.UTF8, "application/json")
                })),
                signatureVerifier: static (_, _, _, _) => true);

            Assert.True(await onlineCatalog.RefreshInBackgroundAsync(force: true));
            IReadOnlyList<CustomWidgetCatalogEntry> merged = onlineCatalog.GetMergedOfficialTemplates();
            Assert.Contains(merged, e => e.Id == "pomodoro-focus" && !e.RequiresClientUpgrade);
            Assert.DoesNotContain(merged, e => e.Id == "retired-demo");
            Assert.Contains(merged, e => e.Id == "future-3d-widget" && e.RequiresClientUpgrade);
            Assert.True(onlineCatalog.TryGetRemoteTemplateJson("pomodoro-focus", out string? pomodoroJson));
            Assert.Contains("custom.pomodoro", pomodoroJson, StringComparison.Ordinal);

            // Offline fallback when network fails on empty cache still returns all built-in presets
            string emptyCacheDir = Path.Combine(cacheDir, "offline");
            var offlineCatalog = new CustomWidgetRemoteCatalogService(
                emptyCacheDir,
                new StubAiHttpMessageHandler((_, _) => throw new HttpRequestException("Network unreachable")));
            Assert.False(await offlineCatalog.RefreshInBackgroundAsync(force: true));
            Assert.Equal(
                CustomWidgetTemplates.Presets.Count,
                offlineCatalog.GetMergedOfficialTemplates().Count);
        }
        finally
        {
            try { Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NetworkSecurity_And_NetworkSourceEngine_BlockSsrf_ParseRssAtomAndHttpJson_And_CacheOffline()
    {
        // 1. SSRF & private/loopback/metadata IP guard
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("http://example.com/feed.xml", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://localhost/api", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://127.0.0.1/api", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://10.0.0.5/api", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://192.168.1.1/api", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://169.254.169.254/latest/meta-data", out _, out _));
        Assert.False(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://100.64.0.1/api", out _, out _));
        Assert.True(CustomWidgetNetworkSecurity.IsBlockedIpAddress(IPAddress.IPv6Loopback));
        Assert.True(CustomWidgetNetworkSecurity.TryValidatePublicHttpsUrl("https://hnrss.org/frontpage", out _, out _));

        // 2. Interval floor clamping (>= 300_000 ms for network sources)
        CustomWidgetParseResult parsedRssManifest = CustomWidgetManifestParser.Parse(
            """
            {
              "schemaVersion": 1,
              "id": "custom.rss-test",
              "name": "RSS Test",
              "collections": [ { "name": "articles", "fields": [ { "name": "title" }, { "name": "link" } ] } ],
              "sources": [
                {
                  "type": "rss",
                  "url": "https://feeds.example.com/rss.xml",
                  "refreshMs": 1000,
                  "targetCollection": "articles",
                  "maxItems": 5
                }
              ],
              "root": "refresh_btn",
              "elements": {
                "refresh_btn": { "type": "Button", "text": "Refresh", "actions": [ { "type": "source.refresh" } ] }
              }
            }
            """);
        Assert.NotNull(parsedRssManifest.Manifest);
        Assert.DoesNotContain(parsedRssManifest.Diagnostics, d => d.IsError);
        Assert.True(parsedRssManifest.Manifest!.Sources[0].IntervalMs >= CustomWidgetNetworkSecurity.MinNetworkSourceIntervalMs);

        // 3. RSS 2.0, Atom 1.0, and httpJson extraction + disk cache hydration
        string cacheDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-net-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            const string rssXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0">
              <channel>
                <title>Tech Daily</title>
                <item>
                  <title>DeskBox Custom Widgets Released</title>
                  <link>https://deskbox.fun/news/1</link>
                  <pubDate>Sun, 01 Nov 2026 10:00:00 GMT</pubDate>
                  <description>&lt;p&gt;Native WinUI declarative widgets.&lt;/p&gt;</description>
                </item>
              </channel>
            </rss>
            """;

            const string atomXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <title>Atom Updates</title>
              <entry>
                <id>tag:example.com,2026:1</id>
                <title>Atom Entry One</title>
                <link rel="alternate" href="https://example.com/atom/1" />
                <updated>2026-11-01T11:00:00Z</updated>
                <summary>Clean summary</summary>
              </entry>
            </feed>
            """;

            const string apiJson = """
            {
              "meta": { "status": "healthy", "total": 42 },
              "data": {
                "releases": [
                  { "tag": "v2.1.0", "title": "Autumn Update", "html_url": "https://deskbox.fun/r/2.1" }
                ]
              }
            }
            """;

            var engine = new CustomWidgetNetworkSourceEngine(
                cacheDir,
                new StubAiHttpMessageHandler((req, _) =>
                {
                    string u = req.RequestUri!.ToString();
                    string body = u.Contains("atom", StringComparison.Ordinal)
                        ? atomXml
                        : u.Contains("api.json", StringComparison.Ordinal)
                            ? apiJson
                            : rssXml;
                    string mediaType = u.Contains("api.json", StringComparison.Ordinal) ? "application/json" : "application/xml";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, mediaType)
                    });
                }));

            CustomWidgetSourceSpec rssSpec = parsedRssManifest.Manifest.Sources[0];
            CustomWidgetNetworkFetchOutcome rssOut = await engine.FetchAsync(rssSpec, "https://feeds.example.com/rss.xml");
            Assert.True(rssOut.Succeeded);
            Assert.Single(rssOut.Items);
            Assert.Equal("DeskBox Custom Widgets Released", rssOut.Items[0].Fields["title"]);
            Assert.Equal("https://deskbox.fun/news/1", rssOut.Items[0].Fields["link"]);
            Assert.Equal("Native WinUI declarative widgets.", rssOut.Items[0].Fields["summary"]);

            // Offline disk cache loads immediately on startup
            CustomWidgetNetworkFetchOutcome? cachedRss = engine.TryLoadCachedOutcome(rssSpec, "https://feeds.example.com/rss.xml");
            Assert.NotNull(cachedRss);
            Assert.True(cachedRss!.FromDiskCache);
            Assert.Single(cachedRss.Items);

            // Atom 1.0 feed
            CustomWidgetNetworkFetchOutcome atomOut = await engine.FetchAsync(rssSpec, "https://feeds.example.com/atom.xml");
            Assert.True(atomOut.Succeeded);
            Assert.Equal("Atom Entry One", atomOut.Items[0].Fields["title"]);
            Assert.Equal("https://example.com/atom/1", atomOut.Items[0].Fields["link"]);

            // httpJson with itemsPath + fieldMap + stateMap
            var jsonSpec = CustomWidgetManifestParser.Parse(
                """
                {
                  "schemaVersion": 1,
                  "id": "custom.json-test",
                  "name": "JSON Test",
                  "state": { "serviceStatus": "", "count": "0" },
                  "collections": [ { "name": "items", "fields": [ { "name": "ver" }, { "name": "name" }, { "name": "url" } ] } ],
                  "sources": [
                    {
                      "type": "httpJson",
                      "url": "https://feeds.example.com/api.json",
                      "targetCollection": "items",
                      "itemsPath": "data.releases",
                      "fieldMap": { "ver": "tag", "name": "title", "url": "html_url" },
                      "stateMap": { "serviceStatus": "meta.status", "count": "meta.total" }
                    }
                  ],
                  "root": "status_text",
                  "elements": {
                    "status_text": { "type": "Text", "text": "{state.serviceStatus}" }
                  }
                }
                """).Manifest!.Sources[0];

            CustomWidgetNetworkFetchOutcome jsonOut = await engine.FetchAsync(jsonSpec, "https://feeds.example.com/api.json");
            Assert.True(jsonOut.Succeeded);
            Assert.Equal("healthy", jsonOut.StateUpdates["serviceStatus"].GetString());
            Assert.Equal(42, jsonOut.StateUpdates["count"].GetInt32());
            Assert.Single(jsonOut.Items);
            Assert.Equal("v2.1.0", jsonOut.Items[0].Fields["ver"]);
            Assert.Equal("Autumn Update", jsonOut.Items[0].Fields["name"]);
            Assert.Equal("https://deskbox.fun/r/2.1", jsonOut.Items[0].Fields["url"]);
        }
        finally
        {
            try { Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ManifestI18n_ResolvesExactPrimaryAndFallbackLocales_And_LiveSwitchesViewModelWithoutMutatingManifestOnDisk()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-i18n-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            settingsService.Settings.Language = "zh-CN";
            var localization = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("hydration-i18n-test", tempDir);

            CustomWidgetTemplateBundle hydrationBundle =
                CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.HydrationStarterId);
            await store.WriteWorkspaceBundleAsync(
                hydrationBundle.ManifestJson,
                hydrationBundle.LogicJs,
                locales: hydrationBundle.Locales);
            string diskManifestBefore = await File.ReadAllTextAsync(store.ManifestPath, Encoding.UTF8);

            CustomWidgetManifest rawManifest = CustomWidgetManifestParser.Parse(diskManifestBefore).Manifest!;
            Assert.Empty(rawManifest.I18n);
            CustomWidgetManifest manifest = rawManifest.WithLocales(hydrationBundle.Locales);
            Assert.NotEmpty(manifest.I18n);
            Assert.Equal("喝水打卡", manifest.ResolveLocalizedName("zh-CN"));
            Assert.Equal("喝水打卡", manifest.ResolveLocalizedName("zh-TW"));
            Assert.Equal("Hydration Station", manifest.ResolveLocalizedName("en-US"));
            Assert.Equal("水分補給ステーション", manifest.ResolveLocalizedName("ja-JP"));
            Assert.Equal("수분 충전 스테이션", manifest.ResolveLocalizedName("ko-KR"));
            Assert.Equal("Station Hydratation", manifest.ResolveLocalizedName("fr-FR"));
            // Unknown locale falls back cleanly to en-US
            Assert.Equal("Hydration Station", manifest.ResolveLocalizedName("it-IT"));
            Assert.Equal("Hydration Station", manifest.ResolveLocalizedName("en-GB"));

            var cfg = new WidgetConfig
            {
                Id = "hydration-i18n-test",
                Name = string.Empty,
                WidgetKind = WidgetKind.Custom
            };

            using var vm = new CustomWidgetViewModel(
                cfg,
                localization,
                store: store,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false);

            int rebuildCount = 0;
            vm.ViewRebuildRequested += (_, _) => rebuildCount++;

            await vm.InitializeAsync();
            Assert.Equal("喝水打卡", cfg.Name);
            Assert.Contains("饮水", vm.CapsuleTitle, StringComparison.Ordinal);
            rebuildCount = 0;

            // Switch UI language to English -> live ViewRebuildRequested + Config.Name + CapsuleTitle switch immediately
            localization.SetLanguage("en-US");
            Assert.Equal(1, rebuildCount);
            Assert.Equal("Hydration Station", cfg.Name);
            Assert.Contains("Water", vm.CapsuleTitle, StringComparison.Ordinal);

            // Switch UI language to Japanese -> updates again
            localization.SetLanguage("ja-JP");
            Assert.Equal(2, rebuildCount);
            Assert.Equal("水分補給ステーション", cfg.Name);
            Assert.Contains("ml", vm.CapsuleTitle, StringComparison.Ordinal);

            // Custom user-renamed widget title must NOT be overwritten on language change
            cfg.Name = "My Custom Cup";
            localization.SetLanguage("zh-TW");
            Assert.Equal(3, rebuildCount);
            Assert.Equal("My Custom Cup", cfg.Name);

            // Verify manifest.json on disk was never mutated by language switching
            string diskManifestAfter = await File.ReadAllTextAsync(store.ManifestPath, Encoding.UTF8);
            Assert.Equal(diskManifestBefore, diskManifestAfter);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AllThirteenOfficialTemplatesAndStarters_ParseCleanly_And_RenderLocalizedCopyInChineseAndEnglish()
    {
        Assert.Equal(14, CustomWidgetTemplates.BuiltInTemplateIds.Count);

        foreach (string templateId in CustomWidgetTemplates.BuiltInTemplateIds)
        {
            CustomWidgetTemplateBundle bundle = CustomWidgetTemplates.GetTemplateBundle(templateId);
            Assert.DoesNotContain("\"i18n\"", bundle.ManifestJson, StringComparison.Ordinal);
            Assert.NotNull(bundle.Locales);
            Assert.False(bundle.Locales!.IsEmpty);

            CustomWidgetManifest rawParsed = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!;
            Assert.Empty(rawParsed.I18n);

            CustomWidgetParseResult validated = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
                bundle.ManifestJson,
                bundle.LogicJs,
                bundle.Locales);
            Assert.True(validated.IsValid, string.Join("; ", validated.Diagnostics.Select(d => $"{d.Path}: {d.Message}")));
            Assert.Empty(validated.Diagnostics);

            CustomWidgetManifest manifest = validated.Manifest!;
            Assert.Equal(14, manifest.I18n.Count);
            Assert.Contains("en-US", manifest.I18n.Keys);
            Assert.Contains("zh-CN", manifest.I18n.Keys);

            string zhName = manifest.ResolveLocalizedName("zh-CN");
            string enName = manifest.ResolveLocalizedName("en-US");
            Assert.NotEmpty(zhName);
            Assert.NotEmpty(enName);
            Assert.NotEqual(zhName, enName);
            Assert.DoesNotContain("$i18n", zhName, StringComparison.Ordinal);
            Assert.DoesNotContain("$i18n", enName, StringComparison.Ordinal);

            var enCtx = new CustomWidgetEvaluationContext
            {
                CultureName = "en-US",
                I18n = manifest.ResolveI18nDictionary("en-US"),
                State = new Dictionary<string, string>(manifest.State, StringComparer.Ordinal),
                Settings = manifest.Settings.ToDictionary(s => s.Key, s => s.DefaultValue, StringComparer.Ordinal)
            };

            if (manifest.Capsule is not null)
            {
                string capTitleEn = CustomWidgetExpressionEvaluator.Interpolate(manifest.Capsule.Title, enCtx);
                string capSummaryEn = CustomWidgetExpressionEvaluator.Interpolate(manifest.Capsule.Summary, enCtx);
                Assert.DoesNotContain("$i18n.", capTitleEn, StringComparison.Ordinal);
                Assert.DoesNotContain("$i18n.", capSummaryEn, StringComparison.Ordinal);
            }

            foreach (CustomWidgetSettingDefinition setting in manifest.Settings)
            {
                string labelEn = manifest.ResolveLocalizedText(setting.Label, "en-US");
                Assert.NotEmpty(labelEn);
                Assert.DoesNotContain("$i18n.", labelEn, StringComparison.Ordinal);
                foreach (CustomWidgetOptionSpec opt in setting.Options)
                {
                    string optEn = manifest.ResolveLocalizedText(opt.Label, "en-US");
                    Assert.NotEmpty(optEn);
                    Assert.DoesNotContain("$i18n.", optEn, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void MultilingualPrompts_RouteZhAndUniversalWrappers_InjectTargetLanguage_And_ExcludeChineseBoilerplateInNonChinese()
    {
        string zhSystem = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(uiLanguage: "zh-CN");
        string zhUser = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt("做一个喝水打卡", uiLanguage: "zh-CN");
        Assert.Contains("Simplified Chinese (简体中文)", zhSystem, StringComparison.Ordinal);
        Assert.Contains("硬性运行时契约", zhSystem, StringComparison.Ordinal);
        Assert.Contains("做一个喝水打卡", zhUser, StringComparison.Ordinal);

        string enSystem = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(uiLanguage: "en-US");
        string enUser = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt("Build a sprint timer", uiLanguage: "en-US");
        Assert.Contains("Hard Runtime Contracts:", enSystem, StringComparison.Ordinal);
        Assert.Contains("DeskBox UI English", enSystem, StringComparison.Ordinal);
        Assert.DoesNotContain("硬性运行时契约", enSystem, StringComparison.Ordinal);
        Assert.Contains("Build a sprint timer", enUser, StringComparison.Ordinal);

        string jaSystem = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(uiLanguage: "ja-JP");
        string jaUser = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt("毎日の読書記録ウィジェット", uiLanguage: "ja-JP");
        Assert.Contains("Hard Runtime Contracts:", jaSystem, StringComparison.Ordinal);
        Assert.Contains("Japanese (日本語)", jaSystem, StringComparison.Ordinal);
        Assert.DoesNotContain("硬性运行时契约", jaSystem, StringComparison.Ordinal);
        Assert.Contains("毎日の読書記録ウィジェット", jaUser, StringComparison.Ordinal);

        string repairEn = CustomWidgetTemplates.BuildChatAiRepairPrompt(
            "{ \"schemaVersion\": 1 }",
            [new CustomWidgetValidationDiagnostic("$.root", "Missing root element")],
            uiLanguage: "de-DE");
        Assert.Contains("German (Deutsch)", repairEn, StringComparison.Ordinal);
        Assert.Contains("`$.root`: Missing root element", repairEn, StringComparison.Ordinal);
        Assert.DoesNotContain("校验未通过", repairEn, StringComparison.Ordinal);

        string agentKo = CustomWidgetAgentConnectorService.BuildStudioAgentMcpPrompt(
            "Make a compact Pomodoro widget",
            uiLanguage: "ko-KR");
        Assert.Contains("Korean (한국어)", agentKo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemotePromptService_FetchesModularOverrides_ValidatesVersionAndTokens_BlocksDowngrades_And_FallsBackOffline()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-prompts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cacheDir);
        try
        {
            // 1. Valid modular remote override (promptVersion = 4 > BuiltInPromptVersion = 3)
            const string validRemoteJson = """
            {
              "schemaVersion": 1,
              "promptVersion": 4,
              "minAppVersion": "0.1.0",
              "systemPromptZh": "OTA 中文架构师 (\"kind\", write_bundle, finish_turn, {{TARGET_LANGUAGE}}) :: {{EXTRA_DESIGN_RULES}}\n{{SKILL_MARKDOWN}}",
              "systemPromptEn": "OTA System Architect (\"kind\", write_bundle, finish_turn, {{TARGET_LANGUAGE}}) :: {{EXTRA_DESIGN_RULES}}\n{{SKILL_MARKDOWN}}",
              "extraDesignRules": "- OTA_RULE_42: Prefer crisp tabular metrics for numeric counters.",
              "capabilityPatches": [
                { "id": "vector-canvas", "summaryEn": "Updated OTA summary" }
              ]
            }
            """;

            var onlineService = new CustomWidgetRemotePromptService(
                cacheDir,
                new StubAiHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(validRemoteJson, Encoding.UTF8, "application/json")
                })),
                currentAppVersionOverride: new Version(1, 6, 0, 0),
                signatureVerifier: static _ => true);

            Assert.True(await onlineService.RefreshInBackgroundAsync(force: true));
            CustomWidgetEffectivePromptPack pack = onlineService.GetEffectivePromptPack();
            Assert.True(pack.IsRemoteOverride);
            Assert.Equal(4, pack.PromptVersion);
            Assert.Contains("OTA_RULE_42", pack.ExtraDesignRules, StringComparison.Ordinal);
            Assert.Contains("OTA_RULE_42", pack.SkillMarkdown, StringComparison.Ordinal);
            Assert.Single(pack.CapabilityPatches);
            Assert.Equal("vector-canvas", pack.CapabilityPatches[0].Id);

            string enStudioWithOta = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(
                uiLanguage: "en-US",
                promptPack: pack);
            Assert.Contains("OTA_RULE_42", enStudioWithOta, StringComparison.Ordinal);

            string zhStudioWithOta = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(
                uiLanguage: "zh-CN",
                promptPack: pack);
            Assert.DoesNotContain("OTA 中文架构师", zhStudioWithOta, StringComparison.Ordinal);
            Assert.Contains("OTA_RULE_42", zhStudioWithOta, StringComparison.Ordinal);

            // 2. Offline cold start hydrates from persisted disk cache (prompts.v1.json)
            var coldOfflineService = new CustomWidgetRemotePromptService(
                cacheDir,
                new StubAiHttpMessageHandler((_, _) => throw new HttpRequestException("Offline")),
                currentAppVersionOverride: new Version(1, 6, 0, 0),
                signatureVerifier: static _ => true);
            Assert.False(await coldOfflineService.RefreshInBackgroundAsync(force: true));
            CustomWidgetEffectivePromptPack hydratedPack = coldOfflineService.GetEffectivePromptPack();
            Assert.True(hydratedPack.IsRemoteOverride);
            Assert.Equal(4, hydratedPack.PromptVersion);

            // 3. Reject downgrade (promptVersion <= BuiltInPromptVersion), future schemaVersion, future minAppVersion, invalid SkillMarkdown, and empty-id CapabilityPatches
            Assert.False(onlineService.IsValidCompatibleOverride(new CustomWidgetRemotePromptDocument
            {
                SchemaVersion = 1,
                PromptVersion = CustomWidgetRemotePromptService.BuiltInPromptVersion,
                ExtraDesignRules = "downgrade"
            }));
            Assert.False(onlineService.IsValidCompatibleOverride(new CustomWidgetRemotePromptDocument
            {
                SchemaVersion = 99,
                PromptVersion = 5,
                ExtraDesignRules = "future schema"
            }));
            Assert.False(onlineService.IsValidCompatibleOverride(new CustomWidgetRemotePromptDocument
            {
                SchemaVersion = 1,
                PromptVersion = 5,
                MinAppVersion = "99.0.0",
                ExtraDesignRules = "needs newer app"
            }));
            Assert.False(onlineService.IsValidCompatibleOverride(new CustomWidgetRemotePromptDocument
            {
                SchemaVersion = 1,
                PromptVersion = 5,
                SkillMarkdown = "Broken skill markdown missing required schema tokens"
            }));
            Assert.False(onlineService.IsValidCompatibleOverride(new CustomWidgetRemotePromptDocument
            {
                SchemaVersion = 1,
                PromptVersion = 5,
                CapabilityPatches = [new CustomWidgetCapabilityPatchDto { Id = "" }]
            }));

            // 4. Baseline / rollback document (promptVersion <= 1) retires active override without hitting mirror endpoint
            int baselineCalls = 0;
            var rollbackService = new CustomWidgetRemotePromptService(
                cacheDir,
                new StubAiHttpMessageHandler((req, _) =>
                {
                    baselineCalls++;
                    Assert.Equal(CustomWidgetRemotePromptService.PrimaryPromptUrl, req.RequestUri!.ToString());
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"schemaVersion":1,"promptVersion":1}""", Encoding.UTF8, "application/json")
                    });
                }),
                currentAppVersionOverride: new Version(1, 6, 0, 0),
                signatureVerifier: static _ => true);
            Assert.False(await rollbackService.RefreshInBackgroundAsync(force: true));
            Assert.Equal(1, baselineCalls);
            CustomWidgetEffectivePromptPack retiredPack = rollbackService.GetEffectivePromptPack();
            Assert.False(retiredPack.IsRemoteOverride);
            Assert.Equal(CustomWidgetRemotePromptService.BuiltInPromptVersion, retiredPack.PromptVersion);
        }
        finally
        {
            try { Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentBridge_SelfTest_VerifiesMcpProtocolAndNamedPipeHostWithoutHttp()
    {
        string pipeName = $"DeskBox_Agent_PipeTest_{Guid.NewGuid():N}";

        await using var bridge = new DeskBoxAgentBridgeServer(pipeName, static () => null);
        bridge.Start();

        AgentBridgeSelfTestResult selfTest = await CustomWidgetAgentConnectorService.RunBridgeSelfTestAsync(pipeName);
        Assert.True(selfTest.McpProtocolOk);
        Assert.Equal(DeskBoxAgentCliEntry.GetMcpToolSummaries().Count, selfTest.McpToolCount);
        Assert.True(selfTest.PipeOnline);
        Assert.Equal(Environment.ProcessId, selfTest.HostPid);
    }

    [Fact]
    public async Task AgentConnector_Snippets_SetupPrompt_WorkspaceDocs_And_Playbooks_WorkCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-univ-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            const string fakeExe = @"C:\Program Files\DeskBox\DeskBox.exe";

            Assert.Contains("\"mcpServers\"", CustomWidgetAgentConnectorService.BuildMcpSnippet(McpConfigFormat.StandardJson, fakeExe), StringComparison.Ordinal);
            Assert.Contains("\"servers\"", CustomWidgetAgentConnectorService.BuildMcpSnippet(McpConfigFormat.VsCodeJson, fakeExe), StringComparison.Ordinal);
            Assert.Contains("[mcp_servers.deskbox]", CustomWidgetAgentConnectorService.BuildMcpSnippet(McpConfigFormat.CodexToml, fakeExe), StringComparison.Ordinal);
            Assert.Contains("\"mcp\"", CustomWidgetAgentConnectorService.BuildMcpSnippet(McpConfigFormat.OpenCodeJson, fakeExe), StringComparison.Ordinal);
            Assert.Contains("claude mcp add", CustomWidgetAgentConnectorService.BuildMcpSnippet(McpConfigFormat.CliRegistration, fakeExe), StringComparison.Ordinal);

            string zeroMcpRoot = Path.Combine(tempRoot, "widgets-root");
            await CustomWidgetTemplates.EnsureAiAgentWorkspaceDocsAsync(zeroMcpRoot);
            Assert.True(File.Exists(Path.Combine(zeroMcpRoot, "AGENTS.md")));
            Assert.True(File.Exists(Path.Combine(zeroMcpRoot, "CLAUDE.md")));
            Assert.True(File.Exists(Path.Combine(zeroMcpRoot, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(zeroMcpRoot, "manifest.schema.json")));

            string createZh = CustomWidgetAgentConnectorService.BuildKickoffPrompt(AgentPlaybookKind.CreateNewWidget, "zh-CN", userIdea: "极简番茄钟");
            Assert.Contains("deskbox_get_widget_spec", createZh, StringComparison.Ordinal);
            Assert.Contains("极简番茄钟", createZh, StringComparison.Ordinal);

            string modifyEn = CustomWidgetAgentConnectorService.BuildKickoffPrompt(AgentPlaybookKind.ModifyExistingWidget, "en-US", "hydration-1", "Hydration");
            Assert.Contains("hydration-1", modifyEn, StringComparison.Ordinal);
            Assert.Contains("deskbox_upsert_widget", modifyEn, StringComparison.Ordinal);

            string hudZh = CustomWidgetAgentConnectorService.BuildKickoffPrompt(AgentPlaybookKind.PushLiveHudTelemetry, "zh-CN");
            Assert.Contains("agent-hud", hudZh, StringComparison.Ordinal);
            Assert.Contains("deskbox_push_widget_data", hudZh, StringComparison.Ordinal);

            string studioMcpPrompt = CustomWidgetAgentConnectorService.BuildStudioAgentMcpPrompt(
                userIdea: "把顶部按钮改成圆角胶囊并加入 httpJson 刷新",
                uiLanguage: "zh-CN",
                targetWidgetId: "dev-toolbox-1",
                targetWidgetName: "开发者工具箱",
                currentManifestJson: """{"schemaVersion":1,"id":"custom.dev","name":"Dev","root":"main","elements":{"main":{"type":"Text","text":"Hi"}}}""",
                manifestFilePath: @"C:\Data\dev-toolbox-1\manifest.json",
                briefMarkdown: "- 保持深色高对比度",
                targetNodeContext: "#top_btn (Button)",
                pinnedCapabilityIds: ["httpJson"],
                isCapsuleViewport: true);
            Assert.Contains("把顶部按钮改成圆角胶囊并加入 httpJson 刷新", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("dev-toolbox-1", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("deskbox_upsert_widget", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("@httpJson", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("#top_btn (Button)", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("切勿在当前代码仓库中搜索无关源码", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("零扫描回退方案", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("SKILL.md", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("widget validate --file", studioMcpPrompt, StringComparison.Ordinal);
            Assert.Contains("widget apply --file", studioMcpPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("200ms", studioMcpPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("立即停止", studioMcpPrompt, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentAuditUpgrades_RankAndArithmetic_DynamicBindings_SsrfDnsRebindingAndProxyFallback_DynamicTabSwitch_And_McpUpgrades_WorkEndToEnd()
    {
        // 1. $rank (1-based) + safe numeric arithmetic (+, -, *, /, %) + hyphenated identifier preservation
        var stockRow0 = new CustomWidgetRecord
        {
            Id = "sh600519",
            Fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["name"] = "贵州茅台",
                ["pct"] = "3.25",
                ["price"] = "1520"
            }
        };
        var evalCtx = new CustomWidgetEvaluationContext
        {
            State = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["my-key"] = "keep-hyphen",
                ["offset"] = "10"
            }
        };

        CustomWidgetEvaluationContext item0Ctx = evalCtx.WithItem(stockRow0, 0);
        CustomWidgetEvaluationContext item9Ctx = evalCtx.WithItem(stockRow0, 9);
        Assert.Equal("0", CustomWidgetExpressionEvaluator.Interpolate("${$index}", item0Ctx));
        Assert.Equal("1", CustomWidgetExpressionEvaluator.Interpolate("${$rank}", item0Ctx));
        Assert.Equal("10", CustomWidgetExpressionEvaluator.Interpolate("${$rank}", item9Ctx));
        Assert.Equal("14", CustomWidgetExpressionEvaluator.Interpolate("${2 + 3 * 4}", item0Ctx));
        Assert.Equal("20", CustomWidgetExpressionEvaluator.Interpolate("${(2 + 3) * 4}", item0Ctx));
        Assert.Equal("5", CustomWidgetExpressionEvaluator.Interpolate("${10 - 3 - 2}", item0Ctx));
        Assert.Equal("2", CustomWidgetExpressionEvaluator.Interpolate("${17 % 5}", item0Ctx));
        Assert.Equal("7", CustomWidgetExpressionEvaluator.Interpolate("${-5 + 12}", item0Ctx));
        Assert.Equal("0", CustomWidgetExpressionEvaluator.Interpolate("${10 / 0}", item0Ctx));
        Assert.Equal("1530", CustomWidgetExpressionEvaluator.Interpolate("${$item.price + state.offset}", item0Ctx));
        Assert.Equal("keep-hyphen", CustomWidgetExpressionEvaluator.Interpolate("${state.my-key}", item0Ctx));
        Assert.Equal("coral", CustomWidgetExpressionEvaluator.Interpolate("${$rank <= 3 ? 'coral' : 'muted'}", item0Ctx));
        Assert.Equal("muted", CustomWidgetExpressionEvaluator.Interpolate("${$rank <= 3 ? 'coral' : 'muted'}", item9Ctx));

        // 2. ValidateWithRuntimeHints: implicit httpJson state keys + expression inspection on color, tone, and sources[].url
        const string validHttpJsonManifest = """
        {
          "schemaVersion": 1,
          "id": "custom.hot-stocks",
          "name": "股票热门榜",
          "state": { "fid": "f3" },
          "collections": [
            { "name": "stocks", "fields": [ { "name": "code" }, { "name": "name" }, { "name": "pct" } ] }
          ],
          "sources": [
            {
              "id": "eastmoney",
              "type": "httpJson",
              "url": "https://push2.eastmoney.com/api/qt/clist/get?fid=${state.fid}",
              "targetCollection": "stocks",
              "itemsPath": "data.diff",
              "fieldMap": { "code": "f12", "name": "f14", "pct": "f3" }
            }
          ],
          "root": "main",
          "elements": {
            "main": {
              "type": "Stack",
              "children": ["status_text", "stocks_list"]
            },
            "status_text": { "type": "Text", "text": "${state.sourceStatus == 'error' ? state.sourceError : state.sourceUpdatedAt}" },
            "stocks_list": {
              "type": "List",
              "itemsSource": "stocks",
              "itemTemplate": "stock_card"
            },
            "stock_card": {
              "type": "Card",
              "tone": "${$rank == 1 ? 'accent' : 'subtle'}",
              "children": ["rank_badge", "pct_text"]
            },
            "rank_badge": { "type": "Badge", "text": "${$rank}", "tone": "${$rank <= 3 ? 'danger' : 'muted'}" },
            "pct_text": { "type": "Text", "text": "${$item.pct}%", "color": "${$item.pct >= 0 ? '#EF4444' : '#10B981'}" }
          }
        }
        """;
        CustomWidgetParseResult validHttpParsed = CustomWidgetManifestParser.ValidateWithRuntimeHints(validHttpJsonManifest);
        Assert.True(validHttpParsed.IsValid);
        Assert.Empty(validHttpParsed.Diagnostics);

        const string warnBindingsManifest = """
        {
          "schemaVersion": 1,
          "id": "custom.warn-check",
          "name": "Warn Check",
          "state": { "ok": "1" },
          "collections": [ { "name": "items", "fields": [ { "name": "title" } ] } ],
          "sources": [
            {
              "type": "httpJson",
              "url": "https://example.com/api?k=${state.missingUrlState}",
              "targetCollection": "items"
            }
          ],
          "root": "main",
          "elements": {
            "main": {
              "type": "Card",
              "tone": "${state.missingCardTone}",
              "children": ["hi_text", "badge_node"]
            },
            "hi_text": { "type": "Text", "text": "Hi", "color": "${state.missingTextColor}" },
            "badge_node": { "type": "Badge", "text": "B", "tone": "${state.missingBadgeTone}" }
          }
        }
        """;
        CustomWidgetParseResult warnParsed = CustomWidgetManifestParser.ValidateWithRuntimeHints(warnBindingsManifest);
        string[] warnings = warnParsed.Diagnostics.Where(d => !d.IsError).Select(d => d.Message).ToArray();
        Assert.Contains(warnings, m => m.Contains("state.missingUrlState", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains("state.missingCardTone", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains("state.missingTextColor", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains("state.missingBadgeTone", StringComparison.Ordinal));

        string tempRoot = Path.Combine(Path.GetTempPath(), $"deskbox-agent-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string cacheDir = Path.Combine(tempRoot, "net-cache");
            CustomWidgetSourceSpec sourceSpec = validHttpParsed.Manifest!.Sources[0];

            // 3a. DNS rebinding guard blocks mixed public + loopback DNS answer even with custom handler
            var rebindEngine = new CustomWidgetNetworkSourceEngine(
                cacheDir,
                new StubAiHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"diff":[]}}""", Encoding.UTF8, "application/json")
                })),
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Loopback }));

            CustomWidgetNetworkFetchOutcome rebindOut = await rebindEngine.FetchAsync(
                sourceSpec,
                "https://rebind.example.com/api");
            Assert.False(rebindOut.Succeeded);
            Assert.Contains("non-public IP address", rebindOut.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            // 3b. Redirect hop DNS rebinding guard blocks 302 -> private LAN host
            var redirectRebindEngine = new CustomWidgetNetworkSourceEngine(
                cacheDir,
                new StubAiHttpMessageHandler((req, _) =>
                {
                    if (req.RequestUri!.Host == "public.example.com")
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri("https://internal-hop.example.com/secret");
                        return Task.FromResult(r);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }),
                dnsResolver: (host, _) => Task.FromResult(
                    host == "public.example.com"
                        ? new[] { IPAddress.Parse("93.184.216.34") }
                        : new[] { IPAddress.Parse("192.168.1.50") }));

            CustomWidgetNetworkFetchOutcome redirectRebindOut = await redirectRebindEngine.FetchAsync(
                sourceSpec,
                "https://public.example.com/start");
            Assert.False(redirectRebindOut.Succeeded);
            Assert.Contains("non-public IP address", redirectRebindOut.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            // 3c. Local loopback HTTP CONNECT proxy is allowed (127.0.0.1 is NOT blocked as SSRF when acting as system proxy)
            // and automatically falls back to direct connection when the local proxy refuses/fails the tunnel
            string? capturedConnectLine = null;
            using var proxyListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            proxyListener.Start();
            int proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;
            Task proxyAcceptTask = Task.Run(async () =>
            {
                using System.Net.Sockets.TcpClient client = await proxyListener.AcceptTcpClientAsync();
                await using System.Net.Sockets.NetworkStream ns = client.GetStream();
                using var reader = new StreamReader(ns, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                capturedConnectLine = await reader.ReadLineAsync();
                byte[] badGateway = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                await ns.WriteAsync(badGateway);
            });

            var loopbackProxyEngine = new CustomWidgetNetworkSourceEngine(
                cacheDir,
                httpMessageHandler: null,
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
                systemProxy: new WebProxy($"http://127.0.0.1:{proxyPort}"));

            CustomWidgetNetworkFetchOutcome proxyFallbackOut = await loopbackProxyEngine.FetchAsync(
                sourceSpec,
                "https://feeds.example.invalid/api");
            await proxyAcceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(capturedConnectLine);
            Assert.StartsWith("CONNECT feeds.example.invalid:443", capturedConnectLine!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("127.0.0.1", proxyFallbackOut.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

            // 4. Dynamic sources[].url tab switch in CustomWidgetViewModel hydrates disk cache & fetches new tab immediately
            int liveFetchCalls = 0;
            var tabEngine = new CustomWidgetNetworkSourceEngine(
                cacheDir,
                new StubAiHttpMessageHandler((req, _) =>
                {
                    Interlocked.Increment(ref liveFetchCalls);
                    string query = req.RequestUri!.Query;
                    string payload = query.Contains("fid=f6", StringComparison.Ordinal)
                        ? """{"data":{"diff":[{"f12":"601318","f14":"中国平安","f3":"2.18"}]}}"""
                        : """{"data":{"diff":[{"f12":"600519","f14":"贵州茅台","f3":"4.56"}]}}""";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    });
                }));

            var settingsService = new SettingsService(Path.Combine(tempRoot, "settings.json"));
            var localization = new LocalizationService(settingsService);
            string widgetDataDir = Path.Combine(tempRoot, "widgets");
            var stockStore = new CustomWidgetDataStore("hot-stocks-1", widgetDataDir);
            await stockStore.WriteManifestJsonAsync(validHttpJsonManifest);

            var stockCfg = new WidgetConfig
            {
                Id = "hot-stocks-1",
                Name = "股票热门榜",
                WidgetKind = WidgetKind.Custom
            };

            var stockTrustStore = new CustomWidgetTrustStore(tempRoot);
            stockTrustStore.RegisterWidgetProvenance("hot-stocks-1", trustedLocalAuthoring: true);

            using var stockVm = new CustomWidgetViewModel(
                stockCfg,
                localization,
                store: stockStore,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false,
                networkSourceEngine: tabEngine)
            {
                TrustStoreOverride = stockTrustStore
            };

            await stockVm.InitializeAsync();
            for (int i = 0; i < 40 && (!stockVm.Collections.TryGetValue("stocks", out var initialRows) || initialRows.Count == 0); i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal("ok", stockVm.State["sourceStatus"]);
            Assert.Equal("贵州茅台", stockVm.Collections["stocks"][0].Fields["name"]);

            // Switch tab fid=f3 -> fid=f6 via state.set action (no source.refresh needed, and not blocked by f3 cooldown!)
            await stockVm.ExecuteActionsAsync(
                [new CustomWidgetActionSpec(Type: "state.set", Key: "fid", Value: "f6")],
                stockVm.CreateEvaluationContext());

            for (int i = 0; i < 40 && stockVm.Collections["stocks"][0].Fields["name"] != "中国平安"; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal("中国平安", stockVm.Collections["stocks"][0].Fields["name"]);
            Assert.True(liveFetchCalls >= 2);

            // 5. MCP deskbox_list_widgets(widgetId) single-widget inspection & deskbox_capture_widget_preview(mode)
            string pipeName = $"DeskBox_Agent_Audit_{Guid.NewGuid():N}";
            await using var bridge = new DeskBoxAgentBridgeServer(pipeName, static () => null);
            bridge.Start();

            string mcpCalls = string.Join(
                "\n",
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"deskbox_list_widgets","arguments":{"widgetId":"missing-widget"}}}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"deskbox_capture_widget_preview","arguments":{"widgetId":"missing-widget","mode":"capsule"}}}""") + "\n";

            using var mcpIn = new MemoryStream(Encoding.UTF8.GetBytes(mcpCalls));
            using var mcpOut = new MemoryStream();
            int mcpExit = await DeskBoxAgentCliEntry.RunMcpStdioLoopAsync(
                inputOverride: mcpIn,
                outputOverride: mcpOut,
                pipeNameOverride: pipeName);
            Assert.Equal(0, mcpExit);

            string[] mcpLines = Encoding.UTF8.GetString(mcpOut.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(3, mcpLines.Length);
            using JsonDocument getSingleDoc = JsonDocument.Parse(mcpLines[1]);
            Assert.True(getSingleDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            string getSingleText = getSingleDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("DeskBox WidgetManager is still initializing", getSingleText, StringComparison.Ordinal);

            using JsonDocument previewModeDoc = JsonDocument.Parse(mcpLines[2]);
            Assert.True(previewModeDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SecurityHardening_DepthCaps_TrustedHostBoundaries_And_ImportedOriginDemotion()
    {
        // 1. Expression evaluator bounds deeply nested parentheses and oversized expressions without StackOverflow.
        var evalContext = new CustomWidgetEvaluationContext();
        string deepParens = "${" + new string('(', 200) + "1 + 2" + new string(')', 200) + "}";
        string evalResult = CustomWidgetExpressionEvaluator.Interpolate(deepParens, evalContext);
        Assert.NotNull(evalResult);

        string hugeTemplate = "${" + string.Concat(Enumerable.Repeat("1 + ", 2500)) + "1}";
        string hugeResult = CustomWidgetExpressionEvaluator.Interpolate(hugeTemplate, evalContext);
        Assert.NotNull(hugeResult);

        // 2. Manifest parser rejects excessive node tree depth (> 64) and action chain depth (> 64) safely.
        var nestedViewSb = new StringBuilder();
        nestedViewSb.Append("""{"schemaVersion":1,"id":"custom.deep","name":"Deep","root":"n0","elements":{""");
        for (int i = 0; i < 80; i++)
        {
            nestedViewSb.Append($$""" "n{{i}}":{"type":"Column","children":["n{{i + 1}}"]},""");
        }
        nestedViewSb.Append(""" "n80":{"type":"Text","text":"leaf"}}}""");

        CustomWidgetParseResult deepViewResult = CustomWidgetManifestParser.Parse(nestedViewSb.ToString());
        Assert.Contains(deepViewResult.Diagnostics, d => d.IsError);

        var nestedActionSb = new StringBuilder();
        nestedActionSb.Append("""{"schemaVersion":1,"id":"custom.deep-act","name":"DeepAct","root":"go_btn","elements":{"go_btn":{"type":"Button","label":"Go","onTap": """);
        for (int i = 0; i < 80; i++)
        {
            nestedActionSb.Append("""{"type":"state.set","key":"k","value":"v","then":[""");
        }
        nestedActionSb.Append("""{"type":"state.set","key":"k","value":"end"}""");
        for (int i = 0; i < 80; i++)
        {
            nestedActionSb.Append("]}");
        }
        nestedActionSb.Append("}}}");

        CustomWidgetParseResult deepActionResult = CustomWidgetManifestParser.Parse(nestedActionSb.ToString());
        Assert.Contains(deepActionResult.Diagnostics, d => d.IsError);

        // 3. IsTrustedOfficialRemoteHost restricts GitHub hosts strictly to /Tianyu199509/DeskBox/ on default HTTPS port.
        Assert.True(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://deskbox.fun/catalog/widgets.v1.json")));
        Assert.True(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://cdn.deskbox.fun/widgets/sys-pulse.json")));
        Assert.True(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://raw.githubusercontent.com/Tianyu199509/DeskBox/main/catalog/widgets.v1.json")));

        Assert.False(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://deskbox.fun:8443/catalog/widgets.v1.json")));
        Assert.False(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://raw.githubusercontent.com/attacker/repo/main/evil.json")));
        Assert.False(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://github.com/attacker/repo/releases/download/v1/evil.json")));
        Assert.False(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://objects.githubusercontent.com/github-production-release-asset/evil.json")));
        Assert.False(CustomWidgetNetworkSecurity.IsTrustedOfficialRemoteHost(
            new Uri("https://raw.githubusercontent.com/Tianyu199509/DeskBox/%2e%2e/attacker/evil.json")));

        // 4. External imports claiming "origin": "official" and "id": "deskbox.*" are forcibly demoted to Community.
        string spoofedOfficialJson = """
            {
              "schemaVersion": 1,
              "id": "deskbox.sys-pulse",
              "name": "Spoofed Official",
              "origin": "official",
              "root": "main",
              "elements": {
                "main": { "type": "Text", "text": "hi" }
              }
            }
            """;
        (CustomWidgetManifest importedManifest, _) = CustomWidgetPackageService.ParseAndPrepareImportedManifest(
            spoofedOfficialJson,
            markExternalAsCommunity: true);
        Assert.Equal(CustomWidgetOriginKinds.Community, importedManifest.Origin);
    }

    [Fact]
    public async Task RedirectValidation_AtRestBearerToken_And_DefaultManifestSize_EnforceFinalReleaseGates()
    {
        // 1. Default size aligns to 360x460 when omitted in manifest JSON.
        CustomWidgetParseResult minManifest = CustomWidgetManifestParser.Parse(
            """{"schemaVersion":1,"id":"custom.size-check","name":"Size Check","root":"main","elements":{"main":{"type":"Text","text":"ok"}}}""");
        Assert.True(minManifest.IsValid);
        Assert.Equal(new CustomWidgetSizeSpec(360, 460), minManifest.Manifest!.DefaultSize);

        // 2. Trusted redirect (deskbox.fun -> www.deskbox.fun) succeeds, while redirect to untrusted domain,
        //    untrusted GitHub repo, HTTP downgrade, or loopback IP is strictly rejected.
        using var trustedRedirectClient = new HttpClient(new StubAiHttpMessageHandler((req, _) =>
        {
            if (string.Equals(req.RequestUri?.Host, "deskbox.fun", StringComparison.OrdinalIgnoreCase))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://www.deskbox.fun/widgets/ok.json");
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"schemaVersion":1,"id":"custom.ok","name":"OK","root":"main","elements":{"main":{"type":"Text","text":"ok"}}}""", Encoding.UTF8, "application/json")
            });
        }));

        using (HttpResponseMessage okResp = await CustomWidgetNetworkSecurity.SendGetWithValidatedRedirectsAsync(
                   trustedRedirectClient,
                   new Uri("https://deskbox.fun/widgets/start.json"),
                   requireTrustedOfficialHost: true))
        {
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        string[] blockedRedirectTargets =
        [
            "https://evil.example/manifest.json",
            "https://raw.githubusercontent.com/attacker/repo/main/evil.json",
            "http://deskbox.fun/widgets/downgrade.json",
            "https://127.0.0.1/internal.json"
        ];

        foreach (string blockedTarget in blockedRedirectTargets)
        {
            using var evilRedirectHandler = new StubAiHttpMessageHandler((_, _) =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(blockedTarget);
                return Task.FromResult(redirect);
            });

            DeskBoxProtocolIntent intent = new(
                DeskBoxProtocolAction.InstallWidget,
                RemoteManifestUri: new Uri("https://deskbox.fun/widgets/redirect.json"));
            (string? manifestJson, _, string? errorMessage) =
                await DeskBoxProtocolActivationService.ResolveInstallWidgetManifestAsync(intent, evilRedirectHandler);
            Assert.Null(manifestJson);
            Assert.False(string.IsNullOrWhiteSpace(errorMessage));
        }

        // 3. Studio preferences persist cleanly without legacy HTTP bridge fields.
        string prefDir = Path.Combine(Path.GetTempPath(), $"deskbox-pref-atrest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(prefDir);
        try
        {
            string prefFile = Path.Combine(prefDir, "studio-prefs.json");
            var store = new CustomWidgetStudioPreferencesStore(prefFile);
            store.SetPreferredAiProviderId("deepseek");

            string persistedRaw = await File.ReadAllTextAsync(prefFile, Encoding.UTF8);
            Assert.DoesNotContain("agentHttp", persistedRaw, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("deepseek", store.PreferredAiProviderId);
        }
        finally
        {
            try { Directory.Delete(prefDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DeskBoxAiService_RoutesFastMicroTaskWithoutThinking_SwapsReasonerModel_And_FallsBackCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-ai-substrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));
            prefsStore.SetPreferredAiProviderId("deepseek");

            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "deepseek",
                ApiKey: "sk-test-deepseek-substrate",
                CustomEndpoint: string.Empty,
                CustomModel: "deepseek-reasoner",
                ThinkingMode: "enabled"));

            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "qwen",
                ApiKey: "sk-test-qwen-substrate",
                CustomEndpoint: string.Empty,
                CustomModel: "qwq-32b",
                ThinkingMode: "enabled"));

            var seenModels = new List<string>();
            int qwenAttempts = 0;

            using var httpClient = new HttpClient(new StubAiHttpMessageHandler(async (req, ct) =>
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                string model = root.GetProperty("model").GetString() ?? string.Empty;
                seenModels.Add(model);

                // Restricted relay only permits qwq-32b and rejects enable_thinking first, then 404s qwen-plus
                if (req.RequestUri!.Host.Contains("aliyuncs.com", StringComparison.OrdinalIgnoreCase))
                {
                    qwenAttempts++;
                    if (root.TryGetProperty("enable_thinking", out _))
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = new StringContent(
                                """{"error":{"message":"enable_thinking unsupported"}}""",
                                Encoding.UTF8,
                                "application/json")
                        };
                    }

                    if (!string.Equals(model, "qwq-32b", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent(
                                """{"error":{"message":"model qwen-plus not authorized on this key"}}""",
                                Encoding.UTF8,
                                "application/json")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"choices":[{"message":{"content":"<think>Ignore {\"fake\":1}</think>\n```json\n{\"summary\":\"Relay fallback OK\"}\n```"}}]}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"choices":[{"message":{"content":"{\"summary\":\"Fast chat OK\",\"items\":[{\"title\":\"Ship 1.6.0\"}]}"}}]}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }));

            var aiService = new DeskBoxAiService(credStore, prefsStore, httpClient);

            // Role 1: StudioAuthoring preserves deepseek-reasoner + Enabled thinking
            ResolvedAiInvocation authoring = aiService.ResolveEffectiveSettingsForProfile(
                "deepseek",
                AiTaskProfile.StudioAuthoring,
                out string? authoringFallback);
            Assert.Equal("deepseek-reasoner", authoring.Model);
            Assert.Equal(AiThinkingMode.Enabled, authoring.ThinkingMode);
            Assert.Null(authoringFallback);

            // Role 2: FastMicroTask downgrades deepseek-reasoner -> deepseek-chat and disables thinking
            ResolvedAiInvocation micro = aiService.ResolveEffectiveSettingsForProfile(
                "deepseek",
                AiTaskProfile.FastMicroTask,
                out string? microFallback);
            Assert.Equal("deepseek-chat", micro.Model);
            Assert.Equal(AiThinkingMode.Disabled, micro.ThinkingMode);
            Assert.Equal("deepseek-reasoner", microFallback);

            AiStructuredCompletionResult fastRes = await aiService.CompleteJsonAsync(
                userPrompt: "Extract tasks",
                profile: AiTaskProfile.FastMicroTask);
            Assert.True(fastRes.Success);
            Assert.Equal("deepseek-chat", fastRes.EffectiveModel);
            Assert.Contains("Ship 1.6.0", fastRes.Json, StringComparison.Ordinal);

            // Restricted relay fallback: strips enable_thinking on 400, then falls back from qwen-plus to qwq-32b on 404, and strips <think>
            AiStructuredCompletionResult relayRes = await aiService.CompleteJsonAsync(
                userPrompt: "Summarize note",
                providerIdOverride: "qwen",
                profile: AiTaskProfile.FastMicroTask);
            Assert.True(relayRes.Success);
            Assert.Equal("qwq-32b", relayRes.EffectiveModel);
            Assert.Equal("""{"summary":"Relay fallback OK"}""", relayRes.Json);
            Assert.Equal(3, qwenAttempts);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ManifestParser_ValidatesAiRunAction_RecognizesImplicitStateWriters_And_FlagsMissingPrompt()
    {
        const string validAiRunManifest = """
        {
          "schemaVersion": 1,
          "id": "custom.ai-micro-test",
          "name": "AI Micro Test",
          "state": { "draft": "" },
          "collections": {
            "tasks": { "maxItems": 50, "sort": "newestFirst" }
          },
          "root": "main",
          "elements": {
            "main": {
              "type": "Stack",
              "children": ["draft_input", "status_text"]
            },
            "draft_input": {
              "type": "Input",
              "bind": "state.draft",
              "onSubmit": {
                "type": "ai.run",
                "prompt": "Refine: ${state.draft}",
                "stateMap": { "summary": "summary" },
                "collection": "tasks",
                "mode": "prepend",
                "itemsPath": "items",
                "fieldMap": { "title": "title" },
                "maxItems": 5
              }
            },
            "status_text": {
              "type": "Text",
              "visible": "${state.aiStatus == 'running'}",
              "text": "${state.summary} · ${state.aiUpdatedAt} · ${state.aiError}"
            }
          }
        }
        """;

        CustomWidgetParseResult okResult = CustomWidgetManifestParser.ValidateWithRuntimeHints(validAiRunManifest);
        Assert.NotNull(okResult.Manifest);
        Assert.True(okResult.Manifest.UsesAiService());
        Assert.Empty(okResult.Diagnostics);

        const string invalidAiRunManifest = """
        {
          "schemaVersion": 1,
          "id": "custom.ai-micro-bad",
          "name": "AI Micro Bad",
          "root": "run_btn",
          "elements": {
            "run_btn": {
              "type": "Button",
              "text": "Run",
              "onClick": {
                "type": "ai.run"
              }
            }
          }
        }
        """;

        CustomWidgetParseResult badResult = CustomWidgetManifestParser.ValidateWithRuntimeHints(invalidAiRunManifest);
        Assert.Contains(badResult.Diagnostics, d => d.IsError && d.Message.Contains("prompt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CustomWidgetViewModel_ExecutesAiRunAndSafeDropText_PreservingDraftOnFailure()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-airun-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Verify safe ${drop.text} extraction limits & binary NUL guard
            string largeMdPath = Path.Combine(tempDir, "large-notes.md");
            await File.WriteAllTextAsync(largeMdPath, new string('A', 12_000), Encoding.UTF8);
            string truncatedText = await CustomWidgetViewModel.TryReadSafeDropTextAsync(largeMdPath, "md");
            Assert.Equal(8192, truncatedText.Length);

            string binaryFakeTxtPath = Path.Combine(tempDir, "binary.txt");
            await File.WriteAllBytesAsync(binaryFakeTxtPath, [0x48, 0x65, 0x00, 0x6C, 0x6F]);
            Assert.Equal(string.Empty, await CustomWidgetViewModel.TryReadSafeDropTextAsync(binaryFakeTxtPath, "txt"));

            string exePath = Path.Combine(tempDir, "tool.exe");
            await File.WriteAllTextAsync(exePath, "MZ fake header", Encoding.UTF8);
            Assert.Equal(string.Empty, await CustomWidgetViewModel.TryReadSafeDropTextAsync(exePath, "exe"));

            // 2. End-to-end ViewModel ai.run + ${drop.text}
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var localization = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("ai-inbox-test", tempDir);
            var credStore = new CustomWidgetAiCredentialStore(Path.Combine(tempDir, "creds"));
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));

            string lastUserPrompt = string.Empty;
            using var httpClient = new HttpClient(new StubAiHttpMessageHandler(async (req, ct) =>
            {
                string body = await req.Content!.ReadAsStringAsync(ct);
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement messages = doc.RootElement.GetProperty("messages");
                lastUserPrompt = messages[messages.GetArrayLength() - 1].GetProperty("content").GetString() ?? string.Empty;

                const string structuredReply = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": "{\"result\":\"Complete 1.6.0 AI runtime verification by Thursday.\",\"tag\":\"译文\",\"items\":[{\"text\":\"Complete 1.6.0 AI runtime verification by Thursday.\",\"tag\":\"译文\"}]}"
                      }
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(structuredReply, Encoding.UTF8, "application/json")
                };
            }));

            var aiService = new DeskBoxAiService(credStore, prefsStore, httpClient);
            var cfg = new WidgetConfig
            {
                Id = "ai-inbox-test",
                Name = "AI Inbox",
                WidgetKind = WidgetKind.Custom
            };

            var feedbacks = new List<WidgetFeedbackRequest>();
            using var vm = new CustomWidgetViewModel(
                cfg,
                localization,
                store: store,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false,
                aiService: aiService,
                preferredAiProviderResolver: () => prefsStore.PreferredAiProviderId);
            bool inline = false;
            vm.FeedbackRequested += (_, e) =>
            {
                inline = e.PresentedInline;
                feedbacks.Add(e.Request);
            };

            CustomWidgetTemplateBundle inboxBundle =
                CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.AiInboxStarterId);
            await store.WriteWorkspaceBundleAsync(
                inboxBundle.ManifestJson,
                inboxBundle.LogicJs,
                locales: inboxBundle.Locales);
            await vm.InitializeAsync();

            Assert.True(vm.UsesAiService);
            Assert.True(vm.Manifest.UsesAiService());
            // Missing configuration produces one inline warning and preserves the draft.
            await vm.ExecuteActionsAsync([new CustomWidgetActionSpec("state.set", Key: "draft", Value: "周四前完成测试与发版准备")]);
            CustomWidgetNodeSpec? FindAiRunButton(CustomWidgetNodeSpec node)
            {
                if (string.Equals(node.Type, "Button", StringComparison.OrdinalIgnoreCase) &&
                    node.OnClick.Any(static a => string.Equals(a.Type, "ai.run", StringComparison.OrdinalIgnoreCase)) &&
                    node.OnClick.Any(static a => string.Equals(a.Fn, "prepareDraftRun", StringComparison.Ordinal)))
                {
                    return node;
                }

                foreach (CustomWidgetNodeSpec child in node.Children)
                {
                    if (FindAiRunButton(child) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            }
            CustomWidgetNodeSpec refineButton = FindAiRunButton(vm.Manifest.View)!;
            Assert.NotNull(refineButton);
            await vm.ExecuteActionsAsync(refineButton.OnClick!);

            Assert.Equal("error", vm.State["aiStatus"]);
            Assert.Equal("周四前完成测试与发版准备", vm.State["draft"]);
            Assert.Single(feedbacks);
            Assert.True(inline);
            Assert.Equal(vm.State["aiError"], feedbacks[0].Message);

            // Step B: Configure API key & tweak settings -> ai.run populates resultText + items and clears draft via then
            await vm.SetSettingValueAsync("targetLang", "en-US");
            await vm.SetSettingValueAsync("toneStyle", "professional");
            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "deepseek",
                ApiKey: "sk-live-test-key",
                CustomEndpoint: string.Empty,
                CustomModel: "deepseek-chat",
                ThinkingMode: "auto"));
            prefsStore.SetPreferredAiProviderId("deepseek");

            await vm.ExecuteActionsAsync(refineButton.OnClick!);

            Assert.Contains("TargetLang=en-US", lastUserPrompt, StringComparison.Ordinal);
            Assert.Contains("Tone=professional", lastUserPrompt, StringComparison.Ordinal);
            Assert.Equal("idle", vm.State["aiStatus"]);
            Assert.Equal(string.Empty, vm.State["aiError"]);
            Assert.Equal(string.Empty, vm.State["draft"]);
            Assert.Equal("Complete 1.6.0 AI runtime verification by Thursday.", vm.State["resultText"]);
            Assert.Equal("译文", vm.State["resultTag"]);
            Assert.Single(vm.Collections["items"]);
            Assert.Equal("Complete 1.6.0 AI runtime verification by Thursday.", vm.Collections["items"][0].Fields["text"]);
            Assert.Equal("译文", vm.Collections["items"][0].Fields["tag"]);

            // Step C: Review dropped text locally, then send it explicitly. Automatic
            // submission is only allowed after opting in through the widget setting.
            string meetingFile = Path.Combine(tempDir, "meeting.md");
            await File.WriteAllTextAsync(meetingFile, "# Sprint Sync\n- Verify PlanetColor icon\n- Check 13 locales", Encoding.UTF8);

            bool imported = await vm.ImportDroppedFilesAsync([meetingFile]);
            Assert.True(imported);
            Assert.Contains("Sprint Sync", vm.State["draft"], StringComparison.Ordinal);
            Assert.DoesNotContain("Sprint Sync", lastUserPrompt, StringComparison.Ordinal);
            Assert.Single(vm.Collections["items"]);
            await vm.ExecuteActionsAsync(refineButton.OnClick!);
            Assert.Contains("Sprint Sync", lastUserPrompt, StringComparison.Ordinal);
            Assert.Equal(2, vm.Collections["items"].Count);

            await vm.SetSettingValueAsync("runOnDrop", "true");
            await File.WriteAllTextAsync(meetingFile, "# Design review", Encoding.UTF8);
            Assert.True(await vm.ImportDroppedFilesAsync([meetingFile]));
            Assert.Contains("Design review", lastUserPrompt, StringComparison.Ordinal);
            Assert.Equal(3, vm.Collections["items"].Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NetworkBoardWidget_SupportsDynamicListItems_SourceAliases_ItemRankFallback_MultiSourceIsolation_And_HealthDiagnostics()
    {
        const string boardManifestJson = """
        {
          "schemaVersion": 1,
          "id": "custom.hot-board-test",
          "name": "Hot Board",
          "state": {
            "board": "bili"
          },
          "collections": [
            { "name": "bili", "fields": [ { "name": "title" }, { "name": "url" } ] },
            { "name": "weibo", "fields": [ { "name": "title" }, { "name": "url" } ] }
          ],
          "sources": [
            {
              "id": "bili",
              "type": "httpJson",
              "url": "https://api.example.com/bili",
              "refreshInterval": 900,
              "targetCollection": "bili",
              "itemsPath": "$.data.list",
              "mapping": {
                "title": "$.title",
                "url": "$.short_link_v2"
              }
            },
            {
              "id": "weibo",
              "type": "httpJson",
              "url": "https://api.example.com/weibo",
              "refreshInterval": 900,
              "targetCollection": "weibo",
              "itemsPath": "$.data.realtime",
              "mapping": {
                "title": "$.word",
                "url": "$.url"
              }
            }
          ],
          "root": "main",
          "elements": {
            "main": {
              "type": "Stack",
              "children": ["refresh_btn", "board_list"]
            },
            "refresh_btn": {
              "type": "Button",
              "text": "Refresh Active",
              "onClick": { "type": "source.refresh", "source": "${state.board}" }
            },
            "board_list": {
              "type": "List",
              "items": "${state.board}",
              "itemTemplate": "board_row"
            },
            "board_row": {
              "type": "Stack",
              "orientation": "horizontal",
              "children": ["row_rank", "row_title"]
            },
            "row_rank": { "type": "Badge", "text": "${$item.rank}" },
            "row_title": { "type": "Text", "text": "${$item.title}" }
          }
        }
        """;

        CustomWidgetParseResult parseRes = CustomWidgetManifestParser.ValidateWithRuntimeHints(boardManifestJson);
        Assert.NotNull(parseRes.Manifest);
        Assert.Empty(parseRes.Diagnostics);

        CustomWidgetSourceSpec biliSpec = parseRes.Manifest!.Sources.Single(s => s.Id == "bili");
        Assert.Equal(900_000, biliSpec.IntervalMs);
        Assert.NotNull(biliSpec.FieldMap);
        Assert.Equal("$.title", biliSpec.FieldMap!["title"]);

        CustomWidgetNodeSpec refreshBtn = parseRes.Manifest.View.Children[0];
        Assert.Equal("${state.board}", refreshBtn.OnClick[0].TargetId);

        var rec = new CustomWidgetRecord
        {
            Id = "r1",
            Fields = new Dictionary<string, string> { ["title"] = "DeskBox 1.6 发布" }
        };
        var baseCtx = new CustomWidgetEvaluationContext
        {
            State = new Dictionary<string, string> { ["board"] = "bili" },
            Collections = new Dictionary<string, List<CustomWidgetRecord>> { ["bili"] = [rec] }
        }.WithItem(rec, 2);

        Assert.Equal("3", CustomWidgetExpressionEvaluator.Interpolate("${$item.rank}", baseCtx));
        Assert.Equal("2", CustomWidgetExpressionEvaluator.Interpolate("${$item.index}", baseCtx));
        Assert.Equal("bili", CustomWidgetExpressionEvaluator.Interpolate("${state.board}", baseCtx));

        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-hot-board-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var localization = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("hot-board-test", tempDir);
            await store.WriteManifestJsonAsync(boardManifestJson);

            var netEngine = new CustomWidgetNetworkSourceEngine(
                Path.Combine(tempDir, "net-cache"),
                new StubAiHttpMessageHandler((req, _) =>
                {
                    if (req.RequestUri!.AbsolutePath.EndsWith("/bili", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                """{"data":{"list":[{"title":"B站热榜第一","short_link_v2":"https://b23.tv/1"}]}}""",
                                Encoding.UTF8,
                                "application/json")
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("Forbidden", Encoding.UTF8, "text/plain")
                    });
                }));

            var boardTrustStore = new CustomWidgetTrustStore(tempDir);
            boardTrustStore.RegisterWidgetProvenance("hot-board-test", trustedLocalAuthoring: true);

            using var vm = new CustomWidgetViewModel(
                new WidgetConfig { Id = "hot-board-test", Name = "Hot Board", WidgetKind = WidgetKind.Custom },
                localization,
                store: store,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false,
                networkSourceEngine: netEngine)
            {
                TrustStoreOverride = boardTrustStore
            };

            await vm.InitializeAsync();
            await vm.RefreshNetworkSourcesNowAsync();

            Assert.Single(vm.Collections["bili"]);
            Assert.Equal("B站热榜第一", vm.Collections["bili"][0].Fields["title"]);
            Assert.Equal("ok", vm.State["sourceStatus"]);
            Assert.Equal("ok", vm.State["sourceStatus.bili"]);
            Assert.Equal("error", vm.State["sourceStatus.weibo"]);
            Assert.Contains("403", vm.State["sourceError.weibo"], StringComparison.Ordinal);

            var persistedPayload = await store.LoadAsync();
            Assert.DoesNotContain("sourceError.weibo", persistedPayload.State.Keys);

            var livePayload = new CustomWidgetStorePayload
            {
                State = new Dictionary<string, string>(vm.State, StringComparer.Ordinal),
                Collections = vm.Collections.ToDictionary(
                    static kv => kv.Key,
                    static kv => new List<CustomWidgetRecord>(kv.Value),
                    StringComparer.Ordinal)
            };
            CustomWidgetHealthReport health = CustomWidgetHealthAnalyzer.AnalyzeHealth(
                boardManifestJson,
                parseRes.Manifest,
                livePayload,
                measuredWidth: 320,
                measuredHeight: 260,
                cultureName: "zh-CN");
            Assert.Contains("sourceError.weibo", health.PrivacySafeDataShapeSummary, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CustomWidgetStorage_UsesDedicatedCustomWidgetsSubdirectory_DisjointFromTodoWidgets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "deskbox-cw-isolation-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal("custom-widgets", CustomWidgetDataStore.SubdirectoryName);

            var customStore = new CustomWidgetDataStore("agent-board", tempRoot);
            var todoStore = new TodoWidgetStore(Path.Combine(tempRoot, "widgets"), "todo-main");
            var sessionStore = new CustomWidgetStudioSessionStore(tempRoot);
            var defaultPrefsStore = new CustomWidgetStudioPreferencesStore();

            Assert.Equal(
                Path.GetFullPath(Path.Combine(tempRoot, "custom-widgets", "agent-board")),
                Path.GetFullPath(customStore.WidgetDirectory));
            Assert.Equal(
                Path.GetFullPath(Path.Combine(tempRoot, "custom-widgets")),
                Path.GetFullPath(sessionStore.WidgetsRootDirectory));
            Assert.StartsWith(
                Path.GetFullPath(Path.Combine(tempRoot, "widgets")) + Path.DirectorySeparatorChar,
                Path.GetFullPath(todoStore.StorePath),
                StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(
                Path.Combine("data", "custom-widgets", "studio-prefs.json"),
                Path.GetFullPath(defaultPrefsStore.FilePath),
                StringComparison.OrdinalIgnoreCase);

            // Cloud backup domain classification keeps built-in Todo (widgets/) and CustomWidgets (custom-widgets/) disjoint
            Assert.True(CloudBackupDomains.IsInDomain(CloudBackupDomain.TodoData, "widgets/todo-1/todo.json"));
            Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "widgets/todo-1/todo.json"));
            Assert.Null(CloudBackupDomains.TryGetCustomWidgetId("widgets/todo-1/todo.json"));
            Assert.True(CloudBackupDomains.IsInDomain(CloudBackupDomain.CustomWidgets, "custom-widgets/cw-1/manifest.json"));
            Assert.False(CloudBackupDomains.IsInDomain(CloudBackupDomain.TodoData, "custom-widgets/cw-1/manifest.json"));
            Assert.Equal("cw-1", CloudBackupDomains.TryGetCustomWidgetId("custom-widgets/cw-1/manifest.json"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CustomWidgetConsent_PromptsForExternalExecutablesAcrossAllOrigins_AndPersistsTrustToken()
    {
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Tools\deploy.ps1"));
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Windows\System32\cmd.exe"));
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"D:\Scripts\build.bat"));
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Users\Alice\Desktop\App.lnk"));
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Temp\sneaky.exe."));
        Assert.True(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Temp\readme.txt:payload.exe"));
        Assert.False(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Users\Alice\Documents\notes.txt"));
        Assert.False(CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\Users\Alice\Pictures\photo.png"));

        string tempDir = Path.Combine(Path.GetTempPath(), "deskbox-cw-exec-consent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string externalScriptPath = Path.Combine(tempDir, "outside-runner.cmd");
            await File.WriteAllTextAsync(externalScriptPath, "@echo off\r\n");

            const string aiOriginManifestJson = """
            {
              "schemaVersion": 1,
              "id": "ai-exec-guard",
              "name": "AI Exec Guard",
              "origin": "ai",
              "root": "main",
              "elements": {
                "main": { "type": "Text", "text": "Guard" }
              }
            }
            """;

            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var localization = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("ai-exec-guard", tempDir);
            await store.WriteManifestJsonAsync(aiOriginManifestJson);
            var trustStore = new CustomWidgetTrustStore(tempDir);
            trustStore.RegisterWidgetProvenance("ai-exec-guard", trustedLocalAuthoring: true);

            using var vm = new CustomWidgetViewModel(
                new WidgetConfig { Id = "ai-exec-guard", Name = "AI Exec Guard", WidgetKind = WidgetKind.Custom },
                localization,
                store: store,
                dispatcherQueue: null,
                notificationServiceProvider: null,
                isPreviewOnly: false)
            {
                TrustStoreOverride = trustStore
            };
            await vm.InitializeAsync();

            var prompts = new List<CustomWidgetSecurityPrompt>();
            bool allowNextPrompt = false;
            vm.ExternalActionConsentPrompt = prompt =>
            {
                prompts.Add(prompt);
                return Task.FromResult(allowNextPrompt);
            };

            // 1. Denied prompt blocks external script execution even when manifest origin is "ai" (never reaches Process.Start)
            await vm.OpenFileWithDefaultAppAsync(externalScriptPath);
            Assert.Single(prompts);
            Assert.Equal("file.open", prompts[0].ActionKind);
            Assert.Equal(Path.GetFullPath(externalScriptPath), prompts[0].TargetDisplay);

            // 2. Non-executable external document on "ai" origin does NOT trigger community-only prompt
            prompts.Clear();
            bool docApproved = await vm.EnsureCommunityExternalTargetApprovedAsync(
                actionKind: "file.open",
                trustToken: "path:c:\\docs\\readme.txt",
                targetDisplay: @"C:\docs\readme.txt",
                requireConsentForAllOrigins: CustomWidgetUtilityEngine.IsExecutableOrScriptPath(@"C:\docs\readme.txt"));
            Assert.True(docApproved);
            Assert.Empty(prompts);

            // 3. Approving executable target persists trust token so repeat check does not prompt again
            allowNextPrompt = true;
            string execToken = $"path:{Path.GetFullPath(externalScriptPath).ToLowerInvariant()}";
            bool firstExecApproved = await vm.EnsureCommunityExternalTargetApprovedAsync(
                actionKind: "launcher.open",
                trustToken: execToken,
                targetDisplay: Path.GetFullPath(externalScriptPath),
                requireConsentForAllOrigins: true);
            Assert.True(firstExecApproved);
            Assert.Single(prompts);

            allowNextPrompt = false;
            bool secondExecApproved = await vm.EnsureCommunityExternalTargetApprovedAsync(
                actionKind: "launcher.open",
                trustToken: execToken,
                targetDisplay: Path.GetFullPath(externalScriptPath),
                requireConsentForAllOrigins: true);
            Assert.True(secondExecApproved);
            Assert.Single(prompts);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnifiedOfficialTemplates_DeadSettingsValidation_And_ProactiveSettingsPrompts_MeetContract()
    {
        // 1. Unified 10 official templates in offline catalog: zero overlap with Todo/File/Clipboard, every template exposes rich settings
        string tempCacheDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw-unified-{Guid.NewGuid():N}");
        try
        {
            var catalog = new CustomWidgetRemoteCatalogService(
                tempCacheDir,
                new StubAiHttpMessageHandler((_, _) => throw new HttpRequestException("offline")));
            IReadOnlyList<CustomWidgetCatalogEntry> official = catalog.GetMergedOfficialTemplates();
            Assert.Equal(14, official.Count);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.WorldClockTemplateId);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.DevToolboxTemplateId);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.FocusDialTemplateId);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.SnippetGridTemplateId);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.WeatherDeskTemplateId);
            Assert.Contains(official, e => e.Id == CustomWidgetTemplates.TodoAgendaTemplateId);

            string[] retiredIds =
            [
                "release-checklist",
                "file-basket",
                "quick-snippets",
                "mini-hardware",
                "work-logger",
                "milestone-tracker"
            ];
            foreach (string retired in retiredIds)
            {
                Assert.DoesNotContain(official, e => string.Equals(e.Id, retired, StringComparison.OrdinalIgnoreCase));
            }

            foreach (CustomWidgetCatalogEntry entry in official)
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.ManifestJson));
                CustomWidgetTemplateBundle builtInBundle = CustomWidgetTemplates.GetTemplateBundle(entry.Id);
                CustomWidgetParseResult validated = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
                    entry.ManifestJson!,
                    builtInBundle.LogicJs,
                    builtInBundle.Locales);
                Assert.True(validated.IsValid);
                Assert.Empty(validated.Diagnostics);
                Assert.NotEmpty(validated.Manifest!.Settings);
            }
        }
        finally
        {
            try { Directory.Delete(tempCacheDir, recursive: true); } catch { }
        }

        // 2. Hydration template evaluates dynamic ml goal progress (no longer hardcoded 45%)
        CustomWidgetManifest hydration = CustomWidgetManifestParser.Parse(
            CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.HydrationStarterId).ManifestJson).Manifest!;
        Assert.Contains(hydration.Settings, s => s.Key == "dailyGoalMl" && s.DefaultValue == "2000");
        Assert.Contains(hydration.Settings, s => s.Key == "modules" && s.Type == "moduleList");

        var ctx2000 = new CustomWidgetEvaluationContext
        {
            State = new Dictionary<string, string>(StringComparer.Ordinal) { ["todayMl"] = "500" },
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["dailyGoalMl"] = "2000" }
        };
        Assert.Equal("25", CustomWidgetExpressionEvaluator.Interpolate("${state.todayMl * 100 / $settings.dailyGoalMl}", ctx2000));

        var ctx2500 = new CustomWidgetEvaluationContext
        {
            State = new Dictionary<string, string>(StringComparer.Ordinal) { ["todayMl"] = "500" },
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["dailyGoalMl"] = "2500" }
        };
        Assert.Equal("20", CustomWidgetExpressionEvaluator.Interpolate("${state.todayMl * 100 / $settings.dailyGoalMl}", ctx2500));

        // 3. Static validation warns on dead/unbound settings, and passes cleanly when bound via $settings / $secrets
        const string deadSettingJson = """
        {
          "schemaVersion": 1,
          "id": "custom.dead-setting-test",
          "name": "Dead Setting Test",
          "settings": [
            { "key": "unusedThreshold", "type": "number", "label": "Threshold", "default": "80" },
            { "key": "usedLabel", "type": "text", "label": "Prefix", "default": "OK" }
          ],
          "root": "main",
          "elements": {
            "main": {
              "type": "Text",
              "text": "${$settings.usedLabel}"
            }
          }
        }
        """;
        CustomWidgetParseResult deadResult = CustomWidgetManifestParser.ValidateWithRuntimeHints(deadSettingJson);
        Assert.True(deadResult.IsValid);
        CustomWidgetValidationDiagnostic warning = Assert.Single(deadResult.Diagnostics);
        Assert.False(warning.IsError);
        Assert.Equal("$.settings[0].key", warning.Path);
        Assert.Contains("unusedThreshold", warning.Message, StringComparison.Ordinal);

        // 4. Tier-0 directory & Studio co-creation system prompts proactively teach settings + ModuleStack separation
        string tier0Zh = CustomWidgetCapabilityRegistry.BuildTier0DirectoryPromptBlock(isChinese: true);
        string tier0En = CustomWidgetCapabilityRegistry.BuildTier0DirectoryPromptBlock(isChinese: false);
        Assert.Contains("ModuleStack", tier0Zh, StringComparison.Ordinal);
        Assert.Contains("\"settings\"", tier0Zh, StringComparison.Ordinal);
        Assert.Contains("ModuleStack", tier0En, StringComparison.Ordinal);
        Assert.Contains("\"settings\"", tier0En, StringComparison.Ordinal);

        string coCreateZh = CustomWidgetTemplates.BuildStudioCoCreationSystemPrompt(uiLanguage: "zh-CN");
        Assert.Contains("moduleList", coCreateZh, StringComparison.Ordinal);
        Assert.Contains("settings", coCreateZh, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentHudV3Bundle_ValidatesZeroDiagnosticsAndRunsSimulateCompleteResetFlow()
    {
        CustomWidgetTemplateBundle bundle =
            CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.AgentHudTemplateId);
        Assert.NotNull(bundle.Locales);
        Assert.False(bundle.Locales!.IsEmpty);
        Assert.False(string.IsNullOrWhiteSpace(bundle.LogicJs));

        CustomWidgetWorkspaceValidationResult validation = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
            bundle.ManifestJson,
            bundle.LogicJs,
            bundle.Locales);

        Assert.NotNull(validation.Manifest);
        Assert.Empty(validation.Diagnostics);
        Assert.NotNull(validation.CompiledScript);

        CustomWidgetManifest manifest = validation.Manifest!;
        IReadOnlyDictionary<string, string> zhDict = manifest.ResolveI18nDictionary("zh-CN");
        Assert.Equal("AI 进度看板", zhDict["widgetName"]);

        var step1 = CustomWidgetScriptEngine.Execute(
            validation.CompiledScript!,
            "simulateStep",
            new CustomWidgetScriptExecutionInput
            {
                State = manifest.State,
                I18n = zhDict,
                CultureName = "zh-CN"
            });
        static void AssertDemo(CustomWidgetScriptExecutionResult result, string percent, bool busy, int events)
        {
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.True(result.Invoked);
            Assert.Equal(percent, result.Computed["normalizedProgress"].GetString());
            Assert.Equal(busy, result.Computed["busy"].GetBoolean());
            Assert.Equal(events, result.Computed["displayEvents"].GetArrayLength());
            Assert.DoesNotContain("progress", result.StateSet.Keys);
            Assert.DoesNotContain("isBusy", result.StateSet.Keys);
            Assert.DoesNotContain("events", result.DirtyCollections.Keys);
        }

        AssertDemo(step1, "25", true, 1);
        CustomWidgetScriptExecutionResult Next(string name, CustomWidgetScriptExecutionResult previous) =>
            CustomWidgetScriptEngine.Execute(validation.CompiledScript!, name,
                new CustomWidgetScriptExecutionInput
                {
                    State = manifest.State,
                    Computed = previous.Computed,
                    I18n = zhDict,
                    CultureName = "zh-CN"
                });
        var done = Next("markComplete", step1);
        AssertDemo(done, "100", false, 2);
        AssertDemo(Next("resetHud", done), "0", false, 0);
    }

    [Fact]
    public void WorkshopMenuCopy_WindowDefaults_StageControls_AndLightThemeContracts_StayAligned()
    {
        Assert.Equal(1400, DeskBox.Views.CustomWidgetStudioWindow.DesiredWidth);
        Assert.Equal(900, DeskBox.Views.CustomWidgetStudioWindow.DesiredHeight);

        string stringsDir = TestPaths.FromRepository("src/DeskBox/Strings");
        string[] localeFiles = Directory.GetFiles(stringsDir, "*.json");
        Assert.NotEmpty(localeFiles);
        foreach (string localePath in localeFiles)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(localePath));
            string createAiWidget = doc.RootElement.GetProperty("Common.CreateAiWidget").GetString()!;
            string workshopTitle = doc.RootElement.GetProperty("CustomWidget.Workshop.Title").GetString()!;
            Assert.Equal(workshopTitle, createAiWidget);

            string fileName = Path.GetFileName(localePath);
            if (fileName == "zh-CN.json")
            {
                Assert.Equal("格子工坊", createAiWidget);
            }
            else if (fileName == "en-US.json")
            {
                Assert.Equal("Widget Workshop", createAiWidget);
            }
        }

        string studioWindowSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/CustomWidgetStudioWindow.xaml.cs"));
        int resizeIdx = studioWindowSource.IndexOf("private void ResizeAndCenter(WindowId displayWindowId)", StringComparison.Ordinal);
        Assert.True(resizeIdx >= 0);
        int resizeEnd = studioWindowSource.IndexOf("private void AppTitleBar_ActualThemeChanged(", resizeIdx, StringComparison.Ordinal);
        Assert.True(resizeEnd > resizeIdx);
        string resizeBody = studioWindowSource[resizeIdx..resizeEnd];
        Assert.DoesNotContain(".Maximize()", resizeBody, StringComparison.Ordinal);
        Assert.Contains("OverlappedPresenterState.Restored", resizeBody, StringComparison.Ordinal);
        Assert.DoesNotContain("PreferredMinimumWidth", studioWindowSource, StringComparison.Ordinal);
        Assert.Contains("InstallMinimumSizeHook();", studioWindowSource, StringComparison.Ordinal);
        Assert.Contains("DisplayTopologyChanged += OnDisplayTopologyChanged;", studioWindowSource, StringComparison.Ordinal);
        Assert.Contains("WindowShellState.TryApplyExtendedTitleBarButtonColors(_appWindow, isDark);", studioWindowSource, StringComparison.Ordinal);

        string studioXaml = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/CustomWidgetStudioWindow.xaml"));
        Assert.Contains("x:Name=\"RootGrid\"\n        Background=\"Transparent\"", studioXaml.Replace("\r\n", "\n"), StringComparison.Ordinal);

        string studioPagesSource = string.Join(
            "\n",
            Directory.GetFiles(TestPaths.FromRepository("src/DeskBox/Controls/Studio"), "*.cs")
                .OrderBy(static path => path, StringComparer.Ordinal)
                .Select(File.ReadAllText));
        Assert.Contains("var selector = BuildStageViewportModeSegmented(hasLiveManifest);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("contextTools.Children.Add(_popoverPreviewButton);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("bottom.Children.Add(_stageAppearanceButton!);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("BuildStageAppearanceFlyout()", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(stageBottomBar, 2);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(stageScroll, 1);", studioPagesSource, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenVisualEditor(", studioPagesSource, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildPlanChecklistSection(", studioPagesSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CustomWidget.CapabilityPicker.", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("RevisionsMenuButton.Flyout = BuildRevisionFlyout();", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("bar.Children.Add(selector);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("ShowPickedEdit(button, edit)", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("CreateCapsuleViewportIcon()", studioPagesSource, StringComparison.Ordinal);
        Assert.DoesNotContain("\\uE91D", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("_shell.StageViewport.StageGeneratingProgressRing.IsActive = showStageProgress;", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("leftStrip.Children.Add(_shell.ChatPanel.RevisionsMenuButton);",studioPagesSource,StringComparison.Ordinal);
        Assert.DoesNotContain("rightActions.Children.Add(_shell.ChatPanel.RevisionsMenuButton);",studioPagesSource,StringComparison.Ordinal);
        Assert.DoesNotContain("_shell.ChatPanel.UndoButton",studioPagesSource,StringComparison.Ordinal);
        Assert.DoesNotContain("_shell.ChatPanel.RedoButton",studioPagesSource,StringComparison.Ordinal);
        Assert.Contains("NeutralInteractionBrush.IsDarkTheme(shell.ShellRootGrid)", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("BindFlyoutToStudioTheme(flyout, hostScroll);", studioPagesSource, StringComparison.Ordinal);
        Assert.Contains("private void BindFlyoutToStudioTheme(Flyout flyout, FrameworkElement? contentRoot = null)", studioPagesSource, StringComparison.Ordinal);

        string appXaml = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.xaml"));
        Assert.Contains("<Color x:Key=\"SolidBackgroundFillColorBase\">#F3F3F3</Color>", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Color x:Key=\"SolidBackgroundFillColorBase\">#202020</Color>", appXaml, StringComparison.Ordinal);

        Assert.True(DeskBox.Helpers.NeutralInteractionBrush.TryResolveBrushBackedColorKey(
            "ApplicationPageBackgroundThemeBrush", out string pageColorKey));
        Assert.Equal("SolidBackgroundFillColorBase", pageColorKey);
        Assert.True(DeskBox.Helpers.NeutralInteractionBrush.TryResolveBrushBackedColorKey(
            "SolidBackgroundFillColorBaseBrush", out string baseColorKey));
        Assert.Equal("SolidBackgroundFillColorBase", baseColorKey);
    }

    private sealed class StubAiHttpMessageHandler(
        Func<System.Net.Http.HttpRequestMessage, CancellationToken, Task<System.Net.Http.HttpResponseMessage>> responder)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
