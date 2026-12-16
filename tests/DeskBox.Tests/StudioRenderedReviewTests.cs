using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class StudioRenderedReviewTests
{
    [Fact]
    public void NewCorpusContainsThirtyDistinctPromptsAndNoAcceptanceHints()
    {
        var bank = JsonNode.Parse(File.ReadAllText(TestPaths.FromRepository("tests/DeskBox.Tests/Benchmarks/widget-see-30.json")))!.AsObject();
        var previous = new[] { "widget-open-8", "widget-open-30", "widget-open-transfer-4", "widget-field-50", "widget-transfer-12" }
            .Select(id => File.ReadAllText(TestPaths.FromRepository($"tests/DeskBox.Tests/Benchmarks/{id}.json"))).ToArray();
        Assert.Equal(30, bank.Count);
        var seen = new HashSet<string>();
        foreach (var (key, value) in bank)
        {
            Assert.Matches("^R[0-9]{2}$", key);
            var prompt = Assert.Single(value!.AsArray())!.GetValue<string>();
            Assert.InRange(prompt.Length, 3, 90);
            Assert.True(seen.Add(prompt));
            Assert.DoesNotContain(previous, text => text.Contains(prompt, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AReviewKeepsUserImagesAndOnlyDetachesTheGeneratedOnes()
    {
        var image = new AiChatImagePart("image/png", "AQID");
        var turns = new List<AiChatTurnMessage>
        {
            new("user", "NATIVE_OBSERVATION same prefix supplied by a user", Images: [image]),
            new("user", "NATIVE_OBSERVATION review", Images: [image]) { IsPreviewObservation=true }
        };
        Assert.True(StudioRenderEvidence.RemovePreviousImages(turns));
        Assert.Same(image, Assert.Single(turns[0].Images!));
        Assert.Null(turns[1].Images);
        Assert.False(StudioRenderEvidence.RemovePreviousImages(turns));
        Assert.False(StudioRenderEvidence.RejectedImage("Insufficient balance"));
        Assert.True(StudioRenderEvidence.RejectedImage("vision unsupported"));
    }

    [Fact]
    public void OnlyIsolatedLocalFirstDraftsAreEligibleForAutoScreenshots()
    {
        var local = new WidgetPreviewBundle("""{"elements":{"main":{"type":"Text","text":"Draft"}}}""", null,null);
        Assert.True(StudioRenderEvidence.AllowContent(true,false,null,local));
        Assert.False(StudioRenderEvidence.AllowContent(false,false,null,local));
        Assert.False(StudioRenderEvidence.AllowContent(true,true,null,local));
        Assert.False(StudioRenderEvidence.AllowContent(true,false,"{}",local));
        foreach (var marker in new[] { "ctx.env.sys", "file.open", "clipboard", "password", "https://example.org" })
            Assert.False(StudioRenderEvidence.AllowContent(true,false,null,local with {Logic=marker}));
    }

    [Fact]
    public void ImagesAreMeasuredAsSpatialEvidenceWithoutCallingAProvider()
    {
        var pixels = new byte[64*64*4];
        for (int i=0; i<pixels.Length; i+=4)
        {
            pixels[i+3] = 255;
            if (i / 4 % 64 >= 32) pixels[i] = pixels[i+1] = pixels[i+2] = 255;
        }
        string[] rows = new WidgetReferenceProfile(320,240,pixels).InkMap().Split('/');
        Assert.Equal(16,rows.Length);
        Assert.All(rows,row=>{ Assert.Equal(16,row.Length); Assert.NotEqual(row[0],row[^1]); });
        var evidence = new StudioRenderEvidence(true,true);
        Assert.True(evidence.Claim());
        Assert.False(evidence.Claim());
        Assert.True(evidence.Fresh().Claim());
        Assert.False(evidence.Measured);
        Assert.Null(evidence.Message(false).Images);
    }

    private static string Pair(string type) => WidgetFeatureRequirements.Stamp("""
        {"schemaVersion":1,"name":"Bounds","id":"custom.bounds","root":"pad",
         "state":{"a":0,"b":10},"elements":{"pad":{"type":"CONTROL",
           "min":0,"max":10,"step":0.5,"bind":"state.a","bindEnd":"state.b"}}}
        """.Replace("CONTROL",type));

    [Theory]
    [InlineData("RangeSlider", 2.5, 8)]
    [InlineData("XYPad", 8, 2.5)]
    public async Task ReplayAndPointerInputShareTheSameQuantizationAndOrdering(string type, double x, double y)
    {
        var raw=Pair(type);
        Assert.Equal("1.6.3",JsonNode.Parse(raw)!["minAppVersion"]!.ToString());
        using var vm = new CustomWidgetViewModel(new WidgetConfig {Id="ui-"+Guid.NewGuid().ToString("N"), WidgetKind=WidgetKind.Custom},
            new LocalizationService(new SettingsService()),isPreviewOnly:true)
            {PreviewRuntime=new WidgetPreviewRuntime(), IsUntrustedStagePreview=true, AllowPreviewHostStandIns=false};
        vm.ApplyPreviewBundle(raw,null,preserveRuntimeData:false);
        var node=vm.Manifest.View!;
        Assert.True(WidgetDualInput.Valid(node));
        var planned=WidgetPreviewAcceptance.Explore(vm.Manifest, _=>true);
        Assert.Equal("adjust", Assert.Single(planned).Op);
        using var doc = JsonDocument.Parse("""{"steps":[{"op":"adjust","id":"pad","x":0.81,"y":0.26}]}""");
        var step=Assert.Single(WidgetPreviewPlan.Parse(doc.RootElement).Steps);
        Assert.Null(await WidgetPreviewRuntime.ActAsync(vm,step,node));
        Assert.Equal(new WidgetDualInput(x,y),WidgetDualInput.Read(node,vm.CreateEvaluationContext()));
        Assert.Equal(new WidgetDualInput(0,10),WidgetDualInput.Snap(node,-1,200));
        Assert.Empty(WidgetPreviewAcceptance.Explore(vm.Manifest,_=>false));
    }

    [Theory]
    [InlineData("state.a")]
    [InlineData("settings.secret")]
    [InlineData("state.obj.key")]
    public void PairedInputsNeverAliasOrWriteSettings(string second)
    {
        string raw=Pair("RangeSlider").Replace("state.b",second);
        Assert.Contains(CustomWidgetManifestParser.Parse(raw).Diagnostics,d=>d.IsError && d.Code=="InvalidDualInput");
    }

    [Theory]
    [InlineData("event.arg", true)]
    [InlineData("ctx.event?.arg", true)]
    [InlineData("event.arg || ctx.args.option", false)]
    [InlineData("event.arg || event.value", false)]
    [InlineData("'event.arg'", false)]
    public void ScalarReaderGetsAnAliasOnlyForASingleNamedScalar(string expression, bool expected)
    {
        var doc = JsonNode.Parse("""
            {"elements":{"choose":{"type":"Button","onClick":{"type":"script.run","fn":"go","args":{"option":"B"}}}}}
            """)!.AsObject();
        string js = $"export function go(ctx,event){{ctx.state.selected={expression};}}";
        var action = doc["elements"]!["choose"]!["onClick"]!.AsObject();
        Assert.Equal(expected, CustomWidgetScriptValidator.AlignGeneratedArguments(doc,js));
        Assert.Equal(expected ? "B" : null,action["arg"]?.ToString());
        Assert.Equal("B",action["args"]!["option"]!.ToString());
        Assert.False(CustomWidgetScriptValidator.AlignGeneratedArguments(doc,js));
        action.Remove("arg");
        action["args"]!["second"]="C";
        Assert.False(CustomWidgetScriptValidator.AlignGeneratedArguments(doc,js));
    }

    [Fact]
    public void AFieldResetIsAnObservationNotASyntheticTestFailure()
    {
        var evidence=new StudioRenderEvidence(false,false);
        evidence.InputReverted("first","second");
        Assert.Contains("inputReview",evidence.Feedback());
        Assert.Contains("#first",evidence.Feedback());
        Assert.Contains("#second",evidence.Feedback());
        Assert.DoesNotContain("state_mismatch",evidence.Feedback());
    }

    [Fact]
    public async Task LocalPopoverReplayCannotOpenAWindowOrNavigateToAnArbitraryNode()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.popup","name":"Test","root":"open",
            "popovers":{"detail":{"root":"panel"}},
            "elements":{"open":{"type":"Button","text":"Open","popover":"detail"},
            "panel":{"type":"Stack","children":["done"]},
            "done":{"type":"Button","text":"Close","onClick":{"type":"popover.close","popoverId":"detail"},"popover":"detail"}}}
            """;
        using var vm = new CustomWidgetViewModel(new WidgetConfig {Id="trial-"+Guid.NewGuid().ToString("N"),WidgetKind=WidgetKind.Custom},
            new LocalizationService(new SettingsService()),isPreviewOnly:true)
            {PreviewRuntime=new WidgetPreviewRuntime(), IsUntrustedStagePreview=true, AllowPreviewHostStandIns=false};
        vm.ApplyPreviewBundle(raw,null,preserveRuntimeData:false);
        vm.PopoverCommandRequested += (_,_) => throw new InvalidOperationException("Unexpected window request.");
        var nodes=vm.Manifest.EnumerateAllNodes().Where(n=>n.Id is not null).ToDictionary(n=>n.Id!);
        using var doc=JsonDocument.Parse("""{"steps":[{"op":"click","id":"open"},{"op":"click","id":"done"},{"op":"dismiss"}]}""");
        var steps=WidgetPreviewPlan.Parse(doc.RootElement).Steps;
        Assert.Null(await WidgetPreviewRuntime.ActAsync(vm,steps[0],nodes["open"]));
        Assert.Equal("detail", vm.PreviewRuntime.ActivePopover);
        Assert.Null(await WidgetPreviewRuntime.ActAsync(vm,steps[1],nodes["done"]));
        Assert.Null(vm.PreviewRuntime.ActivePopover);
        Assert.Null(vm.PreviewRuntime.Blocked);
        vm.RequestPopoverCommand("open","panel");
        Assert.Null(vm.PreviewRuntime.ActivePopover);
        Assert.Equal("unknown_popover",vm.PreviewRuntime.Blocked);
        Assert.False(new WidgetPreviewRuntime().Check("file.open"));
    }

    [Fact]
    public void AnExploratoryGestureIsNotProofOfSuccessOrFailure()
    {
        var evidence=new StudioRenderEvidence(false,false) {Exploratory=true};
        var original=new StudioAiTurnOrchestrator.TwoTierGateEvaluation(true,false,false,null);
        var report=JsonNode.Parse("""{"measured":true,"complete":true,"failure":"not_visible","status":"failed"}""")!.AsObject();
        Assert.Equal(original,StudioAiTurnOrchestrator.ApplyObservedFindings(original,report,evidence));
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        evidence.Complete(report);
        Assert.Contains("not_visible",evidence.Feedback());
        Assert.Contains("exploratory",evidence.Feedback());
    }
}
