using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Windows.Foundation;

namespace DeskBox.Tests;

public sealed class StudioOutcomeChecksTests
{
    private const string Replay = """
        {"checks":[{"op":"input","id":"entry","value":"one"},{"op":"click","id":"save"},
        {"op":"reload"},{"op":"assert","collection":"items","index":0,"field":"label","value":"one"}],
        "theme":"dark","editor":{"id":"second"},"sampleData":{"state":{"flag":true}}}
        """;

    [Fact]
    public void ModelProposalsUseExistingLimitsAndNeverControlTheWorkspace()
    {
        var checks = StudioOutcomeChecks.Read(Replay);
        Assert.Equal(4, checks!.Count);
        var plan = StudioOutcomeChecks.Replay(null, checks, null, false)!;
        Assert.Equal("light", plan.Theme);
        Assert.Null(plan.Editor);
        Assert.Null(plan.Sample);
        Assert.True(plan.Proposed);
        var explicitPlan = plan with { Proposed = false };
        Assert.Same(explicitPlan, StudioOutcomeChecks.Replay(explicitPlan, checks, "{}", true));
        Assert.Null(StudioOutcomeChecks.Read(Replay.Replace("\"op\":\"reload\"", "\"op\":\"resize\",\"height\":500")));
        Assert.Null(StudioOutcomeChecks.Read(Replay[..^2]));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"a"},{"op":"assert","id":"a","visible":true}]}"""));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"reload"},{"op":"assert","state":"a","value":0}]}"""));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"run","id":"a"},{"op":"assert","state":"a","value":0}]}"""));
    }

    [Fact]
    public void ReadsOnlyClosedTopLevelScriptInACutOffBundle()
    {
        Assert.Equal("export function f(){}", StudioWorkspaceEngine.ReadCompletedScript(
            """{"logicJs":"export function f(){}","manifest":{"elements":{"""));
        Assert.Null(StudioWorkspaceEngine.ReadCompletedScript("""{"logicJs":"export function f(){"""));
        Assert.Null(StudioWorkspaceEngine.ReadCompletedScript("""{"manifest":{"logicJs":"example"},"x":"""));
        Assert.Null(StudioWorkspaceEngine.ReadCompletedScript("""{"logicJs":"one","logicJs":"two","x":"""));
    }

    [Fact]
    public void AGraphicIsRealContentAndDoesNotNeedAnOversizedCaption()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.scene","name":"Test","root":"stack","elements":{
              "stack":{"type":"Stack","children":["cap","surface"]},
              "cap":{"type":"Text","text":"Caption"},"surface":{"type":"Canvas","height":210,"viewBox":"0 0 200 210"}}}
            """;
        var view = new WidgetPreviewInspection();
        // The measured bounds of the illustration can exist without any text samples.
        foreach(var id in new[] { "cap", "surface" })
        {
            var bounds = new Rect(0,0,200, id == "cap" ? 15 : 210);
            view.Nodes[id] = new PreviewNode(id,id == "cap" ? "Text" : "Canvas","stack",bounds,bounds,true,true,true,false,"",false,false,0);
        }
        var reading=WidgetVisualPlanner.Read(CustomWidgetManifestParser.Parse(raw).Manifest!,view);
        Assert.Null(reading.Focal);
        Assert.True(reading.Occupancy > .6);
    }

    [Fact]
    public void ScriptInitializationHasPriorityOverSynthesizedInputDefaults()
    {
        const string template = """
            {"schemaVersion":1,"id":"custom.cold","name":"Cold","script":{"entry":"logic.js"},
             "state":{"keep":7},"root":"root","elements":{
             "root":{"type":"Stack","children":["flag","size","label"]},
             "flag":{"type":"Toggle","bind":"state.flag","title":"Option"},
             "size":{"type":"Slider","bind":"state.scale","min":1,"max":12},
             "label":{"type":"Input","bind":"state.label"}}}
            """;
        const string script = """
            export function onInit(ctx) {
              if (ctx.state.flag === undefined) ctx.state.flag = true;
              if (ctx.state.scale === undefined) ctx.state.scale = 8;
              if (ctx.state.label === undefined) ctx.state.label = "cold";
            }
            """;
        var wired = CustomWidgetManifestAutoFixer.AutoWireMissingCapabilities(template);
        Assert.Single(JsonNode.Parse(wired)!["state"]!.AsObject());
        using var vm = new CustomWidgetViewModel(new WidgetConfig { Id="test-"+Guid.NewGuid().ToString("N"),WidgetKind=WidgetKind.Custom },
            new LocalizationService(new SettingsService()),isPreviewOnly:true)
            { PreviewRuntime=new WidgetPreviewRuntime(),IsUntrustedStagePreview=true,AllowPreviewHostStandIns=false };
        vm.ApplyPreviewBundle(wired,script,preserveRuntimeData:false);
        Assert.Equal("true", vm.State["flag"]);
        Assert.Equal("8", vm.State["scale"]);
        Assert.Equal("cold", vm.State["label"]);
        vm.SetStateValueWithoutRebuild("state.label","edited",notifyLiveBindings:true);
        vm.ApplyPreviewManifestJson(wired,preserveRuntimeData:true);
        Assert.Equal("edited",vm.State["label"]);
        var plain = JsonNode.Parse(template)!.AsObject();
        plain.Remove("script");
        var local = JsonNode.Parse(CustomWidgetManifestAutoFixer.AutoWireMissingCapabilities(plain.ToJsonString()))!;
        Assert.Contains("scale", local["state"]!.AsObject().Select(kv=>kv.Key));
    }

    [Fact]
    public void OnlyNewDraftsRecoverUnambiguousStateReferencesAndDynamicContainers()
    {
        const string raw = """
            {"schemaVersion":1,"name":"Example","id":"custom.bind","root":"body",
             "state":{"example":"test","flag":true},"elements":{
              "body":{"type":"Stack","children":["edit","bound","literal","label","flow"]},
              "edit":{"type":"Input","value":"state.example"},
              "bound":{"type":"Toggle","bind":"state.flag","value":"state.example"},
              "literal":{"type":"TextArea","value":"state.undeclared"},
              "label":{"type":"Text","text":"state.example"},
              "flow":{"type":"Wrap","items":"rows","itemTemplate":"row"},
              "row":{"type":"Text","text":"${$item.text}"}}}
            """;
        var input = JsonNode.Parse(raw)!.AsObject();
        Assert.True(StudioWorkspaceEngine.NormalizeNewControlBindings(input));
        Assert.False(StudioWorkspaceEngine.NormalizeNewControlBindings(input));
        var nodes = input["elements"]!;
        Assert.Equal("state.example", nodes["edit"]!["bind"]!.ToString());
        Assert.Null(nodes["edit"]!["value"]);
        Assert.Equal("state.flag", nodes["bound"]!["bind"]!.ToString());
        Assert.Equal("state.undeclared", nodes["literal"]!["value"]!.ToString());
        Assert.Equal("state.example", nodes["label"]!["text"]!.ToString());
        Assert.Equal("ItemsWrap", nodes["flow"]!["type"]!.ToString());
        var original = new StudioWorkspaceEngine(raw);
        original.NormalizeDomInPlace();
        Assert.Null(original.ManifestRoot!["elements"]!["edit"]!["bind"]);
    }

    [Fact]
    public void RowActionsRequireAnExactRowAndCollectionPair()
    {
        static WidgetPreviewPlan Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return WidgetPreviewPlan.Parse(doc.RootElement);
        }
        Assert.Throws<ArgumentException>(()=>Parse("""{"steps":[{"op":"click","id":"a","collection":"entries"}]}"""));
        Assert.Throws<ArgumentException>(()=>Parse("""{"steps":[{"op":"click","id":"a","index":1}]}"""));
        Assert.Single(Parse("""{"steps":[{"op":"click","id":"a","index":1,"collection":"entries"}]}""").Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowMutationUsesTheRequestedRecordAndRejectsAnUnrelatedControl(bool filter)
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.row","name":"Row","root":"root",
            "collections":{"entries":{"maxItems":40,"seedItems":[{"label":"first"},{"label":"second"}]}},
            "elements":{"root":{"type":"Stack","children":["list","outside"]},
            "list":{"type":"List","items":"entries","itemTemplate":"delete"},
            "delete":{"type":"Button","text":"Remove","onClick":{"type":"collection.remove","collection":"entries","targetId":"${$item.id}"}},
            "outside":{"type":"Button","text":"Outside","onClick":{"type":"collection.clear","collection":"entries"}}}}
            """;
        using var vm = new CustomWidgetViewModel(new WidgetConfig {Id="test-"+Guid.NewGuid().ToString("N"),WidgetKind=WidgetKind.Custom},
            new LocalizationService(new SettingsService()),isPreviewOnly:true)
            {PreviewRuntime=new WidgetPreviewRuntime(), IsUntrustedStagePreview=true, AllowPreviewHostStandIns=false};
        var source = JsonNode.Parse(raw)!;
        if (filter) source["elements"]!["list"]!["filter"] = "${$item.label == 'second'}";
        vm.ApplyPreviewBundle(source.ToJsonString(), null, preserveRuntimeData:false);
        var graph = vm.Manifest.EnumerateAllNodes().ToDictionary(n => n.Id!);
        var click = WidgetPreviewAcceptance.ToStep(new JsonObject {["op"]="click",["id"]="delete",["collection"]="entries",["index"]=filter ? 0 : 1});
        Assert.Equal("ambiguous_row", await WidgetPreviewRuntime.ActAsync(vm, click, graph["outside"]));
        Assert.Equal(2,vm.Collections["entries"].Count);
        var keep = vm.Collections["entries"][0].Id;
        Assert.Null(await WidgetPreviewRuntime.ActAsync(vm, click, graph["delete"]));
        Assert.Equal(keep, Assert.Single(vm.Collections["entries"].Where(r=>!r.IsDeleted)).Id);
    }
}
