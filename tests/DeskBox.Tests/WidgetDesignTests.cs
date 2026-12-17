using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using Windows.Foundation;
using Xunit;

namespace DeskBox.Tests;

public sealed class WidgetDesignTests
{
    private const string Minimal = """
        {"schemaVersion":1,"id":"custom.notes","name":"Notes","root":"main",
         "elements":{"main":{"type":"Stack","children":["note"]},"note":{"type":"Text","text":"Hello"}}}
        """;
    private const string Styled = """
        {"schemaVersion":1,"id":"custom.notes","name":"Notes","root":"main",
         "design":{"accent":"violet","density":"compact","motion":"reduced","corners":"soft","surface":"subtle"},
         "elements":{"main":{"type":"Stack","spacing":"sm","padding":"lg","children":["note"]},"note":{"type":"Text","style":"bodyStrong","text":"Hello","margin":"xs"}}}
        """;

    [Fact]
    public void VisualMatrix_IsOptionalAndDoesNotAlterTheSteps()
    {
        using var doc=JsonDocument.Parse("""{"reviewMatrix":true,"steps":[{"op":"click","id":"add"}]}""");
        var plan=WidgetPreviewPlan.Parse(doc.RootElement);
        Assert.True(plan.ReviewMatrix);
        Assert.Single(plan.Steps);
        Assert.Contains(CustomWidgetDesign.ShortGuide,CustomWidgetTemplates.BuildStudioCoCreationUserPrompt("优化视觉和配色"));
    }

    [Fact]
    public void SemanticLengthsAndDefaults_AreCompatible()
    {
        var plain = CustomWidgetManifestParser.Parse(Minimal).Manifest!;
        Assert.Equal(CustomWidgetDesign.Default, plain.Design);
        Assert.Equal(1, plain.Design.SpaceScale);
        Assert.Equal((4d,6d,8d),plain.Design.Radius((4,6,8)));
        var report = CustomWidgetCompilerPipeline.Compile(Styled);
        Assert.False(report.HasHardErrors);
        var m = report.Manifest!;
        Assert.Equal(8, m.View.Spacing);
        Assert.Equal("16",m.View.Padding);
        Assert.Equal("4",Assert.Single(m.View.Children).Margin);
        Assert.Equal("violet",m.Design.ResolveAccent("accent"));
        Assert.Equal("danger",m.Design.ResolveAccent("danger"));
        Assert.Equal((0d,0d,0d),m.Design.Radius((0,0,0)));
        Assert.Equal((5d,8d,11d),m.Design.Radius((4,6,8)));
        Assert.True(m.Design.ReducedMotion);
        Assert.True(m.Design.SpaceScale < 1);
        Assert.Equal(8,CustomWidgetManifestParser.Parse(Styled.Replace("\"spacing\"","\"gap\"")).Manifest!.View.Spacing);
    }

    [Theory]
    [InlineData("violet", "unicorn")]
    [InlineData("compact", "tightest")]
    [InlineData("motion", "movement")]
    [InlineData("\"sm\"", "\"px8\"")]
    public void InvalidTokens_GetStrictAuthoringFeedbackButStillLoad(string from,string to)
    {
        var raw = Styled.Replace(from,to);
        Assert.NotNull(CustomWidgetManifestParser.Parse(raw).Manifest);
        Assert.Contains(CustomWidgetCompilerPipeline.Compile(raw).HardDiagnostics, d => d.Code == "design.invalid");
    }

    [Fact]
    public void InlineRoot_IsLiftedWithoutOverwritingExistingKeys()
    {
        var raw = """{"id":"custom.model","name":"Model","schemaVersion":1,"root":{"type":"Stack","children":["child"]},"elements":{"child":{"type":"Text","text":"ok"}}}""";
        var result = CustomWidgetCompilerPipeline.Compile(raw);
        Assert.False(result.HasHardErrors);
        Assert.Equal("widgetRoot",result.Manifest!.View.Id);
        Assert.Equal("child",Assert.Single(result.Manifest.View.Children).Id);
        var conflict = raw.Replace("\"Stack\"","\"Stack\",\"id\":\"child\"");
        var bad = CustomWidgetCompilerPipeline.Compile(conflict);
        Assert.Contains(bad.HardDiagnostics,d => d.Path == "$.root");
        Assert.True(CustomWidgetCompilerPipeline.Compile(raw.Replace("\"root\":{","\"root\":[{").Replace("]},\"elements\"",
            "]}],\"elements\"")).HasHardErrors);
    }

    [Theory]
    [InlineData("建立按钮，按钮ID为add，默认从0开始。","add")]
    [InlineData("Please keep button ID: markDone","markDone")]
    [InlineData("节点 ID = summary_2","summary_2")]
    public void PreservesNamedTargets(string prompt,string expected)
    {
        var names = WidgetElementRequirements.ReadPrompt(prompt);
        Assert.Equal(expected,Assert.Single(names));
        var manifest = CustomWidgetManifestParser.Parse(Minimal).Manifest!;
        Assert.Equal("element.required_id",Assert.Single(WidgetElementRequirements.Check(manifest,names)).Code);
        Assert.Empty(WidgetElementRequirements.Check(manifest,["note"]));
        Assert.Empty(WidgetElementRequirements.ReadPrompt("显示订单ID为123的物流记录"));
    }

