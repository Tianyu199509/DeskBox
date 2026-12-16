using System.Text.Json.Nodes;
using DeskBox.Services;
using DeskBox.Models;

namespace DeskBox.Tests;

public class StudioFluentTests
{
    [Theory]
    [InlineData("看看胶囊效果",false,true,false,true)]
    [InlineData("请切换到展开视图",true,false,false,true)]
    [InlineData("preview the capsule",false,true,false,true)]
    [InlineData("胶囊模式下，加一个预览效果",false,true,false,false)]
    [InlineData("胶囊里显示最新一项",false,true,false,false)]
    [InlineData("字体大一点",true,true,false,false)]
    [InlineData("展开和胶囊同时修改",true,true,true,false)]
    [InlineData("只改胶囊，别动展开",false,true,false,false)]
    [InlineData("只改展开，别动胶囊",true,false,false,false)]
    [InlineData("胶囊能做什么？",false,true,false,false)]
    public void ResolveView(string prompt,bool current,bool capsule,bool both,bool local)
    {
        var target = StudioViewportIntent.Resolve(prompt,current);
        Assert.Equal(capsule,target.Capsule);
        Assert.Equal(both,target.Both);
        Assert.Equal(local,target.SwitchOnly);
    }

    [Fact]
    public void CapsuleEditPreservesTheExpandedWidgetAndItsScript()
    {
        const string raw = """
            {"schemaVersion":1,"id":"custom.topic","name":"Topic","root":"main","state":{"n":3},
            "script":{"entry":"logic.js"},"elements":{"main":{"type":"Text","text":"Title"}}}
            """;
        const string script = "export function onInit(ctx){ctx.computed.value=ctx.state.n;}";
        var changed=JsonNode.Parse(raw)!.AsObject();
        changed["capsule"]=new JsonObject { ["title"]="Brief",["summary"]="${state.n}" };
        changed["elements"]!["main"]!["text"]="Should not change";
        changed["state"]!["n"]=10;
        var workspace = new StudioWorkspaceEngine(changed.ToJsonString(),"export function onInit(ctx){}",null);
        var (result,_)=StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(workspace,null,null,null,null,raw,script,null,
            "zh-CN",null,false,false,"test","test",capsuleOnly:true);
        Assert.True(result.Success);
        Assert.Equal("Brief",result.ParseResult!.Manifest!.Capsule!.Title);
        Assert.True(StudioViewportIntent.Preserved(raw,result.ManifestJson!));
        Assert.Equal(script,CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(script,result.LogicJsPatchMode,result.LogicJs));
        Assert.False(StudioViewportIntent.Preserved(raw,changed.ToJsonString()));
        Assert.False(StudioViewportIntent.Preserved(raw,"{}"));
    }

    [Fact]
    public void EnterCommitsOnlyTheActiveCompositionAndWorksAfterSpace()
    {
        int sends=0;
        var keys = new StudioComposerShortcut(cb=>{ cb();return true; },()=>sends++);
        keys.CompositionStarted();
        Assert.False(keys.Route(true,false,false,false,true,false));
        keys.CompositionEnded(true);
        Assert.True(keys.Route(true,false,false,false,false,false));
        Assert.Equal(0,sends);
        keys.Release();
        Assert.True(keys.Route(true,false,false,false,false,false));
        Assert.Equal(1,sends);
        keys.Release();
        keys.CompositionStarted();
        keys.CompositionEnded(false);
        Assert.True(keys.Route(true,false,false,false,false,false));
        Assert.Equal(2,sends);
        Assert.True(keys.Route(true,false,false,false,false,true));
        Assert.Equal(2,sends);
        keys.Release();
        Assert.False(keys.Route(true,false,true,false,false,false));
        Assert.False(keys.Route(false,false,false,false,false,false));
        Assert.True(keys.Route(false,true,false,false,false,false));
        Assert.True(keys.Accelerate(false,false,false));
        Assert.Equal(3,sends);
    }

