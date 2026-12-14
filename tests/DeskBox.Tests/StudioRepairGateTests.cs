using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class StudioRepairGateTests
{
    private sealed class TempDirectoryScope : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "DeskBoxRepairGate_" + Guid.NewGuid().ToString("N"));

        public TempDirectoryScope() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        private int _callCount;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            int index = Interlocked.Increment(ref _callCount);
            return responder(request, index, cancellationToken);
        }
    }

    private static string BuildToolCallsSse(params (string Id, string Name, string ArgsJson)[] calls)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < calls.Length; i++)
        {
            string frame = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["choices"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["delta"] = new Dictionary<string, object?>
                        {
                            ["tool_calls"] = new[]
                            {
                                new Dictionary<string, object?>
                                {
                                    ["index"] = i,
                                    ["id"] = calls[i].Id,
                                    ["type"] = "function",
                                    ["function"] = new Dictionary<string, object?>
                                    {
                                        ["name"] = calls[i].Name,
                                        ["arguments"] = calls[i].ArgsJson
                                    }
                                }
                            }
                        },
                        ["finish_reason"] = i == calls.Length - 1 ? "tool_calls" : null
                    }
                }
            });
            sb.Append("data: ").Append(frame).Append("\n\n");
        }

        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    private static HttpResponseMessage SseResponse(params (string Id, string Name, string ArgsJson)[] calls) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(BuildToolCallsSse(calls), Encoding.UTF8, "text/event-stream")
        };

    private static CustomWidgetAiGeneratorService CreateStubGenerator(
        TempDirectoryScope temp,
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder,
        out DeskBoxAiService aiService)
    {
        var credStore = new CustomWidgetAiCredentialStore(temp.Path);
        credStore.Upsert(new AiProviderCredentialEntry(
            ProviderId: "glm",
            ApiKey: "sk-glm-test",
            CustomEndpoint: "https://open.bigmodel.cn/api/paas/v4/chat/completions",
            CustomModel: "glm-5.3",
            ThinkingMode: "disabled"));
        var httpClient = new HttpClient(new StubHttpHandler(responder));
        aiService = new DeskBoxAiService(credStore, httpClient: httpClient);
        return new CustomWidgetAiGeneratorService(aiService);
    }

    private static string BuildLargeDashboardManifest(int leafCount, bool detachLeaves, int height = 220)
    {
        var elements = new JsonObject();
        var colAChildren = new JsonArray();
        var colBChildren = new JsonArray();
        var colCChildren = new JsonArray();

        for (int i = 0; i < leafCount; i++)
        {
            string id = $"leaf_{i + 1:D2}";
            elements[id] = new JsonObject
            {
                ["type"] = "Text",
                ["text"] = $"Metric {i + 1}"
            };

            if (!detachLeaves)
            {
                (i % 3 == 0 ? colAChildren : i % 3 == 1 ? colBChildren : colCChildren).Add((JsonNode?)JsonValue.Create(id));
            }
        }

        elements["header_bar"] = new JsonObject
        {
            ["type"] = "Row",
            ["row"] = 0,
            ["columnSpan"] = 3,
            ["children"] = new JsonArray((JsonNode?)JsonValue.Create("header_title"))
        };
        elements["header_title"] = new JsonObject
        {
            ["type"] = "Text",
            ["text"] = "Workspace Hub"
        };

        if (!detachLeaves)
        {
            elements["col_a"] = new JsonObject { ["type"] = "Stack", ["row"] = 1, ["column"] = 0, ["spacing"] = 8, ["children"] = colAChildren };
            elements["col_b"] = new JsonObject { ["type"] = "Stack", ["row"] = 1, ["column"] = 1, ["spacing"] = 8, ["children"] = colBChildren };
            elements["col_c"] = new JsonObject { ["type"] = "Stack", ["row"] = 1, ["column"] = 2, ["spacing"] = 8, ["children"] = colCChildren };
            elements["main"] = new JsonObject
            {
                ["type"] = "Grid",
                ["rows"] = "Auto,*",
                ["columns"] = "*,*,*",
                ["spacing"] = 8,
                ["children"] = new JsonArray(
                    (JsonNode?)JsonValue.Create("header_bar"),
                    (JsonNode?)JsonValue.Create("col_a"),
                    (JsonNode?)JsonValue.Create("col_b"),
                    (JsonNode?)JsonValue.Create("col_c"))
            };
        }
        else
        {
            // Simulate a destructive repair that deleted col_a/col_b/col_c and replaced main without them,
            // leaving all 81 leaf_XX elements orphaned with deleted parents.
            elements["main"] = new JsonObject
            {
                ["type"] = "Stack",
                ["spacing"] = 8,
                ["children"] = new JsonArray((JsonNode?)JsonValue.Create("header_bar"))
            };
        }

        var root = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = "custom.hub-dashboard",
            ["name"] = "Hub Dashboard",
            ["icon"] = "📊",
            ["defaultSize"] = new JsonObject { ["width"] = 720, ["height"] = height },
            ["root"] = "main",
            ["elements"] = elements
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    [Fact]
    public void CandidateScore_LexicographicOrdering_PrioritizesTiersAndStripsProbe()
    {
        var clean = new StudioCandidateScore(false, 0, 0, 0, 0);
        var overflowOnly = new StudioCandidateScore(false, 0, 0, 0, 48);
        var softIssue = new StudioCandidateScore(false, 0, 0, 1, 0);
        var regressionIssue = new StudioCandidateScore(false, 0, 1, 0, 0);
        var blockingIssue = new StudioCandidateScore(false, 1, 0, 0, 0);
        var invalidManifest = new StudioCandidateScore(true, 0, 0, 0, 0);

        Assert.True(clean.IsBetterThan(overflowOnly));
        Assert.True(overflowOnly.IsBetterThan(softIssue));
        Assert.True(softIssue.IsBetterThan(regressionIssue));
        Assert.True(regressionIssue.IsBetterThan(blockingIssue));
        Assert.True(blockingIssue.IsBetterThan(invalidManifest));

        Assert.Equal(0, clean.CompareTo(new StudioCandidateScore(false, 0, 0, 0, 0)));
        Assert.False(clean.IsBetterThan(clean));
        Assert.False(clean.IsWorseThan(clean));

        var withProbe = new StudioCandidateScore(false, 2, 1, 1, 10, ProbeBlocking: true);
        StudioCandidateScore stripped = withProbe.WithoutProbe();
        Assert.False(stripped.ProbeBlocking);
        Assert.Equal(1, stripped.Blocking);

        var zeroWithProbe = new StudioCandidateScore(false, 0, 0, 0, 0, ProbeBlocking: true);
        Assert.Equal(0, zeroWithProbe.WithoutProbe().Blocking);
    }

    [Fact]
    public void WorkspaceSnapshots_CaptureAndRestore_DeepClonesManifestScriptLocalesAndMutations()
    {
        const string initialManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.snap-test",
              "name": "Snapshot Test",
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["title"] },
                "title": { "type": "Text", "text": "Original" }
              }
            }
            """;
        var initialLocales = new CustomWidgetLocaleCatalog(
            new CustomWidgetLocaleMeta(1, "en-US", new Dictionary<string, string>()),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["en-US"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "Original" }
            });

        var workspace = new StudioWorkspaceEngine(initialManifest, "export function onInit(ctx) {}", initialLocales);
        Assert.True(workspace.ApplyFlatManifestEdit(new StudioFlatManifestEditRequest(
            UpsertElements: new JsonObject
            {
                ["badge"] = new JsonObject { ["type"] = "Text", ["text"] = "v1" },
                ["main"] = new JsonObject { ["type"] = "Stack", ["children"] = new JsonArray("title", "badge") }
            })).Succeeded);

        StudioWorkspaceSnapshot bestSnapshot = workspace.CaptureSnapshot();
        int mutationsAtSnapshot = workspace.RecordedMutations.Count;
        Assert.True(mutationsAtSnapshot > 0);

        // Mutate workspace destructively: drop badge, delete script, replace locales.
        Assert.True(workspace.ApplyFlatManifestEdit(new StudioFlatManifestEditRequest(
            UpsertElements: new JsonObject
            {
                ["main"] = new JsonObject { ["type"] = "Stack", ["children"] = new JsonArray() }
            },
            RemoveElements: ["title", "badge"])).Succeeded);
        workspace.SetLogicJs(null, deleteScript: true);
        workspace.Locales = null;

        workspace.RestoreSnapshot(bestSnapshot);
        Assert.Equal("export function onInit(ctx) {}", workspace.LogicJs);
        Assert.False(workspace.DeleteScript);
        Assert.NotNull(workspace.Locales);
        Assert.Equal(mutationsAtSnapshot, workspace.RecordedMutations.Count);

        StudioElementGraph restoredGraph = StudioElementGraph.Build(workspace.ManifestRoot);
        Assert.Contains("title", restoredGraph.Reachable);
        Assert.Contains("badge", restoredGraph.Reachable);

        // Mutating live DOM after restore must not corrupt the reusable snapshot.
        workspace.ManifestRoot!["elements"]!["title"]!["text"] = "MutatedAgain";
        workspace.RestoreSnapshot(bestSnapshot);
        Assert.Equal("Original", workspace.ManifestRoot!["elements"]!["title"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Orchestrator_RepairRoundDetaches81Elements_DeliversEarlierBestCandidate()
    {
        using var temp = new TempDirectoryScope();
        string baselineManifest = BuildLargeDashboardManifest(leafCount: 81, detachLeaves: false, height: 220);
        string round1GoodWithSoftOverflow = BuildLargeDashboardManifest(leafCount: 81, detachLeaves: false, height: 220)
            .Replace("\"Workspace Hub\"", "\"Workspace Hub v2\"", StringComparison.Ordinal);
        string round2Broken81Orphans = BuildLargeDashboardManifest(leafCount: 81, detachLeaves: true, height: 220);

        int calls = 0;
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, (_, callIndex, _) =>
        {
            calls = callIndex;
            string chosenManifest = callIndex == 1 ? round1GoodWithSoftOverflow : round2Broken81Orphans;
            return Task.FromResult(SseResponse(
                ($"wb_{callIndex}", "write_bundle", JsonSerializer.Serialize(new { manifestJson = chosenManifest })),
                ($"fin_{callIndex}", "finish_turn", """{"kind":"edit","reply":"Updated hub.","changeSummary":"Updated hub title"}""")));
        }, out _);

        StudioTurnResult result = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: "Update the header title text to Workspace Hub v2",
            currentManifestJson: baselineManifest,
            briefMarkdown: "三栏工作台，一屏内展示",
            uiLanguage: "zh-CN");

        Assert.True(calls >= 2);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("Workspace Hub v2", result.ManifestJson, StringComparison.Ordinal);

        var deliveredRoot = StudioWorkspaceEngine.ParsePermissiveJsonNode(result.ManifestJson) as JsonObject;
        StudioElementGraph deliveredGraph = StudioElementGraph.Build(deliveredRoot);
        // 81 leaves + header_bar + header_title + col_a + col_b + col_c + main = 87 reachable elements, 0 orphans!
        Assert.Equal(87, deliveredGraph.Elements.Count);
        Assert.Equal(87, deliveredGraph.Reachable.Count);

        StudioTurnGateOutcome? outcome = result.GetGateOutcome();
        Assert.NotNull(outcome);
        Assert.True(outcome!.Rollbacks >= 1);
        Assert.Equal(0, outcome.ResidualBlocking);
    }

    [Fact]
    public async Task Orchestrator_RepairRegression_RollsBackWorkspaceAndFeedsConcreteRegressionDetailsToModel()
    {
        using var temp = new TempDirectoryScope();
        const string baselineManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.rollback-demo",
              "name": "Rollback Demo",
              "defaultSize": { "width": 360, "height": 180 },
              "state": { "searchQuery": "", "activeTab": "all" },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "spacing": 10, "children": ["header_bar", "body_list"] },
                "header_bar": { "type": "Row", "children": ["logo", "title_text", "refresh_btn"] },
                "logo": { "type": "Text", "text": "⚡" },
                "title_text": { "type": "Text", "text": "Tasks" },
                "refresh_btn": { "type": "Text", "text": "Sync" },
                "body_list": { "type": "Stack", "spacing": 12, "children": ["r1", "r2", "r3", "r4", "r5", "r6"] },
                "r1": { "type": "Text", "text": "Row 1" },
                "r2": { "type": "Text", "text": "Row 2" },
                "r3": { "type": "Text", "text": "Row 3" },
                "r4": { "type": "Text", "text": "Row 4" },
                "r5": { "type": "Text", "text": "Row 5" },
                "r6": { "type": "Text", "text": "Row 6" }
              }
            }
            """;

        var capturedBodies = new List<string>();
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, async (req, callIndex, ct) =>
        {
            capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (callIndex == 1)
            {
                // Round 1: valid edit with soft vertical overflow (becomes BestTurn).
                return SseResponse(
                    ("em_1", "edit_manifest", """{"upsertElements":{"title_text":{"type":"Text","text":"Tasks Updated"}}}"""),
                    ("fin_1", "finish_turn", """{"kind":"edit","reply":"Updated title.","changeSummary":"Updated title"}"""));
            }

            if (callIndex == 2)
            {
                // Round 2: regresses badly via write_bundle — deletes header_bar (leaving logo/title_text/refresh_btn orphaned with deleted parent)
                // AND drops state.searchQuery! (Tests Layer-2 candidate gate rollback when a full bundle rewrite bypasses edit_manifest guards.)
                const string regressedManifest = """
                    {
                      "schemaVersion": 1,
                      "id": "custom.rollback-demo",
                      "name": "Rollback Demo",
                      "defaultSize": { "width": 360, "height": 180 },
                      "state": { "activeTab": "all" },
                      "root": "main",
                      "elements": {
                        "main": { "type": "Stack", "spacing": 10, "children": ["body_list"] },
                        "logo": { "type": "Text", "text": "⚡" },
                        "title_text": { "type": "Text", "text": "Tasks Updated" },
                        "refresh_btn": { "type": "Text", "text": "Sync" },
                        "body_list": { "type": "Stack", "spacing": 12, "children": ["r1", "r2", "r3", "r4", "r5", "r6"] },
                        "r1": { "type": "Text", "text": "Row 1" },
                        "r2": { "type": "Text", "text": "Row 2" },
                        "r3": { "type": "Text", "text": "Row 3" },
                        "r4": { "type": "Text", "text": "Row 4" },
                        "r5": { "type": "Text", "text": "Row 5" },
                        "r6": { "type": "Text", "text": "Row 6" }
                      }
                    }
                    """;
                string writeArgs = JsonSerializer.Serialize(new { manifestJson = regressedManifest });
                return SseResponse(
                    ("wb_2", "write_bundle", writeArgs),
                    ("fin_2", "finish_turn", """{"kind":"edit","reply":"Attempted fix.","changeSummary":"Attempted fix"}"""));
            }

            // Round 3: workspace was already rolled back to Round 1; convert body_list to Scroll at row 1 so overflow is resolved cleanly!
            return SseResponse(
                ("em_3", "edit_manifest", """{"upsertElements":{"body_list":{"type":"Scroll","row":1,"spacing":6,"children":["r1","r2","r3","r4","r5","r6"]},"main":{"type":"Grid","rows":"Auto,*","children":["header_bar","body_list"]},"header_bar":{"type":"Row","row":0,"children":["logo","title_text","refresh_btn"]}}}"""),
                ("fin_3", "finish_turn", """{"kind":"edit","reply":"Wrapped list in Scroll.","changeSummary":"Fixed overflow cleanly"}"""));
        }, out _);

        StudioTurnResult result = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: "Rename header title to Tasks Updated",
            currentManifestJson: baselineManifest,
            briefMarkdown: "Fit on one screen without enlarging size",
            uiLanguage: "en-US");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, capturedBodies.Count);

        // Verify Round 3 received concrete regression rollback details referencing detached IDs and lost state key.
        string round3Request = capturedBodies[2];
        Assert.Contains("Your last edit regressed", round3Request, StringComparison.Ordinal);
        Assert.Contains("logo", round3Request, StringComparison.Ordinal);
        Assert.Contains("title_text", round3Request, StringComparison.Ordinal);
        Assert.Contains("searchQuery", round3Request, StringComparison.Ordinal);

        // Verify final delivered widget kept Round 1's title_text, header_bar children, and searchQuery state key!
        var finalRoot = StudioWorkspaceEngine.ParsePermissiveJsonNode(result.ManifestJson) as JsonObject;
        Assert.NotNull(finalRoot);
        Assert.NotNull(finalRoot!["state"]?["searchQuery"]);
        StudioElementGraph finalGraph = StudioElementGraph.Build(finalRoot);
        Assert.Contains("header_bar", finalGraph.Reachable);
        Assert.Contains("logo", finalGraph.Reachable);
        Assert.Contains("title_text", finalGraph.Reachable);
        Assert.Equal("Tasks Updated", finalRoot["elements"]!["title_text"]!["text"]!.GetValue<string>());

        StudioTurnGateOutcome? outcome = result.GetGateOutcome();
        Assert.NotNull(outcome);
        Assert.Equal(1, outcome!.Rollbacks);
        Assert.Equal(0, outcome.ResidualBlocking);
    }

    [Fact]
    public async Task Orchestrator_WorseEditWithBlockingIssues_KeepsCandidateForRepairInsteadOfApplyingIt()
    {
        using var temp = new TempDirectoryScope();
        const string cleanBaseline = """
            {
              "schemaVersion": 1,
              "id": "custom.baseline-flag",
              "name": "Baseline Flag",
              "defaultSize": { "width": 320, "height": 240 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["hdr", "body"] },
                "hdr": { "type": "Row", "children": ["hdr_txt"] },
                "hdr_txt": { "type": "Text", "text": "Header" },
                "body": { "type": "Text", "text": "Body" }
              }
            }
            """;

        // Every round rewrites bundle deleting hdr while leaving hdr_txt declared & unreachable (edit-induced orphan whose parent was deleted).
        const string regressedBundleManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.baseline-flag",
              "name": "Baseline Flag",
              "defaultSize": { "width": 320, "height": 240 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["body"] },
                "hdr_txt": { "type": "Text", "text": "Header" },
                "body": { "type": "Text", "text": "Body v2" }
              }
            }
            """;
        string regressedWriteArgs = JsonSerializer.Serialize(new { manifestJson = regressedBundleManifest });
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, (_, callIndex, _) =>
        {
            return Task.FromResult(SseResponse(
                ($"wb_{callIndex}", "write_bundle", regressedWriteArgs),
                ($"fin_{callIndex}", "finish_turn", """{"kind":"edit","reply":"Updated body.","changeSummary":"Updated body"}""")));
        }, out _);

        StudioTurnResult result = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: "Update body text to Body v2",
            currentManifestJson: cleanBaseline,
            uiLanguage: "en-US");

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Contains("Body v2", result.ManifestJson, StringComparison.Ordinal);
        Assert.Empty(result.Reply);
        StudioTurnGateOutcome? outcome = result.GetGateOutcome();
        Assert.NotNull(outcome);
        Assert.True(outcome!.WorseThanBaseline);
        Assert.True(outcome.ResidualBlocking >= 1);
        Assert.Equal(outcome.ResidualBlocking, result.GetResidualBlockingCount());
        Assert.Contains(StudioGateDiagnosticPolicy.EditInducedOrphan, outcome.ResidualSummary ?? string.Empty, StringComparison.Ordinal);

        string suffix = StudioAiTurnOrchestrator.FormatTurnDoneQualitySuffix(outcome);
        Assert.Contains($"residualBlocking={outcome.ResidualBlocking}", suffix, StringComparison.Ordinal);
        Assert.Contains("worseThanBaseline=True", suffix, StringComparison.Ordinal);
    }

    [Fact]
    public void EditRegressionAnalyzer_AttributesDetachedChildrenByParentIndexAndTransitiveDescendants()
    {
        var baseline = JsonNode.Parse("""
            {
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["header_bar", "double_drop_outer", "deleted_parent"] },
                "header_bar": { "type": "Row", "children": ["logo", "keep_title", "sub_group"] },
                "logo": { "type": "Text", "text": "Icon" },
                "keep_title": { "type": "Text", "text": "Title" },
                "sub_group": { "type": "Stack", "children": ["leaf_a", "leaf_b"] },
                "leaf_a": { "type": "Text", "text": "A" },
                "leaf_b": { "type": "Text", "text": "B" },
                "double_drop_outer": { "type": "Stack", "children": ["double_drop_inner"] },
                "double_drop_inner": { "type": "Stack", "children": ["deep_leaf"] },
                "deep_leaf": { "type": "Text", "text": "Deep" },
                "deleted_parent": { "type": "Row", "children": ["stranded_child"] },
                "stranded_child": { "type": "Text", "text": "Stranded" }
              }
            }
            """)!.AsObject();

        var candidate = JsonNode.Parse("""
            {
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["header_bar", "double_drop_outer", "dangling_ghost"] },
                "header_bar": { "type": "Row", "children": ["keep_title"] },
                "logo": { "type": "Text", "text": "Icon" },
                "keep_title": { "type": "Text", "text": "Title" },
                "sub_group": { "type": "Stack", "children": ["leaf_a", "leaf_b"] },
                "leaf_a": { "type": "Text", "text": "A" },
                "leaf_b": { "type": "Text", "text": "B" },
                "double_drop_outer": { "type": "Stack" },
                "double_drop_inner": { "type": "Stack" },
                "deep_leaf": { "type": "Text", "text": "Deep" },
                "stranded_child": { "type": "Text", "text": "Stranded" }
              }
            }
            """)!.AsObject();

        StudioEditRegressionReport report = StudioEditRegressionAnalyzer.Analyze(
            baselineRoot: baseline,
            bestCandidateRoot: null,
            candidateRoot: candidate);

        Assert.Contains("logo", report.EditInducedOrphanIds);
        Assert.Contains("sub_group", report.EditInducedOrphanIds);
        Assert.Contains("leaf_a", report.EditInducedOrphanIds);
        Assert.Contains("leaf_b", report.EditInducedOrphanIds);
        Assert.Contains("double_drop_inner", report.EditInducedOrphanIds);
        Assert.Contains("deep_leaf", report.EditInducedOrphanIds);
        Assert.Contains("stranded_child", report.EditInducedOrphanIds);

        StudioOrphanAttribution headerAttr = Assert.Single(report.Attributions, a => a.ParentId == "header_bar");
        Assert.Equal("children", headerAttr.Key);
        Assert.True(headerAttr.ParentExists && headerAttr.ParentReachable);
        Assert.Equal(2, headerAttr.DescendantCount);
        Assert.Equal([("logo", 0), ("sub_group", 2)], headerAttr.LostChildren);

        // Nested double-drop: both double_drop_outer and double_drop_inner dropped their children.
        Assert.Contains(report.Attributions, a => a.ParentId == "double_drop_outer" && a.LostChildren.Any(c => c.Id == "double_drop_inner"));
        Assert.Contains(report.Attributions, a => a.ParentId == "double_drop_inner" && a.LostChildren.Any(c => c.Id == "deep_leaf"));

        StudioOrphanAttribution deletedAttr = Assert.Single(report.Attributions, a => a.ParentId == "deleted_parent");
        Assert.False(deletedAttr.ParentExists);

        Assert.Contains(report.DanglingRefs, d => d.ParentId == "main" && d.MissingId == "dangling_ghost");

        string enAttr = report.FormatAttribution(isChinese: false);
        Assert.Contains("#header_bar.children lost children [logo@0, sub_group@2] (+2 descendant(s))", enAttr, StringComparison.Ordinal);
        string zhAttr = report.FormatAttribution(isChinese: true);
        Assert.Contains("#header_bar.children 丢失了子节点 [logo@0, sub_group@2]（连带 2 个后代节点）", zhAttr, StringComparison.Ordinal);
    }

    [Fact]
    public void EditRegressionAnalyzer_DetectsLostFeatures_UnlessExplicitRemovalRequested()
    {
        var baseline = JsonNode.Parse("""
            {
              "root": "main",
              "state": { "query": "", "filter": "all" },
              "collections": { "tasks": { "fields": { "title": "text" } } },
              "sources": [{ "id": "weather_api" }],
              "settings": [{ "key": "refreshInterval" }],
              "popovers": { "detail_pop": { "root": "pop_txt" } },
              "elements": {
                "main": { "type": "Stack", "children": ["search_box", "act_btn"] },
                "search_box": { "type": "Input", "bind": "${state.query}" },
                "act_btn": { "type": "Button", "text": "Run", "onClick": { "type": "script.run", "handler": "onRefresh" } },
                "pop_txt": { "type": "Text", "text": "Detail" }
              }
            }
            """)!.AsObject();

        var stripped = JsonNode.Parse("""
            {
              "root": "main",
              "state": { "filter": "all" },
              "elements": {
                "main": { "type": "Stack", "children": ["act_btn"] },
                "act_btn": { "type": "Button", "text": "Run" }
              }
            }
            """)!.AsObject();

        const string baseJs = """
            export function onInit(ctx) {}
            export async function onRefresh(ctx) {}
            """;
        const string candJs = "export const helper = 1;";

        // Negated non-removal phrases must NOT be misclassified as removal requests!
        Assert.False(StudioEditRegressionAnalyzer.RequestsRemoval("优化配色，不要出现滚动条"));
        Assert.False(StudioEditRegressionAnalyzer.RequestsRemoval("Add a subtitle without breaking existing state"));
        Assert.False(StudioEditRegressionAnalyzer.RequestsRemoval("[Target language: en-US]\nPlease repair all active diagnostics in one pass"));

        Assert.True(StudioEditRegressionAnalyzer.RequestsRemoval("删掉搜索框和旧数据源"));
        Assert.True(StudioEditRegressionAnalyzer.RequestsRemoval("Please remove the weather_api source and simplify"));

        StudioEditRegressionReport report = StudioEditRegressionAnalyzer.Analyze(
            baseline,
            bestCandidateRoot: null,
            stripped,
            baselineLogicJs: baseJs,
            candidateLogicJs: candJs,
            removalRequested: false);

        Assert.Contains("state key 'query'", report.LostFeatures);
        Assert.Contains("collection 'tasks'", report.LostFeatures);
        Assert.Contains("source 'weather_api'", report.LostFeatures);
        Assert.Contains("setting 'refreshInterval'", report.LostFeatures);
        Assert.Contains("popover 'detail_pop'", report.LostFeatures);
        Assert.Contains("binding '${state.query}'", report.LostFeatures);
        Assert.Contains(report.LostFeatures, f => f.Contains("script export 'onRefresh'", StringComparison.Ordinal));
        Assert.Contains(report.LostFeatures, f => f.Contains("script export 'onInit'", StringComparison.Ordinal));

        StudioEditRegressionReport suppressed = StudioEditRegressionAnalyzer.Analyze(
            baseline,
            bestCandidateRoot: null,
            stripped,
            baselineLogicJs: baseJs,
            candidateLogicJs: candJs,
            removalRequested: true);
        Assert.Empty(suppressed.LostFeatures);
    }

    [Fact]
    public void GateDiagnosticPolicy_ClassifiesLayoutCollisionOverlapAndInducedOrphanCodes()
    {
        Assert.Equal(StudioGateSeverity.Blocking, StudioGateDiagnosticPolicy.Classify("layout.grid_cell_collision"));
        Assert.Equal(StudioGateSeverity.Blocking, StudioGateDiagnosticPolicy.Classify("layout.grid_fixed_rows_overflow"));
        Assert.Equal(StudioGateSeverity.Blocking, StudioGateDiagnosticPolicy.Classify("layout.grid_capacity_exceeded"));
        Assert.Equal(StudioGateSeverity.Blocking, StudioGateDiagnosticPolicy.Classify("layout.render_overlap"));
        Assert.True(StudioGateDiagnosticPolicy.IsCollision("layout.grid_cell_collision"));
        Assert.True(StudioGateDiagnosticPolicy.IsCollision("layout.render_overlap"));

        Assert.Equal(StudioGateSeverity.Soft, StudioGateDiagnosticPolicy.Classify("layout.grid_out_of_range_collapsed"));
        Assert.True(StudioGateDiagnosticPolicy.IsAdditionalSoft("layout.grid_out_of_range_collapsed"));

        Assert.Equal(StudioGateSeverity.Soft, StudioGateDiagnosticPolicy.Classify("ElementGraphOrphanElement", isEditInduced: false));
        Assert.Equal(StudioGateSeverity.Blocking, StudioGateDiagnosticPolicy.Classify("ElementGraphOrphanElement", isEditInduced: true));

        const string validJson = """
            {
              "schemaVersion": 1,
              "id": "custom.policy-test",
              "name": "Policy Test",
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["t1"] },
                "t1": { "type": "Text", "text": "Hi" }
              }
            }
            """;
        CustomWidgetCompilerResult baseCompiled = CustomWidgetCompilerPipeline.Compile(validJson);
        var syntheticCompiler = baseCompiled with
        {
            ActionableSoftDiagnostics =
            [
                new CustomWidgetCompilerDiagnostic("layout.grid_cell_collision", "Cell (0,0) collision", "#main"),
                new CustomWidgetCompilerDiagnostic("layout.grid_fixed_rows_overflow", "Fixed rows overflow", "#main"),
                new CustomWidgetCompilerDiagnostic("layout.grid_capacity_exceeded", "Capacity exceeded", "#main"),
                new CustomWidgetCompilerDiagnostic("layout.render_overlap", "Render overlap", "#t1"),
            ],
            SoftDiagnostics =
            [
                new CustomWidgetCompilerDiagnostic("layout.grid_out_of_range_collapsed", "Column 4 collapsed", "#t1"),
                new CustomWidgetCompilerDiagnostic("ElementGraphOrphanElement", "Orphan element 'stray_1'", "$.elements.stray_1"),
            ]
        };

        StudioGateFacts facts = StudioAiTurnOrchestrator.BuildGateFacts(
            syntheticCompiler,
            smokeErrorCount: 0,
            probeBlocking: false,
            skipResolvedVerticalOverflow: false);

        Assert.Equal(4, facts.PolicyBlockingCount);
        Assert.Equal(4, facts.CollisionCount);
        Assert.Contains(facts.SoftGroups, g => g.Code == "layout.grid_out_of_range_collapsed");
        Assert.Contains("stray_1", facts.OrphanIds);
    }

    [Fact]
    public void DeterministicGraphFixer_ReattachesOrphansRemovesDanglingRefsAndSkipsGridCollisions()
    {
        var baseline = JsonNode.Parse("""
            {
              "root": "main",
              "elements": {
                "main": { "type": "Grid", "rows": "Auto,*", "columns": "*,*", "children": ["hdr", "cell_00", "cell_collide"] },
                "hdr": { "type": "Row", "row": 0, "columnSpan": 2, "children": ["logo", "sub_wrap"] },
                "logo": { "type": "Text", "text": "Logo" },
                "sub_wrap": { "type": "Stack", "children": ["sub_leaf"] },
                "sub_leaf": { "type": "Text", "text": "Sub" },
                "act_card": { "type": "Card", "actionButton": "act_btn", "children": ["card_txt"] },
                "act_btn": { "type": "Button", "text": "Go" },
                "card_txt": { "type": "Text", "text": "Card" },
                "cell_00": { "type": "Stack", "row": 1, "column": 0, "children": ["act_card"] },
                "cell_collide": { "type": "Text", "row": 1, "column": 0, "text": "Colliding sibling" }
              }
            }
            """)!.AsObject();

        var candidate = JsonNode.Parse("""
            {
              "root": "main",
              "elements": {
                "main": { "type": "Grid", "rows": "Auto,*", "columns": "*,*", "children": ["hdr", "cell_00", "missing_child"] },
                "hdr": { "type": "Row", "row": 0, "columnSpan": 2 },
                "logo": { "type": "Text", "text": "Logo" },
                "sub_wrap": { "type": "Stack" },
                "sub_leaf": { "type": "Text", "text": "Sub" },
                "act_card": { "type": "Card", "actionButton": "deleted_btn", "children": ["card_txt"] },
                "card_txt": { "type": "Text", "text": "Card" },
                "cell_00": { "type": "Stack", "row": 1, "column": 0, "children": ["act_card"] },
                "cell_collide": { "type": "Text", "row": 1, "column": 0, "text": "Colliding sibling" }
              }
            }
            """)!.AsObject();

        StudioEditRegressionReport regression = StudioEditRegressionAnalyzer.Analyze(baseline, null, candidate);
        IReadOnlyList<string> fixes = StudioDeterministicGraphFixer.Apply(candidate, regression);

        Assert.Contains(fixes, f => f.Contains("removed dangling ref(s) #main.children -> [missing_child]", StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("removed dangling ref(s) #act_card.actionButton -> [deleted_btn]", StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("reattached [logo@0, sub_wrap@1] to #hdr.children", StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("reattached [sub_leaf@0] to #sub_wrap.children", StringComparison.Ordinal));
        Assert.Contains(fixes, f => f.Contains("skipped reattaching [cell_collide] to #main.children", StringComparison.Ordinal));

        StudioElementGraph afterGraph = StudioElementGraph.Build(candidate);
        Assert.Empty(afterGraph.DanglingRefs);
        Assert.Contains("logo", afterGraph.Reachable);
        Assert.Contains("sub_wrap", afterGraph.Reachable);
        Assert.Contains("sub_leaf", afterGraph.Reachable);
        Assert.DoesNotContain("cell_collide", afterGraph.Reachable);
    }

    [Fact]
    public async Task Orchestrator_DeterministicGraphFixer_ReattachesDetachedChildrenWithoutExtraLlmRound()
    {
        using var temp = new TempDirectoryScope();
        const string baselineManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.det-autofix",
              "name": "AutoFix Demo",
              "defaultSize": { "width": 340, "height": 240 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "spacing": 8, "children": ["header_bar", "body_txt"] },
                "header_bar": { "type": "Row", "spacing": 6, "children": ["c0", "c1", "c2", "c3"] },
                "c0": { "type": "Text", "text": "Mon" },
                "c1": { "type": "Text", "text": "Tue" },
                "c2": { "type": "Text", "text": "Wed" },
                "c3": { "type": "Text", "text": "Thu" },
                "body_txt": { "type": "Text", "text": "Schedule ready" }
              }
            }
            """;

        const string detachedBundleManifest = """
            {
              "schemaVersion": 1,
              "id": "custom.det-autofix",
              "name": "AutoFix Demo",
              "defaultSize": { "width": 340, "height": 240 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "spacing": 8, "children": ["header_bar", "body_txt"] },
                "header_bar": { "type": "Row", "spacing": 12 },
                "c0": { "type": "Text", "text": "Mon" },
                "c1": { "type": "Text", "text": "Tue" },
                "c2": { "type": "Text", "text": "Wed" },
                "c3": { "type": "Text", "text": "Thu" },
                "body_txt": { "type": "Text", "text": "Schedule updated" }
              }
            }
            """;
        string detachedWriteArgs = JsonSerializer.Serialize(new { manifestJson = detachedBundleManifest });
        int llmCalls = 0;
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, (_, callIndex, _) =>
        {
            llmCalls = callIndex;
            // Model rewrites bundle via write_bundle updating header_bar spacing & body_txt, but omits header_bar.children (detaching c0..c3).
            return Task.FromResult(SseResponse(
                ("wb_1", "write_bundle", detachedWriteArgs),
                ("fin_1", "finish_turn", """{"kind":"edit","reply":"Updated spacing.","changeSummary":"Adjusted header spacing"}""")));
        }, out _);

        StudioTurnResult result = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: "Increase header row spacing to 12 and update body text",
            currentManifestJson: baselineManifest,
            uiLanguage: "en-US");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, llmCalls);
        Assert.True(result.WasAutoRepaired);

        var finalRoot = StudioWorkspaceEngine.ParsePermissiveJsonNode(result.ManifestJson) as JsonObject;
        StudioElementGraph finalGraph = StudioElementGraph.Build(finalRoot);
        Assert.Contains("c0", finalGraph.Reachable);
        Assert.Contains("c1", finalGraph.Reachable);
        Assert.Contains("c2", finalGraph.Reachable);
        Assert.Contains("c3", finalGraph.Reachable);

        StudioTurnGateOutcome? outcome = result.GetGateOutcome();
        Assert.NotNull(outcome);
        Assert.Equal(0, outcome!.ResidualBlocking);
        Assert.Contains(outcome.DeterministicFixes, f => f.Contains("reattached [c0@0, c1@1, c2@2, c3@3] to #header_bar.children", StringComparison.Ordinal));
        Assert.Contains(result.ExecutionSteps ?? [], step => step.Id.StartsWith("autofix-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CandidateTracker_DeterministicFixRejectedWhenScoreDoesNotImprove()
    {
        const string baseline = """
            {
              "schemaVersion": 1,
              "id": "custom.reject-fix",
              "name": "Reject Fix",
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["hdr"] },
                "hdr": { "type": "Row", "children": ["child_a"] },
                "child_a": { "type": "Text", "text": "A" }
              }
            }
            """;
        const string candidate = """
            {
              "schemaVersion": 1,
              "id": "custom.reject-fix",
              "name": "Reject Fix",
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["hdr"] },
                "hdr": { "type": "Row" },
                "child_a": { "type": "Text", "text": "A" }
              }
            }
            """;

        var workspace = new StudioWorkspaceEngine(candidate);
        var tracker = new StudioCandidateTracker(
            workspace,
            baselineManifestJson: baseline,
            baselineLogicJs: null,
            baselineLocales: null,
            existingSampleDataJson: null,
            userMessage: "Tweak header",
            briefMarkdown: null,
            isInitialTurn: false,
            language: "en-US",
            isChinese: false);

        CustomWidgetParseResult initialParsed = CustomWidgetManifestParser.Parse(candidate);
        var initialTurn = new StudioTurnResult(
            Success: true,
            Kind: "edit",
            Reply: "Done",
            ChangeSummary: "Done",
            BriefUpdates: null,
            Suggestions: [],
            SampleDataJson: null,
            ManifestJson: candidate,
            ParseResult: initialParsed,
            ErrorMessage: null,
            ProviderId: "glm");
        var initialGate = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(
            IsClean: false,
            HasBlockingFailure: false,
            HasSoftFailure: true,
            PreflightFeedback: "orphan",
            Facts: new StudioGateFacts(0, 0, false, [], [], ["child_a"], 0));

        // Simulate revalidation returning a structurally invalid result after fix -> must reject fix and restore snapshot!
        var invalidTurn = initialTurn with
        {
            Success = false,
            ParseResult = new CustomWidgetParseResult(null, [new CustomWidgetValidationDiagnostic("$.root", "Broken", IsError: true, Code: "Broken")])
        };
        var invalidGate = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(
            IsClean: false,
            HasBlockingFailure: true,
            HasSoftFailure: false,
            PreflightFeedback: null,
            Facts: new StudioGateFacts(1, 0, false, [], [], [], 0));

        StudioCandidateDecision decision = await tracker.ConsiderAsync(
            initialGate,
            initialTurn,
            isNoOp: false,
            allowMutation: true,
            revalidate: () => Task.FromResult((invalidGate, invalidTurn)));

        Assert.Empty(tracker.FixLog);
        Assert.Null(workspace.ManifestRoot!["elements"]!["hdr"]!["children"]);
        Assert.True(decision.Gate.HasBlockingFailure);
    }

    [Fact]
    public async Task DiagnosticAggregatorAndTwoTierGate_ReportAllSoftCodesAndAll81OrphanIdsWithoutCap()
    {
        const string validJson = """
            {
              "schemaVersion": 1,
              "id": "custom.agg-81",
              "name": "Agg 81",
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["t0"] },
                "t0": { "type": "Text", "text": "Hello" }
              }
            }
            """;
        CustomWidgetCompilerResult baseCompiled = CustomWidgetCompilerPipeline.Compile(validJson);

        var softList = new List<CustomWidgetCompilerDiagnostic>(90);
        for (int i = 1; i <= 81; i++)
        {
            string id = $"orphan_{i:D2}";
            softList.Add(new CustomWidgetCompilerDiagnostic(
                StudioGateDiagnosticPolicy.OrphanElement,
                $"Element '{id}' is declared in elements but never referenced.",
                $"$.elements.{id}"));
        }

        string[] sixDistinctSoftCodes =
        [
            "layout.vertical_overflow",
            "layout.cjk_column_squeeze",
            "layout.empty_container",
            "interaction.dead_button",
            "view.unconditional_loading_text",
            "layout.grid_out_of_range_collapsed",
        ];
        var actionableList = new List<CustomWidgetCompilerDiagnostic>();
        foreach (string code in sixDistinctSoftCodes)
        {
            var diag = new CustomWidgetCompilerDiagnostic(code, $"Sample diagnostic for {code}", "#main", $"Fix {code}");
            softList.Add(diag);
            if (!string.Equals(code, "layout.grid_out_of_range_collapsed", StringComparison.Ordinal))
            {
                actionableList.Add(diag);
            }
        }

        CustomWidgetCompilerResult syntheticCompiler = baseCompiled with
        {
            SoftDiagnostics = softList,
            ActionableSoftDiagnostics = actionableList
        };

        using var temp = new TempDirectoryScope();
        _ = CreateStubGenerator(temp, (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), out DeskBoxAiService aiService);
        var orchestrator = new StudioAiTurnOrchestrator(aiService, null, null, new StudioPreFlightProbeService(null));

        StudioAiTurnOrchestrator.TwoTierGateEvaluation gate = await orchestrator.EvaluateTwoTierGateAsync(
            syntheticCompiler,
            effectiveLanguage: "en-US",
            ct: CancellationToken.None);

        Assert.False(gate.IsClean);
        Assert.True(gate.HasSoftFailure);
        Assert.NotNull(gate.PreflightFeedback);

        // No 4-item cap: all 6 soft codes PLUS ElementGraphOrphanElement ×81 must appear!
        foreach (string code in sixDistinctSoftCodes)
        {
            Assert.Contains($"[{code}]", gate.PreflightFeedback!, StringComparison.Ordinal);
        }

        Assert.Contains("[ElementGraphOrphanElement] ×81", gate.PreflightFeedback!, StringComparison.Ordinal);
        for (int i = 1; i <= 81; i++)
        {
            Assert.Contains($"orphan_{i:D2}", gate.PreflightFeedback!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SizeIntentGuard_ClassificationAndRevert_HonorsPromptsBriefOneScreenAndNegations()
    {
        // Guard ON: unrequested size growth in normal edits, synthetic repairs, one-screen brief, and negated size locks.
        Assert.True(StudioSizeIntentGuard.ShouldGuard("优化配色与圆角间距", isInitialTurn: false, 12, 12, briefMarkdown: null));
        Assert.True(StudioSizeIntentGuard.ShouldGuard("Make the title bold and tighten spacing", isInitialTurn: false, 12, 12, briefMarkdown: null));
        Assert.True(StudioSizeIntentGuard.ShouldGuard("调整模块布局", isInitialTurn: false, 10, 30, briefMarkdown: "宽屏三栏，必须一屏内展示不要滚动"));
        Assert.True(StudioSizeIntentGuard.ShouldGuard("不要放大尺寸，把内容排紧凑", isInitialTurn: false, 12, 12, briefMarkdown: null));
        Assert.True(StudioSizeIntentGuard.ShouldGuard("Do not resize the widget; compact the rows", isInitialTurn: false, 12, 12, briefMarkdown: null));
        Assert.True(StudioSizeIntentGuard.ShouldGuard(
            "[Target language: zh-CN]\nPlease repair all active diagnostics and interaction issues in the current widget bundle",
            isInitialTurn: false,
            12,
            12,
            briefMarkdown: "宽屏 1080x800 工作台"));

        // Guard OFF: initial turn, explicit zh/en size requests, or brief size intent without one-screen lock.
        Assert.False(StudioSizeIntentGuard.ShouldGuard("做一个待办卡片", isInitialTurn: true, 0, 14, briefMarkdown: "一屏内展示"));
        Assert.False(StudioSizeIntentGuard.ShouldGuard("把高度加高到 560px", isInitialTurn: false, 12, 12, briefMarkdown: "一屏内展示"));
        Assert.False(StudioSizeIntentGuard.ShouldGuard("Make the widget taller (480x520)", isInitialTurn: false, 12, 12, briefMarkdown: "fit on one screen"));
        Assert.False(StudioSizeIntentGuard.ShouldGuard("按设计简报完成修改", isInitialTurn: false, 12, 14, briefMarkdown: "加宽尺寸到 640x420 双栏"));

        var baseline = JsonNode.Parse("""
            {
              "defaultSize": { "width": 340, "height": 380 }
            }
            """)!.AsObject();
        var candidate = JsonNode.Parse("""
            {
              "defaultSize": { "width": 420, "height": 520 },
              "minSize": { "width": 300, "height": 440 }
            }
            """)!.AsObject();

        IReadOnlyList<string> reverted = StudioSizeIntentGuard.RevertGrowth(candidate, baseline);
        Assert.Equal(3, reverted.Count);
        Assert.Equal(340, candidate["defaultSize"]!["width"]!.GetValue<int>());
        Assert.Equal(380, candidate["defaultSize"]!["height"]!.GetValue<int>());
        Assert.Equal(300, candidate["minSize"]!["width"]!.GetValue<int>());
        Assert.Equal(380, candidate["minSize"]!["height"]!.GetValue<int>());

        string zhFeedback = StudioSizeIntentGuard.BuildFeedback(reverted, oneScreenConstraint: true, isChinese: true);
        Assert.Contains("尺寸放大已被撤销", zhFeedback, StringComparison.Ordinal);
        Assert.Contains("一屏内展示", zhFeedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Orchestrator_UnrequestedSizeGrowthToMaskOverflow_RevertsSizeAndInstructsLayoutFix()
    {
        using var temp = new TempDirectoryScope();
        const string overflowingBaseline = """
            {
              "schemaVersion": 1,
              "id": "custom.size-guard-e2e",
              "name": "Size Guard E2E",
              "defaultSize": { "width": 340, "height": 180 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "spacing": 12, "children": ["t1", "t2", "t3", "t4", "t5", "t6", "t7"] },
                "t1": { "type": "Text", "text": "Line 1" },
                "t2": { "type": "Text", "text": "Line 2" },
                "t3": { "type": "Text", "text": "Line 3" },
                "t4": { "type": "Text", "text": "Line 4" },
                "t5": { "type": "Text", "text": "Line 5" },
                "t6": { "type": "Text", "text": "Line 6" },
                "t7": { "type": "Text", "text": "Line 7" }
              }
            }
            """;

        var capturedBodies = new List<string>();
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, async (req, callIndex, ct) =>
        {
            capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (callIndex == 1)
            {
                // Round 1: tries to cheat by growing defaultSize.height from 180 to 520 instead of fixing layout!
                return SseResponse(
                    ("em_1", "edit_manifest", """{"patchRoot":{"defaultSize":{"width":340,"height":520}},"upsertElements":{"t1":{"type":"Text","text":"Line 1 Fixed"}}}"""),
                    ("fin_1", "finish_turn", """{"kind":"edit","reply":"Increased height.","changeSummary":"Grew height"}"""));
            }

            // Round 2: fixes layout properly with Scroll while keeping defaultSize 340x180!
            return SseResponse(
                ("em_2", "edit_manifest", """{"upsertElements":{"main":{"type":"Grid","rows":"*","children":["scroll_body"]},"scroll_body":{"type":"Scroll","row":0,"spacing":6,"children":["t1","t2","t3","t4","t5","t6","t7"]}}}"""),
                ("fin_2", "finish_turn", """{"kind":"edit","reply":"Moved items into Scroll.","changeSummary":"Fixed overflow via Scroll"}"""));
        }, out _);

        StudioTurnResult result = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: "[Target language: en-US]\nPlease repair all active diagnostics and interaction issues in the current widget bundle in one pass",
            currentManifestJson: overflowingBaseline,
            briefMarkdown: "Compact agenda card; fit on one screen without scrolling the outer desktop frame",
            uiLanguage: "en-US");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, capturedBodies.Count);
        Assert.Contains("Size growth reverted", capturedBodies[1], StringComparison.Ordinal);
        Assert.Contains("fix the layout instead", capturedBodies[1], StringComparison.Ordinal);

        Assert.NotNull(result.ParseResult?.Manifest);
        Assert.Equal(340, result.ParseResult!.Manifest!.DefaultSize.Width);
        Assert.Equal(180, result.ParseResult.Manifest.DefaultSize.Height);
        Assert.True(result.GetGateOutcome()?.SizeGrowthReverted);
    }

    [Fact]
    public async Task ContextCompactor_AndOrchestrator_SlimRepairPrompt_ReducesCharsWhileKeepingBriefWorkspaceDiagnosticsAndSummary()
    {
        const string manifestJson = """
            {
              "schemaVersion": 1,
              "id": "custom.slim-repair",
              "name": "Slim Repair",
              "defaultSize": { "width": 360, "height": 260 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["title"] },
                "title": { "type": "Text", "text": "${$i18n.title}" },
                "orphan_a": { "type": "Text", "text": "Detached A" },
                "orphan_b": { "type": "Text", "text": "Detached B" }
              }
            }
            """;
        const string logicJs = "export function onInit(ctx) { ctx.state.ready = true; }";
        const string briefMarkdown = "## Purpose\nCompact hardware monitor that fits on one screen.\n## Confirmed\n- Keep single-screen compact height";

        var localeEntries = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "Monitor" };
        for (int i = 0; i < 60; i++)
        {
            localeEntries[$"extra_key_{i:D2}"] = $"Long localized copy string number {i} for dashboard telemetry label";
        }
        var locales = new CustomWidgetLocaleCatalog(
            new CustomWidgetLocaleMeta(1, "en-US", new Dictionary<string, string>()),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["en-US"] = localeEntries
            });

        var chatHistory = new List<StudioChatMessage>();
        for (int t = 1; t <= 4; t++)
        {
            chatHistory.Add(new StudioChatMessage
            {
                Id = $"u{t}",
                Role = "user",
                Kind = "prompt",
                Text = $"Historical user turn {t}: " + new string('u', 420)
            });
            chatHistory.Add(new StudioChatMessage
            {
                Id = $"a{t}",
                Role = "assistant",
                Kind = "edit",
                Text = t == 4
                    ? "Latest assistant summary: wired CPU/RAM telemetry header and compact row cards."
                    : $"Historical assistant turn {t}: " + new string('a', 420)
            });
        }

        const string repairPrompt =
            "[Target language: English (en-US)]\nPlease repair all active diagnostics and interaction issues in the current widget bundle in one pass:\n- $.elements.orphan_a: Orphan element\n- $.elements.orphan_b: Orphan element";

        IReadOnlyList<StudioChatMessage> slimMessages = StudioContextCompactor.SlimMessagesForTurn(chatHistory, repairPrompt);
        Assert.Single(slimMessages);
        Assert.Contains("Latest assistant summary", slimMessages[0].Text, StringComparison.Ordinal);

        string fullPrompt = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(
            userMessage: "Add GPU temperature sparkline and memory pressure badge",
            currentManifestJson: manifestJson,
            briefMarkdown: briefMarkdown,
            recentMessages: chatHistory,
            uiLanguage: "en-US",
            currentLogicJs: logicJs,
            currentLocales: locales,
            useNativeTools: true);

        string slimPrompt = StudioContextCompactor.BuildSlimRepairUserPrompt(
            userMessage: repairPrompt,
            currentManifestJson: manifestJson,
            briefMarkdown: briefMarkdown,
            recentMessages: chatHistory,
            uiLanguage: "en-US",
            currentLogicJs: logicJs,
            currentLocales: locales);

        Assert.Contains("fits on one screen", slimPrompt, StringComparison.Ordinal);
        Assert.Contains("\"custom.slim-repair\"", slimPrompt, StringComparison.Ordinal);
        Assert.Contains("export function onInit", slimPrompt, StringComparison.Ordinal);
        Assert.Contains("[ElementGraphOrphanElement] ×2", slimPrompt, StringComparison.Ordinal);
        Assert.Contains("orphan_a, orphan_b", slimPrompt, StringComparison.Ordinal);
        Assert.Contains("Latest assistant summary: wired CPU/RAM telemetry header", slimPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Historical user turn 1", slimPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Historical assistant turn 1", slimPrompt, StringComparison.Ordinal);

        Assert.True(
            slimPrompt.Length < (int)(fullPrompt.Length * 0.65),
            $"Expected slim repair prompt ({slimPrompt.Length} chars) to be <65% of full co-creation prompt ({fullPrompt.Length} chars).");
        Assert.True(
            StreamingTurnAccumulator.EstimateTokenCount(slimPrompt) < StreamingTurnAccumulator.EstimateTokenCount(fullPrompt));

        // Verify RunStudioTurnAsync actually sends the slimmed prompt over the wire for synthetic repair prompts.
        using var temp = new TempDirectoryScope();
        string? wireBody = null;
        CustomWidgetAiGeneratorService generator = CreateStubGenerator(temp, async (req, _, ct) =>
        {
            wireBody = await req.Content!.ReadAsStringAsync(ct);
            return SseResponse(
                ("em_1", "edit_manifest", """{"removeElements":["orphan_a","orphan_b"]}"""),
                ("fin_1", "finish_turn", """{"kind":"edit","reply":"Removed unused orphans.","changeSummary":"Cleaned unused elements"}"""));
        }, out _);

        StudioTurnResult turnResult = await generator.RunStudioTurnAsync(
            providerId: "glm",
            userMessage: repairPrompt,
            currentManifestJson: manifestJson,
            briefMarkdown: briefMarkdown,
            recentMessages: chatHistory,
            currentLogicJs: logicJs,
            currentLocales: locales,
            uiLanguage: "en-US");

        Assert.True(turnResult.Success, turnResult.ErrorMessage);
        Assert.NotNull(wireBody);
        Assert.Contains("Slim Repair Mode", wireBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("Historical user turn 1", wireBody!, StringComparison.Ordinal);
    }

    [Fact]
    public void TurnDoneQualitySuffix_ReportsDistinctResidualBlockingAndOutcomeCounters()
    {
        Assert.Equal(" residualBlocking=0", StudioAiTurnOrchestrator.FormatTurnDoneQualitySuffix(null));

        var outcome = new StudioTurnGateOutcome(
            ResidualBlocking: 3,
            ResidualSoft: 1,
            ResidualSummary: "layout.grid_cell_collision ×3: a, b, c",
            Score: "invalid=0 blocking=3 regressions=3 soft=1 overflowPx=0",
            BaselineScore: "invalid=0 blocking=0 regressions=0 soft=0 overflowPx=0",
            WorseThanBaseline: true,
            Rollbacks: 2,
            DeterministicFixes: ["reattached [x@0] to #hdr.children"],
            SizeGrowthReverted: true);

        Assert.Equal(
            " residualBlocking=3 worseThanBaseline=True rollbacks=2 autoFixes=1 sizeReverted=True",
            StudioAiTurnOrchestrator.FormatTurnDoneQualitySuffix(outcome));
    }
}
