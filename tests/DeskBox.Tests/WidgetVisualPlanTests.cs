using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using Windows.Foundation;
using Xunit;

namespace DeskBox.Tests;

public sealed class WidgetVisualPlanTests
{
    private const string Plain = """
        {"schemaVersion":1,"id":"custom.read","name":"Read","defaultSize":{"width":280,"height":300},
        "state":{"n":0},"root":"main","elements":{"main":{"type":"Stack","children":["total","add"]},
        "total":{"type":"Text","text":"${state.n}"},"add":{"type":"Button","text":"+","onClick":{"type":"state.increment","key":"n","value":1}}}}
        """;

    [Fact]
    public void PlanAndAlternatives_PreserveStructureAndBehavior()
    {
        var m=CustomWidgetManifestParser.Parse(Plain).Manifest!;
        var view=new WidgetPreviewInspection();
        foreach(var id in new[]{"main","total","add"})
            view.Nodes[id]=new PreviewNode(id,"Text",null,new Rect(0,0,100,30),new Rect(0,0,100,30),true,true,true,false,"",false,false,0);
        var reading=WidgetVisualPlanner.Read(m,view);
        Assert.Equal("total",reading.Focal);
        Assert.Equal("add",reading.Primary);
        Assert.Equal(2,WidgetVisualPlanner.Deficits(reading));
        Assert.Equal(1,WidgetVisualPlanner.SparseFlow(reading with { Occupancy=0.36 }));
        Assert.Equal(0,WidgetVisualPlanner.SparseFlow(reading with { Occupancy=0.65 }));
        var candidates=WidgetVisualPlanner.Propose(Plain,reading,[],null).ToList();
        Assert.Equal(2,candidates.Count);
        Assert.NotEqual(candidates[0].Manifest,candidates[1].Manifest);
        foreach(var alternative in candidates)
        {
            var parsed=CustomWidgetCompilerPipeline.Compile(alternative.Manifest);
            Assert.False(parsed.HasHardErrors);
            Assert.Equal(m.DefaultSize,parsed.Manifest!.DefaultSize);
            Assert.Equal("state.increment",Assert.Single(parsed.Manifest.View.Children[1].OnClick).Type);
            Assert.Equal("accent",parsed.Manifest.View.Children[1].Variant);
            Assert.Equal("0",parsed.Manifest.State["n"]);
        }
        Assert.All(WidgetVisualPlanner.Propose(Plain,reading,[],"total"), p=>Assert.Equal("total",Assert.Single(p.Nodes).Key));
    }

    [Fact]
    public void AcceptOnlyCurrentPresentationPatches()
    {
        var bundle=new WidgetPreviewBundle(Plain,null,null);
        var reviewed=JsonNode.Parse("""
            {"selection":"hierarchy","edit":{"upsertElements":{"total":{"type":"Text","text":"${state.n}","style":"hero"}}}}
            """)!.AsObject();
        Assert.Null(WidgetVisualPlanner.ApplyVerified(bundle,reviewed));
        reviewed["reviewedRevision"]=bundle.Revision;
        Assert.Contains("hero",WidgetVisualPlanner.ApplyVerified(bundle,reviewed));
        reviewed["edit"]!["upsertElements"]!["total"]!["text"]="wrong binding";
        Assert.Null(WidgetVisualPlanner.ApplyVerified(bundle,reviewed));
    }

    [Fact]
    public void ExplicitStyleAndScopeArePreserved()
    {
        Assert.True(WidgetVisualPlanner.PreserveExplicitStyle("严格按照这个效果",null));
        Assert.True(WidgetVisualPlanner.PreserveExplicitStyle("add a button","keep layout"));
        using var inputs=JsonDocument.Parse("""{"focusId":"#button","refine":true}""");
        var plan=WidgetPreviewPlan.Parse(inputs.RootElement);
        Assert.True(plan.Refine);
        Assert.False(plan.Repair);
        Assert.Equal("button",plan.Focus);
        using var invalid=JsonDocument.Parse("""{"refine":"maybe"}""");
        Assert.Throws<ArgumentException>(()=>WidgetPreviewPlan.Parse(invalid.RootElement));
    }
}
