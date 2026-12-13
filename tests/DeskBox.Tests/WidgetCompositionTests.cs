using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class WidgetCompositionTests
{
    private static JsonObject Sample() => JsonNode.Parse(WidgetCompositionGuide.Example)!.AsObject();

    [Fact]
    public void ReusableComponents_AreExpandedForNativeRenderingOnly()
    {
        var report=CustomWidgetCompilerPipeline.Compile(WidgetCompositionGuide.Example);
        Assert.False(report.HasHardErrors,string.Join(" / ",report.HardDiagnostics.Select(x=>x.Message)));
        Assert.Contains("\"components\"",report.NormalizedManifestJson);
        Assert.DoesNotContain("read__label",report.NormalizedManifestJson);
        var manifest=report.Manifest!;
        var nodes=manifest.EnumerateAllNodes().ToDictionary(x=>x.Id!);
        Assert.Equal("Card",nodes["read"].Type);
        Assert.Equal("Reading",nodes["read__label"].Text);
        Assert.Equal(new WidgetComponentOrigin("read","counter","label"),manifest.ComponentOrigins!["read__label"]);
        Assert.Equal("Practice",nodes["study__label"].Text);
        Assert.Equal("0",manifest.State["study__n"]);
        Assert.Equal("0",manifest.State["read__n"]);
        Assert.Equal("state.read__n",nodes["read__plus"].OnClick[0].Key);
        Assert.Equal("total",nodes["read__plus"].OnClick[1].Key);
        Assert.DoesNotContain(nodes.Values,n=>n.Type=="Component");
        Assert.DoesNotContain(report.SoftDiagnostics,d=>d.Message.Contains("logic.js is missing"));
    }

    [Fact]
    public async Task TwoInstances_ShareAnEventButNotLocalState_AndSurviveReload()
    {
        string temp=Directory.CreateTempSubdirectory().FullName;
        try
        {
            string id=Guid.NewGuid().ToString("N");
            var store=new CustomWidgetDataStore(id,temp);
            await store.WriteWorkspaceBundleAsync(WidgetCompositionGuide.Example,null,locales:null);
            var loc = new LocalizationService(new SettingsService());
            CustomWidgetViewModel Open() => new(new WidgetConfig {Id=id,WidgetKind=WidgetKind.Custom},loc,store:store);
            using (var vm=Open())
            {
                await vm.InitializeAsync();
                var node=vm.Manifest.EnumerateAllNodes().Single(n=>n.Id=="read__plus");
                await vm.ExecuteActionsAsync(node.OnClick);
                Assert.Equal("1",vm.State["read__n"]);
                Assert.Equal("0",vm.State["study__n"]);
                Assert.Equal("1",vm.State["total"]);
                Assert.Equal("10",vm.Computed["percent"].GetString());
            }
            using var restored=Open();
            await restored.InitializeAsync();
            Assert.Equal("1",restored.State["read__n"]);
            Assert.Equal("0",restored.State["study__n"]);
            Assert.Equal("10",restored.Computed["percent"].GetString());
        }
        finally { Directory.Delete(temp,true); }
    }

    [Fact]
    public void CompositionRejectsCyclesBadPropsAndCollidingIds()
    {
        void Invalid(Action<JsonObject> change)
        {
            var json=Sample();
            change(json);
            var parsed=CustomWidgetManifestParser.Parse(json.ToJsonString());
            Assert.Contains(parsed.Diagnostics,d=>d.Code=="composition.invalid" && d.IsError);
        }
        Invalid(j=>j["elements"]!["read"]!["props"]!.AsObject().Remove("label"));
        Invalid(j=>j["elements"]!["read"]!["props"]!["typo"]=2);
        Invalid(j=>j["elements"]!["read"]!["props"]!["label"]=new JsonObject());
        Invalid(j=>j["elements"]!["read"]!["component"]="unknown");
        Invalid(j=>j["events"]!["record"]=JsonNode.Parse("""[{"type":"event.emit","name":"record"}]"""));
        Invalid(j=>j["elements"]!["read__plus"]=new JsonObject {["type"]="Text"});
        Invalid(j=>j["state"]!["study__n"]=7);
        Invalid(j=>j["components"]!["counter"]!["elements"]!["plus"]=JsonNode.Parse("""{"type":"Component","component":"counter","props":{"label":"recursive"}}"""));
        Invalid(j=>j["components"]!["counter"]!["elements"]!["label"]!["text"]="${$props.missing}");
        Invalid(j=>j["components"]!["counter"]!["elements"]!["label"]!["text"]="${$local.missing}");
    }

    [Fact]
    public void NamedActions_CannotBypassNormalValidationOrThePreviewSandbox()
    {
        var root=Sample();
        root["events"]!["record"]=JsonNode.Parse("""[{"type":"totally.unsupported"}]""");
        Assert.Contains(CustomWidgetManifestParser.Parse(root.ToJsonString()).Diagnostics,d=>d.IsError);
        root["events"]!["record"]=JsonNode.Parse("""[{"type":"clipboard.copy","value":"test"}]""");
        var button=CustomWidgetManifestParser.Parse(root.ToJsonString()).Manifest!.EnumerateAllNodes().Single(n=>n.Id=="read__plus");
        var runtime=new WidgetPreviewRuntime();
        runtime.CheckDispatched(button.OnClick);
        Assert.Equal("clipboard.copy",runtime.Blocked);
    }

    [Fact]
    public void ParameterValuesRemainTypedAndInstancePlacementIsPreserved()
    {
        var j=Sample();
        j["components"]!["counter"]!["params"]!["height"]=56;
        j["components"]!["counter"]!["elements"]!["plus"]!["height"]="${$props.height}";
        j["elements"]!["read"]!["props"]!["height"]=42;
        j["elements"]!["read"]!["column"]=1;
        var nodes=CustomWidgetManifestParser.Parse(j.ToJsonString()).Manifest!.EnumerateAllNodes().ToDictionary(x=>x.Id!);
        Assert.Equal(42,nodes["read__plus"].Height);
        Assert.Equal(56,nodes["study__plus"].Height);
        Assert.Equal(1,nodes["read"].Column);
    }

    [Fact]
    public void PatchingOneInstancePreservesItsSiblingsAndSharedDefinitions()
    {
        var raw = Sample();
        raw["components"]!["counter"]!["params"]!["note"] = "A";
        raw["elements"]!["read"]!["props"]!["note"] = "B";
        var workspace = new StudioWorkspaceEngine(raw.ToJsonString());
        Assert.True(StudioToolTransport.TryParseEditManifestArgs("""
            {"upsertElements":{"read":{"props":{"label":"Books"}}},"patchRoot":{"computed":{"twice":"state.total * 2"},"events":{"clear":[{"type":"state.set","key":"total","value":0}]}}}
            """,out var req,out _));
        Assert.True(workspace.ApplyFlatManifestEdit(req!).Succeeded);
        var updated = workspace.ManifestRoot!;
        Assert.Equal("B",updated["elements"]!["read"]!["props"]!["note"]!.ToString());
        Assert.Equal("Practice",updated["elements"]!["study"]!["props"]!["label"]!.ToString());
        Assert.NotNull(updated["events"]!["record"]);
        Assert.NotNull(updated["computed"]!["percent"]);
        Assert.Equal("Books",CustomWidgetManifestParser.Parse(updated.ToJsonString()).Manifest!
            .EnumerateAllNodes().Single(n=>n.Id=="read__label").Text);
    }

    [Fact]
    public async Task McpCanReturnAnIntentPlanAndExecutableExample()
    {
        async Task<string> Get(object args)
        {
            string rpc=JsonSerializer.Serialize(new {id=1,jsonrpc="2.0",method="tools/call",@params=new {name="deskbox_get_widget_spec",arguments=args}});
            using var response=JsonDocument.Parse((await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc,"unused"))!);
            return response.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        string spec=await Get(new {detail="composition"});
        Assert.Contains(WidgetCompositionGuide.Example,spec);
        var plan=JsonNode.Parse(await Get(new {detail="plan",request="两个重复卡片并排，按钮ID为confirm",width=480,height=320}))!;
        Assert.Contains("Grid",plan["flow"]!.ToString());
        Assert.Contains("Component",plan["reuse"]!.ToString());
        Assert.Equal("confirm",plan["requiredIds"]![0]!.ToString());
    }
}