    [Theory]
    [InlineData("  改标题\r\n  加一行\t说明  ", "改标题 加一行 说明")]
    [InlineData("修改字号 · #header", "修改字号")]
    [InlineData("  ", "编辑")]
    [InlineData("✨ 你好 👩‍💻", "✨ 你好 👩‍💻")]
    public void RevisionLabelIsSingleLine(string original, string expected) =>
        Assert.Equal(expected, StudioReplyPresentation.RevisionTitle(original,"编辑"));

    [Fact]
    public void HistorySummarizesTheDeliveredDifferenceInsteadOfRepeatingAPrompt()
    {
        var old = new StudioPersistedRevision
        {
            RevisionId="old", ManifestSha256="hash", Source="ai", ChangeSummary="make it fancy",
            ManifestJson="""{"name":"Demo","defaultSize":{"width":280,"height":400},"elements":{"a":{"type":"Text","text":"Before"}}}"""
        };
        string Describe(StudioPersistedRevision revision) => StudioRevisionSummary.Describe(old, revision, "zh-CN", "fallback");
        Assert.Contains("Demo", StudioRevisionSummary.Describe(null, old, "zh-CN", "fallback"));
        Assert.Equal("fallback", Describe(old with { ChangeSummary="make everything blue" }));
        Assert.Equal("fallback", Describe(old with { ManifestJson="{" }));
        var edited=old with {ManifestJson=old.ManifestJson.Replace("Before","After").Replace("400","420")};
        Assert.Contains("280 × 420",Describe(edited));
        Assert.Contains("文字",Describe(edited));
        Assert.DoesNotContain("make it fancy",Describe(edited));
        Assert.DoesNotContain("logic.js",Describe(old with { LogicJs="export function doIt(){}" }));
        var json=JsonNode.Parse(old.ManifestJson)!.AsObject();
        json["capsule"]=JsonNode.Parse("""{"primaryAction":{"icon":"add"}}""");
        Assert.Contains("胶囊",Describe(old with {ManifestJson=json.ToJsonString()}));
        json.Remove("capsule");
        json["elements"]!["b"]=JsonNode.Parse("""{"type":"Button","text":"保存"}""");
        Assert.Contains("保存",Describe(old with {ManifestJson=json.ToJsonString()}));
        Assert.Equal("make it fancy",old.ChangeSummary);
    }

    [Fact]
    public void ChatDoesNotElevateTechnicalNamesOrUnverifiedClaims()
    {
        Assert.Null(StudioReplyPresentation.Summary("Removed state key 'draft'"));
        Assert.Null(StudioReplyPresentation.Summary("All actions verified"));
        Assert.Equal("已更新标题",StudioReplyPresentation.Summary("已更新标题。已验证所有功能。"));
    }

    [Fact]
    public void PreferencesKeepInternalStepsPrivateAndPreserveOlderBriefs()
    {
        const string markdown = "# Purpose\r\nDemo\r\n## 固定约束\r\n- @lock layout\r\n" +
            "## Confirmed requirements\r\n* Compact\r\n## Rejected\r\n- Compact\r\n" +
            "## Next steps\r\n- Compact\r\n## Custom notes\r\nDemo";
        var brief = CustomWidgetStudioSessionStore.ParseBriefMarkdown(markdown);
        var entries = StudioPreferences.Visible(brief).ToList();
        Assert.Equal(3, entries.Count);
        var selected = entries.Single(e => e.Value == "Compact" && !e.Rejected);
        var next = CustomWidgetStudioSessionStore.ForgetPreference(markdown, selected);
        Assert.Equal(markdown.Replace("* Compact\r\n", ""), next);
        Assert.Equal(next, CustomWidgetStudioSessionStore.ForgetPreference(next, selected));
        var restored = CustomWidgetStudioSessionStore.ParseBriefMarkdown(next);
        Assert.Equal("@lock layout", Assert.Single(restored.PinnedConstraints));
        Assert.Equal("Compact", Assert.Single(restored.RejectedIdeas));
        Assert.Contains("Compact", restored.NextSteps);
    }
}
