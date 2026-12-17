using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Windows.Foundation;
using Xunit;

namespace DeskBox.Tests;

public sealed class WidgetPreviewAgentTests
{
    private const string Demo = """
        {"schemaVersion":1,"id":"custom.trial","name":"Reader","state":{"count":"0","text":"","complete":"false"},
         "root":"band","elements":{
         "band":{"type":"Stack","orientation":"horizontal","children":["label","add","name","check","external"]},
         "label":{"type":"Text","text":"${state.count} pages","maxLines":1},
         "add":{"type":"Button","text":"+","onClick":{"type":"state.increment","key":"count","value":"1"}},
         "name":{"type":"Input","bind":"state.text"},
         "check":{"type":"CheckBox","bind":"state.complete"},
         "external":{"type":"Button","text":"Test","onClick":{"type":"state.set","key":"text","value":"one","then":[{"type":"clipboard.copy","value":"never"}]}}}}
        """;

    private static WidgetPreviewPlan Plan(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WidgetPreviewPlan.Parse(doc.RootElement);
    }

    private static PreviewStep Step(string json) => Plan("{\"steps\":[" + json + "]}").Steps.Single();

    [Theory]
    [InlineData("""{"width":150}""")]
    [InlineData("""{"theme":"blue"}""")]
    [InlineData("""{"steps":[{"op":"resize"}]}""")]
    [InlineData("""{"steps":[{"op":"click"}]}""")]
    [InlineData("""{"steps":[{"op":"toggle","id":"a","value":"true"}]}""")]
    [InlineData("""{"steps":[{"op":"assert","id":"a"}]}""")]
    [InlineData("""{"steps":[{"op":"assert","state":"a","id":"b","value":"abc"}]}""")]
    [InlineData("""{"steps":[{"op":"assert","id":"a","visible":false,"extra":1}]}""")]
    [InlineData("""{"steps":[{"op":"assert","collection":"rows","count":-1}]}""")]
    [InlineData("""{"steps":[{"op":"input","id":"a","value":{}}]}""")]
    [InlineData("""{"steps":[{"op":"command.run","id":"a"}]}""")]
    [InlineData("""{"steps":[{"op":"advance_time","ms":86400001}]}""")]
    [InlineData("""{"steps":[{"op":"drag","id":"list","from":0}]}""")]
    public void InvalidTestIsRejectedBeforeRendering(string json) =>
        Assert.Throws<ArgumentException>(() => Plan(json));

    [Fact]
    public void PlanIsBoundedAndIndependentOfSourceDocument()
    {
        string steps = string.Join(",", Enumerable.Repeat("""{"op":"assert","state":"count","value":1}""",24));
        var plan = Plan("{\"steps\":[" + steps + "]}");
        Assert.Equal(24, plan.Steps.Count);
        Assert.Equal("1", plan.Steps[0].Value);
        Assert.Throws<ArgumentException>(() => Plan("{\"steps\":[" + steps + ",{\"op\":\"reload\"}]}"));
    }

    [Theory]
    [InlineData("Grid","",true)]
    [InlineData("Stack",",\"orientation\":\"horizontal\"",true)]
    [InlineData("Stack","",false)]
    [InlineData("Button","",false)]
    public void BreakpointsAreOptInAndValidated(string type, string extra, bool valid)
    {
        var json = "{\"schemaVersion\":1,\"id\":\"custom.test\",\"name\":\"Trial\",\"root\":\"layout\",\"elements\":{\"layout\":{\"type\":\"" +
            type + "\"" + extra + ",\"collapseBelow\":360}}}";
        var result = CustomWidgetCompilerPipeline.Compile(json);
        Assert.Equal(valid ? 360 : 0, result.Manifest!.View.CollapseBelow);
        Assert.Equal(!valid, result.HardDiagnostics.Any(x => x.Code == "layout.invalid_breakpoint"));
        Assert.Equal(0, CustomWidgetManifestParser.Parse(Demo).Manifest!.View.CollapseBelow);
    }

