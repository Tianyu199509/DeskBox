using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class StudioEditToolsAndProviderTests
{
    [Fact]
    public void UpsertElements_DefaultShallowMerge_PreservesOmittedStructuralAndSiblingProperties()
    {
        string baselineJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        var engine = new StudioWorkspaceEngine(baselineJson);

        bool parsed = StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "main": { "padding": "12" },
                "hdr_title": { "text": "Updated Workbench Header" },
                "col_tasks": { "tone": "accent" }
              }
            }
            """,
            out StudioFlatManifestEditRequest? req,
            out string? parseErr);

        Assert.True(parsed, parseErr);
        StudioWorkspaceOpResult opRes = engine.ApplyFlatManifestEdit(req!);
        Assert.True(opRes.Succeeded, opRes.ErrorMessage);

        JsonObject elements = engine.ManifestRoot!["elements"]!.AsObject();
        JsonObject main = elements["main"]!.AsObject();
        Assert.Equal("Grid", main["type"]?.GetValue<string>());
        Assert.Equal("Auto,*,Auto", main["rows"]?.GetValue<string>());
        Assert.Equal("*,*,*", main["columns"]?.GetValue<string>());
        Assert.Equal("12", main["padding"]?.GetValue<string>());
        Assert.Equal(
            ["header_bar", "col_tasks", "col_metrics", "col_world", "footer_bar"],
            main["children"]!.AsArray().Select(static x => x!.GetValue<string>()).ToArray());

        JsonObject hdrTitle = elements["hdr_title"]!.AsObject();
        Assert.Equal("Updated Workbench Header", hdrTitle["text"]?.GetValue<string>());
        Assert.Equal("subtitle", hdrTitle["style"]?.GetValue<string>());
        Assert.Equal(0, hdrTitle["column"]?.GetValue<int>());

        JsonObject colTasks = elements["col_tasks"]!.AsObject();
        Assert.Equal("accent", colTasks["tone"]?.GetValue<string>());
        Assert.Equal(1, colTasks["row"]?.GetValue<int>());
        Assert.Equal(0, colTasks["column"]?.GetValue<int>());
        Assert.Equal(7, colTasks["children"]!.AsArray().Count);
    }

    [Fact]
    public void UpsertElements_ReplaceAndUnsetMetaKeys_BehaveDeterministicallyAndStripMetaKeys()
    {
        string baselineJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        StudioWorkspaceEngine.BuildManifestPromptSection(baselineJson, isChinese: false, forceExpanded: true);
        var engine = new StudioWorkspaceEngine(baselineJson);

        // 1) $unset deletes targeted keys (including deliberate structural key removal) and strips $unset
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "tasks_row0_label": {
                  "text": "Compact Label",
                  "$unset": ["maxLines", "width"]
                },
                "footer_bar": {
                  "$unset": ["columnSpan"]
                },
                "brand_new_chip": {
                  "$replace": true,
                  "type": "Badge",
                  "text": "NEW",
                  "tone": "emerald",
                  "$unset": ["obsoleteProp"]
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? unsetReq,
            out _);

        StudioWorkspaceOpResult unsetRes = engine.ApplyFlatManifestEdit(unsetReq!);
        Assert.True(unsetRes.Succeeded, unsetRes.ErrorMessage);

        JsonObject elements = engine.ManifestRoot!["elements"]!.AsObject();
        JsonObject row0Label = elements["tasks_row0_label"]!.AsObject();
        Assert.Equal("Compact Label", row0Label["text"]?.GetValue<string>());
        Assert.Equal("caption", row0Label["style"]?.GetValue<string>());
        Assert.False(row0Label.ContainsKey("maxLines"));
        Assert.False(row0Label.ContainsKey("width"));
        Assert.False(row0Label.ContainsKey("$unset"));

        JsonObject footerBar = elements["footer_bar"]!.AsObject();
        Assert.False(footerBar.ContainsKey("columnSpan"));
        Assert.False(footerBar.ContainsKey("$unset"));

        // 2) "$replace": true performs full replacement (dropping omitted non-structural keys) and strips "$replace"
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "tasks_row1_label": {
                  "$replace": true,
                  "type": "Text",
                  "text": "Freshly Replaced"
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? replaceReq,
            out _);

        StudioWorkspaceOpResult replaceRes = engine.ApplyFlatManifestEdit(replaceReq!);
        Assert.True(replaceRes.Succeeded, replaceRes.ErrorMessage);

        JsonObject row1Label = elements["tasks_row1_label"]!.AsObject();
        Assert.Equal("Freshly Replaced", row1Label["text"]?.GetValue<string>());
        Assert.False(row1Label.ContainsKey("style"));
        Assert.False(row1Label.ContainsKey("color"));
        Assert.False(row1Label.ContainsKey("width"));
        Assert.False(row1Label.ContainsKey("$replace"));

        string serialized = engine.GetManifestJson()!;
        Assert.DoesNotContain("\"$replace\"", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("\"$unset\"", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolSchema_And_BlockEnvelopeNormalizers_DocumentAndApplyShallowMergeSemantics()
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            StudioToolTransport.WriteOpenAiToolsArray(writer);
            writer.WriteEndObject();
        }

        using JsonDocument toolsDoc = JsonDocument.Parse(ms.ToArray());
        JsonElement tools = toolsDoc.RootElement.GetProperty("tools");
        Assert.Equal(7, tools.GetArrayLength());

        JsonElement editTool = tools.EnumerateArray()
            .Single(static t => t.GetProperty("function").GetProperty("name").GetString() == StudioToolTransport.ToolEditManifest)
            .GetProperty("function");
        string upsertDesc = editTool
            .GetProperty("parameters")
            .GetProperty("properties")
            .GetProperty("upsertElements")
            .GetProperty("description")
            .GetString()!;
        Assert.Contains("SHALLOW MERGE", upsertDesc, StringComparison.Ordinal);
        Assert.Contains("$replace", upsertDesc, StringComparison.Ordinal);
        Assert.Contains("$unset", upsertDesc, StringComparison.Ordinal);

        // Fenced deskbox-manifest-edit block applies shallow merge without dropping container children/columns
        string baseline = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        const string baselineLogicJs =
            """
            export function onInit(ctx) {
              ctx.computed.footerSummary = "Ready";
              for (const col of ["tasks", "metrics", "world"]) {
                for (let r = 0; r < 6; r++) {
                  ctx.computed[`${col}Value${r}`] = String(r);
                  ctx.computed[`${col}Trend${r}`] = "+1";
                }
              }
            }
            export function refreshAll(ctx) {}
            """;
        const string fencedResponse =
            """
            ```deskbox-meta
            { "kind": "edit", "reply": "Updated title and padding.", "changeSummary": "Update header" }
            ```
            ```deskbox-manifest-edit
            {
              "upsertElements": {
                "main": { "padding": "12" },
                "hdr_title": { "text": "Merged via Fenced Block" }
              }
            }
            ```
            """;

        StudioTurnResult turnRes = StudioTurnResponseParser.ParseStudioTurnResponse(
            fencedResponse,
            currentLogicJs: baselineLogicJs,
            currentManifestJson: baseline,
            runOnInitDryRun: true);
        Assert.True(turnRes.Success, turnRes.ErrorMessage);
        using JsonDocument updatedDoc = JsonDocument.Parse(turnRes.ManifestJson);
        JsonElement updatedMain = updatedDoc.RootElement.GetProperty("elements").GetProperty("main");
        Assert.Equal("*,*,*", updatedMain.GetProperty("columns").GetString());
        Assert.Equal(5, updatedMain.GetProperty("children").GetArrayLength());
        Assert.Equal(
            "Merged via Fenced Block",
            updatedDoc.RootElement.GetProperty("elements").GetProperty("hdr_title").GetProperty("text").GetString());
    }

    [Fact]
    public void StructuralLossGuard_RejectsDroppingProtectedKeysAndEmbedsCurrentElementJson()
    {
        string baselineJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        StudioWorkspaceEngine.BuildManifestPromptSection(baselineJson, isChinese: false, forceExpanded: true);
        var engine = new StudioWorkspaceEngine(baselineJson);

        // Attempt "$replace": true on main Grid while omitting "columns" and "rows"
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "main": {
                  "$replace": true,
                  "type": "Grid",
                  "padding": "12",
                  "children": ["header_bar", "col_tasks", "col_metrics", "col_world", "footer_bar"]
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? badMainReq,
            out _);

        StudioWorkspaceOpResult badMainRes = engine.ApplyFlatManifestEdit(badMainReq!);
        Assert.False(badMainRes.Succeeded);
        Assert.Contains("columns", badMainRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("rows", badMainRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Current JSON of #main:", badMainRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("\"Auto,*,Auto\"", badMainRes.ErrorMessage, StringComparison.Ordinal);

        // Workspace was rolled back cleanly
        Assert.Equal("8", engine.ManifestRoot!["elements"]!["main"]!["padding"]?.GetValue<string>());

        // Attempt "$replace": true on col_metrics dropping "row" and "column"
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "col_metrics": {
                  "$replace": true,
                  "type": "Card",
                  "tone": "accent",
                  "children": ["metrics_title", "metrics_row0", "metrics_row1", "metrics_row2", "metrics_row3", "metrics_row4", "metrics_row5"]
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? badColReq,
            out _);

        StudioWorkspaceOpResult badColRes = engine.ApplyFlatManifestEdit(badColReq!);
        Assert.False(badColRes.Succeeded);
        Assert.Contains("row", badColRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("column", badColRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Current JSON of #col_metrics:", badColRes.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OrphanGuard_RejectsShrinkingChildrenOrOrphaningDescendantsOnRemove_AllowsReparentOrFullSubtreeRemoval()
    {
        string baselineJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        var engine = new StudioWorkspaceEngine(baselineJson);

        // 1) Shrinking main.children without removing or re-parenting col_world is rejected with #main JSON
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "main": {
                  "children": ["header_bar", "col_tasks", "col_metrics", "footer_bar"]
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? shrinkReq,
            out _);

        StudioWorkspaceOpResult shrinkRes = engine.ApplyFlatManifestEdit(shrinkReq!);
        Assert.False(shrinkRes.Succeeded);
        Assert.Contains("col_world", shrinkRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Current JSON of #main:", shrinkRes.ErrorMessage, StringComparison.Ordinal);

        // 2) Re-parenting footer_text from footer_bar into header_bar in the same batch succeeds
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "header_bar": {
                  "children": ["hdr_title", "hdr_refresh", "footer_text"]
                },
                "footer_bar": {
                  "children": []
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? reparentReq,
            out _);

        StudioWorkspaceOpResult reparentRes = engine.ApplyFlatManifestEdit(reparentReq!);
        Assert.True(reparentRes.Succeeded, reparentRes.ErrorMessage);

        // 3) Deleting container #col_tasks without its descendants is rejected and names orphaned descendants
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "removeElements": ["col_tasks"]
            }
            """,
            out StudioFlatManifestEditRequest? orphanRemReq,
            out _);

        StudioWorkspaceOpResult orphanRemRes = engine.ApplyFlatManifestEdit(orphanRemReq!);
        Assert.False(orphanRemRes.Succeeded);
        Assert.Contains("tasks_title", orphanRemRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("tasks_row0", orphanRemRes.ErrorMessage, StringComparison.Ordinal);
        Assert.NotNull(engine.ManifestRoot!["elements"]!["col_tasks"]);

        // 4) Deleting #header_bar together with all its current children succeeds and cleans main.children
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "removeElements": ["header_bar", "hdr_title", "hdr_refresh", "footer_text"]
            }
            """,
            out StudioFlatManifestEditRequest? cleanRemReq,
            out _);

        StudioWorkspaceOpResult cleanRemRes = engine.ApplyFlatManifestEdit(cleanRemReq!);
        Assert.True(cleanRemRes.Succeeded, cleanRemRes.ErrorMessage);
        Assert.DoesNotContain(
            "header_bar",
            engine.ManifestRoot!["elements"]!["main"]!["children"]!.AsArray().Select(static x => x!.GetValue<string>()));
    }

    [Fact]
    public void ReadBeforeWrite_FoldedManifest_RejectsBlindReplaceTrue_AttachesCurrentJson_AndAllowsRetryOrReadWorkspace()
    {
        string reproJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        string promptSection = StudioWorkspaceEngine.BuildManifestPromptSection(reproJson, isChinese: false);
        Assert.Contains("Container & Layout Topology", promptSection, StringComparison.Ordinal);

        var engine = new StudioWorkspaceEngine(reproJson);
        Assert.False(engine.IsElementSeenInFull("tasks_row3_label"));

        // 1) Blind "$replace": true on folded leaf is rejected with its full current JSON attached
        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "tasks_row3_label": {
                  "$replace": true,
                  "type": "Text",
                  "text": "Blindly Overwritten"
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? blindReplaceReq,
            out _);

        StudioWorkspaceOpResult rejected = engine.ApplyFlatManifestEdit(blindReplaceReq!);
        Assert.False(rejected.Succeeded);
        Assert.Contains("was not shown to you this turn", rejected.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Current JSON of #tasks_row3_label:", rejected.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Metric label number 3 for tasks", rejected.ErrorMessage, StringComparison.Ordinal);

        // Because the error echoed #tasks_row3_label in full, an immediate informed retry is now permitted
        Assert.True(engine.IsElementSeenInFull("tasks_row3_label"));
        StudioWorkspaceOpResult retryOk = engine.ApplyFlatManifestEdit(blindReplaceReq!);
        Assert.True(retryOk.Succeeded, retryOk.ErrorMessage);

        // 2) Calling read_workspace(section="node", nodePath="#metrics_row2_label") marks that element seen in full
        Assert.False(engine.IsElementSeenInFull("metrics_row2_label"));
        string nodeRead = engine.ReadWorkspace(new StudioReadWorkspaceRequest("node", "#metrics_row2_label", MaxDepth: 3));
        Assert.Contains("Metric label number 2 for metrics", nodeRead, StringComparison.Ordinal);
        Assert.True(engine.IsElementSeenInFull("metrics_row2_label"));

        StudioToolTransport.TryParseEditManifestArgs(
            """
            {
              "upsertElements": {
                "metrics_row2_label": {
                  "$replace": true,
                  "type": "Text",
                  "text": "Read Then Replaced",
                  "style": "caption"
                }
              }
            }
            """,
            out StudioFlatManifestEditRequest? readFirstReq,
            out _);

        StudioWorkspaceOpResult readFirstRes = engine.ApplyFlatManifestEdit(readFirstReq!);
        Assert.True(readFirstRes.Succeeded, readFirstRes.ErrorMessage);

        // 3) Newly created elements in the same session can be replaced freely
        StudioToolTransport.TryParseEditManifestArgs(
            """{ "upsertElements": { "session_new_badge": { "type": "Badge", "text": "v1" } } }""",
            out StudioFlatManifestEditRequest? createReq,
            out _);
        Assert.True(engine.ApplyFlatManifestEdit(createReq!).Succeeded);

        StudioToolTransport.TryParseEditManifestArgs(
            """{ "upsertElements": { "session_new_badge": { "$replace": true, "type": "Badge", "text": "v2", "tone": "accent" } } }""",
            out StudioFlatManifestEditRequest? replaceNewReq,
            out _);
        Assert.True(engine.ApplyFlatManifestEdit(replaceNewReq!).Succeeded);
    }

    [Fact]
    public void TopologyPreservingFolding_OnReproWorkbench_PreservesContainerStructureAndUnfoldsActiveDiagnostics()
    {
        string reproJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        Assert.True(StudioWorkspaceEngine.ShouldFoldManifest(reproJson));

        var activeDiags = new[]
        {
            new CustomWidgetValidationDiagnostic(
                "#world_row4_value.text",
                "Unknown token in world_row4_value",
                IsError: true)
        };

        string folded = StudioWorkspaceEngine.BuildManifestPromptSection(
            reproJson,
            isChinese: false,
            activeDiagnostics: activeDiags);

        // Container topology, tracks, coordinates, spans, orientation, and full child ID arrays stay visible
        Assert.Contains("\"main\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"rows\":\"Auto,*,Auto\"", folded, StringComparison.Ordinal);
        Assert.Contains("\"columns\":\"*,*,*\"", folded, StringComparison.Ordinal);
        Assert.Contains("\"header_bar\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"columnSpan\":3", folded, StringComparison.Ordinal);
        Assert.Contains("\"col_tasks\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"col_metrics\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"col_world\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"footer_bar\":", folded, StringComparison.Ordinal);
        Assert.Contains("\"orientation\":\"horizontal\"", folded, StringComparison.Ordinal);
        Assert.Contains("\"tasks_row5\"", folded, StringComparison.Ordinal);
        Assert.Contains("\"world_row5\"", folded, StringComparison.Ordinal);

        // Unfocused leaf text copy is folded out, keeping prompt budget compact
        Assert.DoesNotContain("Metric label number 3 for tasks", folded, StringComparison.Ordinal);
        Assert.True(folded.Length < reproJson.Length / 2, $"Expected compact folded prompt, got {folded.Length} vs raw {reproJson.Length}");

        // Element referenced by active diagnostic IS unfolded in full and marked seen-in-full
        Assert.Contains("Auto-Expanded Diagnostic Elements", folded, StringComparison.Ordinal);
        Assert.Contains("worldValue4", folded, StringComparison.Ordinal);
        var engine = new StudioWorkspaceEngine(reproJson);
        Assert.True(engine.IsElementSeenInFull("world_row4_value"));
    }

    [Fact]
    public void PatchManifestAndPathResolution_SupportHashId_ElementsPath_LegacyViewIndex_AndSuggestHashIdOnFailure()
    {
        string reproJson = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        var engine = new StudioWorkspaceEngine(reproJson);

        bool parsed = StudioToolTransport.TryParsePatchManifestArgs(
            """
            [
              { "op": "set", "path": "#hdr_title.text", "value": "Workbench v2" },
              { "op": "set", "path": "/#col_tasks/padding", "value": "14" },
              { "op": "set", "path": "$.elements.col_metrics.tone", "value": "accent" },
              { "op": "set", "path": "/elements/footer_text/color", "value": "accent" },
              { "op": "set", "path": "$.view.children[1].children[0].text", "value": "Tasks Column Heading" }
            ]
            """,
            out List<StudioManifestPathOp> ops,
            out string? parseErr);

        Assert.True(parsed, parseErr);
        StudioWorkspaceOpResult patchRes = engine.ApplyManifestPatch(ops);
        Assert.True(patchRes.Succeeded, patchRes.ErrorMessage);

        JsonObject elems = engine.ManifestRoot!["elements"]!.AsObject();
        Assert.Equal("Workbench v2", elems["hdr_title"]!["text"]?.GetValue<string>());
        Assert.Equal("14", elems["col_tasks"]!["padding"]?.GetValue<string>());
        Assert.Equal("accent", elems["col_metrics"]!["tone"]?.GetValue<string>());
        Assert.Equal("accent", elems["footer_text"]!["color"]?.GetValue<string>());
        Assert.Equal("Tasks Column Heading", elems["tasks_title"]!["text"]?.GetValue<string>());

        // Out-of-bounds legacy index fails atomically and suggests #elemId with nearest element ID
        StudioWorkspaceOpResult badIdxRes = engine.ApplyManifestPatch(
        [
            new StudioManifestPathOp("set", "$.view.children[99].text", JsonValue.Create("Nope"))
        ]);
        Assert.False(badIdxRes.Succeeded);
        Assert.Contains("#footer_bar", badIdxRes.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("upsertElements", badIdxRes.ErrorMessage, StringComparison.Ordinal);

        // patch_manifest tool alias normalizes to edit_manifest in streaming accumulator & block action parser
        var acc = new StreamingTurnAccumulator();
        acc.AppendToolCallDelta(0, "call_pm", "patch_manifest", """{"ops":[{"op":"set","path":"#hdr_title.text","value":"Via Alias"}]}""");
        IReadOnlyList<AiToolCallSpec> built = acc.BuildToolCalls();
        Assert.Single(built);
        Assert.Equal(StudioToolTransport.ToolEditManifest, built[0].Name);
    }

    [Fact]
    public void TruncatedWriteBundleSalvage_RecoversCompletedMultiColumnElements_AndReturnsEditManifestContinuationPrompt()
    {
        string fullManifest = StudioReproManifestFixture.BuildWorkbenchManifestJson();
        string fullWriteBundleArgs = JsonSerializer.Serialize(new
        {
            manifest = JsonNode.Parse(fullManifest)
        });

        // Cut mid-way inside col_world's rows (after main, header_bar, col_tasks, and col_metrics are already complete,
        // even though main.children at the top already referenced "col_world")
        int cutPos = fullWriteBundleArgs.IndexOf("\"world_row3\"", StringComparison.Ordinal);
        Assert.True(cutPos > 0);
        string truncatedArgs = fullWriteBundleArgs[..(cutPos + 18)];

        Assert.False(StudioToolTransport.TryParseWriteBundleArgs(
            truncatedArgs,
            out _,
            out _,
            out _,
            out _,
            out string? parseErr));
        Assert.Contains("edit_manifest", parseErr, StringComparison.Ordinal);

        bool salvaged = StudioWorkspaceEngine.TrySalvageWriteBundleDetails(truncatedArgs, out StudioSalvagedWriteBundleResult details);
        Assert.True(salvaged);
        Assert.Contains("main", details.SalvagedElementIds);
        Assert.Contains("header_bar", details.SalvagedElementIds);
        Assert.Contains("col_tasks", details.SalvagedElementIds);
        Assert.Contains("col_metrics", details.SalvagedElementIds);
        Assert.Contains("col_world", details.PrunedDanglingElementIds);
        Assert.Contains("edit_manifest", details.ContinuationPrompt, StringComparison.Ordinal);
        Assert.Contains("Do NOT re-emit a full `write_bundle`", details.ContinuationPrompt, StringComparison.Ordinal);

        CustomWidgetParseResult parseRes = CustomWidgetManifestParser.Parse(details.ManifestJson);
        Assert.NotNull(parseRes.Manifest);
        Assert.Empty(parseRes.Diagnostics.Where(static d => d.IsError));
    }

    [Fact]
    public void GoldenLayoutArchetypeScaffolds_ParseAndValidateWithZeroDiagnostics()
    {
        IReadOnlyList<CustomWidgetLayoutArchetypeScaffold> scaffolds = CustomWidgetCapabilityRegistry.LayoutArchetypeScaffolds;
        Assert.Contains(scaffolds, static s => s.Id == "multi-column-dashboard");
        Assert.Contains(scaffolds, static s => s.Id == "sidebar-and-content");
        Assert.Contains(scaffolds, static s => s.Id == "tabbed-workbench");

        foreach (CustomWidgetLayoutArchetypeScaffold scaffold in scaffolds)
        {
            CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(scaffold.GoldenManifestJson);
            Assert.True(
                parsed.Manifest is not null && parsed.Diagnostics.Count == 0,
                $"Scaffold '{scaffold.Id}' had parser diagnostics: {string.Join("; ", parsed.Diagnostics.Select(static d => $"{d.Path}: {d.Message}"))}");

            CustomWidgetParseResult validated = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
                scaffold.GoldenManifestJson,
                logicJs: null,
                locales: null,
                runOnInitDryRun: true,
                strictAuthoring: true);
            Assert.True(
                validated.Manifest is not null && validated.Diagnostics.Count == 0,
                $"Scaffold '{scaffold.Id}' had strict validator diagnostics: {string.Join("; ", validated.Diagnostics.Select(static d => $"{d.Path}: {d.Message}"))}");

            CustomWidgetHealthReport health = CustomWidgetHealthAnalyzer.AnalyzeHealth(
                scaffold.GoldenManifestJson,
                validated.Manifest!,
                storePayload: null);
            Assert.True(
                health.Issues.Count == 0,
                $"Scaffold '{scaffold.Id}' had health issues: {string.Join("; ", health.Issues.Select(static i => $"{i.Code}: {i.Message}"))}");
        }

        CustomWidgetLayoutArchetypeScaffold multiCol = scaffolds.Single(static s => s.Id == "multi-column-dashboard");
        using JsonDocument doc = JsonDocument.Parse(multiCol.GoldenManifestJson);
        JsonElement main = doc.RootElement.GetProperty("elements").GetProperty("main");
        Assert.Equal("Auto,*,Auto", main.GetProperty("rows").GetString());
        Assert.Equal("*,*,*", main.GetProperty("columns").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("elements").GetProperty("toolbar_row").GetProperty("columnSpan").GetInt32());
        Assert.Equal(3, doc.RootElement.GetProperty("elements").GetProperty("footer_bar").GetProperty("columnSpan").GetInt32());
    }

    [Fact]
    public void ProviderReasoningContentPassback_PreservesReasoningAcrossDeepSeekAndOpenAiCompatibleToolLoops()
    {
        var toolTurnWithReasoning = new AiChatTurnMessage[]
        {
            new(
                Role: "assistant",
                Content: string.Empty,
                ReasoningContent: "First inspect layout-and-overlays before writing Grid.",
                ToolCalls: [new AiToolCallSpec("call_1", StudioToolTransport.ToolInspectCapabilities, """{"ids":["layout-and-overlays"]}""")]),
            new(
                Role: "tool",
                Content: "[DeskBox Local Tool Result: inspectCapabilities]",
                ToolCallId: "call_1",
                ToolName: StudioToolTransport.ToolInspectCapabilities)
        };

        // 1) DeepSeek reasoner preserves non-empty reasoning_content AND emits "" when ReasoningContent is null even if includeThinkingParams=false
        CustomWidgetAiProviderPreset deepSeekPreset = AiProviderCatalog.FindProviderPreset("deepseek");
        var reasonerInvocation = new ResolvedAiInvocation(
            deepSeekPreset,
            "https://api.deepseek.com/chat/completions",
            "deepseek-reasoner",
            "sk-test",
            AiThinkingMode.Enabled,
            UsesCustomEndpoint: false);

        // Adaptive stage router keeps ThinkingMode.Enabled on Round 0 for DeepSeekModelSwap so orchestrator doesn't swap back to deepseek-chat
        AiThinkingMode adaptiveMode = StudioTurnStageRouter.ResolveAdaptiveStudioThinkingMode(
            reasonerInvocation,
            "Create a 3-column workbench",
            hasExistingManifest: false,
            targetNodePath: null,
            recentMessages: null,
            isPostMutationRound: false,
            thinkingParamsUnsupportedOnRoute: false);
        Assert.Equal(AiThinkingMode.Enabled, adaptiveMode);

        byte[] reasonerNullReasoningPayload = AiChatTransportClient.BuildChatRequestPayload(
            reasonerInvocation with { ThinkingMode = AiThinkingMode.Auto },
            systemPrompt: "sys",
            userPrompt: "build",
            stream: true,
            includeThinkingParams: false,
            isProbe: false,
            structuredTurns:
            [
                new AiChatTurnMessage(
                    Role: "assistant",
                    Content: string.Empty,
                    ReasoningContent: null,
                    ToolCalls: [new AiToolCallSpec("call_1", StudioToolTransport.ToolReadWorkspace, """{"section":"overview"}""")]),
                new AiChatTurnMessage(Role: "tool", Content: "ok", ToolCallId: "call_1", ToolName: StudioToolTransport.ToolReadWorkspace)
            ],
            includeStudioTools: true);

        using (JsonDocument rDoc = JsonDocument.Parse(reasonerNullReasoningPayload))
        {
            JsonElement assistantMsg = rDoc.RootElement.GetProperty("messages")[2];
            Assert.True(assistantMsg.TryGetProperty("reasoning_content", out JsonElement rc));
            Assert.Equal(string.Empty, rc.GetString());
        }

        // 2) Qwen / OpenAI-compatible custom thinking providers preserve non-empty reasoning_content across tool loops
        CustomWidgetAiProviderPreset customPreset = AiProviderCatalog.FindProviderPreset(AiProviderCatalog.CustomProviderId);
        var customThinkingInvocation = new ResolvedAiInvocation(
            customPreset,
            "https://relay.example.com/v1/chat/completions",
            "qwen3-coder-plus",
            "sk-test",
            AiThinkingMode.Enabled,
            UsesCustomEndpoint: true);

        byte[] customPayload = AiChatTransportClient.BuildChatRequestPayload(
            customThinkingInvocation,
            systemPrompt: "sys",
            userPrompt: "build",
            stream: true,
            includeThinkingParams: false,
            isProbe: false,
            structuredTurns: toolTurnWithReasoning,
            includeStudioTools: true);

        using (JsonDocument cDoc = JsonDocument.Parse(customPayload))
        {
            JsonElement assistantMsg = cDoc.RootElement.GetProperty("messages")[2];
            Assert.Equal(
                "First inspect layout-and-overlays before writing Grid.",
                assistantMsg.GetProperty("reasoning_content").GetString());
        }
    }

    [Fact]
    public async Task SendStudioStreamingRoundAsync_Http400MissingReasoningContent_RetriesWithReasoningContentAndCachesRoute()
    {
        var capturedBodies = new List<string>();
        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            using JsonDocument reqDoc = JsonDocument.Parse(body);
            JsonElement assistantMsg = reqDoc.RootElement.GetProperty("messages")[2];
            if (!assistantMsg.TryGetProperty("reasoning_content", out _))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"error":{"message":"The reasoning_content in the thinking mode must be passed back to the API","type":"invalid_request_error"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            const string sseOk =
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Verified.\",\"tool_calls\":[{\"index\":0,\"id\":\"call_fin\",\"type\":\"function\",\"function\":{\"name\":\"finish_turn\",\"arguments\":\"{\\\"kind\\\":\\\"answer\\\",\\\"reply\\\":\\\"Done\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseOk, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        var aiService = new DeskBoxAiService(httpClient: httpClient);
        CustomWidgetAiProviderPreset customPreset = AiProviderCatalog.FindProviderPreset(AiProviderCatalog.CustomProviderId);
        var resolved = new ResolvedAiInvocation(
            customPreset,
            "https://thinking-gateway.example.com/v1/chat/completions",
            "custom-gateway-v1",
            "sk-test",
            AiThinkingMode.Auto,
            UsesCustomEndpoint: true);

        var priorTurns = new AiChatTurnMessage[]
        {
            new(
                Role: "assistant",
                Content: string.Empty,
                ReasoningContent: null,
                ToolCalls: [new AiToolCallSpec("call_0", StudioToolTransport.ToolReadWorkspace, """{"section":"overview"}""")]),
            new(Role: "tool", Content: "overview", ToolCallId: "call_0", ToolName: StudioToolTransport.ToolReadWorkspace)
        };

        var requestBudget = new StudioRequestBudget(3);
        StudioStreamRoundOutcome round1 = await AiChatTransportClient.SendStudioStreamingRoundAsync(
            aiService,
            resolved,
            nativeSystemPrompt: "native-sys",
            blockSystemPrompt: "block-sys",
            userPrompt: "Inspect workspace",
            structuredTurns: priorTurns,
            includeStudioTools: true,
            isRepairRound: false,
            sw: Stopwatch.StartNew(),
            onProgress: null,
            cancellationToken: CancellationToken.None,
            allowAutoSynthesisThinking: true,
            requestBudget: requestBudget);

        Assert.True(round1.Success, round1.ErrorMessage);
        Assert.False(round1.RetriedWithoutTools);
        Assert.Equal(2, capturedBodies.Count);
        Assert.True(aiService.IsReasoningHistoryRequiredRoute(resolved));

        // Subsequent round on the same route includes reasoning_content on Attempt 0 (1 HTTP call, zero 400 retry)
        capturedBodies.Clear();
        StudioStreamRoundOutcome round2 = await AiChatTransportClient.SendStudioStreamingRoundAsync(
            aiService,
            resolved,
            nativeSystemPrompt: "native-sys",
            blockSystemPrompt: "block-sys",
            userPrompt: "Inspect workspace",
            structuredTurns: priorTurns,
            includeStudioTools: true,
            isRepairRound: false,
            sw: Stopwatch.StartNew(),
            onProgress: null,
            cancellationToken: CancellationToken.None,
            allowAutoSynthesisThinking: true,
            requestBudget: requestBudget);

        Assert.True(round2.Success, round2.ErrorMessage);
        Assert.Single(capturedBodies);

        Assert.Equal(0, requestBudget.Remaining);
        var exhausted = await AiChatTransportClient.SendStudioStreamingRoundAsync(aiService, resolved,
            "native-sys", "block-sys", "retry", priorTurns, true, true, Stopwatch.StartNew(), null,
            CancellationToken.None, requestBudget: requestBudget);
        Assert.False(exhausted.Success);
        Assert.Equal(Localized.T("CustomWidget.Workshop.Review.Budget"), exhausted.ErrorMessage);
        Assert.Single(capturedBodies);
    }

    [Fact]
    public void CustomWidgetMinimumSize_IsHostUnified_AndStudioStripsAiAuthoredMinSizeWhilePreservingDefaultSize()
    {
        // 1) Desktop window minimum size contract: ContentWidgetWindow must NOT clamp custom widgets by Manifest.MinSize;
        //    custom widgets share DeskBox's unified host minimum size (SettingsService.MinWidgetWidth/MinWidgetHeight = 25).
        string contentWindowCode = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"));
        Assert.DoesNotContain("Manifest.MinSize", contentWindowCode, StringComparison.Ordinal);

        // Studio stage preview resize also never clamps by Manifest.MinSize.
        string stageResizeCode = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Controls/Studio/StudioStageViewportController.HeaderAndResize.cs"));
        Assert.DoesNotContain("MinSize", stageResizeCode, StringComparison.Ordinal);

        // 2) Parser defaults omitted minSize to host floor (25x25) while keeping AI-authored defaultSize intact.
        const string manifestWithAiMinSize = """
            {
              "schemaVersion": 1,
              "id": "custom.ai-card",
              "name": "AI Card",
              "minSize": { "width": 480, "height": 420 },
              "defaultSize": { "width": 380, "height": 300 },
              "root": "main",
              "elements": {
                "main": { "type": "Stack", "children": ["t1"] },
                "t1": { "type": "Text", "text": "Hello" }
              }
            }
            """;

        var engine = new StudioWorkspaceEngine();
        StudioWorkspaceOpResult writeRes = engine.SetFullBundle(manifestWithAiMinSize, logicJs: null, deleteScript: false);
        Assert.True(writeRes.Succeeded, writeRes.ErrorMessage);
        Assert.Null(engine.ManifestRoot!["minSize"]);
        Assert.Equal(380, engine.ManifestRoot["defaultSize"]!["width"]!.GetValue<int>());
        Assert.Equal(300, engine.ManifestRoot["defaultSize"]!["height"]!.GetValue<int>());

        // 3) edit_manifest ignores patchRoot.minSize and ops on $.minSize while applying defaultSize & element edits cleanly.
        StudioWorkspaceOpResult editRes = engine.ApplyFlatManifestEdit(new StudioFlatManifestEditRequest(
            PatchRoot: new JsonObject
            {
                ["minSize"] = new JsonObject { ["width"] = 520, ["height"] = 460 },
                ["defaultSize"] = new JsonObject { ["width"] = 420, ["height"] = 340 }
            },
            Ops:
            [
                new StudioManifestPathOp("set", "$.minSize", new JsonObject { ["width"] = 600, ["height"] = 500 })
            ]));
        Assert.True(editRes.Succeeded, editRes.ErrorMessage);
        Assert.Null(engine.ManifestRoot["minSize"]);
        Assert.Equal(420, engine.ManifestRoot["defaultSize"]!["width"]!.GetValue<int>());
        Assert.Equal(340, engine.ManifestRoot["defaultSize"]!["height"]!.GetValue<int>());

        CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(engine.GetManifestJson()!);
        Assert.NotNull(parsed.Manifest);
        Assert.Equal((int)SettingsService.MinWidgetWidth, parsed.Manifest!.MinSize.Width);
        Assert.Equal((int)SettingsService.MinWidgetHeight, parsed.Manifest.MinSize.Height);
        Assert.Equal(420, parsed.Manifest.DefaultSize.Width);
        Assert.Equal(340, parsed.Manifest.DefaultSize.Height);

        // 4) Zero-token Studio metadata resize strips stale minSize and allows compact sizes down to host floor.
        string resizedJson = CustomWidgetManifestCompatibility.WithUpdatedMetadataJson(
            manifestWithAiMinSize,
            newDefaultSize: new CustomWidgetSizeSpec(120, 90));
        Assert.DoesNotContain("\"minSize\"", resizedJson, StringComparison.Ordinal);
        CustomWidgetManifest resizedManifest = CustomWidgetManifestParser.Parse(resizedJson).Manifest!;
        Assert.Equal(120, resizedManifest.DefaultSize.Width);
        Assert.Equal(90, resizedManifest.DefaultSize.Height);

        // 5) AI prompts explicitly forbid emitting minSize while keeping defaultSize for initial dimensions.
        string zhPrompt = CustomWidgetCapabilityRegistry.BuildTier0DirectoryPromptBlock(isChinese: true);
        string enPrompt = CustomWidgetCapabilityRegistry.BuildTier0DirectoryPromptBlock(isChinese: false);
        Assert.Contains("禁写 `minSize`", zhPrompt, StringComparison.Ordinal);
        Assert.Contains("never emit `minSize`", enPrompt, StringComparison.Ordinal);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
