using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class StudioWorkspaceEngineAndStreamingTests
{
    private const string Meter = """
        {"schemaVersion":1,"id":"custom.percentage","name":"Humidity","script":{"entry":"logic.js"},
        "state":{"value":0},"root":"body","elements":{"body":{"type":"Stack","children":["reading","change"]},
        "reading":{"type":"Text","text":"${$computed.fmt}"},
        "change":{"type":"Button","text":"Next","onClick":{"type":"script.run","fn":"advance"}}}}
        """;
    private const string Init = "export function onInit(ctx){ctx.computed.fmt = String(ctx.state.value)+'%';}";
    private const string Advance = "export function advance(ctx){ctx.state.value+=1;onInit(ctx);}";
    private static readonly string CutBundle = "{\"manifest\":" + Meter + ",\"logicJs\":\"export function onInit(ctx) { // UNFINISHED_";
    private static string StepCall(int n,string name,string args,string reason="tool_calls") =>
        BuildSingleToolCallWithFinishReasonSse($"c{n}",name,args,reason);
    private static string Part(string name,string source,bool last=false) =>
        new JsonObject { ["part"]=name,["content"]=source,["final"]=last }.ToJsonString();
    private static string FinishPart(int n,string name,string source) =>
        BuildToolCallsSse([($"c{n}","patch_script",Part(name,source,true)),($"f{n}","finish_turn","""{"kind":"edit","reply":"Created."}""")]);

    private static async Task<(StudioTurnResult Result, List<string> Requests)> RunRecovery(
        Func<int,string> next, CancellationToken ct=default)
    {
        var folder=Directory.CreateTempSubdirectory("DeskBox-Recovery-");
        try
        {
            using var keys=new CustomWidgetAiCredentialStore(folder.FullName);
            keys.Upsert(new AiProviderCredentialEntry("openai","test-only",CustomModel:"gpt-4o",ThinkingMode:"disabled"));
            using var prefs=new CustomWidgetStudioPreferencesStore(Path.Combine(folder.FullName,"prefs.json"));
            var capture=new CapturingHttpHandler((_,_,n)=>new HttpResponseMessage(HttpStatusCode.OK)
                {Content=new StringContent(next(n),Encoding.UTF8,"text/event-stream")});
            using var http=new HttpClient(capture);
            var service=new CustomWidgetAiGeneratorService(new DeskBoxAiService(keys,prefs,http));
            var result=await service.RunStudioTurnAsync("openai","Make an adjustable humidity meter",uiLanguage:"en-US",
                turnIntent:StudioTurnIntent.Edit,cancellationToken:ct);
            return (result,capture.RequestBodies);
        }
        finally { folder.Delete(recursive:true); }
    }

    [Fact]
    public async Task TruncatedModuleRecoversInCompiledPartsAndDoesNotEchoIncompleteArguments()
    {
        var (turn,calls)=await RunRecovery(n=>n switch
        {
            1=>StepCall(n,"write_bundle",CutBundle+new string('x',24000),"length"),
            2=>StepCall(n,"patch_script","{\"content\":\"UNFINISHED_2"+new string('x',20000),"length"),
            3=>StepCall(n,"patch_script",Part("setup",Init)),
            4=>FinishPart(n,"action",Advance),
            _=>throw new InvalidOperationException()
        });
        Assert.True(turn.Success,turn.ErrorMessage);
        Assert.False(turn.IncompleteOutput);
        Assert.Equal(4,calls.Count);
        Assert.Contains(Init,turn.LogicJs);
        Assert.Contains(Advance,turn.LogicJs);
        Assert.All(calls.Skip(1),body=>Assert.DoesNotContain("UNFINISHED_",body));
        Assert.Contains("advance",calls[2]);
        Assert.True(CustomWidgetScriptEngine.Compile(turn.LogicJs).IsSuccess);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("tool_calls")]
    public async Task SameFailureDifferentBytesStopWithoutFalseSuccess(string finish)
    {
        var (turn,calls)=await RunRecovery(n=>n==1 ? StepCall(n,"write_bundle",CutBundle,"length")
            : StepCall(n,"patch_script","{\"content\":\"UNFINISHED_"+n+new string('x',23000+n),finish));
        Assert.InRange(calls.Count,3,4);
        Assert.All(calls.Skip(1),body=>Assert.DoesNotContain("UNFINISHED_",body));
        Assert.False(turn.Success);
        Assert.True(turn.IncompleteOutput);
        Assert.Contains("custom.percentage",turn.ManifestJson);
        Assert.Empty(turn.Reply);
        Assert.Empty(turn.ChangeSummary);
        Assert.DoesNotContain("script.run",turn.ErrorMessage);
        Assert.Null(turn.Verification);
    }

    [Fact]
    public async Task TransportFailureAfterValidWriteNeverCommitsUnfinishedDraft()
    {
        var bundle=new JsonObject { ["manifest"]=JsonNode.Parse(Meter), ["logicJs"]=Init+"\n"+Advance };
        var (turn,calls)=await RunRecovery(n=>n==1
            ? BuildToolCallsSse([("write","write_bundle",bundle.ToJsonString()),("inspect","test_widget","{}")])
            : throw new HttpRequestException("offline",null,HttpStatusCode.PaymentRequired));
        Assert.InRange(calls.Count,2,5);
        Assert.False(turn.Success);
        Assert.True(turn.IncompleteOutput);
        Assert.Empty(turn.Reply);
        Assert.Null(turn.Verification);
        Assert.Contains("custom.percentage",turn.ManifestJson);
        Assert.Contains("advance",turn.LogicJs);
    }

    [Fact]
    public async Task LostConnectionWithPendingPartsKeepsRepairableDraft()
    {
        var (turn,calls)=await RunRecovery(n=>n switch
        {
            1=>StepCall(n,"write_bundle",CutBundle,"length"),
            2=>StepCall(n,"patch_script",Part("init",Init)),
            _=>throw new HttpRequestException("offline")
        });
        Assert.False(turn.Success);
        Assert.True(turn.IncompleteOutput);
        Assert.Empty(turn.Reply);
        Assert.Contains("custom.percentage",turn.ManifestJson);
        Assert.Contains("onInit",turn.LogicJs);
        Assert.InRange(calls.Count,3,6);
    }

    [Fact]
    public void StagingPreservesExistingCodeChecksExportsAndIsIdempotent()
    {
        const string old="export function prior(){}";
        var workspace=new StudioWorkspaceEngine(Meter,old);
        var assembly=new StudioScriptAssembly();
        Assert.True(assembly.Stage(workspace,new("base",Init,false)).Succeeded);
        Assert.True(assembly.Stage(workspace,new("base",Init,false)).Succeeded);
        Assert.Equal(1,assembly.Version);
        Assert.Equal(old,workspace.LogicJs);
        var broken=assembly.Stage(workspace,new("base","export function onInit(",true));
        Assert.False(broken.Succeeded);
        Assert.Equal(Init,assembly.Draft);
        Assert.False(assembly.Stage(workspace,new("duplicate",Init,true)).Succeeded);
        var missing=assembly.Stage(workspace,new("base",Init,true));
        Assert.Contains("advance",missing.Summary);
        Assert.True(assembly.Pending);
        Assert.Equal(old,workspace.LogicJs);
        Assert.True(assembly.Stage(workspace,new("next",Advance,true)).Succeeded);
        Assert.False(assembly.Pending);
        Assert.Contains("onInit",workspace.LogicJs);
        Assert.Contains("advance",workspace.LogicJs);
        Assert.Null(assembly.Draft);
        Assert.False(assembly.Stage(workspace,new("oversize",new string('大',50000),false)).Succeeded);
    }

    [Theory]
    [InlineData("""{"part":"a","hunks":[],"content":"x"}""")]
    [InlineData("""{"part":"a","content":"x","final":"true"}""")]
    [InlineData("""{"content":"x","final":true}""")]
    [InlineData("""{"part":"a","content":"first","content":"other"}""")]
    public void MalformedPartNeverBecomesAnUnconditionalReplacement(string json)
    {
        Assert.False(StudioToolTransport.TryParsePatchScriptArgs(json,out _,out _,out _,out _));
        Assert.False(StudioToolTransport.TryParsePatchScriptArgs(json,out _,out _,out _));
    }

    [Fact]
    public void FormulaMethodsAreCheckedOnlyOnCodeAndOnlyForAuthoredDrafts()
    {
        var manifest=JsonNode.Parse(Meter)!.AsObject();
        manifest.Remove("script");
        manifest["elements"]!["body"]!["children"]=new JsonArray("reading");
        manifest["elements"]!.AsObject().Remove("change");
        manifest["computed"]=new JsonObject {["fmt"]="state.value.imaginary(1)"};
        var bad=CustomWidgetScriptValidator.ValidateWorkspaceBundle(manifest.ToJsonString(),strictAuthoring:true);
        Assert.Contains(bad.Diagnostics,d=>d.Code=="computed.unsupported_method" && d.IsError);
        var loaded=CustomWidgetScriptValidator.ValidateWorkspaceBundle(manifest.ToJsonString(),strictAuthoring:false);
        Assert.DoesNotContain(loaded.Diagnostics,d=>d.Code=="computed.unsupported_method");
        foreach(string text in new[] {"state.value.trim()", "state.value.toUpperCase()", "'a.imaginary(1)'",
            "a.imaginary(1) ${state.value}", "state.value.replace('x','y')"})
        {
            manifest["computed"]!["fmt"]=text;
            var valid=CustomWidgetScriptValidator.ValidateWorkspaceBundle(manifest.ToJsonString(),strictAuthoring:true);
            Assert.DoesNotContain(valid.Diagnostics,d=>d.Code=="computed.unsupported_method");
        }
    }

    [Fact]
    public void ScriptOutputCannotBeSilentlyShadowedByAFormula()
    {
        var manifest=JsonNode.Parse(Meter)!.AsObject();
        manifest["computed"]=new JsonObject {["fmt"]="'static'"};
        var bad=CustomWidgetScriptValidator.ValidateWorkspaceBundle(manifest.ToJsonString(),Init+"\n"+Advance,strictAuthoring:true);
        Assert.Contains(bad.Diagnostics,d=>d.Code=="computed.shadowed_output" && d.IsError);
        manifest["computed"]=new JsonObject {["other"]="computed.fmt"};
        var valid=CustomWidgetScriptValidator.ValidateWorkspaceBundle(manifest.ToJsonString(),Init+"\n"+Advance,strictAuthoring:true);
        Assert.DoesNotContain(valid.Diagnostics,d=>d.Code=="computed.shadowed_output");
    }

    [Theory]
    [InlineData("Expected end of string but instead reached end of data.",true)]
    [InlineData("',' is invalid after a property name. Expected a ':'. LineNumber: 0 | BytePositionInLine: 7",false)]
    [InlineData("Unexpected end of input", true)]
    [InlineData("Invalid after a single JSON value. Expected end of data.",false)]
    public void LengthAndSyntaxAreDifferentFailureClasses(string message,bool truncated) =>
        Assert.Equal(truncated,StudioAiTurnOrchestrator.IsTruncatedJsonError(message));

    [Fact]
    public async Task TwoInvalidFinishesDoNotCauseAnotherFullRewrite()
    {
        var (result,requests)=await RunRecovery(n=>n switch
        {
            1=>StepCall(n,"write_bundle",CutBundle,"length"),
            2=>StepCall(n,"patch_script",new JsonObject {["content"]=Init+"\n"+Advance}.ToJsonString()),
            _=>StepCall(n,"finish_turn","{\"kind\",\"edit\"}")
        });
        Assert.Equal(4,requests.Count);
        Assert.True(result.Success,result.ErrorMessage);
        Assert.Contains("advance",result.LogicJs);
        Assert.DoesNotContain("UNFINISHED_",requests.Last());
    }

    [Fact]
    public async Task IncompletePartsNeverProduceAnApprovedEditEvenWithFinishTurn()
    {
        var (result,calls)=await RunRecovery(n=>n==1 ? StepCall(n,"write_bundle",CutBundle,"length")
            : BuildToolCallsSse([($"p{n}","patch_script",Part("initial",Init)),($"f{n}","finish_turn","""{"kind":"edit","reply":"Done!"}""")]));
        Assert.InRange(calls.Count,3,5);
        Assert.False(result.Success);
        Assert.Empty(result.Reply);
        Assert.Equal("draft",StudioTurnRecovery.Delivery(result));
        Assert.Contains("onInit",result.LogicJs);
    }

}
