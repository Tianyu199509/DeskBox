using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetFieldCorpusTests
{
    [Theory]
    [InlineData("余额 15 元",5,false)]
    [InlineData("余额 15.00 元",15,true)]
    [InlineData("-15",15,false)]
    [InlineData("3 × 5",5,false)]
    [InlineData("0.5",5,false)]
    public void NumberMeansOneCompleteReadout(string text,int expected,bool matches) =>
        Assert.Equal(matches,WidgetPreviewTrial.SingleNumber(text,expected));

    [Fact]
    public void CheckExpectedEffectRatherThanTrustingTheAction()
    {
        const string raw="""
            {"schemaVersion":1,"name":"Test","id":"custom.field","state":{"b":0},"root":"box",
            "elements":{"box":{"type":"Stack","children":["n","go"]},"n":{"type":"Text","text":"${state.b}"},
            "go":{"type":"Button","text":"Add","onClick":{"type":"state.increment","key":"b","value":1}}}}
            """;
        var m=CustomWidgetManifestParser.Parse(raw).Manifest!;
        var verify=WidgetFieldChecks.Build(m,raw,["inc:5"],null);
        var args=new JsonObject {["steps"]=verify.Steps};
        using var doc=JsonDocument.Parse(args.ToJsonString());
        var parsed=WidgetPreviewPlan.Parse(doc.RootElement);
        Assert.Contains(parsed.Steps,s=>s.Args.TryGetProperty("text",out var readout)&&readout.GetString()=="5");
        Assert.True(WidgetFieldChecks.IsLocal(m,raw));
        Assert.False(WidgetFieldChecks.IsLocal(m,raw.Replace("state.increment","external.open")));
    }
}