    [Fact]
    public void ExplicitTargets_RepairOnlyUnambiguousFreshReferences()
    {
        var root = JsonNode.Parse(Minimal.Replace("\"note\"","\"txt_note\""))!.AsObject();
        Assert.True(WidgetElementRequirements.RestoreNamedKeys(root,["note"]));
        Assert.True(JsonNode.DeepEquals(root,JsonNode.Parse(Minimal)));
        var withScript = JsonNode.Parse(Minimal.Replace("\"note\"","\"txt_note\""))!.AsObject();
        withScript["script"] = new JsonObject { ["entry"]="logic.js" };
        Assert.False(WidgetElementRequirements.RestoreNamedKeys(withScript,["note"]));
        withScript.Remove("script");
        withScript["elements"]!["txt_note"]!["text"] = "See txt_note";
        Assert.False(WidgetElementRequirements.RestoreNamedKeys(withScript,["note"]));
        var conflict = JsonNode.Parse(Minimal.Replace("\"note\"","\"txt_note\""))!.AsObject();
        conflict["elements"]!["lbl_note"] = new JsonObject { ["type"]="Text" };
        Assert.False(WidgetElementRequirements.RestoreNamedKeys(conflict,["note"]));
    }

    [Fact]
    public void ExactRowGridGetsOneExplicitTrackOnlyWhenPlacementsAreUnambiguous()
    {
        const string json = """
            {"schemaVersion":1,"id":"custom.grid","name":"Example","root":"g","elements":{
             "g":{"type":"Grid","rows":"Auto,*","children":["title","body"]},
             "title":{"type":"Text","text":"Headline"},"body":{"type":"Text","text":"Body"}}}
            """;
        var normalized = CustomWidgetCompilerPipeline.Compile(json);
        Assert.Equal("*",normalized.Manifest!.View.Columns);
        foreach (string example in new[] {json.Replace("Auto,*","*"), json.Replace("\"Headline\"","\"Headline\",\"row\":0")})
        {
            var obj=JsonNode.Parse(example)!;
            Assert.False(StudioWorkspaceEngine.NormalizeImplicitGridTracks(obj["elements"]!["g"]!.AsObject(),obj["elements"]!.AsObject()));
        }
    }

    [Fact]
    public void ChangingTheAccent_PreservesOtherDesignKeys()
    {
        var engine = new StudioWorkspaceEngine(Styled);
        Assert.True(StudioToolTransport.TryParseEditManifestArgs("""
            {"patchRoot":{"design":{"accent":"cyan","surface":null}}}
            """,out var edit,out _));
        Assert.True(engine.ApplyFlatManifestEdit(edit!).Succeeded);
        var updated = CustomWidgetManifestParser.Parse(engine.GetManifestJson()!).Manifest!;
        Assert.Equal("cyan",updated.Design.Accent);
        Assert.Equal("default",updated.Design.Surface);
        Assert.Equal("compact",updated.Design.Density);
        Assert.Equal("soft",updated.Design.Corners);
        Assert.True(updated.Design.ReducedMotion);
        Assert.Equal("note",Assert.Single(updated.View.Children).Id);
    }

