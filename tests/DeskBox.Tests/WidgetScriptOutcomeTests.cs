using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetScriptOutcomeTests
{
    internal static string Keypad()
    {
        var keys=new JsonArray();
        var elements=new JsonObject
        {
            ["root"]=new JsonObject{["type"]="Stack",["children"]=new JsonArray("out","pad")},
            ["out"]=new JsonObject{["type"]="Text",["style"]="hero",["text"]="${state.n}"},
            ["pad"]=new JsonObject{["type"]="Grid",["columns"]="*,*,*,*",["rows"]="Auto,Auto,Auto,Auto",["children"]=keys}
        };
        int i=0;
        foreach(string label in "789+456-123×C0=÷".Select(c=>c.ToString()))
        {
            string id="btn"+i;
            keys.Add(id);
            elements[id]=new JsonObject{["type"]="Button",["text"]=label,["column"]=i%4,["row"]=i/4,
                ["onClick"]=new JsonObject{["type"]="script.run",["fn"]="handle",["arg"]=label}};
            i++;
        }
        return new JsonObject{["schemaVersion"]=1,["id"]="custom.keys",["name"]="Numbers",["root"]="root",
            ["state"]=new JsonObject{["n"]="0"},["script"]=new JsonObject{["entry"]="logic.js"},["elements"]=elements}.ToJsonString();
    }

    [Fact]
    public void AutoTestDerivesAnIndependentInputAndOutputCheck()
    {
        var m=CustomWidgetManifestParser.Parse(Keypad()).Manifest!;
        var checks=WidgetCreationIntent.Read("我想快速算点东西").Infer(m,m.State,_=>true,_=>true);
        Assert.Contains("arithmetic",checks.Planned);
        Assert.Contains(checks.Steps,x=>x.Op=="click" && x.Id=="btn8");
        Assert.Contains(checks.Steps,x=>x.Op=="assert" && x.Id=="out" &&
            x.Args.TryGetProperty("visibleNumber",out var value) && value.GetInt32()==3);
        Assert.Empty(checks.Evidence(false)["checked"]!.AsArray());
        Assert.True(checks.Steps.Count<=WidgetPreviewPlan.StepLimit);
        Assert.Empty(WidgetCreationIntent.Read("计算器").Infer(m,m.State,id=>id!="btn14",_=>true).Steps);
    }

    [Fact]
    public void ButtonCompatibilityNeverOverwritesAnActualInputOrNamedArgs()
    {
        var spec=CustomWidgetManifestParser.Parse(Keypad()).Manifest!;
        var action=spec.EnumerateAllNodes().First(n=>n.Id=="btn8").OnClick.Single();
        Assert.Equal("1",CustomWidgetScriptEngine.ResolveActionValue(action,"1",null));
        Assert.Equal("0",CustomWidgetScriptEngine.ResolveActionValue(action,"1","0"));
        Assert.Equal("",CustomWidgetScriptEngine.ResolveActionValue(action,"1",""));
        var named=action with {Args=new Dictionary<string,string>{{"kind","increase"}}};
        Assert.Null(CustomWidgetScriptEngine.ResolveActionValue(named,"1",null));
    }

    [Fact]
    public void LayoutAndUnrelatedAssertionsDoNotCountAsProof()
    {
        var report=JsonNode.Parse("""
            {"complete":true,"steps":[{"op":"assert","ok":true,"effectAssertion":true},
                {"op":"click","ok":true},{"op":"assert","ok":true}]}
            """)!.AsObject();
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        report["steps"]![2]!["effectAssertion"]=true;
        Assert.True(WidgetScriptAcceptance.HasOutcome(report));
        report["failure"]="visible_number_mismatch";
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
        report["failure"]=null;
        report["goalReview"]=JsonNode.Parse("""{"outcome":"unverified","unverified":["arithmetic"]}""");
        Assert.False(WidgetScriptAcceptance.HasOutcome(report));
    }

    [Fact]
    public void FailureExplainsWhichClickAndWhatWasObserved()
    {
        var report=JsonNode.Parse("""
            {"complete":true,"status":"failed","steps":[{"op":"click","id":"button","ok":true},
              {"op":"assert","id":"total","ok":false,"reason":"visible_number_mismatch","expectedNumber":1,"actualNumber":0}]}
            """)!.AsObject();
        string note=WidgetScriptAcceptance.Feedback(report);
        Assert.Contains("button",note);
        Assert.Contains("Expected display 1, observed 0",note);
        Assert.Contains("ctx.event.arg",note);
    }

    [Fact]
    public void DisambiguatesKeypadsFromQuantityConverters()
    {
        var goal=WidgetCreationIntent.Read("做个桌面计算器");
        Assert.True(goal.Native.Keypad);
        Assert.False(goal.Native.Formula);
        Assert.False(goal.SuggestByShape("做个桌面计算器"));
        Assert.Contains("numeric input surface",WidgetVisualPlanner.Brief("做个桌面计算器",300,440,false)["data"]!.ToString());
        Assert.False(WidgetCreationIntent.Read("单价和数量计算器").Native.Keypad);
    }

    [Fact]
    public void ShorthandOnlyNormalizesForAClearlyDeclaredSidecarAndLocalCallback()
    {
        var doc=JsonNode.Parse(Keypad())!;
        var call=doc["elements"]!["btn8"]!["onClick"]!.AsObject();
        call.Remove("type");
        call["script"]="logic.js";
        var engine=new StudioWorkspaceEngine(doc.ToJsonString(),"export function handle(ctx){}");
        engine.NormalizeDomInPlace();
        Assert.Equal("script.run",engine.ManifestRoot!["elements"]!["btn8"]!["onClick"]!["type"]!.ToString());
        call["script"]="unknown.js";
        var invalid=new StudioWorkspaceEngine(doc.ToJsonString(),"export function handle(ctx){}");
        invalid.NormalizeDomInPlace();
        Assert.Null(invalid.ManifestRoot!["elements"]!["btn8"]!["onClick"]!["type"]);
    }

    [Fact]
    public void HiddenInitialReadoutCanAppearOnInputButAmbiguousEqualsCannotBeAssumed()
    {
        var doc=JsonNode.Parse(Keypad())!;
        var graph=doc["elements"]!;
        var duplicate=graph["btn14"]!.DeepClone();
        graph["btn15"]=duplicate;
        var manifest=CustomWidgetManifestParser.Parse(doc.ToJsonString()).Manifest!;
        var active=WidgetCreationIntent.Read("计算器").Infer(manifest,manifest.State,id=>id!="out",_=>true);
        Assert.Contains("arithmetic",active.Planned);
        duplicate["onClick"]!["arg"]="other";
        manifest=CustomWidgetManifestParser.Parse(doc.ToJsonString()).Manifest!;
        var invalid=WidgetCreationIntent.Read("计算器").Infer(manifest,manifest.State,_=>true,_=>true);
        Assert.DoesNotContain("arithmetic",invalid.Planned);
    }

    [Fact]
    public void ARecoveredDuplicateIsSpannedOnlyIfUnreferenced()
    {
        var root=JsonNode.Parse(Keypad())!;
        var graph=root["elements"]!;
        var left=graph["btn14"]!;
        left["variant"]="accent";
        left["onClick"]!["type"]="script";
        left["onClick"]!["script"]="logic.js";
        graph["btn15"]=left.DeepClone();
        graph["btn15"]!["column"]=3;
        const string logic="export function handle(ctx){}";
        var workspace=new StudioWorkspaceEngine(root.ToJsonString(),logic);
        workspace.NormalizeDomInPlace();
        var normalized=workspace.ManifestRoot!["elements"]!;
        Assert.Null(normalized["btn15"]);
        Assert.Equal(2,normalized["btn14"]!["columnSpan"]!.GetValue<int>());
        var referenced=new StudioWorkspaceEngine(root.ToJsonString(),logic+" // btn15");
        referenced.NormalizeDomInPlace();
        Assert.NotNull(referenced.ManifestRoot!["elements"]!["btn15"]);
    }

    [Fact]
    public void UnsafeOrAmbiguousControlsDoNotGetGuessed()
    {
        var raw=JsonNode.Parse(Keypad())!;
        raw["elements"]!["btn8"]!["onClick"]=new JsonObject{["type"]="url.open",["url"]="https://example.invalid/"};
        var m=CustomWidgetManifestParser.Parse(raw.ToJsonString()).Manifest!;
        var test=WidgetCreationIntent.Read("计算器").Infer(m,m.State,_=>true,_=>true);
        Assert.Empty(test.Steps);
        Assert.Equal("unverified",test.Evidence(true)["outcome"]!.ToString());
    }
}
