using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class StudioVerificationTests
{
    private static readonly WidgetPreviewBundle Bundle = new("""
        {"schemaVersion":1,"name":"Demo","id":"custom.demo","root":"hero","elements":{"hero":{"type":"Text","text":"Hello"}}}
        """,null,null);
    private static readonly WidgetPreviewPlan Plan = new(0,0,"light",null,[],false,null,null);
    private static JsonObject Result() => new()
    {
        ["revision"]=Bundle.Revision,["measured"]=true,["complete"]=true,["status"]="passed",
        ["assertions"]=1,["steps"]=JsonNode.Parse("""[{"op":"click","ok":true},{"op":"assert","ok":true,"effectAssertion":true}]""")
    };

    [Fact]
    public void EvidenceBoundToRevisionInputAndMode()
    {
        var proof=StudioVerification.Read(Bundle,Plan,Result());
        Assert.Equal("passed",proof.Behavior);
        Assert.True(proof.Matches(Bundle,null,false));
        Assert.False(proof.Matches(Bundle,null,true));
        Assert.False(proof.Matches(Bundle,"""{"state":{"visible":true}}""",false));
        Assert.False(proof.Matches(Bundle with {Logic="export function init(){}"},null,false));
        Assert.False(proof.Matches(Bundle with {Manifest=Bundle.Manifest.Replace("Hello","Changed")},null,false));
        var result=Result();
        result["revision"]="stale";
        Assert.NotEqual("passed",StudioVerification.Read(Bundle,Plan,result).Behavior);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("blocked")]
    [InlineData("disputed")]
    [InlineData("unchanged")]
    [InlineData("missing_step")]
    public void NoPassOnMissingOrContradictoryEvidence(string state)
    {
        var report=Result();
        switch(state)
        {
            case "incomplete": report["complete"]=false; break;
            case "disputed": report["proposedFailure"]="mismatch"; break;
            case "blocked": report["status"]="blocked"; report["failure"]="blocked:http.request"; break;
            case "unchanged": report["steps"]![1]!["effectAssertion"]=false; break;
            case "missing_step": report["steps"]!.AsArray().RemoveAt(0); break;
        }
        Assert.Equal("unverified",StudioVerification.Read(Bundle,Plan,report).Behavior);
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
    }

    [Fact]
    public void LateFailureOverridesEarlierPassAndCannotBorrowAnotherPath()
    {
        var report=Result();
        report["steps"]!.AsArray().Add(JsonNode.Parse("""{"op":"assert","ok":false,"reason":"state_mismatch"}"""));
        report["independentCheck"]=Result();
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        Assert.NotEqual("passed",StudioVerification.Read(Bundle,Plan,report).Behavior);
        report["failure"]="state_mismatch";
        report["status"]="failed";
        Assert.Equal("failed",StudioVerification.Read(Bundle,Plan,report).Behavior);
    }

    [Fact]
    public void IsolatedMetricsVaryOnlyAfterSampleAndNeverReadTheClipboard()
    {
        var manifest = new CustomWidgetManifest { Sources = [new("systemMetrics",100),new("clipboard"),new("httpJson")] };
        var data=new WidgetPreviewFixtures(manifest,"en-US",DateTimeOffset.UnixEpoch);
        Assert.Equal(1000,data.SampleInterval);
        var initial=data.SystemMetrics!.CpuPercent;
        data.Advance(999);
        Assert.Equal(initial,data.SystemMetrics.CpuPercent);
        data.Advance(1000);
        Assert.NotEqual(initial,data.SystemMetrics.CpuPercent);
        Assert.Equal("Sample",data.Clipboard!.Text);
        Assert.Equal("isolated_no_live_data",data.Sources[2]!["mode"]!.ToString());
        Assert.False(new WidgetPreviewRuntime{Fixtures=data}.Check("http.request"));
        Assert.False(new WidgetPreviewRuntime{Fixtures=data}.Check("file.writeText"));
    }

    [Fact]
    public void NavigationStartsAtAReachableOpenerAndDoesNotInferFromAnOrphanCycle()
    {
        CustomWidgetNodeSpec Open(string id,string target) => new(){Type="Button",Id=id,Popover=target};
        CustomWidgetNodeSpec Panel(string id,CustomWidgetNodeSpec child) =>
            new(){Type="Popover",Id=id,PopoverId=id,Children=[new(){Type="Stack",Id=id+"Body",Children=[child]}]};
        var manifest = new CustomWidgetManifest
        {
            View = Open("start","one"), Popovers=[Panel("one",Open("nested","two")),Panel("two",new()),
                Panel("x",Open("loop","y")),Panel("y",Open("loop2","x"))]
        };
        Assert.Equal(["x","y"], WidgetPreviewDiscovery.MissingRoutes(manifest,null).ToArray());
        var steps=WidgetPreviewDiscovery.Paths(manifest,manifest.State,id=>id=="start",_=>null);
        Assert.Equal(["click","assert","dismiss","assert"],steps.Select(step=>step.Op).ToArray());
        Assert.Equal("oneBody",steps[1].Id);
        Assert.Empty(WidgetPreviewDiscovery.Paths(manifest,manifest.State,_=>false,_=>null));
        Assert.Empty(WidgetPreviewDiscovery.MissingRoutes(manifest,"ctx.dispatch({type:'popover.open',popoverId:id})"));
    }

    [Fact]
    public void TableWithExistingRowsAndNoAddButtonUsesARealEditableColumnAndReload()
    {
        var parsed=CustomWidgetManifestParser.Parse("""
          {"schemaVersion":1,"id":"custom.entries","name":"Entry","root":"board",
           "collections":{"data":{"maxItems":20}},"elements":{"board":{"type":"Table","collection":"data","allowAdd":false,
           "columns":[{"key":"slot","header":"Slot","editable":false},{"key":"label","header":"Label","editable":true}]}}}
          """);
        var manifest=parsed.Manifest!;
        var row=new CustomWidgetRecord();
        row.Fields["label"]="existing";
        var steps=WidgetPreviewDiscovery.Paths(manifest,manifest.State,_=>true,_=>row);
        Assert.Equal(["table_edit","assert","reload","assert"],steps.Select(step=>step.Op).ToArray());
        Assert.Equal("label",steps[0].Args.GetProperty("field").GetString());
        Assert.Equal("existing",row.GetField("label"));
        Assert.Empty(WidgetPreviewDiscovery.Paths(manifest,manifest.State,_=>true,_=>null));
    }

    [Fact]
    public void SupportsMultiStepChecksAndDisallowsArbitraryChangedAssertions()
    {
        Assert.NotNull(StudioOutcomeChecks.Read("""{"checks":[{"op":"advance_time","ms":2000},{"op":"assert","id":"time","changed":true}]}"""));
        Assert.NotNull(StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"open"},{"op":"assert","id":"inside","visible":true}]}"""));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"assert","id":"inside","changed":true}]}"""));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"go"},{"op":"assert","id":"inside","changed":false}]}"""));
        Assert.Null(StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"go"},{"op":"assert","id":"inside","changed":true,"text":"ignored"}]}"""));
    }

    [Fact]
    public void AZeroResultOnSampleDataIsNotARepairRequestByItself()
    {
        var warn=new CustomWidgetValidationDiagnostic("logic.js","sample",false,Code:"ScriptSampleDataZeroEffect");
        Assert.Empty(StudioHealthRepairPlanner.CollectIssues(null,[warn],true));
        Assert.Single(StudioHealthRepairPlanner.CollectIssues(null,[warn with { IsError=true }],true));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"collections":{}}""")]
    [InlineData("""{"state":{},"collections":{}}""")]
    public void EmptySampleEnvelopesAreNotFailedHydration(string sample)
    {
        Assert.Null(WidgetPreviewPlan.EffectiveSample(sample));
        Assert.True(StudioVerification.Read(Bundle,Plan,Result()).Matches(Bundle,sample,false));
        const string emptyRows = """{"collections":{"rows":[]}}""";
        Assert.Equal(emptyRows,WidgetPreviewPlan.EffectiveSample(emptyRows));
        Assert.Null(WidgetPreviewPlan.EffectiveSample(emptyRows,new CustomWidgetManifest()));
        Assert.True(StudioVerification.Read(Bundle,Plan,Result()).Matches(Bundle,emptyRows,false));
        var withRows = Bundle with { Manifest=Bundle.Manifest.Replace("\"root\":", "\"collections\":{\"rows\":{}},\"root\":") };
        Assert.Equal(emptyRows,WidgetPreviewPlan.EffectiveSample(emptyRows,CustomWidgetManifestParser.Parse(withRows.Manifest).Manifest!));
        var result=Result();
        result["revision"]=withRows.Revision;
        Assert.False(StudioVerification.Read(withRows,Plan,result).Matches(withRows,emptyRows,false));
    }

    [Fact]
    public void PreviewToolsPublishTheSameOperationAndAssertionFields()
    {
        static JsonObject Schema(bool checks)
        {
            using var stream = new MemoryStream();
            using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                if (checks) StudioOutcomeChecks.WriteSchema(writer);
                else WidgetPreviewPlan.WriteProperties(writer, false);
                writer.WriteEndObject();
            }
            return JsonNode.Parse(stream.ToArray())!.AsObject();
        }
        var tools=Schema(false);
        var steps=tools["steps"]!["items"]!;
        Assert.True(JsonNode.DeepEquals(steps,Schema(true)["checks"]!["items"]));
        Assert.Equal("string",steps["properties"]!["computed"]!["type"]!.ToString());
        Assert.Equal("boolean",steps["properties"]!["changed"]!["type"]!.ToString());
        Assert.Equal(WidgetPreviewPlan.StepLimit,tools["steps"]!["maxItems"]!.GetValue<int>());
        Assert.Null(tools["revision"]);
    }
}
