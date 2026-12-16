using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class StudioQualityTests
{
    [Theory]
    [InlineData(null, "", "string:")]
    [InlineData(null, "false", "string:false")]
    [InlineData(JsonValueKind.Undefined, "", "undefined:undefined")]
    [InlineData(JsonValueKind.String, "", "string:")]
    [InlineData(JsonValueKind.String, "false", "string:false")]
    [InlineData(JsonValueKind.True, "true", "boolean:true")]
    [InlineData(JsonValueKind.False, "false", "boolean:false")]
    [InlineData(JsonValueKind.Number, "0", "number:0")]
    [InlineData(JsonValueKind.Number, "-1.25", "number:-1.25")]
    public void ScriptBridgePreservesInputSemantics(JsonValueKind? kind, string input, string expected)
    {
        var script = CustomWidgetScriptEngine.Compile("""
            export function read(ctx,event){
                ctx.computed.seen = typeof ctx.event.value + ':' + String(event.value);
                ctx.computed.arg = ctx.event.arg;
            }
            """);
        Assert.True(script.IsSuccess, script.ErrorMessage);
        var execution = CustomWidgetScriptEngine.Execute(script.Compiled!, "read", new CustomWidgetScriptExecutionInput
        {
            CallKind = CustomWidgetScriptCallKind.UiEvent,
            Event = new CustomWidgetScriptEventPayload(Arg: "7", Value: input) { ValueKind = kind }
        });
        Assert.True(execution.IsSuccess, execution.ErrorMessage);
        Assert.Equal(expected, execution.Computed["seen"].GetString());
        Assert.Equal("7", execution.Computed["arg"].GetString());
    }

    [Fact]
    public void ExistingScriptOptionsSurviveSynchronization()
    {
        const string raw = """{"root":"label","script":{"typedEvents":false,"visualTick":true,"tickIntervalMs":200}}""";
        string next = CustomWidgetTemplates.SyncManifestScriptPropertyJson(raw, "export function onTick(ctx){}", true);
        var spec = JsonNode.Parse(next)!["script"]!;
        Assert.False(spec["typedEvents"]!.GetValue<bool>());
        Assert.True(spec["visualTick"]!.GetValue<bool>());
        Assert.Equal(200, spec["tickIntervalMs"]!.GetValue<int>());
        Assert.Equal("logic.js", spec["entry"]!.ToString());
        Assert.Equal(next, CustomWidgetTemplates.SyncManifestScriptPropertyJson(next, "export function onTick(ctx){}", true));
    }

    [Fact]
    public void LegacyTimerAndEventTypesDoNotChangeWithoutOptIn()
    {
        var graph = JsonNode.Parse(WidgetScriptOutcomeTests.Keypad())!.AsObject();
        graph["script"]!["tickIntervalMs"] = 26;
        var legacy = CustomWidgetManifestParser.Parse(graph.ToJsonString()).Manifest!.Script!;
        Assert.Equal(1000, legacy.TickIntervalMs);
        Assert.False(legacy.TypedEvents);
        Assert.False(legacy.VisualTick);
        graph["script"]!["typedEvents"] = true;
        graph["script"]!["visualTick"] = true;
        var next = CustomWidgetManifestParser.Parse(WidgetFeatureRequirements.Stamp(graph.ToJsonString())).Manifest!.Script!;
        Assert.Equal(100, next.TickIntervalMs);
        Assert.True(next.TypedEvents);
        Assert.True(next.VisualTick);
        Assert.Contains("script.visualTick", WidgetFeatureRequirements.Detect(graph));
        Assert.Contains("script.typedEvents", WidgetFeatureRequirements.Detect(graph));
    }

    [Theory]
    [InlineData("ctx.args.amount", true)]
    [InlineData("ctx.args?.amount", true)]
    [InlineData("ctx.args.amount || ctx.event.arg", false)]
    [InlineData("ctx.args.amount || ctx.args.label", false)]
    [InlineData("ctx.args[ctx.state.which]", false)]
    [InlineData("'ctx.args.amount'", false)]
    [InlineData("ctx.event.value", false)]
    public void OnlyUnambiguousArgumentsCanBeAligned(string expression, bool map)
    {
        var graph = JsonNode.Parse(WidgetScriptOutcomeTests.Keypad())!.AsObject();
        var first = graph["elements"]!["btn8"]!["onClick"]!;
        var explicitArgs = graph["elements"]!["btn7"]!["onClick"]!;
        explicitArgs["args"] = new JsonObject { ["amount"] = 8 };
        Assert.Equal(map, CustomWidgetScriptValidator.AlignGeneratedArguments(graph,
            $"export function handle(ctx){{ctx.state.result={expression};}}"));
        Assert.Equal("1", (map ? first["args"]!["amount"] : first["arg"])!.ToString());
        Assert.Equal(8, explicitArgs["args"]!["amount"]!.GetValue<int>());
    }

    [Fact]
    public void QuickJsRepairsOnlyIdenticalExportsAndReportsConflicts()
    {
        const string fn = "export function change(ctx){if(ctx.state.n){ ctx.state.n++; }}";
        string twice = fn + "\n" + fn;
        var repair = CustomWidgetScriptValidator.RemoveIdenticalDefinitions(twice);
        Assert.NotNull(repair);
        Assert.Equal(fn, repair.Trim());
        string conflict = fn + "\nexport function change(ctx){ctx.state.n--;}";
        Assert.Null(CustomWidgetScriptValidator.RemoveIdenticalDefinitions(conflict));
        var failure = CustomWidgetScriptEngine.Compile(conflict);
        Assert.False(failure.IsSuccess);
        Assert.Contains("change at lines 1, 2", CustomWidgetScriptValidator.DescribeDuplicateDeclarations(conflict, failure.ErrorMessage));
    }

    [Theory]
    [InlineData("""{"event":"item","shapeId":"leaf"}""", true)]
    [InlineData("""{"event":"up","x":0.1,"y":1}""", true)]
    [InlineData("""{"event":"item","x":0.1,"y":1}""", false)]
    [InlineData("""{"event":"move","x":0.8}""", false)]
    [InlineData("""{"event":"down","x":-1,"y":0.5}""", false)]
    [InlineData("""{"event":"click","x":0.1,"y":2}""", false)]
    [InlineData("""{"event":"down","x":0.1,"y":0.2,"shapeId":"a"}""", false)]
    public void CanvasReplayValidatesTargetAndCoordinates(string fields, bool valid)
    {
        var action = JsonNode.Parse(fields)!.AsObject();
        action["op"] = "canvas";
        action["id"] = "art";
        using var doc = JsonDocument.Parse(new JsonObject { ["steps"] = new JsonArray(action) }.ToJsonString());
        if (valid) Assert.Single(WidgetPreviewPlan.Parse(doc.RootElement).Steps);
        else Assert.Throws<ArgumentException>(() => WidgetPreviewPlan.Parse(doc.RootElement));
    }

    [Fact]
    public async Task ReplayingComputedItemsUsesTheRenderedIndex()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.options","name":"Options","root":"row",
            "script":{"entry":"logic.js"},"state":{"picked":""},
            "elements":{"row":{"type":"ItemsWrap","items":"${$computed.values}","itemTemplate":"use"},
            "use":{"type":"Button","text":"${$item.value}","onClick":{"type":"state.set","key":"picked","value":"${$item.value}"}}}}
            """;
        using var vm = new CustomWidgetViewModel(new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Custom },
            new LocalizationService(new SettingsService()), isPreviewOnly: true)
            { PreviewRuntime = new WidgetPreviewRuntime(), IsUntrustedStagePreview = true, AllowPreviewHostStandIns = false };
        vm.ApplyPreviewBundle(raw, "export function onInit(ctx){ctx.computed.values=['a','b'];}", preserveRuntimeData: false);
        var spec = vm.Manifest.EnumerateAllNodes().Single(n => n.Id == "use");
        var click = WidgetPreviewAcceptance.ToStep(new JsonObject
            { ["op"] = "click", ["id"] = "use", ["collection"] = "${$computed.values}", ["index"] = 1 });
        Assert.Null(await WidgetPreviewRuntime.ActAsync(vm, click, spec));
        Assert.Equal("b", vm.State["picked"]);
    }

    [Fact]
    public void DetectShadowedArrayWithoutRewritingNamedCollections()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.repeated","name":"Test","root":"list",
            "script":{"entry":"logic.js"},"collections":{"options":{"maxItems":20}},
            "elements":{"list":{"type":"ItemsWrap","items":"options","itemTemplate":"row"},
            "row":{"type":"Text","text":"${$item.value}"}}}
            """;
        const string logic = "export function onInit(ctx){ctx.state.options=[1,2,3];}";
        var result = CustomWidgetCompilerPipeline.Compile(raw, logic);
        Assert.Contains(result.ActionableSoftDiagnostics, d => d.Code == "script.empty_collection_binding");
        Assert.Equal("options", result.ValidationResult.Manifest!.View!.Items);
        var seeded = raw.Replace("\"maxItems\":20", "\"maxItems\":20,\"seedItems\":[{\"text\":\"real\"}]");
        Assert.DoesNotContain(CustomWidgetCompilerPipeline.Compile(seeded, logic).ActionableSoftDiagnostics,
            d => d.Code == "script.empty_collection_binding");
        Assert.DoesNotContain(CustomWidgetCompilerPipeline.Compile(raw, logic, strictAuthoring: false).ActionableSoftDiagnostics,
            d => d.Code == "script.empty_collection_binding");
    }

    [Theory]
    [InlineData("[]", true)]
    [InlineData("""[{"id":"first","root":"panel","title":"Title"}]""", true)]
    [InlineData("""[{"id":"a","root":"panel"},{"id":"A","root":"panel"}]""", false)]
    [InlineData("""[{"id":"a","root":"unknown"}]""", false)]
    [InlineData("""[{"id":"a","children":["panel"]}]""", false)]
    public void NormalizeFlatPopoversOnlyWhenLossless(string array, bool valid)
    {
        var graph = JsonNode.Parse("""{"elements":{"panel":{"type":"Text","text":"Hi"}}}""")!.AsObject();
        graph["popovers"] = JsonNode.Parse(array);
        var original = graph.DeepClone();
        Assert.Equal(valid, StudioWorkspaceEngine.NormalizeFlatPopovers(graph));
        if (!valid) Assert.True(JsonNode.DeepEquals(original, graph));
        else
        {
            var map = graph["popovers"]!.AsObject();
            if (map.Count > 0) Assert.Equal("Title", map["first"]!["title"]!.ToString());
            Assert.False(StudioWorkspaceEngine.NormalizeFlatPopovers(graph));
        }
    }

    [Fact]
    public void DiscussionIsReservedForRequestsForAPlan()
    {
        Assert.Equal(StudioTurnIntent.Edit, StudioProcessTracePlanner.ResolveTurnIntent("明天要选出活动方案，给我做个投票面板", false));
        Assert.Equal(StudioTurnIntent.Propose, StudioProcessTracePlanner.ResolveTurnIntent("做一个投票面板，先给我两种设计方案", false));
    }

    [Fact]
    public void LabelledFieldsReflowTogetherWithoutOverridingAnExplicitWidth()
    {
        const string raw = """
            {"elements":{
            "bar":{"type":"Stack","orientation":"horizontal","children":["left","right"]},
            "left":{"type":"Stack","children":["a","x"]},"right":{"type":"Stack","children":["b","y"]},
            "a":{"type":"Text","text":"Start"},"x":{"type":"NumberBox"},
            "b":{"type":"Text","text":"End"},"y":{"type":"NumberBox"}}}
            """;
        var fit = StudioCanvasLayout.Fit(raw, null);
        Assert.Equal("AdaptiveRow", JsonNode.Parse(fit!)!["elements"]!["bar"]!["type"]!.ToString());
        Assert.Null(StudioCanvasLayout.Fit(raw.Replace("\"type\":\"NumberBox\"", "\"type\":\"NumberBox\",\"width\":112"), null));
    }

    [Fact]
    public void NewNativeElementsComposeAndDeclareTheirRuntimeFloor()
    {
        const string raw = """
            {"schemaVersion":1,"name":"Studio","id":"custom.shapes","root":"body","elements":{
                "body":{"type":"Stack","children":["row","art","list"]},
                "row":{"type":"AdaptiveRow","children":["in","next"]},
                "in":{"type":"NumberBox"},"next":{"type":"Input"},
                "art":{"type":"ZStack","children":["dot","legend"]},
                "dot":{"type":"Circle","size":32,"fill":"#0088CD"},
                "legend":{"type":"Caption","text":"Legend"},
                "list":{"type":"ItemsWrap","items":"rows","itemTemplate":"mark"},
                "mark":{"type":"Icon","icon":"Heart"}
            },"collections":{"rows":{"maxItems":10}}}
            """;
        var stamped = WidgetFeatureRequirements.Stamp(raw);
        var root = JsonNode.Parse(stamped)!.AsObject();
        Assert.Equal("1.6.3",root["minAppVersion"]!.ToString());
        Assert.Equal(["layout.adaptiveRow","layout.itemsWrap","visual.caption","visual.icon","visual.shape"],
            WidgetFeatureRequirements.Detect(root));
        var parsed = CustomWidgetManifestParser.Parse(stamped);
        Assert.NotNull(parsed.Manifest);
        var children = parsed.Manifest.View!.Children;
        Assert.True(children[0].MeasureIntrinsicRow);
        Assert.True(children[0].CollapseBelow > 100);
        Assert.All(children[0].Children, child => Assert.Equal(1, child.Flex));
        var canvas = children[1].Children[0];
        Assert.Equal("Canvas", canvas.Type);
        Assert.Equal("circle", Assert.Single(canvas.Elements).Type);
        Assert.Equal("0 0 32 32", canvas.ViewBox);
        Assert.Equal("Caption", children[1].Children[1].Type);
        Assert.Equal("ItemsWrap", children[2].Type);
        Assert.Equal("Icon", children[2].ItemTemplate!.Type);
    }
}