    [Fact]
    public async Task TrialDispatch_UsesRealLocalHandlersAndBlocksNestedExternalActions()
    {
        using var vm = NewPreview();
        var nodes = vm.Manifest.EnumerateAllNodes().ToDictionary(n => n.Id!);
        async Task Run(string json)
        {
            var step = Step(json);
            Assert.Null(await WidgetPreviewRuntime.ActAsync(vm,step,nodes[step.Id!]));
        }
        await Run("""{"op":"click","id":"add"}""");
        Assert.Null(WidgetPreviewRuntime.CheckState(Step("""{"op":"assert","state":"count","value":1}"""),vm));
        Assert.Equal("state_mismatch",WidgetPreviewRuntime.CheckState(Step("""{"op":"assert","state":"count","value":2}"""),vm));
        await Run("""{"op":"input","id":"name","value":"Example"}""");
        Assert.Equal("Example",vm.State["text"]);
        await Run("""{"op":"toggle","id":"check"}""");
        Assert.Equal("true",vm.State["complete"]);
        Assert.Null(vm.PreviewRuntime!.Blocked);
        await Run("""{"op":"click","id":"external"}""");
        Assert.Equal("clipboard.copy",vm.PreviewRuntime.Blocked);
        using var isolated = NewPreview();
        Assert.Equal("0",isolated.State["count"]);
    }

