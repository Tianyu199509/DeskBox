using System.Text.Json.Nodes;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioOpenAuthoringTests
{
    [Theory]
    [InlineData("几个人一起挑周末活动，点一下就能换个建议")]
    [InlineData("做成一张画，让我看出自己在哪")]
    [InlineData("把路程变成一个光环，让我看到当前位置在哪")]
    [InlineData("每点一下随机换一句我写过的话")]
    [InlineData("Click to rearrange my words")]
    public void AmbiguousInteractionDoesNotForceAnIncrementOrAPrototype(string prompt)
    {
        var goal = WidgetCreationIntent.Read(prompt);
        Assert.False(goal.Native.Counter);
        Assert.DoesNotContain("state.increment", goal.PrimitiveHint());
        Assert.Empty(CustomWidgetArchetypeCatalog.SelectPromptBlueprintBlock(null, prompt, true));
        Assert.Equal(StudioTurnIntent.Edit, StudioProcessTracePlanner.ResolveTurnIntent(prompt, false));
    }

    [Fact]
    public void OpenContractKeepsDrawingAndScriptToolsWhileExternalWorkRetainsDiscovery()
    {
        var contract = CustomWidgetTemplates.BuildScopedStudioPrompt("zh-CN",
            new(1, false, null, null, null, "", "", []), StudioToolScope.LocalAuthoring);
        Assert.Contains("ctx.collections.get", contract);
        Assert.Contains("elementsSource", contract);
        Assert.Contains("logicJs", contract);
        Assert.False(WidgetCreationIntent.CanUseLocalTools("请求 https://example.org 的数据", null, null));
        Assert.False(WidgetCreationIntent.CanUseLocalTools("调整显示效果", """{"sources":[]}""", null));
        Assert.False(WidgetCreationIntent.CanUseLocalTools("先问我", null, null));
        Assert.Equal(StudioTurnIntent.Answer, StudioProcessTracePlanner.ResolveTurnIntent("当前数据存在哪里？", true));
    }

    [Fact]
    public void RecoveredSkeletonCanBePatchedButCannotFinishAsARealWidget()
    {
        const string skeleton = """
            {"schemaVersion":1,"id":"custom.temp","name":"Incomplete","root":"main","elements":{
            "main":{"type":"Stack","children":["skeleton_placeholder"]},
            "skeleton_placeholder":{"type":"Text","text":"..."}}}
            """;
        var draft = new StudioWorkspaceEngine(skeleton, null, null);
        var (turn, _) = StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(draft, null, null, null, null, null, null,
            null, "zh-CN", null, true, false, "test", "model");
        Assert.False(turn.Success);
        Assert.Contains(turn.ParseResult!.Diagnostics, d => d.Code == "studio.incomplete_view");
    }

    [Fact]
    public void CanvasGridFollowsActualRepeatedGeometryAndLeavesIntentionalOverflowAlone()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.art","name":"Art","defaultSize":{"width":320,"height":250},
             "root":"scene","elements":{"scene":{"type":"Canvas","height":120,"viewBox":"0 0 120 120",
                "elementsSource":"${$computed.cells}"}},"script":{"entry":"logic.js","tickIntervalMs":0}}
            """;
        const string script = """
            export function onInit(ctx) {
                ctx.computed.cells=Array.from({length:40}, (_,i)=>({type:"rect",x:(i%10)*25,y:Math.floor(i/10)*20,width:18,height:18,fill:"#4280ff"}));
            }
            """;
        var workspace = new StudioWorkspaceEngine(raw, script, null);
        var (draft, _) = StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(workspace, null, null, null, null, null, null,
            null, "zh-CN", null, true, false, "test", "model");
        Assert.True(draft.Success, draft.ErrorMessage);
        Assert.Equal("0 0 245 122", draft.ParseResult!.Manifest!.View.ViewBox);
        var (edited, _) = StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(workspace, null, null, null, null, raw, script,
            null, "zh-CN", null, false, false, "test", "model");
        Assert.Equal("0 0 120 120", edited.ParseResult!.Manifest!.View.ViewBox);
        var (locked, _) = StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(workspace, null, null, null, null, null, null,
            null, "zh-CN", null, true, false, "test", "model", allowCanvasFit: false);
        Assert.Equal("0 0 120 120", locked.ParseResult!.Manifest!.View.ViewBox);
        var oneMark = script.Replace("length:40", "length:1");
        var check = CustomWidgetCompilerPipeline.Compile(raw, oneMark);
        Assert.Null(check.ValidationResult.InitialCanvasBounds);
    }

    [Fact]
    public void SideBySideIllustrationsUseTracksOnlyWhenTheyCannotFit()
    {
        const string raw = """
            {"defaultSize":{"width":280},"root":"row","elements":{
            "row":{"type":"Stack","orientation":"horizontal","children":["a","b"]},
            "a":{"type":"Canvas","height":100,"viewBox":"0 0 160 80"},
            "b":{"type":"Canvas","height":100,"viewBox":"0 0 160 80"}}}
            """;
        var nodes = JsonNode.Parse(StudioCanvasLayout.Fit(raw, null)!)!["elements"]!;
        Assert.Equal("*,*", nodes["row"]!["columns"]!.ToString());
        Assert.Equal("1", nodes["b"]!["column"]!.ToString());
        Assert.Null(StudioCanvasLayout.Fit(raw.Replace("280", "460"), null));
        Assert.Null(StudioCanvasLayout.Fit(raw.Replace("\"height\":100", "\"width\":70,\"height\":100"), null));
    }

    [Fact]
    public void Version162DraftSurvivesEditAndRoundTripWithoutNewMetadata()
    {
        // v1.6.2 stores the graph as a string and shares script and locale dictionaries by reference.
        const string manifest = """
            {"schemaVersion":1,"id":"custom.old","name":"Restored","root":"label","elements":{
            "label":{"type":"Text","text":"${$i18n.title}"}},"script":{"entry":"logic.js","tickIntervalMs":0}}
            """;
        const string logic = "export function onInit(ctx){ctx.computed.ready=true;}";
        var old = new JsonObject
        {
            ["schemaVersion"] = 2, ["selectedRevisionIndex"] = 0,
            ["scriptBlobs"] = new JsonObject { ["9a11b0207183412b"] = logic },
            ["localeBlobs"] = new JsonObject { ["7f020881102251ab"] = new JsonObject { ["title"]="老标题" } },
            ["revisions"] = new JsonArray(new JsonObject
            {
                ["revisionId"]="old", ["manifestJson"]=manifest, ["scriptRef"]="9a11b0207183412b",
                ["localeRefs"]=new JsonObject { ["zh-CN"]="7f020881102251ab" }
            })
        };
        var draft = Assert.IsType<StudioDraftSnapshot>(CustomWidgetStudioSessionStore.ParseDraftJson(old.ToJsonString()));
        var rev = Assert.Single(draft.Revisions);
        Assert.Null(rev.PreviewSettings);
        var bundle = new WidgetPreviewBundle(rev.ManifestJson, rev.LogicJs, rev.Locales);
        var picked = Assert.IsType<StudioPickedEdit>(StudioPickedEdit.Resolve(bundle, "#label", "zh-CN", []));
        var next = picked.Replace(bundle, "zh-CN", "新标题");
        var updated = rev with { Locales=next.Locales,
            ManifestSha256=CustomWidgetStudioSessionStore.ComputeManifestSha256(next.Manifest,next.Logic,next.Locales) };
        string raw = CustomWidgetStudioSessionStore.SerializeDraftJson(draft with { Revisions = [updated] });
        var saved = Assert.Single(CustomWidgetStudioSessionStore.ParseDraftJson(raw)!.Revisions);
        Assert.Equal("新标题", saved.Locales!.Locales["zh-CN"]["title"]);
        Assert.Equal(logic, saved.LogicJs);
        Assert.Equal(manifest, saved.ManifestJson);
    }
}
