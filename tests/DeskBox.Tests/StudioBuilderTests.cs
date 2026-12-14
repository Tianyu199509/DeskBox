using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class StudioBuilderTests
{
    private static WidgetVisualEdit Blank()=>new(WidgetVisualEdit.Blank("Builder"));
    private const string Counter="""
        {"operations":[
          {"op":"add","parent":"body","type":"Card","id":"first"},
          {"op":"add","parent":"body","type":"Card","id":"second"},
          {"op":"add","parent":"first","type":"Text","id":"amount"},
          {"op":"add","parent":"first","type":"Button","id":"plus","text":"Add"},
          {"op":"state","key":"count","value":1},
          {"op":"bind","id":"amount","kind":"state","key":"count","suffix":" pages"},
          {"op":"action","id":"plus","kind":"state.increment","key":"count","value":2}]}
        """;

    [Fact]
    public void BlankEditor_CanRenderBeforeAnyEdit_AndUndoBackToAnEmptyDraft()
    {
        var edit = Blank();
        var original = edit.Document.DeepClone().AsObject();
        var initial = edit.Build(null);
        Assert.NotNull(CustomWidgetManifestParser.Parse(initial.Manifest).Manifest);
        Assert.Empty(edit.Children(edit.Root));
        Assert.Empty(edit.Changes());
        Assert.Equal((null, -1, 0), edit.SiblingPosition(edit.Root));

        string child = edit.Add(edit.Root, "Text", text: "今日阅读");
        Assert.Equal((edit.Root, 0, 1), edit.SiblingPosition(child));
        Assert.NotEmpty(edit.Changes());
        Assert.NotNull(CustomWidgetManifestParser.Parse(edit.Build(null).Manifest).Manifest);
        edit.Restore(original);
        Assert.Empty(edit.Children(edit.Root));
        Assert.Empty(edit.Changes());
    }

    [Fact]
    public void InspectorMove_StaysInTheSameGroupAndPreservesButtonActions()
    {
        var edit = Blank();
        edit.Apply(JsonNode.Parse(Counter)!.AsObject());
        Assert.Equal(("first", 1, 2), edit.SiblingPosition("plus"));
        Assert.Equal("plus", edit.MoveSibling("plus", -1));
        Assert.Equal(["plus", "amount"], edit.Children("first"));
        Assert.Throws<ArgumentException>(() => edit.MoveSibling("plus", -1));
        Assert.Throws<ArgumentException>(() => edit.MoveSibling("body", 1));
        Assert.Equal(["first", "second"], edit.Children(edit.Root));
        var plus = CustomWidgetManifestParser.Parse(edit.Build(null).Manifest).Manifest!.EnumerateAllNodes()
            .Single(n => n.Id == "plus");
        Assert.Equal("state.count", plus.OnClick.Single().Key);
        edit.MoveSibling("plus", 1);
        Assert.Equal(["amount", "plus"], edit.Children("first"));
    }

    [Fact]
    public void InspectorMove_InGridKeepsCoordinatesWithTheirSlots()
    {
        var edit = Blank();
        string grid = edit.Add(edit.Root, "Grid");
        string left = edit.Add(grid, "Text");
        string right = edit.Add(grid, "Button");
        edit.MoveSibling(right, -1);
        Assert.Equal([right, left], edit.Children(grid));
        Assert.Equal("0", edit.Node(right)!["column"]!.ToString());
        Assert.Equal("1", edit.Node(left)!["column"]!.ToString());
        Assert.NotNull(CustomWidgetManifestParser.Parse(edit.Build(null).Manifest).Manifest);
    }

    [Fact]
    public void EveryPaletteEntryCreatesACompilableNodeWithUniqueIDs()
    {
        foreach (string type in WidgetVisualEdit.Palette)
        {
            var edit=Blank();
            var a=edit.Add(edit.Root,type);
            var b=edit.Add(edit.Root,type);
            Assert.NotEqual(a,b);
            var compiled=CustomWidgetCompilerPipeline.Compile(edit.Document.ToJsonString(),runOnInitDryRun:false);
            Assert.False(compiled.HasHardErrors,type+" "+string.Join(" / ",compiled.HardDiagnostics.Select(x=>x.Message)));
            Assert.Equal(type,edit.Node(a)!["type"]!.ToString());
        }
    }

    [Fact]
    public void MoveBetweenCards_CarriesActions_AndRejectsCycles()
    {
        var edit=Blank();
        edit.Apply(JsonNode.Parse(Counter)!.AsObject());
        edit.Move("plus","second");
        Assert.Equal(["amount"],edit.Children("first"));
        Assert.Equal(["plus"],edit.Children("second"));
        var draft=edit.Build(null);
        Assert.Equal("state.count",CustomWidgetManifestParser.Parse(draft.Manifest).Manifest!.EnumerateAllNodes()
            .Single(n=>n.Id=="plus").OnClick.Single().Key);
        Assert.Equal("${state.count} pages",edit.Node("amount")!["text"]!.ToString());
        var nested=edit.Add("first","Stack");
        Assert.Throws<ArgumentException>(()=>edit.Move("first",nested));
        Assert.Throws<ArgumentException>(()=>edit.Move("plus","amount"));
        Assert.Throws<ArgumentException>(()=>edit.Move("body","first"));
        Assert.Throws<ArgumentException>(()=>edit.Move("amount","second",44));
        Assert.Equal(["plus"],edit.Children("second"));
        Assert.Equal("first",edit.Layers().Single(n=>n.Id=="amount").Parent);
    }

    [Fact]
    public void DuplicateRewritesSubtreeIDsWhileKeepingSharedVariablesAndListTemplates()
    {
        var edit=Blank();
        edit.Apply(JsonNode.Parse(Counter)!.AsObject());
        var list=edit.Add("first","List");
        var other=edit.Duplicate("first","cloned");
        var copy=edit.Children(other);
        Assert.Equal(3,copy.Length);
        Assert.Empty(copy.Intersect(edit.Children("first")));
        Assert.Equal("state.count",edit.Node(copy[1])!["onClick"]!["key"]!.ToString());
        Assert.NotEqual(edit.Node(list)!["itemTemplate"]!.ToString(),edit.Node(copy[2])!["itemTemplate"]!.ToString());
        edit.Remove("first");
        Assert.Null(edit.Node("amount"));
        Assert.NotNull(edit.Node(copy[0]));
        Assert.NotNull(edit.Document["state"]!["count"]);
        Assert.Single(edit.Names("collections"));
        Assert.Empty(StudioElementGraph.Build(edit.Document).DanglingRefs);
        Assert.NotNull(edit.Build(null));
    }

    [Fact]
    public void InvalidBatchIsAtomic_AndProtectedDraftIsUnchanged()
    {
        var edit=Blank();
        string original=edit.Document.ToJsonString();
        Assert.Throws<ArgumentException>(()=>edit.Apply(JsonNode.Parse("""
            {"operations":[{"op":"add","type":"Text","id":"a"},{"op":"add","type":"Button","id":"a"}]}
            """)!.AsObject()));
        Assert.Equal(original,edit.Document.ToJsonString());
        Assert.Throws<ArgumentException>(()=>edit.Apply(JsonNode.Parse("""
            {"operations":[{"op":"add","type":"Button","id":"save"},{"op":"action","id":"save","kind":"script.run","key":"foo"}]}
            """)!.AsObject()));
        Assert.Empty(edit.Changes());
        edit.Apply(JsonNode.Parse(Counter)!.AsObject());
        Assert.Throws<InvalidOperationException>(()=>edit.Build("## Pinned constraints\n- @lock behavior"));
        Assert.Equal(original,JsonNode.Parse(edit.Source.Manifest)!.ToJsonString());
    }

    [Fact]
    public void BindingsSupportComputedValuesInputsAndLocalCollections()
    {
        var edit=Blank();
        edit.Apply(JsonNode.Parse("""
        {"operations":[
          {"op":"add","type":"Input","id":"draft"},
          {"op":"add","type":"Table","id":"entries"},
          {"op":"add","type":"Button","id":"save"},
          {"op":"add","type":"Text","id":"summary"},
          {"op":"formula","key":"total","expression":"count(entriesRows)"},
          {"op":"bind","id":"summary","kind":"computed","key":"total"},
          {"op":"action","id":"save","kind":"collection.append","key":"entriesRows","field":"text","from":"draft"}
        ]}
        """)!.AsObject());
        var ready=edit.Build(null);
        Assert.Equal("state.draft",edit.Node("draft")!["bind"]!.ToString());
        Assert.Equal("${computed.total}",edit.Node("summary")!["text"]!.ToString());
        Assert.Equal("${state.draft}",edit.Node("save")!["onClick"]!["item"]!["text"]!.ToString());
        Assert.Contains("table.edit",ready.Manifest);
        Assert.Contains("computed",ready.Manifest);
        Assert.Throws<ArgumentException>(()=>edit.Execute(JsonNode.Parse("""{"op":"bind","id":"draft","kind":"clock","key":"fullTime"}""")!.AsObject()));
    }

    [Theory]
    [InlineData("clock","fullTime","clock")]
    [InlineData("calendar","today","calendar")]
    [InlineData("deviceState","volumeText","device")]
    public void BuiltInSourcesAreDeclaredOnce(string kind,string field,string scope)
    {
        var edit=Blank();
        edit.Add("body","Text","display");
        for(int i=0;i<2;i++)
            edit.Execute(new JsonObject {["op"]="bind",["kind"]=kind,["key"]=field,["id"]="display"});
        Assert.Single(edit.Document["sources"]!.AsArray());
        Assert.Equal("${$"+scope+"."+field+"}",edit.Node("display")!["text"]!.ToString());
        Assert.NotNull(edit.Build(null));
    }

    [Fact]
    public void EditorPatchRoundTripsRemovedAndAddedElements()
    {
        var original=Blank();
        original.Apply(JsonNode.Parse(Counter)!.AsObject());
        var edit=new WidgetVisualEdit(original.Build(null));
        edit.Add("second","Button","newButton");
        edit.Move("amount","second",0);
        edit.Remove("plus");
        var changes=edit.Changes();
        Assert.Equal("plus",changes["removeElements"]![0]!.ToString());
        Assert.NotNull(changes["upsertElements"]!["newButton"]);
        Assert.Empty(StudioElementGraph.Build(edit.Document).DanglingRefs);
        Assert.True(edit.Source.Manifest.Contains("plus",StringComparison.Ordinal));
        Assert.False(edit.Build(null).Manifest.Contains("plus",StringComparison.Ordinal));
    }
}
