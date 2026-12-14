using System.Globalization;
using System.Text;
using System.Text.Json;
using DeskBox.FileSafety;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// P2：外部 Agent 写入默认暂存、显式提交边界的回归测试。
/// 通过 RootOverride 隔离到临时目录，测试结束删除自己创建的目录。
/// </summary>
public sealed class CustomWidgetAgentStageStoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousRoot;
    private readonly CultureInfo _previousUiCulture;

    public CustomWidgetAgentStageStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "DeskBoxStageTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousRoot = CustomWidgetAgentStageStore.RootOverride;
        CustomWidgetAgentStageStore.RootOverride = _root;
        _previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("zh-CN");
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _previousUiCulture;
        CustomWidgetAgentStageStore.RootOverride = _previousRoot;
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }

    private static string Stage(string? widgetId, string manifest, string? logicJs = null, string? localesJson = null)
        => CustomWidgetAgentStageStore.Stage(new AgentStageRequest(
            widgetId,
            manifest,
            logicJs,
            logicJs is not null,
            localesJson,
            localesJson is not null,
            false));

    private string MetaPath(string stageId) => Path.Combine(_root, stageId, "meta.txt");

    private string ManifestPath(string stageId) => Path.Combine(_root, stageId, "manifest.json");

    private static bool TryConsumeManifestOnly(string? stageId, string manifestJson, out string? widgetId, out string error)
    {
        bool ok = CustomWidgetAgentStageStore.TryConsumeBundle(
            stageId,
            manifestJson,
            hasCallerLogicJs: false,
            callerLogicJs: null,
            hasCallerLocales: false,
            callerLocalesJson: null,
            out AgentStageBundle? bundle,
            out error);
        widgetId = bundle?.WidgetId;
        return ok;
    }

    [Fact]
    public void Stage_ThenConsume_WithSameManifest_SucceedsOnlyOnce()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-1", manifest);

        Assert.Equal(32, stageId.Length);
        Assert.True(File.Exists(ManifestPath(stageId)));

        bool ok = TryConsumeManifestOnly(stageId, manifest, out string? widgetId, out string error);

        Assert.True(ok, error);
        Assert.Equal("widget-1", widgetId);
        // Three-state lease: the stage directory survives until the workspace write completes.
        Assert.True(Directory.Exists(Path.Combine(_root, stageId)));
        CustomWidgetAgentStageStore.CompleteCommit(stageId);
        Assert.False(Directory.Exists(Path.Combine(_root, stageId)));

        bool second = TryConsumeManifestOnly(stageId, manifest, out _, out string secondError);
        Assert.False(second);
        Assert.Contains("不存在或已被提交", secondError);
    }

    [Fact]
    public void Consume_RejectsDifferentManifest_AndKeepsStageUsable()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"A\"}}}";
        const string tampered = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"B\"}}}";
        string stageId = Stage(null, manifest);

        bool ok = TryConsumeManifestOnly(stageId, tampered, out _, out string error);
        Assert.False(ok);
        Assert.Contains("不一致", error);
        Assert.True(File.Exists(MetaPath(stageId)));

        bool retry = TryConsumeManifestOnly(stageId, manifest, out string? widgetId, out _);
        Assert.True(retry);
        Assert.Null(widgetId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("not-a-valid-stage-id")]
    public void Consume_RejectsMissingOrMalformedStageId(string? stageId)
    {
        bool ok = TryConsumeManifestOnly(stageId, "{}", out _, out string error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Stage_PreservesFullBundle_AndListPendingReturnsIt()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        const string logic = "export function onInit(ctx) { ctx.computed.done = true; }";
        const string locales = "{\"zh-CN\":{\"t\":\"标题\"}}";
        string stageId = Stage("widget-3", manifest, logic, locales);

        var pending = CustomWidgetAgentStageStore.ListPending();
        Assert.Single(pending);
        Assert.Equal(stageId, pending[0].StageId);
        Assert.Equal("widget-3", pending[0].WidgetId);

        bool read = CustomWidgetAgentStageStore.TryReadBundle(stageId, out AgentStageBundle? bundle, out string error);
        Assert.True(read, error);
        Assert.NotNull(bundle);
        Assert.Equal(manifest, bundle.ManifestJson);
        Assert.Equal(logic, bundle.LogicJs);
        Assert.Equal(locales, bundle.LocalesJson);
        Assert.True(bundle.HasLogicJs);
        Assert.True(bundle.HasLocales);
        // 读取 bundle 不消费批次，仍可提交
        Assert.True(File.Exists(MetaPath(stageId)));
    }

    [Fact]
    public void TryReadBundle_RejectsMissingStage()
    {
        bool read = CustomWidgetAgentStageStore.TryReadBundle("0123456789abcdef0123456789abcdef",
            out AgentStageBundle? bundle, out string error);
        Assert.False(read);
        Assert.Null(bundle);
        Assert.Contains("不存在或已被提交", error);
    }

    [Fact]
    public void ManifestHash_IsStableAndContentSensitive()
    {
        string first = CustomWidgetAgentStageStore.ComputeManifestHash("{\"a\":1}");
        string again = CustomWidgetAgentStageStore.ComputeManifestHash("{\"a\":1}");
        string different = CustomWidgetAgentStageStore.ComputeManifestHash("{\"a\":2}");

        Assert.Equal(first, again);
        Assert.NotEqual(first, different);
        Assert.Equal(64, first.Length);
    }

    [Fact]
    public void CleanupStale_KeepsFreshStageFiles()
    {
        string stageId = Stage("widget-2", "{}");

        int removed = CustomWidgetAgentStageStore.CleanupStale();

        Assert.Equal(0, removed);
        Assert.True(File.Exists(ManifestPath(stageId)));
    }

    [Fact]
    public void TryDiscard_RemovesPendingStage_WithoutConsumingIt()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-4", manifest);
        Assert.Single(CustomWidgetAgentStageStore.ListPending());

        bool discarded = CustomWidgetAgentStageStore.TryDiscard(stageId, out string error);

        Assert.True(discarded, error);
        Assert.False(Directory.Exists(Path.Combine(_root, stageId)));
        Assert.Empty(CustomWidgetAgentStageStore.ListPending());
        // 忽略不等于已提交：同一 stageId 不能再被拿来落盘。
        Assert.False(TryConsumeManifestOnly(stageId, manifest, out _, out string consumeError));
        Assert.Contains("不存在或已被提交", consumeError);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void TryDiscard_RejectsMissingOrMalformedStageId(string? stageId)
    {
        bool discarded = CustomWidgetAgentStageStore.TryDiscard(stageId, out string error);
        Assert.False(discarded);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryConsume_RecordsCommittedState_ForIdempotentRetry()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-4b", manifest);

        Assert.False(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out _));

        Assert.True(TryConsumeManifestOnly(stageId, manifest, out _, out string error), error);
        // Lease acquired but not yet committed: the tombstone appears only after
        // the workspace write completes.
        Assert.False(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out _));
        CustomWidgetAgentStageStore.CompleteCommit(stageId);

        // 消费后应立即能查到幂等记录：重试提交走的是「已提交」而不是「stageId 不存在」。
        Assert.True(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out string? committedWidgetId));
        Assert.Equal("widget-4b", committedWidgetId);
        Assert.False(TryConsumeManifestOnly(stageId, manifest, out _, out _));
    }

    [Fact]
    public void RecordCommitted_OverwritesWidgetId_AfterRealUpsertResolvesIt()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        // 暂存时 widgetId 为空（新格子由 manifest.id 决定），提交后才知道真实 id。
        string stageId = Stage(null, manifest);
        Assert.True(TryConsumeManifestOnly(stageId, manifest, out string? stagedWidgetId, out _));
        Assert.Null(stagedWidgetId);

        CustomWidgetAgentStageStore.CompleteCommit(stageId);
        CustomWidgetAgentStageStore.RecordCommitted(stageId, "custom.resolved");

        Assert.True(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out string? resolved));
        Assert.Equal("custom.resolved", resolved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void TryGetCommitted_RejectsUnknownOrMalformedStageId(string? stageId)
    {
        Assert.False(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out string? widgetId));
        Assert.Null(widgetId);
    }

    [Fact]
    public void TryDiscard_DoesNotCreateCommittedRecord()
    {
        string stageId = Stage("widget-4c", "{}");
        Assert.True(CustomWidgetAgentStageStore.TryDiscard(stageId, out _));

        // 拒绝不等于已提交：不能因为用户按了「忽略」就让重试提交拿到成功结果。
        Assert.False(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out _));
    }

    [Fact]
    public void Changed_FiresOnStageConsumeAndDiscard()
    {
        int notifications = 0;
        Action handler = () => notifications++;
        CustomWidgetAgentStageStore.Changed += handler;
        try
        {
            string first = Stage("widget-5", "{}");
            Assert.True(TryConsumeManifestOnly(first, "{}", out _, out _));
            // Completing the lease (directory delete + tombstone) notifies once.
            CustomWidgetAgentStageStore.CompleteCommit(first);
            string second = Stage("widget-6", "{}");
            Assert.True(CustomWidgetAgentStageStore.TryDiscard(second, out _));

            Assert.Equal(4, notifications);
        }
        finally
        {
            CustomWidgetAgentStageStore.Changed -= handler;
        }
    }

    [Fact]
    public async Task BridgeStageOps_ListGetDiscard_RoundTripWithoutTouchingDesktop()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-7", manifest);

        await using var bridge = new DeskBoxAgentBridgeServer(
            "DeskBox_Stage_Op_Test_" + Guid.NewGuid().ToString("N"),
            static () => null);

        using (JsonDocument listDoc = JsonDocument.Parse(
            await bridge.DispatchRequestJsonAsync("{\"op\":\"stage_list\"}")))
        {
            Assert.True(listDoc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement result = listDoc.RootElement.GetProperty("result");
            Assert.Equal(1, result.GetProperty("count").GetInt32());
            Assert.Equal(stageId, result.GetProperty("stages")[0].GetProperty("stageId").GetString());
        }

        using (JsonDocument getDoc = JsonDocument.Parse(
            await bridge.DispatchRequestJsonAsync("{\"op\":\"stage_get\",\"stageId\":\"" + stageId + "\"}")))
        {
            Assert.Equal(manifest, getDoc.RootElement.GetProperty("result").GetProperty("manifestJson").GetString());
        }

        using (JsonDocument discardDoc = JsonDocument.Parse(
            await bridge.DispatchRequestJsonAsync("{\"op\":\"stage_discard\",\"stageId\":\"" + stageId + "\"}")))
        {
            Assert.True(discardDoc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement result = discardDoc.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("discarded").GetBoolean());
            Assert.False(result.GetProperty("committed").GetBoolean());
        }

        Assert.Empty(CustomWidgetAgentStageStore.ListPending());
    }

    /// <summary>
    /// 回归：MCP 工具定义里写了 stageId / commit，但适配器曾经把两者丢掉，
    /// 导致外部 Agent 按文档「确认后再提交」时永远无法闭环。
    /// </summary>
    [Theory]
    [InlineData("这个按钮是做什么的？")]
    [InlineData("先给我两个方案")]
    public void WorkshopDiscussionPrompt_KeepsQuestionsAndOptionsReadOnly(string question)
    {
        string prompt = CustomWidgetAgentConnectorService.BuildStudioAgentMcpPrompt(question, "zh-CN",
            targetWidgetId: "sample", currentManifestJson: "private draft", briefMarkdown: "keep tabs");
        Assert.Contains(question, prompt);
        Assert.Contains("只读", prompt);
        Assert.Contains("keep tabs", prompt);
        Assert.DoesNotContain("deskbox_upsert_widget", prompt);
        Assert.DoesNotContain("private draft", prompt);
    }

    private static async Task<(bool Error, string Text)> CallMcpAsync(
        DeskBoxAgentBridgeServer bridge, string name, object arguments)
    {
        string rpc = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
        string? reply = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc, "unused", CancellationToken.None,
            directBridgeSender: async (write, _) =>
            {
                using var buffer = new MemoryStream();
                using (var w = new Utf8JsonWriter(buffer))
                {
                    w.WriteStartObject();
                    write(w);
                    w.WriteEndObject();
                }
                return await bridge.DispatchRequestJsonAsync(Encoding.UTF8.GetString(buffer.ToArray()));
            });
        using var doc = JsonDocument.Parse(reply!);
        var result = doc.RootElement.GetProperty("result");
        return (result.GetProperty("isError").GetBoolean(), result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    [Fact]
    public async Task McpLocks_BlockConflictingRestageAndRecheckAfterApproval()
    {
        const string manifest = """{"schemaVersion":1,"id":"custom.locks","name":"Locks","root":"title","elements":{"title":{"type":"Text","text":"first"}}}""";
        const string script = "export function onInit(ctx) {}";
        string first = Stage(null, manifest, script, null);
        var settings = new SettingsService(Path.Combine(_root, "settings"));
        await settings.LoadAsync();
        var files = new FileService();
        var manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
            new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "notes"))),
            () => Path.Combine(_root, "desktop"), recycleManagedFolderDeletes: false);
        string? stage = first;
        string? pin = "## Pinned constraints\n- @lock #title";
        bool approved = false;
        await using var bridge = new DeskBoxAgentBridgeServer("locked-" + Guid.NewGuid().ToString("N"), () => manager,
            studioContextProvider: _ => Task.FromResult(JsonSerializer.Serialize(new { ok=true, result = new {
                isOpen=true, revision="current", stageRevision="current", pendingPreviewStageId=stage,
                manifestJson=manifest, logicJs=script, briefMarkdown=pin }})),
            commitApprovalProvider: _ =>
            {
                pin = "## Pinned constraints\n- @lock #title";
                approved = true;
                return Task.FromResult(true);
            });
        var edit = new { baseStageId = first, baseRevision="current", upsertElements = new { title = new { type = "Text", text = "second" } } };
        var blocked = await CallMcpAsync(bridge,"deskbox_upsert_widget",edit);
        Assert.True(blocked.Error,blocked.Text);
        Assert.Contains("@lock #title",blocked.Text);
        Assert.True(CustomWidgetAgentStageStore.TryReadBundle(first,out _,out _));
        pin = null;
        var ok = await CallMcpAsync(bridge,"deskbox_upsert_widget",edit);
        Assert.False(ok.Error,ok.Text);
        using var staged = JsonDocument.Parse(ok.Text);
        stage = staged.RootElement.GetProperty("stageId").GetString();
        var commit = await CallMcpAsync(bridge,"deskbox_upsert_widget",new { commit=true,stageId=stage });
        Assert.True(approved,commit.Text);
        Assert.True(commit.Error,commit.Text);
        Assert.Contains("@lock #title",commit.Text);
        Assert.False(CustomWidgetAgentStageStore.HasPendingCommitLease(stage!));
        Assert.True(CustomWidgetAgentStageStore.TryReadBundle(stage,out _,out _));
    }

    [Fact]
    public async Task McpRestage_PreservesPriorEditsAndSidecars_RejectsStaleBase()
    {
        const string manifest = """{"schemaVersion":1,"id":"custom.rounds","name":"Rounds","root":"title","elements":{"title":{"type":"Text","text":"first"}}}""";
        const string script = "export function onInit(ctx) {}";
        const string locales = """{"en-US":{"label":"Hello"}}""";
        string first = Stage(null, manifest, script, locales);
        var settings = new SettingsService(Path.Combine(_root, "settings"));
        await settings.LoadAsync();
        var files = new FileService();
        var manager = new WidgetManager(settings, files, TestOrganizerServices.Create(settings, files),
            new ThemeService(settings), new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "notes"))),
            () => Path.Combine(_root, "desktop"), recycleManagedFolderDeletes: false);
        string context = DeskBoxAgentBridgeServer.BuildHeadlessStudioContextResponseJson();
        await using var bridge = new DeskBoxAgentBridgeServer("restage-" + Guid.NewGuid().ToString("N"), () => manager,
            studioContextProvider: _ => Task.FromResult(context));

        var closed = await CallMcpAsync(bridge, "deskbox_get_studio_context", new { stageId = first, includeManifest = false });
        using var state = JsonDocument.Parse(closed.Text);
        Assert.Equal("workshopClosed", state.RootElement.GetProperty("previewReview").GetProperty("status").GetString());
        Assert.False(state.RootElement.TryGetProperty("manifestJson", out _));

        var edit = new { baseStageId = first, upsertElements = new { title = new { type = "Text", text = "second" } } };
        var second = await CallMcpAsync(bridge, "deskbox_upsert_widget", edit);
        Assert.False(second.Error, second.Text);
        using var staged = JsonDocument.Parse(second.Text);
        string secondId = staged.RootElement.GetProperty("stageId").GetString()!;
        Assert.False(staged.RootElement.GetProperty("committed").GetBoolean());
        Assert.True(CustomWidgetAgentStageStore.TryReadBundle(secondId, out var bundle, out string error), error);
        Assert.Equal(script, bundle!.LogicJs);
        Assert.Equal(locales, bundle.LocalesJson);
        Assert.Contains("second", bundle.ManifestJson);
        var replay = await CallMcpAsync(bridge, "deskbox_upsert_widget", edit);
        Assert.True(replay.Error);
        Assert.Contains(secondId, replay.Text);

        string manual = bundle.ManifestJson.Replace("second", "manual");
        context = JsonSerializer.Serialize(new { ok = true, result = new { isOpen = true, pendingPreviewStageId = secondId,
            stageRevision = "original", revision = "manual-revision", manifestJson = manual, logicJs = script } });
        var conflict = await CallMcpAsync(bridge, "deskbox_upsert_widget", new { baseStageId = secondId, patchRoot = new { name = "Third" } });
        Assert.True(conflict.Error);
        Assert.Contains("manual-revision", conflict.Text);
        var refreshed = await CallMcpAsync(bridge, "deskbox_get_studio_context", new { stageId = secondId });
        using var current = JsonDocument.Parse(refreshed.Text);
        Assert.Equal("previewChanged", current.RootElement.GetProperty("previewReview").GetProperty("status").GetString());
        Assert.Equal(manual, current.RootElement.GetProperty("manifestJson").GetString());

        var third = await CallMcpAsync(bridge, "deskbox_upsert_widget", new { baseStageId = secondId,
            baseRevision = "manual-revision", patchRoot = new { name = "Third" } });
        Assert.False(third.Error, third.Text);
        var pending = Assert.Single(CustomWidgetAgentStageStore.ListPending());
        Assert.True(CustomWidgetAgentStageStore.TryReadBundle(pending.StageId, out var final, out error), error);
        using var saved = JsonDocument.Parse(final!.ManifestJson);
        Assert.Equal("Third", saved.RootElement.GetProperty("name").GetString());
        Assert.Equal("manual", saved.RootElement.GetProperty("elements").GetProperty("title").GetProperty("text").GetString());
        Assert.Empty(settings.Settings.WidgetLayout.Widgets.Where(w => w.WidgetKind == DeskBox.Models.WidgetKind.Custom));
    }

    [Fact]
    public async Task Restage_OnlyOneConcurrentSuccessorCanReplaceTheSameParent()
    {
        string initial = Stage(null, "{}");
        async Task<string?> TryReplaceAsync(string manifest)
        {
            try
            {
                return await Task.Run(() => CustomWidgetAgentStageStore.Stage(
                    new AgentStageRequest(null, manifest, null, false, null, false, false), initial));
            }
            catch (InvalidOperationException) { return null; }
        }
        var results = await Task.WhenAll(TryReplaceAsync("""{"name":"A"}"""), TryReplaceAsync("""{"name":"B"}"""));
        string? winner = Assert.Single(results.Where(s => s is not null));
        Assert.Equal(winner, Assert.Single(CustomWidgetAgentStageStore.ListPending()).StageId);
        Assert.False(CustomWidgetAgentStageStore.TryReadBundle(initial, out _, out string conflict));
        Assert.Contains(winner!, conflict);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("9.0.0")]
    public async Task CompactSpec_ReportsLocalAndHostVersionsSeparately(string? hostVersion)
    {
        const string request = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"deskbox_get_widget_spec","arguments":{}}}""";
        var response = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(request, "unused", CancellationToken.None,
            (_, _) => Task.FromResult(hostVersion is null ? null : JsonSerializer.Serialize(
                new { ok = true, result = new { appVersion = hostVersion, mcpContractVersion = 1 } })));
        using var rpc = JsonDocument.Parse(response!);
        string spec = rpc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains($"local MCP {CustomWidgetAgentConnectorService.GetAppVersionString()}", spec);
        Assert.Contains($"Desktop host: {hostVersion ?? "unavailable"}", spec);
        if (hostVersion is not null) Assert.Contains("Version mismatch", spec);
    }

    [Fact]
    public async Task McpStageContext_ReportsOnlyTheRequestedStagesMeasurement()
    {
        string stage = Stage(null, "{}");
        string other = Stage(null, "{}");
        string context = JsonSerializer.Serialize(new { ok = true, result = new { isOpen = true, pendingPreviewStageId = stage,
            revision = "v", stageRevision = "v", previewReview = new { status = "measured", verticalOverflowPx = 33, width = 280, height = 400 } } });
        await using var bridge = new DeskBoxAgentBridgeServer("receipt-" + Guid.NewGuid().ToString("N"), () => null,
            studioContextProvider: _ => Task.FromResult(context));
        var hit = await CallMcpAsync(bridge, "deskbox_get_studio_context", new { stageId = stage, includeManifest = false });
        using var measured = JsonDocument.Parse(hit.Text);
        Assert.Equal(33, measured.RootElement.GetProperty("previewReview").GetProperty("verticalOverflowPx").GetInt32());
        var miss = await CallMcpAsync(bridge, "deskbox_get_studio_context", new { stageId = other, includeManifest = false });
        using var unmeasured = JsonDocument.Parse(miss.Text);
        var review = unmeasured.RootElement.GetProperty("previewReview");
        Assert.Equal("notInPreview", review.GetProperty("status").GetString());
        Assert.False(review.TryGetProperty("verticalOverflowPx", out _));
    }

    [Fact]
    public async Task McpUpsert_ForwardsStageIdAndCommit_ToBridgePayload()
    {
        const string stageId = "0123456789abcdef0123456789abcdef";
        string capturedJson = string.Empty;

        Func<Action<Utf8JsonWriter>, CancellationToken, Task<string?>> sender = (writePayload, _) =>
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writePayload(writer);
                writer.WriteEndObject();
            }

            capturedJson = Encoding.UTF8.GetString(buffer.ToArray());
            return Task.FromResult<string?>("{\"ok\":true,\"result\":{\"staged\":false,\"committed\":true}}");
        };

        string request = """
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"deskbox_upsert_widget","arguments":{"widgetId":"custom.x","manifestJson":"{\"schemaVersion\":1,\"id\":\"custom.x\",\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"X\"}}}","commit":true,"stageId":"0123456789abcdef0123456789abcdef"}}}
            """;

        string? response = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            request,
            pipeNameOverride: "unused",
            cancellationToken: CancellationToken.None,
            directBridgeSender: sender);

        Assert.NotNull(response);
        using JsonDocument payload = JsonDocument.Parse(capturedJson);
        Assert.Equal("upsert", payload.RootElement.GetProperty("op").GetString());
        Assert.True(payload.RootElement.GetProperty("commit").GetBoolean());
        Assert.Equal(stageId, payload.RootElement.GetProperty("stageId").GetString());
        Assert.False(payload.RootElement.TryGetProperty("reveal", out _));
    }

    /// <summary>
    /// 端到端往返：MCP 适配器产出的 payload 必须能被真实 Bridge 反序列化理解，
    /// 且 manager 不可用时只报错、不消费暂存批次。
    /// 单段测试（payload 正确 / Bridge 能解析）都过，中间字段名对不上照样是断的。
    /// </summary>
    [Fact]
    public async Task McpUpsertPayload_RoundTripsThroughBridge_WithoutConsumingStage()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-9", manifest);
        string capturedPayload = string.Empty;

        Func<Action<Utf8JsonWriter>, CancellationToken, Task<string?>> sender = (writePayload, _) =>
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writePayload(writer);
                writer.WriteEndObject();
            }

            capturedPayload = Encoding.UTF8.GetString(buffer.ToArray());
            return Task.FromResult<string?>(null);
        };

        string escapedManifest = manifest.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string request =
            "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_upsert_widget\"," +
            "\"arguments\":{\"widgetId\":\"widget-9\",\"manifestJson\":\"" + escapedManifest + "\"," +
            "\"commit\":true,\"stageId\":\"" + stageId + "\"}}}";

        await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            request,
            pipeNameOverride: "unused",
            cancellationToken: CancellationToken.None,
            directBridgeSender: sender);

        Assert.False(string.IsNullOrWhiteSpace(capturedPayload));

        await using var bridge = new DeskBoxAgentBridgeServer(
            "DeskBox_Stage_RoundTrip_" + Guid.NewGuid().ToString("N"),
            static () => null);

        using JsonDocument response = JsonDocument.Parse(
            await bridge.DispatchRequestJsonAsync(capturedPayload));

        // manager 未就绪 → 明确报错，而不是假装成功。
        Assert.False(response.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(response.RootElement.GetProperty("error").GetString()));

        // 关键：失败路径不能把批次吃掉，用户确认后还要能重试。
        Assert.True(File.Exists(MetaPath(stageId)));
        Assert.Single(CustomWidgetAgentStageStore.ListPending());
        Assert.False(CustomWidgetAgentStageStore.TryGetCommitted(stageId, out _));
    }

    [Fact]
    public async Task BridgeStageCommit_WhenManagerUnavailable_KeepsStagePending()
    {
        const string manifest = "{\"id\":\"deskbox.test\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-8", manifest);

        await using var bridge = new DeskBoxAgentBridgeServer(
            "DeskBox_Stage_Commit_Test_" + Guid.NewGuid().ToString("N"),
            static () => null);

        string response = await bridge.DispatchRequestJsonAsync(
            "{\"op\":\"stage_commit\",\"stageId\":\"" + stageId + "\"}");
        using JsonDocument doc = JsonDocument.Parse(response);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("WidgetManager", doc.RootElement.GetProperty("error").GetString());

        // 提交失败不能吞掉用户还没确认的内容。
        Assert.Single(CustomWidgetAgentStageStore.ListPending());
        Assert.Equal(stageId, CustomWidgetAgentStageStore.ListPending()[0].StageId);
    }

    [Fact]
    public void TryFindLatestPendingBundle_ResolvesByStageId_WidgetId_AndManifestId()
    {
        const string manifest = "{\"id\":\"custom.hydration_tracker\",\"name\":\"喝水打卡\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"OK\"}}}";
        string stageId = Stage("widget-instance-42", manifest, "export function onInit() {}");

        Assert.True(CustomWidgetAgentStageStore.TryFindLatestPendingBundle(stageId, out AgentStageBundle? byStageId));
        Assert.NotNull(byStageId);
        Assert.Equal(stageId, byStageId.StageId);

        Assert.True(CustomWidgetAgentStageStore.TryFindLatestPendingBundle("widget-instance-42", out AgentStageBundle? byWidgetId));
        Assert.NotNull(byWidgetId);
        Assert.Equal(stageId, byWidgetId.StageId);

        Assert.True(CustomWidgetAgentStageStore.TryFindLatestPendingBundle("custom.hydration_tracker", out AgentStageBundle? byManifestId));
        Assert.NotNull(byManifestId);
        Assert.Equal(stageId, byManifestId.StageId);

        Assert.False(CustomWidgetAgentStageStore.TryFindLatestPendingBundle("non-existent-widget", out _));
    }

    [Fact]
    public async Task StageIdOnlyCommit_ConsumesStagedBundleWithoutManifestEcho_AndToleratesCanonicalJsonFormatting()
    {
        const string compactManifest = "{\"id\":\"custom.stage_only\",\"name\":\"Stage Only\",\"schemaVersion\":1,\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"Hi\"}}}";
        const string prettyReorderedManifest = """
        {
          "schemaVersion": 1,
          "elements": {
            "root": {
              "text": "Hi",
              "type": "Text"
            }
          },
          "root": "root",
          "name": "Stage Only",
          "id": "custom.stage_only"
        }
        """;

        Assert.Equal(
            CustomWidgetAgentStageStore.ComputeCanonicalJsonHash(compactManifest),
            CustomWidgetAgentStageStore.ComputeCanonicalJsonHash(prettyReorderedManifest));

        // 1. Canonical JSON equivalence allows re-indented/re-ordered manifestJson on TryConsumeBundle
        string stageFormatted = Stage("widget-canon", compactManifest);
        Assert.True(
            CustomWidgetAgentStageStore.TryConsumeBundle(
                stageFormatted,
                prettyReorderedManifest,
                hasCallerLogicJs: false,
                callerLogicJs: null,
                hasCallerLocales: false,
                callerLocalesJson: null,
                out AgentStageBundle? canonBundle,
                out string canonError),
            canonError);
        Assert.NotNull(canonBundle);
        Assert.Equal("widget-canon", canonBundle.WidgetId);

        // 2. stageId-only TryConsumeBundle (manifestJson: null) + idempotent TryGetCommitted(stageId, out ..., expectedManifestJson: null)
        string stageNoEcho = Stage("widget-stage-only", compactManifest, "export function onInit() {}");
        Assert.True(
            CustomWidgetAgentStageStore.TryConsumeBundle(
                stageNoEcho,
                manifestJson: null,
                hasCallerLogicJs: false,
                callerLogicJs: null,
                hasCallerLocales: false,
                callerLocalesJson: null,
                out AgentStageBundle? noEchoBundle,
                out string noEchoError),
            noEchoError);
        Assert.NotNull(noEchoBundle);
        Assert.Equal(compactManifest, noEchoBundle.ManifestJson);
        Assert.True(noEchoBundle.HasLogicJs);
        CustomWidgetAgentStageStore.CompleteCommit(stageNoEcho);
        Assert.True(CustomWidgetAgentStageStore.TryGetCommitted(stageNoEcho, out string? committedId, expectedManifestJson: null));
        Assert.Equal("widget-stage-only", committedId);

        // 3. MCP deskbox_upsert_widget accepts commit:true + stageId without manifestJson and preserves stage when WidgetManager is unavailable
        string stageForMcp = Stage("widget-mcp-stage-only", compactManifest);
        string capturedBridgePayload = string.Empty;
        Func<Action<Utf8JsonWriter>, CancellationToken, Task<string?>> sender = (writePayload, _) =>
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writePayload(writer);
                writer.WriteEndObject();
            }

            capturedBridgePayload = Encoding.UTF8.GetString(ms.ToArray());
            return Task.FromResult<string?>("{\"ok\":true,\"result\":{\"staged\":false,\"committed\":true,\"widgetId\":\"widget-mcp-stage-only\"}}");
        };

        string mcpCall =
            "{\"jsonrpc\":\"2.0\",\"id\":21,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_upsert_widget\"," +
            "\"arguments\":{\"commit\":true,\"stageId\":\"" + stageForMcp + "\"}}}";

        string? mcpResp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            mcpCall,
            pipeNameOverride: "unused",
            cancellationToken: CancellationToken.None,
            directBridgeSender: sender);

        Assert.NotNull(mcpResp);
        using (JsonDocument mcpDoc = JsonDocument.Parse(mcpResp!))
        {
            Assert.False(mcpDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }

        using (JsonDocument bridgeReqDoc = JsonDocument.Parse(capturedBridgePayload))
        {
            Assert.Equal("upsert", bridgeReqDoc.RootElement.GetProperty("op").GetString());
            Assert.True(bridgeReqDoc.RootElement.GetProperty("commit").GetBoolean());
            Assert.Equal(stageForMcp, bridgeReqDoc.RootElement.GetProperty("stageId").GetString());
            Assert.False(bridgeReqDoc.RootElement.TryGetProperty("manifestJson", out _));
        }

        await using var bridge = new DeskBoxAgentBridgeServer(
            "DeskBox_StageOnly_Bridge_" + Guid.NewGuid().ToString("N"),
            static () => null);
        using JsonDocument bridgeResp = JsonDocument.Parse(
            await bridge.DispatchRequestJsonAsync(capturedBridgePayload));
        Assert.False(bridgeResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("WidgetManager", bridgeResp.RootElement.GetProperty("error").GetString());
        Assert.Contains(CustomWidgetAgentStageStore.ListPending(), s => s.StageId == stageForMcp);
    }

    [Fact]
    public void Stage_WithRawCallerManifest_AcceptsEitherNormalizedOrRawCallerManifestOnConsume()
    {
        const string rawCallerJson = """{"schemaVersion":1,"id":"deskbox.stage.norm","name":"Norm","root":"root","elements":{"root":{"type":"Text","text":"Hi","textColor":"accent"}}}""";
        var engine = new StudioWorkspaceEngine(rawCallerJson);
        Assert.True(engine.NormalizeDomInPlace());
        string normalizedJson = engine.GetManifestJson(indented: true)!;

        string stageId1 = CustomWidgetAgentStageStore.Stage(new AgentStageRequest(
            "w-norm-1",
            normalizedJson,
            null,
            false,
            null,
            false,
            false,
            RawCallerManifestJson: rawCallerJson));
        Assert.True(TryConsumeManifestOnly(stageId1, rawCallerJson, out string? w1, out string err1), err1);
        Assert.Equal("w-norm-1", w1);

        string stageId2 = CustomWidgetAgentStageStore.Stage(new AgentStageRequest(
            "w-norm-2",
            normalizedJson,
            null,
            false,
            null,
            false,
            false,
            RawCallerManifestJson: rawCallerJson));
        Assert.True(TryConsumeManifestOnly(stageId2, normalizedJson, out string? w2, out string err2), err2);
        Assert.Equal("w-norm-2", w2);
    }
}