    [Fact]
    public void AdaptiveSingleRow_GetsDistinctCellsWithoutChangingOrdinaryOverlays()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.grid","name":"Layout","root":"g",
             "elements":{"g":{"type":"Grid","columns":"*","rows":"*","collapseBelow":300,"children":["a","b"]},
             "a":{"type":"Card","children":["at"]},"at":{"type":"Text","text":"One"},
             "b":{"type":"Card","children":["bt"]},"bt":{"type":"Text","text":"Two"}}}
            """;
        var report = CustomWidgetCompilerPipeline.Compile(raw);
        Assert.Equal("*,*",report.Manifest!.View.Columns);
        Assert.DoesNotContain(report.SoftDiagnostics,d=>d.Code=="layout.grid_cell_collision");
        var plain = CustomWidgetCompilerPipeline.Compile(raw.Replace("\"collapseBelow\":300,",""));
        Assert.Equal("*",plain.Manifest!.View.Columns);
        var positioned = CustomWidgetCompilerPipeline.Compile(raw.Replace("\"a\":{\"type\":", "\"a\":{\"column\":0,\"type\":"));
        Assert.Equal("*",positioned.Manifest!.View.Columns);
    }

    [Fact]
    public async Task McpDesignGuide_AndRequiredIds_AreExecutable()
    {
        async Task<string> Call(string name,object arguments)
        {
            string request = JsonSerializer.Serialize(new { id=1, jsonrpc="2.0", method="tools/call", @params=new { name, arguments } });
            using var doc = JsonDocument.Parse((await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(request,"unused-design-test"))!);
            return doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        string guide = await Call("deskbox_get_widget_spec",new { detail="design" });
        Assert.Equal(guide,await Call("deskbox_get_capability_spec",new {query="设计系统"}));
        string example = guide.Split('\n').Single(line=>line.StartsWith("{\"schemaVersion\""));
        Assert.False(CustomWidgetCompilerPipeline.Compile(example).HasHardErrors);
        var response = await Call("deskbox_validate_manifest",new {manifestJson=Minimal,requiredIds=new[]{"other"}});
        Assert.Contains("element.required_id",response);
        using var report = JsonDocument.Parse(response);
        Assert.False(report.RootElement.GetProperty("isValid").GetBoolean());
    }

    [Fact]
    public void LinearLight_AndAlphaCompositing_AreUsedForContrast()
    {
        var white = new WidgetVisualReview.Pixel(255,255,255,1);
        var black = new WidgetVisualReview.Pixel(0,0,0,1);
        Assert.Equal(21,WidgetVisualReview.Ratio(white.Luminance,black.Luminance),3);
        Assert.Equal(1,WidgetVisualReview.Ratio(white.Luminance,white.Luminance),3);
        var muted = new WidgetVisualReview.Pixel(0,0,0,0.5).Over(white);
        Assert.Equal(127.5,muted.R);
        Assert.InRange(WidgetVisualReview.Ratio(white.Luminance,muted.Luminance),3.95,4);
        Assert.False(CustomWidgetDesign.UseDarkInk(109,40,217));
        Assert.True(CustomWidgetDesign.UseDarkInk(167,139,250));
        Assert.False(CustomWidgetDesign.UseDarkInk(4,120,87));
    }

    [Fact]
    public void VisualReview_SpacingHierarchyAndContrast_AreScopedToPeers()
    {
        var check = new WidgetVisualReview();
        for (int i=0;i<4;i++)
            check.Samples.Add(new("t"+i,"Text","main",new Rect(i==1 ? 5 : 0,i*18,100,15),"body",12,400,
                i==0 ? 2 : 9, "solid-brush",false,false,false));
        check.Samples.Add(new("a","Button","main",new Rect(0,80,90,22),"body",12,400,null,"unavailable",true,true,false));
        check.Samples.Add(new("b","Button","main",new Rect(0,103,90,30),"body",12,400,null,"unavailable",true,true,false));
        check.Evaluate(new Dictionary<string,CustomWidgetNodeSpec>{["main"]=new(){Type="Stack"}},500);
        var codes = check.Findings.Select(x=>x.Code).ToHashSet();
        foreach (var code in new[] {"contrast","alignment","spacing","hierarchy","target","primary_actions","unused_space"})
            Assert.Contains(code,codes);
        var result = check.Json(true);
        Assert.Equal("review",result["status"]!.GetValue<string>());
        Assert.Equal(6,result["samples"]!.AsArray().Count);
        var gate = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(true,false,false,null,StudioGateFacts.Empty);
        var report = new JsonObject {["issues"]=new JsonArray(),["complete"]=true,["visualReview"]=result};
        var reviewed = StudioAiTurnOrchestrator.ApplyNativeFindings(gate,report);
        Assert.True(reviewed.HasSoftFailure);
        Assert.False(reviewed.HasBlockingFailure);
        Assert.Equal(2,reviewed.Facts!.SoftGroups.Count);
    }

    [Theory]
    [InlineData(257,105,true)]
    [InlineData(257,135,false)]
    [InlineData(200,72,false)]
    public void UnusedSpace_OnlyAdvisesOnLargeBottomGaps(double height, double lastEdge, bool expectAdvice)
    {
        var review = new WidgetVisualReview();
        for (int i=0;i<3;i++)
            review.Samples.Add(new($"line{i}","Text","main",new Rect(8,lastEdge-20*(3-i),100,20),
                "body",13,400,8,"solid-brush",false,false,false));
        review.Evaluate(new Dictionary<string,CustomWidgetNodeSpec>{["main"]=new(){Type="Stack"}},height);
        Assert.Equal(expectAdvice,review.Findings.Any(x=>x is { Code:"unused_space", Estimated:true }));
        var initial = new StudioAiTurnOrchestrator.TwoTierGateEvaluation(true,false,false,null,StudioGateFacts.Empty);
        var result = new JsonObject {["issues"]=new JsonArray(),["complete"]=true,["visualReview"]=review.Json(false)};
        Assert.Equal(initial,StudioAiTurnOrchestrator.ApplyNativeFindings(initial,result));
    }

    [Fact]
    public void VisualRepair_ChangesOnlyTheFlaggedNode()
    {
        string raw = Minimal.Replace("\"text\":\"Hello\"","\"text\":\"Hello\",\"color\":\"muted\"");
        var patch = WidgetPreviewRunner.SuggestVisual(raw,[new("contrast","note","hint","3:1")])!.Value;
        Assert.Equal("note",Assert.Single(patch.Changes).Key);
        Assert.Equal("default",patch.Changes["note"]!["color"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(raw)!["elements"]!["main"],JsonNode.Parse(patch.Json)!["elements"]!["main"]));
        Assert.Null(WidgetPreviewRunner.SuggestVisual(Minimal,[new("unused_space","note","hint","80%")]));
    }
}
