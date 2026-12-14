using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioNaturalCreationTests
{
    private const string Counter="""
        {"schemaVersion":1,"name":"积分","id":"custom.score","defaultSize":{"width":280,"height":300},
        "state":{"score":3},"root":"main","elements":{"main":{"type":"Stack","children":["score","increase","reset"]},
        "score":{"type":"Text","text":"${state.score}","fontSize":18},
        "increase":{"type":"Button","text":"加分","onClick":{"type":"state.increment","key":"score","value":1}},
        "reset":{"type":"Button","text":"清空","onClick":{"type":"state.set","key":"score","value":0}}}}
        """;

    [Theory]
    [InlineData("想养成读书的习惯")]
    [InlineData("帮我做个倒计时")]
    [InlineData("做个喝水记录")]
    [InlineData("记个账，输错了能改")]
    [InlineData("做个按钮，点一下加一，能清零")]
    [InlineData("Make a daily journal")]
    public void LocalCreationDoesNotRequireChoosingImplementation(string prompt)
    {
        Assert.Equal(StudioTurnIntent.Edit,StudioProcessTracePlanner.ResolveTurnIntent(prompt,false));
        Assert.False(StudioTurnStageRouter.ShouldPreferInitialClarification(prompt,false,null));
        Assert.False(WidgetVisualPlanner.Brief(prompt,280,300,false)["needsDecision"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("直接做，删除所有旧记录")]
    [InlineData("读取我的文件，按日期整理")]
    [InlineData("直接同步到云端")]
    public void ASelectedNodeOrImageCannotGrantConsent(string prompt)
    {
        Assert.Equal(StudioTurnIntent.Confirm,StudioProcessTracePlanner.ResolveTurnIntent(prompt,true,
            targetNodePath:"#score",hasPriorClarifyTurn:true,hasReferenceImages:true));
        Assert.True(WidgetCreationIntent.NeedsDecision(prompt,true));
    }

    [Theory]
    [InlineData("按一下加一",1)]
    [InlineData("点一下就加 5 页",5)]
    [InlineData("每次加 250 毫升",250)]
    [InlineData("每次加一百",null)]
    [InlineData("每次加1.5",null)]
    [InlineData("每次输入后增加一个按钮",null)]
    [InlineData("加一个标题",null)]
    public void RecognizesUnambiguousChangesOnly(string prompt,int? expected) =>
        Assert.Equal(expected,WidgetCreationIntent.Read(prompt).Delta);

    [Fact]
    public void PlainRequestsAvoidIrrelevantExamplesAndContradictoryDefaults()
    {
        const string request="读书打卡，点一下加 5 页，还能清零";
        string prompt=CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(request,uiLanguage:"zh-CN",allowSampleData:true);
        Assert.Contains("smallest local native interaction",prompt);
        Assert.DoesNotContain("首次点击后应从 0 变成 1",prompt);
        Assert.DoesNotContain(CustomWidgetArchetypeCatalog.RecordingExample,prompt);
        string details=CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(request+"，保留每周趋势图",
            uiLanguage:"zh-CN",allowSampleData:true);
        Assert.DoesNotContain("首次点击后应从 0 变成 1",details);
        Assert.DoesNotContain("smallest local native interaction",details);
        var plan=WidgetVisualPlanner.Brief("想记下每笔支出，能看到合计金额",280,400,false);
        Assert.Contains("native footer",plan["data"]!.ToString());
        Assert.DoesNotContain("event.emit",plan["data"]!.ToString());
    }

    [Fact]
    public void WrongButtonCannotSetItsOwnAcceptanceCriteria()
    {
        var manifest=CustomWidgetManifestParser.Parse(Counter).Manifest!;
        var intent=WidgetCreationIntent.Read("点一下加 5 分，能看到分数，也能清零");
        var state=new Dictionary<string,string>{{"score","3"}};
        var checks=intent.Infer(manifest,state,_=>true,_=>true);
        Assert.Equal(["increment_by_5","visible_value","reload","reset_to_zero"],checks.Planned);
        Assert.Equal("8",checks.Steps[1].Args.GetProperty("value").ToString());
        Assert.Equal("8",checks.Steps[2].Args.GetProperty("text").ToString());
        Assert.Empty(checks.Evidence(false)["checked"]!.AsArray());
        var missing=intent.Infer(manifest,state,id=>id!="increase",_=>true);
        Assert.Contains("increment",missing.Unverified);
        Assert.DoesNotContain("increment_by_5",missing.Planned);
    }

    [Theory]
    [InlineData("score","这个字大一点","fontSize","20")]
    [InlineData("score","把这个字调大一点","fontSize","20")]
    [InlineData("score","加粗","fontWeight","bold")]
    [InlineData("increase","按钮靠右","horizontalAlignment","right")]
    [InlineData("increase","把这个按钮放到右边","horizontalAlignment","right")]
    public void SimpleEditsTargetOneProperty(string id,string prompt,string field,string expected)
    {
        var change=StudioQuickChange.Request(Counter,id,prompt)!;
        Assert.Equal(id,change["id"]!.ToString());
        Assert.Single(change["properties"]!.AsObject());
        Assert.Equal(expected,change["properties"]![field]!.ToString());
        var edit=new WidgetVisualEdit(new WidgetPreviewBundle(Counter,null,null));
        edit.Apply(change);
        var result=edit.Build(null);
        Assert.Contains("${state.score}",result.Manifest);
        Assert.Contains("state.increment",result.Manifest);
    }

    [Fact]
    public void UnclearOrBoundEditsRemainWithTheAgent()
    {
        Assert.Equal("score",StudioQuickChange.Request(Counter,null,"这个字大一点")!["id"]!.ToString());
        Assert.Null(StudioQuickChange.Request(Counter,null,"大一点"));
        Assert.Null(StudioQuickChange.Request(Counter,null,"按钮靠右"));
        Assert.Null(StudioQuickChange.Request(Counter,"score","按钮靠右"));
        Assert.Null(StudioQuickChange.Request(Counter,"score","大一点，顺便改成蓝色"));
        Assert.Null(StudioQuickChange.Request(Counter.Replace("18","\"${state.size}\""),"score","字号小一点"));
        Assert.Null(StudioQuickChange.Request(Counter,"missing","靠右"));
    }
}