public sealed class WidgetComputedTests
{
    private const string Header = """
        {"schemaVersion":1,"id":"custom.formulas","name":"Totals","root":"v","elements":{"v":{"type":"Text","text":"${computed.total}"}},"state":{"rate":"2"},"collections":{"rows":{}},"computed":
        """;
    private static CustomWidgetViewModel Preview(string json)
    {
        var vm=new CustomWidgetViewModel(new WidgetConfig { Id="__formula_test", WidgetKind=WidgetKind.Custom },
            new LocalizationService(new SettingsService()),isPreviewOnly:true) { IsUntrustedStagePreview=true };
        vm.ApplyPreviewBundle(json,null,preserveRuntimeData:false);
        return vm;
    }

    [Fact]
    public async Task ChainedFormulas_ReevaluateOnDataChanges_AndDoNotPersistAsState()
    {
        string json=Header+"""{"total":"computed.amount * state.rate","amount":"sum(rows,'price')","avg":"avg(rows,'price')","lowest":"min(rows,'price')","highest":"max(rows,'price')","valid":"countIf(rows,'valid')","red":"countIf(rows,'color','red')","n":"count(rows)"}}""";
        Assert.False(CustomWidgetCompilerPipeline.Compile(json).HasHardErrors);
        using var vm=Preview(json);
        Assert.Equal("0",vm.Computed["total"].GetString());
        Assert.Equal("",vm.Computed["avg"].GetString());
        Assert.True(vm.ApplyPreviewSampleDataJson("""{"collections":{"rows":[{"price":3.5,"valid":true,"color":"red"},{"price":4.5,"valid":false},{"price":"?"}]}}"""));
        string? Value(string key)=>vm.Computed[key].GetString();
        Assert.Equal("16",Value("total"));
        Assert.Equal("4",Value("avg"));
        Assert.Equal("3.5",Value("lowest"));
        Assert.Equal("4.5",Value("highest"));
        Assert.Equal("1",Value("valid"));
        Assert.Equal("1",Value("red"));
        Assert.Equal("3",Value("n"));
        vm.SetStateValueWithoutRebuild("state.rate","3");
        Assert.Equal("24",Value("total"));
        Assert.Same(vm.Computed,vm.Computed);
        await vm.ExecuteActionsAsync(CustomWidgetManifestParser.ParseDispatchedActions("""
            [{"type":"collection.append","collection":"rows","fields":{"price":"2"}},
             {"type":"state.set","key":"latest","value":"${computed.total}"}]
            """));
        Assert.Equal("30",vm.State["latest"]);
        Assert.DoesNotContain("total",vm.State.Keys);
    }

    [Theory]
    [InlineData("""{"total":"computed.total+1"}""","computed.cycle")]
    [InlineData("""{"total":"computed.n", "n":"computed.total"}""","computed.cycle")]
    [InlineData("""{"total":"computed.unknown"}""","computed.missing")]
    [InlineData("""{"total":"$secrets.token"}""","computed.scope")]
    [InlineData("""{"total":"sum(unknown,'price')"}""","computed.collection")]
    [InlineData("""{"total":"sum(rows,'price'"}""","computed.invalid")]
    [InlineData("""{"total":25}""","computed.invalid")]
    public void BadFormulasHaveLocalDiagnostics(string formula,string code)
    {
        var parsed=CustomWidgetManifestParser.Parse(Header+formula+"}");
        Assert.Contains(parsed.Diagnostics,d=>d.IsError && d.Code==code && d.Path.StartsWith("$.computed",StringComparison.Ordinal));
    }
}