    private static CustomWidgetViewModel NewPreview()
    {
        var settings = new SettingsService();
        var vm = new CustomWidgetViewModel(new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Custom },
            new LocalizationService(settings), isPreviewOnly:true)
        {
            PreviewRuntime = new WidgetPreviewRuntime(), IsUntrustedStagePreview = true, AllowPreviewHostStandIns = false
        };
        vm.ApplyPreviewBundle(Demo,null,preserveRuntimeData:false);
        return vm;
    }

    [Theory]
    [InlineData("todo.add")]
    [InlineData("clipboard.copy")]
    [InlineData("command.run")]
    [InlineData("file.writeText")]
    [InlineData("http.request")]
    [InlineData("collection.exportMarkdown")]
    [InlineData("audio.play")]
    [InlineData("system.control")]
    [InlineData("unknown")]
    public void HostEffectsAndUnknownActionsAreBlocked(string type)
    {
        var runtime = new WidgetPreviewRuntime();
        Assert.False(runtime.Check(type));
        Assert.Equal(type, runtime.Blocked);
        Assert.False(runtime.Check("state.set"));
    }

    [Fact]
    public void SuppressedFeedbackCueIsReportedButCannotAuthorizePlaybackOrChainedActions()
    {
        var trial = new WidgetPreviewRuntime();
        trial.CheckDispatched([new CustomWidgetActionSpec("audio.cue")], suppressPreviewSideEffects: true);
        Assert.Null(trial.Blocked);
        Assert.Contains("audio.cue", trial.SuppressedEffects);
        Assert.Empty(trial.Actions);
        Assert.False(trial.Check("audio.cue"));
        var chained = new WidgetPreviewRuntime();
        chained.CheckDispatched([new CustomWidgetActionSpec("audio.cue", Then: [new CustomWidgetActionSpec("system.control")])],
            suppressPreviewSideEffects: true);
        Assert.NotNull(chained.Blocked);
        var playback = new WidgetPreviewRuntime();
        playback.CheckDispatched([new CustomWidgetActionSpec("audio.play")], suppressPreviewSideEffects: true);
        Assert.Equal("audio.play", playback.Blocked);
    }

    [Fact]
    public void TrialRejectsMissingTargetsAndNeverInfersSuccessFromAnIncompleteTree()
    {
        var args = Step("""{"op":"assert","id":"note","visible":false}""").Args;
        Assert.Null(WidgetPreviewTrial.CheckNode(args,null,false));
        Assert.Equal("unmeasured", WidgetPreviewTrial.CheckNode(args,null,true));
        var box = WidgetPreviewInspection.Intersection(new Rect(5,30,100,60),new Rect(0,0,88,40));
        Assert.Equal(83,box.Width);
        Assert.Equal(10,box.Height);
        Assert.Equal(0,WidgetPreviewInspection.Intersection(new Rect(100,0,10,10),new Rect(0,0,50,50)).Width);
    }

    [Fact]
    public void RepairsStayInScopeAndCannotTradeOneDefectForAnother()
    {
        PreviewFinding clipped = new("layout.clipped","add","band","Clip", true);
        PreviewFinding trimmed = new("layout.trimmed","label","band","Trim");
        var patch = WidgetPreviewRunner.Suggest(Demo,[clipped],new Dictionary<string,PreviewNode>(),280)!.Value;
        Assert.Equal("band",Assert.Single(patch.Changes).Key);
        Assert.Equal(281,patch.Changes["band"]!["collapseBelow"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Demo)!["elements"]!["add"],JsonNode.Parse(patch.Json)!["elements"]!["add"]));
        Assert.Null(WidgetPreviewRunner.Suggest(patch.Json,[clipped],new Dictionary<string,PreviewNode>(),410));
        Assert.True(WidgetPreviewRunner.Improves([clipped,trimmed],[trimmed]));
        Assert.False(WidgetPreviewRunner.Improves([clipped,trimmed],[clipped with { Id="other" }]));
        Assert.False(WidgetPreviewRunner.Improves([trimmed],[trimmed]));
    }

    [Fact]
    public void GateOnlyUsesCompleteNativeEvidence()
    {
        var gate = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(true,false,false,null,StudioGateFacts.Empty);
        var report = JsonNode.Parse("""{"complete":false,"issues":[{"id":"add","blocking":true,"code":"layout.zero_size"}]}""")!.AsObject();
        Assert.Equal(gate,StudioAiTurnOrchestrator.ApplyNativeFindings(gate,report));
        report["complete"] = true;
        var check = StudioAiTurnOrchestrator.ApplyNativeFindings(gate,report);
        Assert.True(check.HasBlockingFailure);
        Assert.Contains("#add",check.PreflightFeedback);
        Assert.Equal(1,check.Facts!.PolicyBlockingCount);
    }

    [Fact]
    public void FailedBehaviorReplayBecomesARepairTarget()
    {
        var gate = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(true,false,false,null,StudioGateFacts.Empty);
        var report = JsonNode.Parse("""{"complete":true,"status":"failed","failure":"text_mismatch","steps":[{"op":"click","ok":true},{"op":"assert","id":"sum","ok":false,"reason":"text_mismatch"}]}""")!.AsObject();
        var result = StudioAiTurnOrchestrator.ApplyNativeFindings(gate,report);
        Assert.True(result.HasBlockingFailure);
        Assert.Contains("step 2",result.PreflightFeedback);
        Assert.Equal("sum",Assert.Single(Assert.Single(result.Facts!.BlockingGroups).SubjectIds));
        report["status"] = "blocked";
        Assert.Equal(gate,StudioAiTurnOrchestrator.ApplyNativeFindings(gate,report));
    }

    [Fact]
    public void RowAssertionsVerifyOrderAndValues()
    {
        using var vm = NewPreview();
        var entry = new CustomWidgetRecord();
        entry.Fields["name"] = "A";
        vm.CollectionsInternal["items"] = [entry];
        var step = Step("""{"op":"assert","collection":"items","index":0,"field":"name","value":"A"}""");
        Assert.Null(WidgetPreviewRuntime.CheckState(step,vm));
        entry.Fields["name"] = "B";
        Assert.Equal("record_field_mismatch",WidgetPreviewRuntime.CheckState(step,vm));
        Assert.Throws<ArgumentException>(() => Step("""{"op":"assert","collection":"items","index":0,"value":"B"}"""));
    }

    [Fact]
    public async Task McpTestRequiresStageAndCannotOverrideBridgeOperation()
    {
        foreach (string options in new[] { "{}", """{"stageId":"x","op":"todo.remove"}""", """{"stageId":"x","widgetId":"live"}""" })
        {
            string rpc = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_test_widget\",\"arguments\":" + options + "}}";
            using var response = JsonDocument.Parse((await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc, "unused"))!);
            Assert.True(response.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }
    }
}
