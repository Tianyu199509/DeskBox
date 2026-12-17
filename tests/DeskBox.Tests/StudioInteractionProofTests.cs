using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public class StudioInteractionProofTests
{
    [Theory]
    [InlineData(0,1,0,1,true)]
    [InlineData(0,1,2,3,false)]
    [InlineData(1,1,1,1,false)]
    [InlineData(1,2,1,3,false)]
    public void ChangesMustRepeatAndRestore(int a,int b,int c,int d,bool ok) =>
        Assert.Equal(ok,WidgetResponseProbe.Alternates(a,b,c,d));

    [Theory]
    [InlineData("5.00","5",true,true)]
    [InlineData("5.00","5",false,false)]
    [InlineData("17.01","17",true,false)]
    [InlineData("003","3",false,false)]
    [InlineData("17 kg","17",true,false)]
    [InlineData("NaN","0",true,false)]
    public void NumericEqualityDoesNotRelaxStringChecks(string actual,string expected,bool numeric,bool matches) =>
        Assert.Equal(matches,WidgetPreviewRuntime.SameValue(actual,expected,numeric));

    [Fact]
    public void UnrelatedHostActionDoesNotProveAProposedWorkflow()
    {
        static JsonObject Trial(string id) => new() { ["steps"]=new JsonArray(
            (JsonNode)new JsonObject { ["op"]="click", ["id"]=id, ["ok"]=true }) };
        Assert.False(StudioVerification.SharesAction(Trial("submit"),Trial("filter")));
        Assert.True(StudioVerification.SharesAction(Trial("commit"),Trial("commit")));
    }

    [Theory]
    [InlineData(402, "", true)]
    [InlineData(200, "insufficient_quota", true)]
    [InlineData(200, "invalid_api_key", true)]
    [InlineData(200, "stream interrupted", false)]
    public void TransportFailuresAreClassifiedWithoutReadingLocalizedMessages(int code,string detail,bool service) =>
        Assert.Equal(service,AiServiceFeedback.IsServiceFailure((System.Net.HttpStatusCode)code,detail));

    [Fact]
    public void HostChoosesInputsAndNeverTriesUnreachableControls()
    {
        var model=CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"id":"custom.range","name":"Range","state":{"position":1},"root":"slide",
              "elements":{"slide":{"type":"Slider","min":0,"max":10,"step":1,"bind":"state.position"}}}
            """).Manifest!;
        Assert.Null(WidgetResponseProbe.Create(model,model.State,_=>false,_=>true));
        var steps=WidgetResponseProbe.Create(model,model.State,_=>true,_=>true)!.Steps;
        Assert.Equal(4,steps.Count);
        Assert.All(steps,step=>Assert.Equal("input",step.Op));
        Assert.NotEqual(steps[0].Value,steps[1].Value);
        Assert.Equal(steps[0].Value,steps[3].Value);
        Assert.Equal(steps[1].Value,steps[2].Value);
    }

    [Fact]
    public void SubmitActionConnectsFieldsAcrossRowsButDoesNotIncludeAnUnrelatedFilter()
    {
        var model=CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"id":"custom.editor","name":"Editor","state":{"one":"","two":"","query":""},
             "root":"main","collections":{"items":{"maxItems":12}},"elements":{
             "main":{"type":"Stack","children":["filter","first","row"]},
             "row":{"type":"Stack","children":["second","save"]},
             "first":{"type":"Input","bind":"state.one","onSubmit":{"type":"script.run","fn":"save"}},
             "second":{"type":"Input","bind":"state.two"},
             "filter":{"type":"Input","bind":"state.query"},
             "save":{"type":"Button","text":"Save","onClick":{"type":"script.run","fn":"save"}}}}
            """).Manifest!;
        var plan=WidgetResponseProbe.Create(model,model.State,_=>true,_=>true)!;
        Assert.Equal(["first","second"],plan.Steps.Where(s=>s.Op=="input").Select(s=>s.Id));
        Assert.Equal("reload",plan.Steps.Last().Op);
    }

    [Fact]
    public void FailedCheckCannotBeDischargedByNewData()
    {
        var original=StudioOutcomeChecks.Read("""{"checks":[{"op":"click","id":"commit"},{"op":"assert","collection":"rows","count":1}]}""")!;
        var scene=StudioOutcomeChecks.Replay(null,original,null,true)!;
        var failed=JsonNode.Parse("""{"failure":"collection_count:0","steps":[{"op":"click","ok":true},{"op":"assert","ok":false}]}""")!.AsObject();
        var passed=JsonNode.Parse("""{"complete":true,"measured":true,"status":"passed"}""")!.AsObject();
        var budget=new StudioRequestBudget();
        budget.Trials.Observe(scene,failed,budget);
        var seeded=scene with {Sample="""{"collections":{"rows":[{}]}}"""};
        budget.Trials.Observe(seeded,passed,budget);
        Assert.True(budget.Trials.HasPending);
        var replay=budget.Trials.PendingReplay(seeded,passed)!;
        Assert.True(replay.ModelSequence);
        Assert.Null(replay.Sample);
        Assert.True(StudioTrialProgress.SameScene(scene,replay));
        budget.Trials.Observe(replay,passed,budget);
        Assert.False(budget.Trials.HasPending);
    }

    [Fact]
    public void RepeatedClippedCellsExtendDrawingButDecorativeBleedAloneDoesNot()
    {
        var model=CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"id":"custom.grid","name":"Drawing","root":"art",
             "elements":{"art":{"type":"Canvas","viewBox":"0 0 100 100","stretch":"fill","elementsSource":"${$computed.shapes}"}}}
            """).Manifest!;
        var shapes=new JsonArray();
        for(int i=0;i<16;i++) shapes.Add((JsonNode)new JsonObject
            {["kind"]="rect",["x"]=(i%4)*24,["y"]=(i/4)*28,["width"]=20,["height"]=21});
        Dictionary<string,JsonElement> Values()
        {
            using var doc=JsonDocument.Parse(shapes.ToJsonString());
            return new(){["shapes"]=doc.RootElement.Clone()};
        }
        Assert.Equal("0 0 102 107",StudioCanvasLayout.Measure(model,Values())!["art"]);
        for (int i=13;i<16;i++) shapes[i]!["x"]=0;
        Assert.Null(StudioCanvasLayout.Measure(model,Values()));
    }

    [Fact]
    public void ActionSchemaExposesSupportedPairedAndCanvasParameters()
    {
        using var bytes=new MemoryStream();
        using(var writer=new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            WidgetPreviewPlan.WriteSequence(writer,"steps",24,"trial");
            writer.WriteEndObject();
        }
        var schema=JsonNode.Parse(bytes.ToArray())!["steps"]!["items"]!["properties"]!;
        foreach(string field in new[]{"x","y","event","shapeId"}) Assert.NotNull(schema[field]);
    }
}
