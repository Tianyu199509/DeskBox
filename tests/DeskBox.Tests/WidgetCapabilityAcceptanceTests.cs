using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetCapabilityAcceptanceTests
{
    private const string Draft="""
        {"schemaVersion":1,"id":"custom.history","name":"Count","root":"root","state":{"n":7,"memo":""},
        "elements":{"root":{"type":"Stack","children":["amount","add","memo"]},
        "amount":{"type":"Text","text":"${state.n}"},
        "add":{"type":"Button","text":"More","onClick":{"type":"state.increment","key":"n","value":2}},
        "memo":{"type":"TextArea","bind":"state.memo"}}}
        """;

    [Fact]
    public async Task EarlierActionsAreComparedWithTheAcceptedRevision()
    {
        var before=new WidgetPreviewBundle(Draft,null,null);
        var lost=before with {Manifest=Draft.Replace("\"value\":2","\"value\":4")};
        var result=await WidgetBehaviorContinuity.CheckAsync(before,lost,CancellationToken.None);
        Assert.Equal("changed",result.Status);
        Assert.Contains("#add",result.Conflict);
        var copy=before with {Manifest=Draft.Replace("More","Again")};
        Assert.Null((await WidgetBehaviorContinuity.CheckAsync(before,copy,CancellationToken.None)).Conflict);
        var binding=before with {Manifest=Draft.Replace("state.memo","state.n")};
        Assert.Contains("#memo",(await WidgetBehaviorContinuity.CheckAsync(copy,binding,CancellationToken.None)).Conflict);
        Assert.DoesNotContain("Again",WidgetBehaviorContinuity.Describe(copy.Manifest));
        var fixedLabel=before with {Manifest=Draft.Replace("${state.n}","7")};
        Assert.Contains("#amount",(await WidgetBehaviorContinuity.CheckAsync(before,fixedLabel,CancellationToken.None)).Conflict);
    }

    [Theory]
    [InlineData("再加一个搜索框",true)]
    [InlineData("只美化一下，别动功能",true)]
    [InlineData("把按钮文字改成下一步",true)]
    [InlineData("现在改成每次加一",false)]
    [InlineData("删除上一个按钮",false)]
    [InlineData("改变之前的读取方式",false)]
    public void RespectDeliberateChanges(string text,bool expected) =>
        Assert.Equal(expected,WidgetCreationIntent.Read(text).PreserveInteractions);

    [Theory]
    [InlineData("我用的是 350 毫升的杯子，每次喝完点一下",350)]
    [InlineData("我的杯子 350 毫升，点一下记下几杯",null)]
    [InlineData("我的杯子有 200 毫升和 500 毫升，喝完点一下",null)]
    public void DistinguishAGivenMeasurementFromCounts(string text,int? expected) =>
        Assert.Equal(expected,WidgetCreationIntent.Read(text).Delta);

    [Fact]
    public void GeneralGuidanceDoesNotMaskAnExternalDependency()
    {
        string text="替我做个可以随时调整的小工具吧";
        Assert.Contains("native data shape",WidgetNativeAuthoring.ByShape);
        Assert.True(WidgetCreationIntent.Read(text).SuggestByShape(text));
        Assert.False(WidgetCreationIntent.Read("网页接口获取内容").SuggestByShape("网页接口获取内容"));
        Assert.False(WidgetCreationIntent.Read("先问我需要什么").SuggestByShape("先问我需要什么"));
    }

    [Fact]
    public void LocalAliasesAreRepairedWithoutRewritingOtherActionTypes()
    {
        const string raw="""
            {"schemaVersion":1,"id":"custom.actions","name":"test","root":"root",
             "state":{"flip":false},"collections":{"data":{}},
             "elements":{"root":{"type":"Stack","children":["change","tbl"]},
             "change":{"type":"Button","text":"Change","onClick":{"action":"state.toggle","key":"flip"}},
             "tbl":{"type":"Table","collection":"data","columns":[{"key":"qty","width":"sm","header":"Qty"}]}}}
            """;
        var compiled=CustomWidgetCompilerPipeline.Compile(raw);
        Assert.False(compiled.HasHardErrors);
        var nodes=compiled.Manifest!.EnumerateAllNodes().ToDictionary(n=>n.Id!);
        Assert.Equal("state.toggle",nodes["change"].OnClick.Single().Type);
        Assert.Equal("*",nodes["tbl"].TableColumns.Single().Width);
        Assert.True(CustomWidgetCompilerPipeline.Compile(raw.Replace("state.toggle","url.open")).HasHardErrors);
    }

    [Theory]
    [InlineData("!state.keyword || ($item.name || '').toLowerCase().includes(state.keyword.toLowerCase()) || ($item.owner || '').toLowerCase().includes(state.keyword.toLowerCase())","name","owner")]
    [InlineData("!state.keyword || ($item.title || '').toLowerCase().includes(state.keyword.toLowerCase()) || ($item.author || '').toLowerCase().includes(state.keyword.toLowerCase())","title","author")]
    [InlineData("!state.keyword || ($item.item || '').toLowerCase().includes(state.keyword.toLowerCase())","item",null)]
    public void EvaluateCustomTableFiltersWithEmptyMatchingAndUnrelatedSearch(string filter,string first,string? second)
    {
        bool Test(string input,string field)
        {
            var ctx=new CustomWidgetEvaluationContext { State=new Dictionary<string,string>{{"keyword",input}} };
            var record=new CustomWidgetRecord{Id="test",Fields=new Dictionary<string,string>{{field,"DeskBox"}}};
            return CustomWidgetExpressionEvaluator.EvaluateCondition(filter,ctx.WithItem(record,0));
        }
        Assert.True(Test("",first));
        Assert.True(Test("skB",first));
        if(second!=null)Assert.True(Test("box",second));
        Assert.False(Test("missing",first));
    }

    private sealed class Transport : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Assert.Equal("https://bench.example.com/feed",request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get,request.Method);
            await Task.Delay(12,ct);
            Calls++;
            if(Calls==2)return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if(Calls==3)return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{",Encoding.UTF8,"application/json")};
            if(Calls==4)return new HttpResponseMessage(HttpStatusCode.NotModified);
            int value=Calls==1?13:29;
            var response=new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content=new StringContent(JsonSerializer.Serialize(new{data=new{value,rows=new[]{new{count=value}}}}),Encoding.UTF8,"application/json")
            };
            response.Headers.ETag=new System.Net.Http.Headers.EntityTagHeaderValue("\"version-"+Calls+"\"");
            return response;
        }
    }

    [Fact]
    public async Task MapAsyncSourceKeepLastGoodValueThenRecover()
    {
        const string raw="""
            {"schemaVersion":1,"id":"custom.lab-data","name":"Data","root":"output","state":{"total":0},
            "collections":{"items":{"maxItems":4}},
            "sources":[{"type":"httpJson","id":"stock","intervalMs":600000,"url":"https://bench.example.com/feed",
            "targetCollection":"items","itemsPath":"data.rows","stateMap":{"total":"data.value"},"fieldMap":{"qty":"count"}}],
            "elements":{"output":{"type":"Text","text":"${state.total}"}}}
            """;
        var parsed=CustomWidgetManifestParser.Parse(raw).Manifest!;
        var spec=Assert.Single(parsed.Sources);
        var cache=Directory.CreateTempSubdirectory("deskbox-field-source-");
        try
        {
            using var handler=new Transport();
            var engine=new CustomWidgetNetworkSourceEngine(cache.FullName,handler,
                dnsResolver:static (_,_)=>Task.FromResult(new[]{IPAddress.Parse("93.184.216.34")}));
            var first=await engine.FetchAsync(spec,spec.Url!);
            Assert.True(first.Succeeded,first.ErrorMessage);
            Assert.Equal("13",first.StateUpdates["total"].ToString());
            Assert.Equal("13",Assert.Single(first.Items).Fields["qty"]);
            var unavailable=await engine.FetchAsync(spec,spec.Url!);
            Assert.False(unavailable.Succeeded);
            var offline=engine.TryLoadCachedOutcome(spec,spec.Url!);
            Assert.NotNull(offline);
            Assert.True(offline.FromDiskCache);
            Assert.Equal("13",offline.StateUpdates["total"].ToString());
            var broken=await engine.FetchAsync(spec,spec.Url!);
            Assert.False(broken.Succeeded);
            Assert.Equal("13",engine.TryLoadCachedOutcome(spec,spec.Url!)!.StateUpdates["total"].ToString());
            var unchanged=await engine.FetchAsync(spec,spec.Url!);
            Assert.True(unchanged.NotModified);
            Assert.Equal("13",unchanged.StateUpdates["total"].ToString());
            var recovered=await engine.FetchAsync(spec,spec.Url!);
            Assert.True(recovered.Succeeded,recovered.ErrorMessage);
            Assert.Equal("29",recovered.StateUpdates["total"].ToString());
            Assert.Equal("29",Assert.Single(recovered.Items).Fields["qty"]);
            Assert.Equal("29",engine.TryLoadCachedOutcome(spec,spec.Url!)!.StateUpdates["total"].ToString());
            Assert.Equal(5,handler.Calls);
            if(Environment.GetEnvironmentVariable("DESKBOX_WIDGET_SOURCE_EVIDENCE") is {Length:>0} folder)
            {
                var sample=new[]{first,offline,unchanged,recovered}.Select(x=>new {
                    state=x.StateUpdates,collections=new {items=x.Items.Select(item=>item.Fields)},cached=x.FromDiskCache
                });
                await File.WriteAllTextAsync(Path.Combine(folder,"source-fixtures.json"),JsonSerializer.Serialize(sample));
            }
        }
        finally {cache.Delete(true);}
    }
}
