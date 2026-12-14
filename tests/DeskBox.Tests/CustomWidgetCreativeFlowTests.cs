using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetCreativeFlowTests
{
    private const string Counter="""
        {"schemaVersion":1,"id":"deskbox.probe","version":"1.0.0","name":"Counter","origin":"official",
         "state":{"n":1},"root":"body","elements":{
         "body":{"type":"Stack","children":["value","add"]},"value":{"type":"Text","text":"${state.n}"},
         "add":{"type":"Button","text":"Add","onClick":{"type":"state.increment","key":"n","value":1}}}}
        """;
    private static readonly WidgetPreviewBundle Source=new(Counter,null,null);

    private static JsonObject Release(string version="1.0.0",string min="1.0.0",string? digest=null) => new()
    {
        ["id"]="probe",["version"]=version,["minAppVersion"]=min,
        ["bundlePath"]=$"packages/probe/{version}.dbxwidget",["sha256"]=digest??new string('a',64),
        ["category"]="tools",["tags"]=new JsonArray("reading"),["featured"]=true,
        ["names"]=new JsonObject { ["en-US"]="Counter" },["descriptions"]=new JsonObject { ["en-US"]="Quick count" }
    };

    private static string Signed(ECDsa signer,int revision,params JsonObject[] rows)
    {
        var payload=new JsonObject
        {
            ["schemaVersion"]=3,["keyId"]="official",["revision"]=revision,["templates"]=new JsonArray(rows)
        };
        using var doc=JsonDocument.Parse(payload.ToJsonString());
        byte[] bytes=WidgetMarketIndex.SigningBytes(doc.RootElement);
        return new JsonObject
        {
            ["signed"]=payload, ["contentSha256"]=Convert.ToHexString(SHA256.HashData(bytes)),
            ["signature"]=Convert.ToHexString(signer.SignData(bytes,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
        }.ToJsonString();
    }

    private sealed class Handler(Func<Uri,HttpResponseMessage> onGet):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            Task.FromResult(onGet(request.RequestUri!));
    }

    [Fact]
    public void SignedTracks_RejectAlterationUnsafeRoutesAndDuplicates()
    {
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key=signer.ExportSubjectPublicKeyInfoPem();
        var raw=Signed(signer,5,Release(),Release("1.0.4","1.6.2"),Release("2.0.0","1.6.3"));
        var parsed=WidgetMarketIndex.Parse(raw,key);
        Assert.Equal("1.0.4",parsed.Select(new Version(1,6,2,0)).Single().Version);
        Assert.Equal("2.0.0",parsed.Select(new Version(1,6,3,0)).Single().Version);
        Assert.Throws<InvalidDataException>(()=>WidgetMarketIndex.Parse(raw.Replace("Quick count","Modified"),key));
        Assert.Throws<InvalidDataException>(()=>WidgetMarketIndex.Parse(Signed(signer,6,Release(),Release()),key));
        var invalid=Release();
        invalid["bundlePath"]="../escape.dbxwidget";
        Assert.Throws<InvalidDataException>(()=>WidgetMarketIndex.Parse(Signed(signer,7,invalid),key));
    }

    [Fact]
    public async Task CatalogIsLazy_RejectsWrongBytesFallsBackAndSurvivesOfflineRestart()
    {
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key=signer.ExportSubjectPublicKeyInfoPem();
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            using var stream=new MemoryStream();
            using (var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
            {
                using var entry=zip.CreateEntry("manifest.json").Open();
                entry.Write(Encoding.UTF8.GetBytes(Counter));
            }
            byte[] data=stream.ToArray();
            string signed=Signed(signer,8,Release(digest:Convert.ToHexStringLower(SHA256.HashData(data))));
            var urls=new List<string>();
            var handler=new Handler(uri=>
            {
                urls.Add(uri.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content=new ByteArrayContent(uri.Host=="deskbox.fun"?new byte[]{0}:data) };
            });
            var market=new CustomWidgetRemoteCatalogService(folder.FullName,handler,null,key);
            Assert.True(market.InstallIndex(signed));
            Assert.True(market.GetMergedOfficialTemplates().Single(e=>e.Id=="probe").PackageRequired);
            Assert.Empty(urls);
            var opened=await Task.WhenAll(market.OpenMarketTemplateAsync("probe"),market.OpenMarketTemplateAsync("probe"));
            Assert.All(opened,package=>Assert.Contains("deskbox.probe",package!.ManifestJson));
            Assert.Equal(2,urls.Count);
            Assert.EndsWith("/widgets/packages/probe/1.0.0.dbxwidget",urls[0]);
            Assert.EndsWith("/catalog/packages/probe/1.0.0.dbxwidget",urls[1]);
            var cold=new CustomWidgetRemoteCatalogService(folder.FullName,new Handler(_=>throw new InvalidOperationException()),null,key);
            Assert.NotNull(await cold.OpenMarketTemplateAsync("probe"));
            Assert.Throws<InvalidDataException>(()=>cold.InstallIndex(Signed(signer,7,Release())));
            Assert.True(cold.InstallIndex(Signed(signer,9,new JsonObject { ["id"]="probe",["deprecated"]=true })));
            Assert.Null(await cold.OpenMarketTemplateAsync("probe"));
        }
        finally { folder.Delete(true); }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task MarketSync_ReportsFailureAndPerEntryDiffAndRevalidatesBothIndexes()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key = signer.ExportSubjectPublicKeyInfoPem();
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var requests = new List<(bool Market, bool NoCache, string? Tag)>();
            string? market = null;
            bool notModified = false;
            var handler = new CaptureHandler(request =>
            {
                bool v2 = request.RequestUri!.AbsolutePath.Contains("v2");
                requests.Add((v2, request.Headers.CacheControl?.NoCache == true, request.Headers.IfNoneMatch.FirstOrDefault()?.Tag));
                if (v2 && market is null) return new(HttpStatusCode.ServiceUnavailable);
                if (!v2 && notModified) return new(HttpStatusCode.NotModified);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(v2 ? market! : """{"schemaVersion":2,"marketIndex":true,"widgets":[]}""")
                };
                response.Headers.ETag = new(v2 ? "\"market\"" : "\"bootstrap\"");
                return response;
            });
            var service = new CustomWidgetRemoteCatalogService(folder.FullName, handler, null, key);
            Assert.Equal(CustomWidgetCatalogSyncStatus.OfflineOrFailed, (await service.SyncAsync(force: true)).Status);
            Assert.Null(service.GetLastCheckedUtc());
            Assert.Equal(2, requests.Count(r => r.Market));
            Assert.All(requests, r => Assert.True(r.NoCache));
            static JsonObject Second() => JsonNode.Parse(Release().ToJsonString().Replace("probe", "second"))!.AsObject();
            market = Signed(signer, 1, Release(), Second());
            Assert.Equal(2, (await service.SyncAsync(force: true)).ChangedCount);
            var changed = Release();
            changed["sortOrder"] = 19;
            market = Signed(signer, 2, changed, Second());
            string path = Path.Combine(folder.FullName, "meta.json");
            var meta = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            meta["lastCheckedUtcTicks"] = DateTimeOffset.UtcNow.AddDays(-1).UtcTicks;
            await File.WriteAllTextAsync(path, meta.ToJsonString());
            requests.Clear();
            notModified = true;
            service = new CustomWidgetRemoteCatalogService(folder.FullName, handler, null, key);
            var updated = await service.SyncAsync();
            Assert.Equal(CustomWidgetCatalogSyncStatus.Updated, updated.Status);
            Assert.Equal(1, updated.ChangedCount);
            Assert.True(updated.LastCheckedUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
            Assert.Equal(updated.LastCheckedUtc, service.GetLastCheckedUtc());
            Assert.Equal(new[] { "\"bootstrap\"", "\"market\"" }, requests.Select(r => r.Tag));
            market = null;
            Assert.Equal(CustomWidgetCatalogSyncStatus.OfflineOrFailed, (await service.SyncAsync(force: true)).Status);
            Assert.Equal(updated.LastCheckedUtc, service.GetLastCheckedUtc());
            Assert.Contains(service.GetMergedOfficialTemplates(), e => e.Id == "probe");
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task MarketRemembersImmutableReleasesAndOnlyFallsBackToTheSameBuiltIn()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            CustomWidgetRemoteCatalogService Open() => new(folder.FullName,
                new Handler(_ => new(HttpStatusCode.ServiceUnavailable)), null, signer.ExportSubjectPublicKeyInfoPem());
            var service = Open();
            var prior = service.GetMergedOfficialTemplates().Single(e => e.Id == "ai-pulse");
            var row = JsonNode.Parse(Release("1.0.2").ToJsonString().Replace("probe", "ai-pulse"))!.AsObject();
            row["names"] = new JsonObject { ["ar-SA"] = "Arabic", ["en-US"] = "Wallet" };
            Assert.True(service.InstallIndex(Signed(signer, 1, row.DeepClone().AsObject())));
            Assert.False(service.InstallIndex(Signed(signer, 1, row.DeepClone().AsObject())));
            var card = service.GetMergedOfficialTemplates().Single(e => e.Id == "ai-pulse");
            Assert.Equal("Wallet", card.Name);
            Assert.Equal((prior.DefaultWidth, prior.DefaultHeight, prior.BadgeColorHex),
                (card.DefaultWidth, card.DefaultHeight, card.BadgeColorHex));
            Assert.Null(card.ManifestJson);
            var (fallback, used) = await service.ResolveInstallationAsync("deskbox.ai-pulse", "en-US");
            Assert.True(used);
            Assert.Equal("ai-pulse", fallback!.Id);
            Assert.Equal("USD", JsonNode.Parse(fallback.ManifestJson)!["settings"]![0]!["default"]!.ToString());
            Assert.Null((await service.ResolveInstallationAsync("not-a-template")).Bundle);
            Assert.True(service.InstallIndex(Signed(signer, 2, new JsonObject { ["id"]="ai-pulse", ["deprecated"]=true })));
            Assert.Null((await service.ResolveInstallationAsync("ai-pulse")).Bundle);
            row["sha256"] = new string('b', 64);
            Assert.Throws<InvalidDataException>(() => Open().InstallIndex(Signed(signer, 3, row)));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task IncompatiblePromptIsNotARollbackAndManualRefreshSkipsValidators()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var calls = new List<(bool NoCache, bool HasETag)>();
            var handler = new CaptureHandler(request =>
            {
                calls.Add((request.Headers.CacheControl?.NoCache == true, request.Headers.IfNoneMatch.Any()));
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(calls.Count == 1
                        ? """{"schemaVersion":1,"promptVersion":4,"extraDesignRules":"keep","skillMarkdown":"schemaVersion root elements"}"""
                        : """{"schemaVersion":1,"promptVersion":5,"minAppVersion":"99.0.0","extraDesignRules":"future"}""")
                };
                response.Headers.ETag = new("\"rule\"");
                return response;
            });
            var service = new CustomWidgetRemotePromptService(dir.FullName, handler, new Version(1, 6, 3), _ => true);
            Assert.True(await service.RefreshInBackgroundAsync(force: true));
            Assert.False(await service.RefreshInBackgroundAsync(force: true));
            Assert.Equal(2, calls.Count);
            Assert.All(calls, call => Assert.Equal((true, false), call));
            Assert.Equal(4, service.GetEffectivePromptPack().PromptVersion);
            Assert.False(await service.RefreshInBackgroundAsync());
            Assert.Equal(2, calls.Count);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Combine_NamespacesStateAndActions_AndDoesNotImportScripts()
    {
        var graph=JsonNode.Parse(WidgetRemix.Combine(Source,Source,null).Manifest)!;
        Assert.Equal("n",graph["elements"]!["add"]!["onClick"]!["key"]!.ToString());
        Assert.Equal("part_n",graph["elements"]!["part_add"]!["onClick"]!["key"]!.ToString());
        Assert.Equal("${state.part_n}",graph["elements"]!["part_value"]!["text"]!.ToString());
        Assert.NotNull(graph["state"]!["part_n"]);
        Assert.False(WidgetRemix.CanEmbed(Source with {Logic="export function onInit(ctx) {}"}));
        Assert.False(WidgetRemix.CanEmbed(Source with {Manifest=Counter.Replace("state.increment","file.open")}));
        Assert.Throws<InvalidDataException>(()=>WidgetRemix.Combine(Source,Source,"## Pinned constraints\n- @lock layout"));
    }

    [Fact]
    public void ThreeWayMerge_KeepsEditsAndBlocksConflictsIncludingScripts()
    {
        var fork=CustomWidgetOnboardingHelper.CreateForkBundle(Counter,null,null);
        var local=new WidgetPreviewBundle(fork.ManifestJson.Replace("\"Add\"","\"My add\""),null,null);
        var upstream=Source with {Manifest=Counter.Replace("1.0.0","2.0.0").Replace("${state.n}","Value ${state.n}")};
        var merged=WidgetRemix.Merge(Source,local,upstream,null);
        Assert.Empty(merged.Conflicts);
        Assert.Contains("My add",merged.Draft.Manifest);
        Assert.Contains("Value ${state.n}",merged.Draft.Manifest);
        Assert.Contains(fork.NewManifestId,merged.Draft.Manifest);
        var conflicting=upstream with { Manifest=upstream.Manifest.Replace("\"Add\"","\"Other\"") };
        var blocked=WidgetRemix.Merge(Source,local,conflicting,null);
        Assert.Contains("$.elements.add.text",blocked.Conflicts);
        Assert.Equal(local,blocked.Draft);
        Assert.Contains("logic.js",WidgetRemix.Merge(Source,local with { Logic="local" },
            upstream with { Logic="official" },null).Conflicts);
        Assert.NotEmpty(WidgetRemix.Merge(Source,local,upstream,"## Pinned constraints\n- @lock #value").Conflicts);
    }

    [Fact]
    public void LanguageMetadataIsRegeneratedButTranslationConflictsRemainVisible()
    {
        static CustomWidgetLocaleCatalog Pack(string name,string hint,bool withMeta)
        {
            var map=new Dictionary<string,string> { ["widgetName"]=name,["hint"]=hint };
            return new CustomWidgetLocaleCatalog(withMeta ? CustomWidgetLocaleMeta.BuildFromBaseDictionary("en-US",map):null,
                new Dictionary<string,IReadOnlyDictionary<string,string>> { ["en-US"]=map });
        }
        var before=Source with {Locales=Pack("Name","Hint",false)};
        var local=before with {Locales=Pack("Custom","Hint",true)};
        var upstream=Source with {Manifest=Counter.Replace("1.0.0","1.1.0"),Locales=Pack("Name","New",true)};
        var result=WidgetRemix.Merge(before,local,upstream,null);
        Assert.Empty(result.Conflicts);
        Assert.Equal("Custom",result.Draft.Locales!.Locales["en-US"]["widgetName"]);
        Assert.Equal("New",result.Draft.Locales!.Locales["en-US"]["hint"]);
        Assert.Equal(CustomWidgetLocaleMeta.ComputeTextHash("New"),result.Draft.Locales!.Meta!.Hashes["hint"]);
        Assert.Contains("locales.en-US.widgetName",WidgetRemix.Merge(before,local,upstream with {Locales=Pack("Changed","New",true)},null).Conflicts);
    }

    [Fact]
    public async Task AgentMarket_OmitsRetiredTemplatesAndPreservesTableRemix()
    {
        var catalog = await WidgetRemix.InspectMarketAsync("market", CancellationToken.None);
        Assert.Contains("sys-pulse", catalog);
        foreach (var name in new[] { "project", "ledger", "schedule" })
        {
            Assert.DoesNotContain("\"template\":\"" + name + "\"", catalog);
            Assert.Equal("No compatible template available.", await WidgetRemix.InspectMarketAsync("market/" + name, CancellationToken.None));
        }
        var profile = await WidgetRemix.InspectMarketAsync("market/sys-pulse", CancellationToken.None);
        Assert.Contains("elements", profile);
        Assert.DoesNotContain("seedItems", profile);

        var example = JsonNode.Parse(WidgetAuthoringRecipes.Get("project"))!;
        example["elements"]!["project"]!["columns"]![0]!["header"] = "${$i18n.task}";
        var labels = new Dictionary<string,string> { ["task"]="任务" };
        var localized = new CustomWidgetLocaleCatalog(CustomWidgetLocaleMeta.BuildFromBaseDictionary("zh-CN", labels),
            new Dictionary<string,IReadOnlyDictionary<string,string>> { ["zh-CN"]=labels });
        var mixed = WidgetRemix.Combine(Source with { Locales = CustomWidgetLocaleCatalog.Empty },
            new WidgetPreviewBundle(example.ToJsonString(), null, localized), null);
        var graph=JsonNode.Parse(mixed.Manifest)!;
        Assert.Equal("part_tasks",graph["elements"]!["part_project"]!["collection"]!.ToString());
        Assert.Contains("part_task",mixed.Locales!.Locales["zh-CN"].Keys);
        Assert.Equal(CustomWidgetLocaleMeta.ComputeTextHash(mixed.Locales.Locales["zh-CN"]["part_task"]),
            mixed.Locales.Meta!.Hashes["part_task"]);
        Assert.Contains("$i18n.part_task",graph["elements"]!["part_project"]!["columns"]![0]!["header"]!.ToString());
        Assert.False(WidgetRemix.CanEmbed(Source with { Manifest=Counter.Replace("state.increment","openUrl") }));
    }

    [Fact]
    public void Options_HaveDifferentStructuresAndStableFunctionalIds()
    {
        var options=WidgetDesignOptions.Generate(Source,null).ToArray();
        Assert.Equal(new[]{"cards","columns","pages"},options.Select(o=>o.Kind));
        foreach (var option in options)
        {
            var parsed=CustomWidgetManifestParser.Parse(option.Bundle.Manifest).Manifest!;
            Assert.Contains(parsed.EnumerateAllNodes(),n=>n.Id=="add" && n.OnClick.Single().Key=="n");
        }
        Assert.Contains("collapseBelow",options[1].Bundle.Manifest);
        Assert.Contains("\"Tabs\"",options[2].Bundle.Manifest);
        Assert.Empty(WidgetDesignOptions.Generate(Source,"## Pinned constraints\n- @lock layout"));
    }
}
