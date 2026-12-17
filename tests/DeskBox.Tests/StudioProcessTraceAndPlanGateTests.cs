using System.Net;
using System.Text;
using System.Text.Json;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioProcessTraceAndPlanGateTests
{
    private sealed class SequenceHttpHandler(Func<HttpRequestMessage, string?, int, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        private int _callCount;
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            int index = Interlocked.Increment(ref _callCount);
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            if (body is not null)
            {
                RequestBodies.Add(body);
            }

            return responder(request, body, index);
        }
    }

    [Fact]
    public void PreferencesAndDescriptionsDoNotTriggerExtraGeneration()
    {
        Assert.True(StudioToolTransport.TryParseFinishTurnArgs(
            """{"kind":"clarify","reply":"请确认","briefUpdates":{"addConfirmed":["A","B"],"addStylePreferences":["warm"]}}""",
            out var turn, out _));
        Assert.Null(turn!.PlanChecklist);
        Assert.Equal(["A","B"], turn.BriefUpdates!.AddConfirmed);
        Assert.Empty(StudioProcessTracePlanner.NormalizeChecklistItems(null));
        var request = new string('长', 150) + "保留数据";
        Assert.Equal(["新建", request], StudioProcessTracePlanner.NormalizeChecklistItems(["- 新建", request]));
        Assert.Empty(StudioProcessTracePlanner.NormalizeChecklistItems(["新建", new string('长', 601)]));
        Assert.Empty(StudioProcessTracePlanner.NormalizeChecklistItems(
            Enumerable.Range(1, StudioWorkPlan.Limit + 1).Select(i => "edit " + i).ToArray()));
    }

    [Fact]
    public void StreamingDiscussionPreview_OnlyShowsTopLevelReplyFromFinish()
    {
        var acc = new StreamingTurnAccumulator();
        acc.AppendToolCallDelta(0, "id", "read_workspace", """{"reply":"internal"}""");
        Assert.Null(acc.GetStreamingReply());
        acc.AppendToolCallDelta(1, "fin", "finish_turn", """{"questions":[{"reply":"nested"}],"reply":"first\nseco""");
        Assert.Equal("first\nseco", acc.GetStreamingReply());
        acc.AppendToolCallDelta(1, null, null, """nd","other":"hidden"}""");
        Assert.Equal("first\nsecond", acc.GetStreamingReply());
    }

    [Fact]
    public void ShouldRequestPlanConfirmation_DistinguishesNewCreationMajorOverhaulMinorTweaksAndOverrides()
    {
        // 1. A local creation can be previewed without a plan card.
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "做一个温和亲切的「小日常微习惯打卡贴」格子，包含 2×3 打卡卡片与 28 天热力格",
            hasExistingManifest: false));

        // 2. Explicit direct-build phrases bypass confirmation gate
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "直接生成一个极简数字时钟小组件，不用问直接做",
            hasExistingManifest: false));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "Build directly: a compact CPU monitor card without asking",
            hasExistingManifest: false));

        // 3. Pure consultation questions do not trigger plan confirmation gate
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "DeskBox 是否支持读取本地剪贴板内容？",
            hasExistingManifest: false));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "How does onSourceData work in DeskBox?",
            hasExistingManifest: false));

        // 4. Existing widget minor tweaks, picked node edits, repairs, and confirmed continuations run straight through
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "把标题字号调大一点，按钮改成柔和绿色",
            hasExistingManifest: true));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "重做这个按钮的样式",
            hasExistingManifest: true,
            targetNodePath: "#btn_checkin"));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "重做布局并修复所有诊断问题",
            hasExistingManifest: true,
            isSystemOrRepairPrompt: true));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "做一个番茄钟",
            hasExistingManifest: false,
            isConfirmedContinuation: true));

        // 5. Choosing an external data source can require a decision.
        Assert.True(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "把这个组件整体改版重做，接入实时天气接口数据源",
            hasExistingManifest: true));
    }

    [Fact]
    public void StreamingThoughtTitle_ClarifyPromptComposition_And_SessionStoreRoundTrip_PreserveAllMetadata()
    {
        // 1. StreamingTurnAccumulator latches thoughtTitle across fragmented SSE tool-call deltas
        var acc = new StreamingTurnAccumulator();
        string fragmentedArgs = """{"thoughtTitle":"规划 2×3 习惯卡片与 28 天热力统计","ids":["layout-and-overlays"]}""";
        for (int i = 0; i < fragmentedArgs.Length; i += 5)
        {
            int len = Math.Min(5, fragmentedArgs.Length - i);
            acc.AppendToolCallDelta(0, i == 0 ? "tc_0" : null, i == 0 ? "inspect_capabilities" : null, fragmentedArgs[i..(i + len)]);
        }
        Assert.Equal("规划 2×3 习惯卡片与 28 天热力统计", acc.LatestThoughtTitle);

        // 2. Chinese UI avoids promoting English raw CoT lines when explicit thoughtTitle is missing
        string fallbackZh = StudioProcessTracePlanner.ResolveThoughtTitle(
            explicitThoughtTitle: null,
            rawThinkingText: "I will use a static Grid of 6 Card elements and a HeatmapGrid below.",
            phase: StudioProcessPhase.Understand,
            isChinese: true);
        Assert.DoesNotContain("static Grid", fallbackZh, StringComparison.OrdinalIgnoreCase);

        // 3. Only actual selections and the note are included as user confirmation.
        var qStyle = new StudioClarifyQuestionSpec(
            "density",
            "布局密度",
            [new StudioClarifyOptionSpec("cozy", "舒展卡片", Recommended: true)]);
        var state = new StudioClarifyCardBuilder.QuestionSelectionState { Spec = qStyle };
        state.SelectedOptionIndices.Add(0);

        (string prompt, string receipt) = StudioClarifyCardBuilder.ComposeConfirmedPlanPrompt(
            [state],
            supplementaryNote: "配色偏暖米色",
            cultureName: "zh-CN",
            loc: null);

        Assert.DoesNotContain("- [x]", prompt, StringComparison.Ordinal);
        Assert.Contains("舒展卡片", prompt, StringComparison.Ordinal);
        Assert.Contains("配色偏暖米色", prompt, StringComparison.Ordinal);
        Assert.Contains("配色偏暖米色", receipt, StringComparison.Ordinal);
        Assert.Contains("舒展卡片", receipt, StringComparison.Ordinal);

        // 4. CustomWidgetStudioSessionStore persists extended ExecutionSteps and PlanChecklist cleanly
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-trace-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new CustomWidgetStudioSessionStore(tempDir);
            var msg = new StudioChatMessage
            {
                Id = "msg-a-1",
                Role = "assistant",
                Kind = "edit",
                Text = "当前预览仍有一项问题。",
                CandidateNote = "已完成打卡贴。",
                HasPreviewReceipt = true,
                PlanChecklist = ["2×3 习惯卡片", "28 天热力图"],
                ExecutionSteps =
                [
                    new(
                        "r1-think",
                        StudioStreamStepState.Completed,
                        "设计 2×3 习惯网格与状态持久化",
                        Phase: StudioProcessPhase.Understand,
                        Kind: StudioProcessStepKind.Thinking,
                        Detail: "原始推理详情内容",
                        DurationMs: 640),
                    new(
                        "r1-edit_manifest",
                        StudioStreamStepState.Completed,
                        "应用布局补丁 (3 处)",
                        Phase: StudioProcessPhase.Assemble,
                        Kind: StudioProcessStepKind.ToolCall,
                        Detail: "upserted: card_1, card_2, heatmap",
                        TargetNodes: ["#card_1", "#heatmap"],
                        DurationMs: 180)
                ]
            };

            store.SaveCreateDraft(new StudioDraftSnapshot
            {
                UpdatedAtUtcTicks = DateTimeOffset.UtcNow.UtcTicks,
                ChatMessages = [msg]
            });

            StudioDraftSnapshot? loaded = store.TryLoadCreateDraft();
            Assert.NotNull(loaded);
            StudioChatMessage roundTripped = Assert.Single(loaded!.ChatMessages);
            Assert.Equal(msg.Text, roundTripped.Text);
            Assert.Equal(msg.CandidateNote, roundTripped.CandidateNote);
            Assert.True(roundTripped.HasPreviewReceipt);
            Assert.Equal(["2×3 习惯卡片", "28 天热力图"], roundTripped.PlanChecklist);
            Assert.Equal(2, roundTripped.ExecutionSteps.Count);
            Assert.Equal(StudioProcessPhase.Understand, roundTripped.ExecutionSteps[0].Phase);
            Assert.Equal(StudioProcessStepKind.Thinking, roundTripped.ExecutionSteps[0].Kind);
            Assert.Equal("原始推理详情内容", roundTripped.ExecutionSteps[0].Detail);
            Assert.Equal(640, roundTripped.ExecutionSteps[0].DurationMs);
            Assert.Equal(["#card_1", "#heatmap"], roundTripped.ExecutionSteps[1].TargetNodes);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunStudioTurnAsync_PlanConfirmationGatePausesInPhase1_And_ContinuationCarriesSeedStepsIntoFourPhases()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-plangate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            credStore.Upsert(new AiProviderCredentialEntry("deepseek", "sk-test-gate", CustomModel: "deepseek-chat", ThinkingMode: "disabled"));
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));

            // Turn 1 (requirePlanConfirmation: true):
            // Round 1 tries write_bundle prematurely -> rejected by Phase-1 confirmation gate ->
            // Round 2 emits finish_turn(kind="clarify", thoughtTitle=..., planChecklist=[...])!
            const string prematureBundleArgs = """{"thoughtTitle":"尝试直接写入","manifestJson":"{\"schemaVersion\":1,\"id\":\"custom.habit\",\"name\":\"Habit\",\"root\":\"main\",\"elements\":{\"main\":{\"type\":\"Stack\",\"children\":[]}}}"}""";
            const string clarifyFinishArgs = """
            {
              "kind": "clarify",
              "thoughtTitle": "梳理 6 项习惯卡片与 28 天热力图方案",
              "reply": "我先整理了制作清单，确认后马上开始制作：",
              "planChecklist": [
                "2×3 六张圆角习惯打卡卡片",
                "底部近 28 天打卡热力图与连续天数",
                "支持在设置中自定义六个习惯名称"
              ],
              "questions": []
            }
            """;

            // Turn 2 (continuation after user clicks "按此方案制作", seedSteps from Phase 1):
            // Writes full bundle with manifest + logic.js + finish_turn(kind="edit")
            const string validManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.habit-sticker",
              "name": "小日常微习惯打卡贴",
              "state": { "streak": 1 },
              "script": { "entry": "logic.js" },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["title", "btn"] },
                "title": { "type": "Text", "text": "${$computed.headline}" },
                "btn": { "type": "Button", "text": "打卡", "onClick": { "type": "script.run", "fn": "toggleToday" } }
              }
            }
            """;
            const string validLogicJs = """
            export function onInit(ctx) {
              ctx.computed.headline = "连续打卡 " + (ctx.state.streak || 1) + " 天";
            }
            export function toggleToday(ctx) {
              ctx.state.streak = (ctx.state.streak || 0) + 1;
              ctx.computed.headline = "连续打卡 " + ctx.state.streak + " 天";
            }
            """;
            string writeBundleTurn2 = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["thoughtTitle"] = "搭建习惯打卡主视图并编写连续天数脚本",
                ["manifestJson"] = validManifest,
                ["logicJs"] = validLogicJs
            });
            const string editFinishTurn2 = """
            {
              "kind": "edit",
              "thoughtTitle": "完成结构与脚本校验并汇总说明",
              "reply": "「小日常微习惯打卡贴」已做好啦！",
              "changeSummary": "创建小日常微习惯打卡贴",
              "planChecklist": [
                "2×3 六张圆角习惯打卡卡片",
                "底部近 28 天打卡热力图与连续天数",
                "支持在设置中自定义六个习惯名称"
              ]
            }
            """;

            var handler = new SequenceHttpHandler((_, _, callIdx) =>
            {
                string sse = callIdx switch
                {
                    1 => BuildToolCallsSse([("c1", "write_bundle", prematureBundleArgs)], reasoning: "先看看能不能直接写。"),
                    2 => BuildToolCallsSse([("c2", "finish_turn", clarifyFinishArgs)], reasoning: "按门禁要求输出确认清单。"),
                    _ => BuildToolCallsSse(
                        [("c3", "write_bundle", writeBundleTurn2), ("c4", "finish_turn", editFinishTurn2)],
                        reasoning: "根据已确认方案一次性生成布局与脚本。")
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            });

            var ai = new DeskBoxAiService(credStore, prefsStore, new HttpClient(handler));
            var gen = new CustomWidgetAiGeneratorService(ai, diagnosticArchive: new CustomWidgetDiagnosticArchive(tempDir));

            // Execute Stage 1: Understand & Confirm
            StudioTurnResult clarifyRes = await gen.RunStudioTurnAsync(
                "deepseek",
                "做一个小日常微习惯打卡贴",
                uiLanguage: "zh-CN",
                requirePlanConfirmation: true);

            Assert.True(clarifyRes.Success, clarifyRes.ErrorMessage);
            Assert.Equal("clarify", clarifyRes.Kind);
            Assert.NotNull(clarifyRes.PlanChecklist);
            Assert.Equal(3, clarifyRes.PlanChecklist!.Count);
            Assert.NotNull(clarifyRes.ExecutionSteps);
            Assert.Contains(clarifyRes.ExecutionSteps!, s =>
                s.Kind == StudioProcessStepKind.Thinking &&
                s.Label.Contains("梳理 6 项习惯卡片", StringComparison.Ordinal));

            // Execute Stage 2: Confirmed Continuation with Phase 1 seedSteps
            var seedSteps = new List<StudioStreamStepItem>(clarifyRes.ExecutionSteps!)
            {
                new(
                    "plan-confirmed",
                    StudioStreamStepState.Completed,
                    "已确认 · 3 项制作清单",
                    Phase: StudioProcessPhase.Understand,
                    Kind: StudioProcessStepKind.PlanConfirmation)
            };

            StudioTurnResult buildRes = await gen.RunStudioTurnAsync(
                "deepseek",
                "请按以下已确认方案直接开始生成组件：\n- [x] 2×3 六张圆角习惯打卡卡片",
                uiLanguage: "zh-CN",
                requirePlanConfirmation: false,
                seedSteps: seedSteps);

            Assert.True(buildRes.Success, buildRes.ErrorMessage);
            Assert.Equal("edit", buildRes.Kind);
            Assert.NotNull(buildRes.ParseResult?.Manifest);
            Assert.Equal(3, buildRes.PlanChecklist?.Count);
            Assert.NotNull(buildRes.ExecutionSteps);

            // All 4 phases (Understand, Assemble, Script, Validate) have concrete steps!
            var phasesRepresented = buildRes.ExecutionSteps!
                .Select(static step => step.Phase)
                .ToHashSet();
            Assert.Contains(StudioProcessPhase.Understand, phasesRepresented);
            Assert.Contains(StudioProcessPhase.Assemble, phasesRepresented);
            Assert.Contains(StudioProcessPhase.Script, phasesRepresented);
            Assert.Contains(StudioProcessPhase.Validate, phasesRepresented);
            Assert.Contains(buildRes.ExecutionSteps!, s => s.Kind == StudioProcessStepKind.PlanConfirmation);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("格子里的数据存在哪里？", false, null, StudioTurnIntent.Answer)]
    [InlineData("这个按钮是干什么的？", true, "#button", StudioTurnIntent.Answer)]
    [InlineData("先别改，只解释一下点这个按钮会发生什么", true, "#button", StudioTurnIntent.Answer)]
    [InlineData("想做一个读书格子，先给我两个方案。", false, null, StudioTurnIntent.Propose)]
    [InlineData("给我两个读书格子方案", true, "#button", StudioTurnIntent.Propose)]
    [InlineData("做个喝水打卡，目标 8 杯，点一下记一杯。", false, null, StudioTurnIntent.Edit)]
    [InlineData("做个团队排班格子，同步现有数据。", false, null, StudioTurnIntent.Confirm)]
    public void ResolveTurnIntent_RoutesUserRequest(string prompt, bool existing, string? target, StudioTurnIntent expected)
    {
        Assert.Equal(expected, StudioProcessTracePlanner.ResolveTurnIntent(prompt, existing, target));
    }

    [Fact]
    public void ProposalSelection_OnlyExplicitBuildStartsEditingAndCarriesChosenBrief()
    {
        Assert.Equal(StudioTurnIntent.Propose, StudioProcessTracePlanner.ResolveTurnIntent(
            "更喜欢第二个，但保留记书摘", false, followingProposal: true));
        Assert.Equal(StudioTurnIntent.Propose, StudioProcessTracePlanner.ResolveTurnIntent(
            "第二个方案添加每周统计", false, followingProposal: true));
        Assert.Equal(StudioTurnIntent.Answer, StudioProcessTracePlanner.ResolveTurnIntent(
            "这两个方案有什么区别？", false, followingProposal: true));
        Assert.Equal(StudioTurnIntent.Edit, StudioProcessTracePlanner.ResolveTurnIntent(
            "按这个做", false, followingProposal: true));
        var choice = new StudioClarifyCardBuilder.QuestionSelectionState
        {
            Spec = new StudioClarifyQuestionSpec("design", "方向", [
                new("保存摘录和页码", "记书摘"), new("显示当前书名和进度，点击更新页码", "追踪阅读")])
        };
        choice.SelectedOptionIndices.Add(1);
        var (prompt, _) = StudioClarifyCardBuilder.ComposeConfirmedPlanPrompt([choice], null,
            "zh-CN", loc: null, includeOptionValues: true);
        Assert.Contains("显示当前书名和进度，点击更新页码", prompt);
        Assert.DoesNotContain("保存摘录和页码", prompt);
    }

    [Theory]
    [InlineData("这个按钮是干什么的？", "answer", true)]
    [InlineData("给我两个方案", "proposal", true)]
    [InlineData("给我两个方案", "proposal", false)]
    [InlineData("只给我两个方案", "proposal", true, "proposal")]
    [InlineData("只给我两个方案", "proposal", false, "proposal")]
    public async Task Discussion_AdvertisesReadOnlyToolsAndIgnoresUnexpectedWrites(string prompt, string kind, bool nativeTools, string wireKind = "clarify")
    {
        string dir = Directory.CreateTempSubdirectory("deskbox-discussion-").FullName;
        try
        {
            var credentials = new CustomWidgetAiCredentialStore(dir);
            credentials.Upsert(new AiProviderCredentialEntry("deepseek", "sk-test", CustomModel: "deepseek-chat", ThinkingMode: "disabled"));
            string finish = $$"""
                {"kind":"{{wireKind}}","reply":"记页码或存书摘。","deleteScript":true,"resetBrief":true,
                 "questions":[{"header":"方向","options":[{"label":"页码","value":"记录阅读页数，显示当前书名、剩余页数和阅读进度。点击主按钮输入最新页码，取消时保留原记录。初次使用先添加书籍，完成阅读后仍能查看最后一次进度。"},{"label":"书摘","value":"保存喜欢的句子"}]}]}
                """;
            var handler = new SequenceHttpHandler((_, _, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = nativeTools
                    ? new StringContent(BuildToolCallsSse([
                        ("write", "patch_script", """{"content":"export function erase() {}"}"""),
                        ("finish", "finish_turn", finish)]), Encoding.UTF8, "text/event-stream")
                    : new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { role = "assistant", content = finish }, finish_reason = "stop" } }
                    }), Encoding.UTF8, "application/json")
            });
            using var client = new HttpClient(handler);
            var service = new DeskBoxAiService(credentials, new CustomWidgetStudioPreferencesStore(Path.Combine(dir, "prefs.json")), client);
            var generator = new CustomWidgetAiGeneratorService(service, diagnosticArchive: new CustomWidgetDiagnosticArchive(dir));
            if (!nativeTools)
            {
                service.MarkToolsUnsupportedRoute(generator.ResolveEffectiveStudioInvocation("deepseek"));
            }
            StudioTurnResult result = await generator.RunStudioTurnAsync("deepseek", prompt,
                currentLogicJs: "export function keep() {}", targetNodePath: "#page", uiLanguage: "zh-CN");

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(kind, result.Kind);
            Assert.Equal("记页码或存书摘。", result.Reply);
            Assert.True(string.IsNullOrEmpty(result.ManifestJson));
            Assert.Equal(StudioLogicJsPatchMode.KeepExisting, result.LogicJsPatchMode);
            Assert.Null(result.BriefUpdates);
            Assert.Null(result.PlanChecklist);
            if (kind == "proposal")
                Assert.Equal(["记录阅读页数，显示当前书名、剩余页数和阅读进度。点击主按钮输入最新页码，取消时保留原记录。初次使用先添加书籍，完成阅读后仍能查看最后一次进度。", "保存喜欢的句子"], Assert.Single(result.ClarifyQuestions!).Options.Select(o => o.Value));
            using JsonDocument request = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
            Assert.Equal(nativeTools, request.RootElement.TryGetProperty("tools", out JsonElement tools));
            if (nativeTools)
            {
                Assert.Equal(["read_workspace", "inspect_capabilities", "probe_http", "finish_turn"],
                    tools.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()));
            }
            string user = request.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            Assert.Contains("#page", user);
            Assert.DoesNotContain("先快速确认", user);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("clarify")]
    [InlineData("proposal")]
    public void OptionsSurviveRegardlessOfRoutingAndPersistInOrder(string kind)
    {
        string folder=Directory.CreateTempSubdirectory("StudioChoice-").FullName;
        try
        {
            var options=Enumerable.Range(1,9).Select(number=>new {label=$"L{number}",value=$"Independent description {number}"}).ToArray();
            var args=JsonSerializer.Serialize(new {kind,reply="Discuss",questions=new[]{new{header="Choices",options}}});
            Assert.True(StudioToolTransport.TryParseFinishTurnArgs(args,out var spec,out _));
            var turn=StudioDiscussionTurn.Complete(StudioTurnIntent.Answer,new StudioTurnResult(true,spec!.Kind,spec.Reply,
                "",null,[],null,"",null,null,"local",ClarifyQuestions:spec.ClarifyQuestions));
            Assert.Equal("answer",turn.Kind);
            Assert.Equal(9,StudioDiscussionTurn.Count(turn.ClarifyQuestions));
            Assert.False(StudioDiscussionDelivery.NeedsReview(turn));
            var message=new StudioChatMessage { Id="m",Role="assistant",Kind=turn.Kind,Text=turn.Reply,
                ExecutionSummary="model · 00:01 · ↑12 · ↓8 tokens",ClarifyQuestions=turn.ClarifyQuestions! };
            var store=new CustomWidgetStudioSessionStore(folder);
            store.SaveCreateDraft(new StudioDraftSnapshot { ChatMessages=[message] });
            var loaded=Assert.Single(store.TryLoadCreateDraft()!.ChatMessages);
            Assert.True(StudioDiscussionTurn.HasOptions(loaded));
            Assert.Equal(message.ExecutionSummary,loaded.ExecutionSummary);
            Assert.Contains("9. L9 — Independent description 9",StudioConversation.Context([loaded]));
        }
        finally { Directory.Delete(folder,true); }
    }

    [Fact]
    public void DiscussionMergesVisibleProseAndRejectsTransportArtifacts()
    {
        Assert.Equal("A complete answer\n\nNext steps", StudioDiscussionTurn.MergeVisible("A complete answer","Next steps"));
        Assert.Equal("One answer",StudioDiscussionTurn.MergeVisible("One answer","One answer"));
        const string twoParts="Longer original body\n\nRecap";
        Assert.Equal("Longer original body",StudioDiscussionDelivery.Consolidate("""{"duplicate":true}""",twoParts,"Recap"));
        Assert.Equal(twoParts,StudioDiscussionDelivery.Consolidate("""{"duplicate":false}""",twoParts,"Recap"));
        Assert.Equal(twoParts,StudioDiscussionDelivery.Consolidate("invalid",twoParts,"Recap"));
        Assert.Equal("One answer",StudioDiscussionTurn.MergeVisible("{\"tool\":\"write_bundle\"}","One answer"));
        Assert.Equal("One answer",StudioDiscussionTurn.MergeVisible("<think>internal</think>","One answer"));
        Assert.Equal("Public\n\nSummary",StudioDiscussionTurn.MergeVisible("Public\n```deskbox-action\n{}\n```","Summary"));
        Assert.Null(StudioDiscussionDelivery.Missing("""{"delivery":"missing","delivery":"present"}"""));
        Assert.Null(StudioDiscussionDelivery.Missing("not JSON"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingAnswerReceivesOneReadOnlyCorrectionAndNeverEdits(bool recovered)
    {
        string dir=Directory.CreateTempSubdirectory("StudioRepair-").FullName;
        try
        {
            using var keys=new CustomWidgetAiCredentialStore(dir);
            keys.Upsert(new AiProviderCredentialEntry("openai","test-only",CustomModel:"gpt-4o",ThinkingMode:"disabled"));
            using var prefs=new CustomWidgetStudioPreferencesStore(Path.Combine(dir,"prefs.json"));
            var handler=new SequenceHttpHandler((_,body,n)=>
            {
                if (n%2==0)
                {
                    string check=JsonSerializer.Serialize(new {delivery=recovered && n==4 ? "present" : "missing"});
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(
                        JsonSerializer.Serialize(new { choices=new[]{new { message=new {role="assistant",content=check},finish_reason="stop"}}}),
                        Encoding.UTF8,"application/json") };
                }
                string text=n==1 ? "Done." : "A public answer with details.";
                return new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent(
                    BuildToolCallsSse([($"f{n}","finish_turn",JsonSerializer.Serialize(new {kind="answer",reply=text}))]),
                    Encoding.UTF8,"text/event-stream")};
            });
            using var client=new HttpClient(handler);
            var generator=new CustomWidgetAiGeneratorService(new DeskBoxAiService(keys,prefs,client));
            var intents = new List<StudioTurnIntent>();
            var turn = await generator.RunStudioTurnAsync("openai", "How would this work?",
                uiLanguage: "en-US", turnIntent: StudioTurnIntent.Answer, onIntent: intents.Add);
            Assert.Equal(StudioTurnIntent.Answer, Assert.Single(intents));
            Assert.Equal(4,handler.RequestBodies.Count);
            Assert.Equal(recovered,turn.Success);
            Assert.Empty(turn.ManifestJson);
            Assert.DoesNotContain("write_bundle",handler.RequestBodies[2]);
            if(recovered) Assert.Contains("public answer",turn.Reply);
            else Assert.Empty(turn.Reply);
        }
        finally { Directory.Delete(dir,true); }
    }

    [Fact]
    public async Task TokenScopesSeparateConcurrentMessagesAndIncludeSubrequests()
    {
        string dir=Directory.CreateTempSubdirectory("StudioUsage-").FullName;
        try
        {
            using var keys=new CustomWidgetAiCredentialStore(dir);
            using var prefs=new CustomWidgetStudioPreferencesStore(Path.Combine(dir,"prefs.json"));
            var service=new DeskBoxAiService(keys,prefs);
            async Task<(long,long,long)> Measure(int value)
            {
                using var scope=service.MeasureMessage();
                await Task.Yield();
                service.RecordCallTelemetry(value,value/2,1,1);
                await Task.Run(()=>service.RecordCallTelemetry(10,2,3,1));
                return (scope.Input,scope.Cached,scope.Output);
            }
            var left=Measure(100);
            var right=Measure(200);
            service.RecordCallTelemetry(900,800,900,1);
            Assert.Equal((110L,52L,4L),await left);
            Assert.Equal((210L,102L,4L),await right);
        }
        finally { Directory.Delete(dir,true); }
    }

    [Fact]
    public void StickyAnchorSurvivesTransientPanelReflow()
    {
        Assert.True(StudioUxInteractionHelper.ComputeNextChatStickToBottom(true,550,550,270,490));
        Assert.True(StudioUxInteractionHelper.ComputeNextChatStickToBottom(true,270,490,270,490));
        Assert.False(StudioUxInteractionHelper.ComputeNextChatStickToBottom(true,270,490,150,490));
        Assert.True(StudioUxInteractionHelper.ComputeNextChatStickToBottom(false,150,490,490,490));
    }

    [Fact]
    public void ReviewCanOnlyPromoteVerbatimOrderedTitlesAndCannotEdit()
    {
        string prose="A yellow kite floats upward. A moving compass points home.";
        const string labels="""{"labels":["yellow kite","moving compass"]}""";
        var group=Assert.Single(StudioDiscussionDelivery.GroundedChoices(labels,prose,"Options")!);
        Assert.Equal(["yellow kite","moving compass"],group.Options.Select(p=>p.Label));
        Assert.Null(StudioDiscussionDelivery.GroundedChoices(labels, "A yellow kite.", "Options"));
        Assert.Null(StudioDiscussionDelivery.GroundedChoices(labels, "moving compass, yellow kite", "Options"));
        var history=new[] {new StudioChatMessage {Id="a", Role="assistant", Kind="answer",Text=prose,ClarifyQuestions=[group]}};
        Assert.Equal(StudioTurnIntent.Answer,StudioConversation.ForDispatch(StudioTurnIntent.Edit,"1 + 2",history,false));
        Assert.Equal(StudioTurnIntent.Interpret,StudioConversation.ForDispatch(StudioTurnIntent.Edit,"Kombiniere die beiden Entwürfe",history,false));
        Assert.Equal(StudioTurnIntent.Edit,StudioConversation.ForDispatch(StudioTurnIntent.Edit,"Build it",history,true));
    }

    private static string BuildToolCallsSse(
        IReadOnlyList<(string Id, string Name, string ArgsJson)> calls,
        string? reasoning = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(reasoning))
        {
            string thinkChunk = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["choices"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["delta"] = new Dictionary<string, object?>
                        {
                            ["reasoning_content"] = reasoning
                        }
                    }
                }
            });
            sb.Append("data: ").Append(thinkChunk).Append("\n\n");
        }

        var deltaCalls = new List<Dictionary<string, object?>>();
        for (int i = 0; i < calls.Count; i++)
        {
            deltaCalls.Add(new Dictionary<string, object?>
            {
                ["index"] = i,
                ["id"] = calls[i].Id,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = calls[i].Name,
                    ["arguments"] = calls[i].ArgsJson
                }
            });
        }

        string toolChunk = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["choices"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["delta"] = new Dictionary<string, object?>
                    {
                        ["tool_calls"] = deltaCalls
                    },
                    ["finish_reason"] = "tool_calls"
                }
            }
        });
        sb.Append("data: ").Append(toolChunk).Append("\n\ndata: [DONE]\n\n");
        return sb.ToString();
    }

    [Fact]
    public void ShouldRequestPlanConfirmation_HandlesConsultWithoutQuestionMark_AndPriorClarify()
    {
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "how does DeskBox persist custom widget state",
            hasExistingManifest: false));

        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "做一个番茄钟卡片",
            hasExistingManifest: false,
            hasPriorClarifyTurn: true));

        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "按所选方案执行",
            hasExistingManifest: false));
    }

    [Fact]
    public void TryExtractThoughtTitleFromToolArgs_ValidJsonWithoutRootTitle_DoesNotLeakNested_AndDecodesEscapes()
    {
        string cleanJsonWithNested = """{"manifest":{"elements":[{"thoughtTitle":"nested-should-be-ignored"}]},"reply":"ok"}""";
        Assert.Null(StudioToolTransport.TryExtractThoughtTitleFromToolArgs(cleanJsonWithNested));

        string partialEscaped = "{\"payload\":\"" + new string('x', 1100) + "\",\"thoughtTitle\":\"\\u6784\\u5efa\\u5361\\u7247\\u5e03\\u5c40\"";
        Assert.Equal("构建卡片布局", StudioToolTransport.TryExtractThoughtTitleFromToolArgs(partialEscaped));
    }

    [Fact]
    public void ShouldRequestPlanConfirmation_SupportsInspirationRefImages_MultiLocaleMarkers_AndClarifySubmitGuard()
    {
        // Reference images or inspiration/template seeds skip Plan Gate unless user asks for plan/options.
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "按截图做一个深色天气小组件",
            hasExistingManifest: false,
            hasReferenceImages: true));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "做一个番茄钟专注卡片",
            hasExistingManifest: false,
            isFromInspirationOrTemplate: true));
        Assert.True(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "根据这张截图先出几个方案对比",
            hasExistingManifest: false,
            hasReferenceImages: true));

        // 14-locale direct edits and source decisions + Turkish dotted-I normalization.
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "İklim kartını doğrudan oluştur",
            hasExistingManifest: false));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "シンプルな時計ウィジェットを直接作成して",
            hasExistingManifest: false));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "Erstelle eine schlichte Uhr direkt ohne Rückfrage",
            hasExistingManifest: false));
        Assert.True(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "Kartı sıfırdan oluştur ve canlı veri kaynağı ekle",
            hasExistingManifest: true));
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "このウィジェットを全面改修して",
            hasExistingManifest: true));

        // Word-boundary protection for Latin build/consult tokens (e.g. "shadow" contains "how").
        Assert.False(StudioProcessTracePlanner.ShouldRequestPlanConfirmation(
            "A weather card with soft shadow",
            hasExistingManifest: false));

    }

    [Fact]
    public async Task RunStudioTurnAsync_MultiRoundThinking_PreservesChronologicalOrder_AndIsolatesLiveThinkingPerRound()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "deskbox-trace-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            credStore.Upsert(new AiProviderCredentialEntry("deepseek", "sk-test", CustomModel: "deepseek-chat", ThinkingMode: "disabled"));
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "prefs.json"));

            const string manifestJson = """
                {
                  "schemaVersion": 1,
                  "id": "quick-hub",
                  "name": "快捷控制中心",
                  "defaultSize": { "width": 320, "height": 380 },
                  "root": "root",
                  "elements": {
                    "root": { "type": "Stack", "children": ["title"] },
                    "title": { "type": "Text", "text": "快捷控制中心" }
                  }
                }
                """;

            var handler = new SequenceHttpHandler((_, _, callIdx) =>
            {
                string sse = callIdx switch
                {
                    1 => BuildToolCallsSse(
                        [("c1", "inspect_capabilities", """{"thoughtTitle":"第一轮：查阅设备与媒体能力","ids":["device-media"]}""")],
                        reasoning: "Round 1 reasoning: inspect device-media capability first."),
                    2 => BuildToolCallsSse(
                        [("c2", "read_workspace", """{"thoughtTitle":"第二轮：核对现有工作区节点"}""")],
                        reasoning: "Round 2 reasoning: check current workspace manifest structure."),
                    _ => BuildToolCallsSse(
                        [
                            ("c3", "write_bundle", JsonSerializer.Serialize(new Dictionary<string, object?>
                            {
                                ["thoughtTitle"] = "第三轮：生成控制中心布局",
                                ["manifestJson"] = manifestJson
                            })),
                            ("c4", "finish_turn", """{"kind":"edit","reply":"已完成更新。","changeSummary":"优化布局"}""")
                        ],
                        reasoning: "Round 3 reasoning: assemble updated control center manifest.")
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            });

            var ai = new DeskBoxAiService(credStore, prefsStore, new HttpClient(handler));
            var gen = new CustomWidgetAiGeneratorService(ai, diagnosticArchive: new CustomWidgetDiagnosticArchive(tempDir));

            var observedProgress = new List<AiGenerationStreamProgress>();
            StudioTurnResult res = await gen.RunStudioTurnAsync(
                "deepseek",
                "优化快捷控制中心布局并点亮卡片",
                currentManifestJson: manifestJson,
                uiLanguage: "zh-CN",
                requirePlanConfirmation: false,
                onProgress: observedProgress.Add);

            Assert.True(res.Success, res.ErrorMessage);
            Assert.NotNull(res.ExecutionSteps);

            // Verify non-Thinking stages never leak completed ThinkingText as live streaming text.
            Assert.All(
                observedProgress.Where(static p => p.Stage != AiGenerationStage.Thinking),
                static p => Assert.True(string.IsNullOrEmpty(p.ThinkingText)));

            // Keep tool calls and model reasoning in their actual order.
            // connect -> r0-think -> r0-inspect_capabilities -> r1-think -> r1-read_workspace
            List<string> orderedStepIds = res.ExecutionSteps!
                .Select(static s => s.Id)
                .ToList();

            int idxConnect = orderedStepIds.IndexOf("connect");
            int idxR0Think = orderedStepIds.IndexOf("r0-think");
            int idxR0Tool = orderedStepIds.IndexOf("r0-inspect_capabilities");
            int idxR1Think = orderedStepIds.IndexOf("r1-think");
            int idxR1Tool = orderedStepIds.IndexOf("r1-read_workspace");

            Assert.True(idxConnect >= 0 && idxR0Think > idxConnect, $"Expected connect before r0-think, got: {string.Join(", ", orderedStepIds)}");
            Assert.True(idxR0Tool > idxR0Think, $"Expected r0-think before r0-inspect_capabilities, got: {string.Join(", ", orderedStepIds)}");
            Assert.True(idxR1Think > idxR0Tool, $"Expected r0-inspect_capabilities before r1-think, got: {string.Join(", ", orderedStepIds)}");
            Assert.True(idxR1Tool > idxR1Think, $"Expected r1-think before r1-read_workspace, got: {string.Join(", ", orderedStepIds)}");

            // Verify each round's thinking detail is strictly isolated (no cross-round concatenation or title bleed).
            StudioStreamStepItem r0Think = res.ExecutionSteps!.Single(static s => s.Id == "r0-think");
            StudioStreamStepItem r1Think = res.ExecutionSteps!.Single(static s => s.Id == "r1-think");
            StudioStreamStepItem r2Think = res.ExecutionSteps!.Single(static s => s.Id == "r2-think");

            Assert.Contains("第一轮", r0Think.Label, StringComparison.Ordinal);
            Assert.Contains("Round 1 reasoning", r0Think.Detail ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Round 2 reasoning", r0Think.Detail ?? string.Empty, StringComparison.Ordinal);

            Assert.Contains("第二轮", r1Think.Label, StringComparison.Ordinal);
            Assert.Contains("Round 2 reasoning", r1Think.Detail ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Round 1 reasoning", r1Think.Detail ?? string.Empty, StringComparison.Ordinal);

            Assert.Equal(StudioProcessPhase.Assemble, r2Think.Phase);
            Assert.Contains("第三轮", r2Think.Label, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
