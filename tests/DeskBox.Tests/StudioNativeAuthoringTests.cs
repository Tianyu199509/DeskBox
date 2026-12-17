using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioNativeAuthoringTests
{
    [Theory]
    [InlineData("排练室总有人敲门，我想一按就在“录音中”和“可进入”之间换，门牌上的字得跟着变。")]
    [InlineData("面粉、黄油、鸡蛋、牛奶，烤之前我想挨个划勾，隔天回来别忘了勾到哪了。")]
    [InlineData("想给摄影棚做个器材表，先有器材名和编号，能加新行也能改。")]
    public void ShapeBasedCreationUsesTheSameLocalGuidance(string request)
    {
        var intent = WidgetCreationIntent.Read(request);
        Assert.True(intent.UseLocalCreation(request, null, null, false, null, false, false));
        Assert.False(intent.UseLocalCreation(request, null, null, true, null, false, false));
        Assert.Contains(intent.PrimitiveHint(), CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(request, uiLanguage: "zh-CN"));
    }

    [Fact]
    public void NarrowProfilesUseCanonicalSchemasAndNeverExpandReadOnlyPermissions()
    {
        static string[] Tools(StudioToolScope scope, bool readOnly = false)
        {
            using var buffer = new MemoryStream();
            using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                StudioToolTransport.WriteOpenAiToolsArray(writer, readOnly, scope);
                writer.WriteEndObject();
            }
            return JsonNode.Parse(buffer.ToArray())!["tools"]!.AsArray()
                .Select(t => t!["function"]!["name"]!.ToString()).Order().ToArray();
        }
        Assert.Equal(Tools(StudioToolScope.Full).Where(name => name != "probe_http"), Tools(StudioToolScope.LocalAuthoring));
        Assert.Contains("patch_script", Tools(StudioToolScope.LocalAuthoring));
        Assert.Equal(["finish_turn", "inspect_capabilities", "write_bundle"], Tools(StudioToolScope.FirstDraft));
        Assert.Equal(Tools(StudioToolScope.Full, true), Tools(StudioToolScope.FirstDraft, true));
        Assert.Contains("inspect_capabilities", Tools(StudioToolScope.LocalAuthoring));
        Assert.Equal(["edit_manifest", "finish_turn", "read_workspace"], Tools(StudioToolScope.Appearance));
        Assert.Equal(Tools(StudioToolScope.Full, true), Tools(StudioToolScope.LocalAuthoring, true));
        Assert.True(StudioToolTransport.GetToolsByteCount(false, StudioToolScope.LocalAuthoring) < StudioToolTransport.GetToolsByteCount(false));
    }

    [Theory]
    [InlineData("想写几行便签放在桌面", "TextArea")]
    [InlineData("列一个出差前能逐项勾选的检查单", "CheckBox")]
    [InlineData("我想算每小时单价乘上服务小时数", "NumberBox")]
    [InlineData("做个可编辑的物品盘点表，数量要合计", "aggregate")]
    [InlineData("每处理一件快递就点一下", "state.increment")]
    [InlineData("把我的数据画成一张折线图", "seedItems")]
    [InlineData("用两个标签页写工作和读书笔记", "Tabs")]
    public void LocalCapabilitiesAreSharedWithExternalAgents(string prompt,string expected)
    {
        var goal=WidgetCreationIntent.Read(prompt);
        Assert.True(goal.PreferLocalPrimitives(prompt));
        Assert.Contains(expected,goal.PrimitiveHint());
        Assert.Contains(expected,WidgetVisualPlanner.Brief(prompt,280,360,false)["data"]!.ToString());
    }

    [Theory]
    [InlineData("读取本地文件生成表格")]
    [InlineData("每天自动清零，点一下记一次")]
    [InlineData("我需要实时更新的库存表格")]
    [InlineData("把读书笔记同步到云端")]
    [InlineData("做个便签，到点要提醒我")]
    public void SimplePatternsDoNotOverrideBroaderWorkflows(string request) =>
        Assert.False(WidgetCreationIntent.Read(request).PreferLocalPrimitives(request));

    [Fact]
    public void ClarificationComesBeforeUnrequestedEdits()
    {
        const string s="帮我画一张图，先问我需要哪一年的数据";
        Assert.Equal(StudioTurnIntent.Confirm,StudioProcessTracePlanner.ResolveTurnIntent(s,false));
        Assert.True(WidgetVisualPlanner.Brief(s,360,380,false)["needsDecision"]!.GetValue<bool>());
        Assert.False(WidgetNativeAuthoring.ExplicitQuestion("不用先问我，直接做一个本地便签"));
    }

    [Fact]
    public void ExplicitAccentIsAppliedToTheExistingDesignOnly()
    {
        const string source="""
            {"design":{"density":"compact"},"state":{"x":13},"elements":{"a":{"type":"Text","text":"${state.x}"}}}
            """;
        string projected=WidgetAppearanceEdit.Apply(source,source,WidgetNativeAuthoring.From("只改配色，我喜欢绿色").Accent);
        var root=JsonNode.Parse(projected)!;
        Assert.Equal("emerald",root["design"]!["accent"]!.ToString());
        Assert.Equal("compact",root["design"]!["density"]!.ToString());
        Assert.Equal(13,root["state"]!["x"]!.GetValue<int>());
        Assert.Null(WidgetNativeAuthoring.From("别用绿色").Accent);
    }

    [Fact]
    public void CapsuleNeverTruncatesPartOfABinding()
    {
        const string value="${state.first && state.second && state.third ? 'Complete all the items' : 'There are missing items'}";
        var workspace=new StudioWorkspaceEngine("""
            {"schemaVersion":1,"name":"Status","id":"custom.check","root":"label",
             "state":{"first":true,"second":false,"third":true},
             "elements":{"label":{"type":"Text","text":"BINDING"}}}
            """.Replace("BINDING",value),null);
        workspace.NormalizeDomInPlace();
        var json=workspace.GetManifestJson()!;
        Assert.Equal(value,JsonNode.Parse(json)!["capsule"]!["summary"]!.ToString());
        Assert.False(CustomWidgetCompilerPipeline.Compile(json).HasHardErrors);
    }

    [Fact]
    public void NativeBindingRepairHonorsGuardedActionsAndExistingCollections()
    {
        var workspace=new StudioWorkspaceEngine("""
            {"schemaVersion":1,"name":"Score","id":"custom.count","root":"root","state":{"x":1,"y":2,"memo":""},
             "collections":{"series":{"maxItems":50}},"elements":{
                "root":{"type":"Stack","children":["reset","restricted","edit","graph"]},
                "reset":{"type":"Button","text":"Clear","onClick":{"type":"SetState","state":{"x":0,"y":0}}},
                "restricted":{"type":"Button","text":"Restricted","onClick":{"type":"SetState","guard":"false","state":{"x":7}}},
                "edit":{"type":"Input","value":"${state.memo}","onChange":{"setState":{"memo":"${event.value}"}}},
                "graph":{"type":"Chart","collection":"series","seedItems":[{"value":77}]}}}
            """,null);
        workspace.NormalizeDomInPlace();
        var result=JsonNode.Parse(workspace.GetManifestJson()!)!;
        var nodes=result["elements"]!;
        Assert.Equal(2,nodes["reset"]!["onClick"]!.AsArray().Count);
        Assert.Equal("state.set",nodes["reset"]!["onClick"]![1]!["type"]!.ToString());
        Assert.Equal("false",nodes["restricted"]!["onClick"]!["guard"]!.ToString());
        Assert.Equal("state.memo",nodes["edit"]!["bind"]!.ToString());
        Assert.Null(nodes["edit"]!["onChange"]);
        Assert.Null(result["collections"]!["series"]!["seedItems"]);
    }

    [Fact]
    public void TabsPreferCanonicalIdsAndRejectAmbiguousAliases()
    {
        var manifest=CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"name":"Pages","id":"custom.pages","state":{"tab":"b"},"root":"pages",
             "elements":{"pages":{"type":"Tabs","bind":"state.tab","children":["a","b","c"]},
             "a":{"type":"Text","text":"One","value":"b"},"b":{"type":"Text","text":"Two","value":"double"},
             "c":{"type":"Text","text":"Three","value":"double"}}}
            """).Manifest!;
        var tabs=manifest.View;
        Assert.Equal("b",WidgetTabKeys.Key(tabs,1));
        Assert.Equal(1,WidgetTabKeys.Find(tabs,"b"));
        Assert.Equal(2,WidgetTabKeys.Find(tabs,"2"));
        Assert.Equal(-1,WidgetTabKeys.Find(tabs,"double"));
        Assert.Equal(-1,WidgetTabKeys.Find(tabs,"unknown"));
    }
}
