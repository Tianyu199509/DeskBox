using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioAppearanceContinuityTests
{
    private const string Draft="""
        {"schemaVersion":1,"name":"Progress","id":"custom.progress","defaultSize":{"width":320,"height":280},
        "state":{"score":7},"root":"main","design":{"accent":"teal","corners":"soft"},
        "elements":{"main":{"type":"Stack","children":["value","inc","reset"],"spacing":"md"},
        "value":{"type":"Text","text":"${state.score}"},
        "inc":{"type":"Button","text":"More","onClick":{"type":"state.increment","key":"score","value":2}},
        "reset":{"type":"Button","text":"Clear","onClick":{"type":"state.set","key":"score","value":0}}}}
        """;
    private const string BadRewrite="""
        {"schemaVersion":1,"id":"custom.other","name":"New","state":{"score":0},
        "defaultSize":{"width":999,"height":460},"root":"main","design":{"density":"comfortable"},
        "elements":{"main":{"type":"Stack","gap":"lg","children":["value","inc","injected"]},
        "value":{"type":"Text","text":"10","style":"hero"},
        "inc":{"type":"Button","text":"Forget","variant":"accent","onClick":{"type":"state.set","key":"score","value":0}},
        "injected":{"type":"Text","text":"extra"}}}
        """;

    [Theory]
    [InlineData("只美化一下，保留数据")]
    [InlineData("排版清爽一点，功能别动")]
    [InlineData("太挤了，整理得清爽一点，原来的分数和按钮功能别动。")]
    [InlineData("Make it cleaner, keep my current score")]
    public void BothRoutesUsePresentationOnlyForClearCosmeticRequests(string prompt)
    {
        var goal=WidgetCreationIntent.Read(prompt);
        Assert.True(goal.AppearanceOnly);
        Assert.True(WidgetVisualPlanner.Brief(prompt,320,300,true)["goal"]!["appearanceOnly"]!.GetValue<bool>());
        Assert.Contains("Appearance-only",goal.Guidance(true));
    }

    [Theory]
    [InlineData("把按钮改成每次加 5，顺便美化")]
    [InlineData("只改颜色，同时添加清零按钮")]
    [InlineData("保留原来的记录，增加一个金额列，调整间距")]
    [InlineData("Make it cleaner and add a new button")]
    [InlineData("把列表移到上面，功能不变")]
    public void MixedRequestsKeepTheFunctionalEditor(string prompt) =>
        Assert.False(WidgetCreationIntent.Read(prompt).AppearanceOnly);

    [Fact]
    public void RevisionsKeepActualDataAndInteractionsEvenAfterAReplacementManifest()
    {
        string applied=WidgetAppearanceEdit.Apply(Draft,BadRewrite);
        var root=JsonNode.Parse(applied)!;
        Assert.Equal("custom.progress",root["id"]!.ToString());
        Assert.Equal("teal",root["design"]!["accent"]!.ToString());
        Assert.Equal("comfortable",root["design"]!["density"]!.ToString());
        Assert.Equal("lg",root["elements"]!["main"]!["spacing"]!.ToString());
        Assert.Equal("hero",root["elements"]!["value"]!["style"]!.ToString());
        Assert.Equal("accent",root["elements"]!["inc"]!["variant"]!.ToString());
        Assert.Null(root["elements"]!["injected"]);
        var prior=JsonNode.Parse(Draft)!;
        Assert.True(JsonNode.DeepEquals(root["elements"]!["main"]!["children"],prior["elements"]!["main"]!["children"]));
        Assert.True(JsonNode.DeepEquals(root["defaultSize"],prior["defaultSize"]));
        Assert.Null(WidgetEditConstraints.Check("## Pinned constraints\n- @lock behavior",Draft,null,applied,null));
        Assert.NotNull(WidgetEditConstraints.Check("## Pinned constraints\n- @lock #value",Draft,null,applied,null));
        string again=WidgetAppearanceEdit.Apply(applied,BadRewrite.Replace("hero","title"));
        var final=CustomWidgetManifestParser.Parse(again).Manifest!;
        Assert.Equal("7",final.State["score"]);
        Assert.Equal("title",final.View.Children[0].Style);
        Assert.Equal("${state.score}",final.View.Children[0].Text);
        Assert.Equal("2",final.View.Children[1].OnClick.Single().Value);
        Assert.Equal("reset",final.View.Children[2].Id);
    }

    [Fact]
    public void SelectedAppearanceKeepsGlobalDesignSiblingsAndBehaviors()
    {
        var applied = WidgetAppearanceEdit.Apply(Draft, BadRewrite, "rose", "value");
        var expected = JsonNode.Parse(Draft)!;
        expected["elements"]!["value"]!["style"] = "hero";
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(applied)));
        Assert.Equal(Draft, WidgetAppearanceEdit.Apply(Draft, BadRewrite, "rose", "missing"));
    }

    [Fact]
    public void BoundVisualsAndNewExpressionsAreNeverCopiedFromARewrite()
    {
        string bound=Draft.Replace("\"spacing\":\"md\"","\"spacing\":\"${state.space}\"");
        var next=JsonNode.Parse(WidgetAppearanceEdit.Apply(bound,BadRewrite.Replace("hero","${state.style}")))!;
        Assert.Null(next["elements"]!["value"]!["style"]);
        Assert.Equal("${state.space}",next["elements"]!["main"]!["spacing"]!.ToString());
        Assert.Equal(Draft,WidgetAppearanceEdit.Apply(Draft,"""{"elements":{"inc":{"type":"Text","style":"title"}}}"""));
    }

    [Fact]
    public void StudioCompilerReceivesRebasedCandidate()
    {
        var (turn,compiler)=StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(
            new StudioWorkspaceEngine(BadRewrite,"function extra() {}"),null,null,null,null,Draft,null,null,
            "zh-CN",null,false,false,"test","model",appearanceOnly:true);
        Assert.True(turn.Success,turn.ErrorMessage);
        Assert.True(turn.WasAutoRepaired);
        Assert.Null(turn.LogicJs);
        Assert.Equal("7",compiler!.Manifest!.State["score"]);
        Assert.Equal("hero",compiler.Manifest.View.Children[0].Style);
        Assert.Equal("state.increment",compiler.Manifest.View.Children[1].OnClick.Single().Type);
        Assert.Equal("reset",compiler.Manifest.View.Children[2].Id);
    }

    [Fact]
    public void LocalInstructionsUseOneNativeMechanismPerEffect()
    {
        var toggle=WidgetCreationIntent.Read("在工作和休息之间来回切换");
        Assert.Contains("bind",toggle.PrimitiveHint());
        Assert.Contains("state.flag ?",toggle.PrimitiveHint());
        var records=WidgetCreationIntent.Read("记录每一笔费用，需要显示合计");
        Assert.Contains("\"aggregate\":\"sum\"",records.PrimitiveHint());
        Assert.Contains("native footer",records.PrimitiveHint());
        Assert.False(WidgetCreationIntent.Read("每次加 5，使用每周趋势图").PreferLocalPrimitives("每次加 5，使用每周趋势图"));
    }
}
