using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetMarketIntegrationTests
{
    private const string Original = """{"schemaVersion":1,"id":"deskbox.probe","name":"Probe","origin":"official","version":"1.0.0","root":"line","elements":{"line":{"type":"Text","text":"before"}}}""";
    private static string NewManifest => Original.Replace("1.0.0","2.0.0").Replace("before","after");
    private static string Catalog(string? manifest,bool deprecated=false) =>
        JsonSerializer.Serialize(new {schemaVersion=2,widgets=new[] {new { id="probe",manifestId="deskbox.probe",
            version="2.0.0",manifestJson=manifest,deprecated }} });

    [Fact]
    public void Publication_RejectsOverLimitInvalidAndUnsignedContent()
    {
        Assert.Equal(1,CustomWidgetRemoteCatalogService.ValidatePublication(Catalog(NewManifest),true));
        Assert.Throws<InvalidDataException>(()=>CustomWidgetRemoteCatalogService.ValidatePublication(Catalog(NewManifest),false));
        Assert.Throws<InvalidDataException>(()=>CustomWidgetRemoteCatalogService.ValidatePublication(Catalog(NewManifest)+new string(' ',524288),true));
        Assert.Throws<InvalidDataException>(()=>CustomWidgetRemoteCatalogService.ValidatePublication(Catalog(Original),true));
        Assert.Throws<InvalidDataException>(()=>CustomWidgetRemoteCatalogService.ValidatePublication(
            Catalog(NewManifest.Replace("\"Text\"","\"Component\"")),true));
        var changed=JsonNode.Parse(Catalog(null,true))!;
        changed["widgets"]![0]!["contentSha256"]="0000";
        Assert.Throws<InvalidDataException>(()=>CustomWidgetRemoteCatalogService.ValidatePublication(changed.ToJsonString(),true));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("ledger")]
    [InlineData("schedule")]
    public async Task RetiredTemplatesAreNotInstallableButTheirTableExamplesStillCompile(string id)
    {
        var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.True(catalog.IsDeprecated("deskbox." + id));
        Assert.False(CustomWidgetTemplates.IsKnownBuiltInTemplate(id));
        Assert.Null(await catalog.OpenMarketTemplateAsync(id));
        Assert.Null(await catalog.OpenMarketTemplateAsync("deskbox." + id));
        var example = JsonNode.Parse(WidgetAuthoringRecipes.Get(id))!;
        Assert.Equal("custom." + id, example["id"]!.ToString());
        Assert.Null(example["origin"]);
        Assert.DoesNotContain("$i18n", example.ToJsonString());
        Assert.Equal(WidgetFeatureRequirements.NewRuntime, example["minAppVersion"]!.ToString());
        Assert.True(WidgetFeatureRequirements.MeetsFloor(example.ToJsonString(), "1.6.3"));
        Assert.False(WidgetFeatureRequirements.MeetsFloor(example.ToJsonString(), "1.6.2"));
        Assert.False(CustomWidgetCompilerPipeline.Compile(example.ToJsonString()).HasHardErrors);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("ledger")]
    [InlineData("schedule")]
    public async Task RetiredCardsStayHiddenAndInstalledCopiesKeepTheirData(string id)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var cache = Path.Combine(temp.FullName, "catalog");
            var catalog = new CustomWidgetRemoteCatalogService(cache, null, (_, _, _, _) => true);
            var stale = Catalog(NewManifest).Replace("probe", id);
            await catalog.ApplyCatalogJsonAsync(stale, null, CustomWidgetRemoteCatalogService.PrimaryCatalogUrl);
            var cold = new CustomWidgetRemoteCatalogService(cache, null, (_, _, _, _) => true);
            Assert.DoesNotContain(cold.GetMergedOfficialTemplates(), entry => entry.Id == id);
            Assert.False(cold.TryGetRemoteTemplateBundle(id, out _));
            Assert.Null(await cold.OpenMarketTemplateAsync(id));

            var store = new CustomWidgetDataStore("saved", temp.FullName);
            string installed = await File.ReadAllTextAsync(TestPaths.FromRepository(
                $"tests/DeskBox.Tests/Fixtures/RetiredTableManifests/{id}.json"));
            await store.WriteWorkspaceBundleAsync(installed, logicJs: null, locales: null);
            const string data = """{"state":{"memo":"kept"}}""";
            await File.WriteAllTextAsync(store.StorePath, data);
            string before = await File.ReadAllTextAsync(store.ManifestPath);
            var reopened = await store.ReadOrCreateManifestJsonAsync(catalogOverride: cold);
            Assert.Equal(before, reopened);
            Assert.Equal("deskbox." + id, JsonNode.Parse(reopened)!["id"]!.ToString());
            Assert.Equal(data, await File.ReadAllTextAsync(store.StorePath));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void RuntimeFloor_DetectsNestedFeaturesWithoutMarkingPlainTables()
    {
        string result=WidgetFeatureRequirements.Stamp(WidgetCompositionGuide.Example);
        Assert.Equal(result,WidgetFeatureRequirements.Stamp(result));
        Assert.Contains("1.6.3",result);
        Assert.False(WidgetFeatureRequirements.MeetsFloor(result,"1.6.2"));
        Assert.True(WidgetFeatureRequirements.MeetsFloor(result,"1.6.3"));
        Assert.False(WidgetFeatureRequirements.MeetsFloor(WidgetCompositionGuide.Example,"1.6.3"));
        Assert.Equal(Original,WidgetFeatureRequirements.Stamp(Original));
        Assert.Contains("table.edit",WidgetFeatureRequirements.Stamp(
            """{"components":{"card":{"elements":{"t":{"type":"Table","columns":[{"editable":true}]}}}}}"""));
        const string plain="""{"elements":{"t":{"type":"Table","columns":[{"key":"a","header":"Amount"}]}}}""";
        Assert.Equal(plain,WidgetFeatureRequirements.Stamp(plain));
        Assert.Equal("9.0.0",JsonNode.Parse(WidgetFeatureRequirements.Stamp(result.Replace("1.6.3","9.0.0")))!["minAppVersion"]!.ToString());
    }

    [Fact]
    public async Task ReadsDraftAndLocks_DoNotUpgradeAndLiveLoadSnapshotsOnlyWhenAllowed()
    {
        var temp=Directory.CreateTempSubdirectory();
        try
        {
            var catalog=new CustomWidgetRemoteCatalogService(Path.Combine(temp.FullName,"cache"),null,(_,_,_,_)=>true);
            await catalog.ApplyCatalogJsonAsync(Catalog(NewManifest),null,CustomWidgetRemoteCatalogService.PrimaryCatalogUrl);
            var store=new CustomWidgetDataStore("test",temp.FullName);
            await store.WriteWorkspaceBundleAsync(Original,logicJs:null,locales:null);
            var draft=Path.Combine(store.WidgetDirectory,CustomWidgetStudioSessionStore.DraftFileName);
            var brief=Path.Combine(store.WidgetDirectory,CustomWidgetStudioSessionStore.BriefFileName);
            var backup=Path.Combine(store.WidgetDirectory,".prev-official.json");
            await File.WriteAllTextAsync(draft,"{}");
            Assert.Contains("before",await store.ReadOrCreateManifestJsonAsync(catalogOverride:catalog));
            File.Delete(draft);
            await File.WriteAllTextAsync(brief,"## Pinned constraints\n- @lock #line");
            Assert.Contains("before",await store.ReadOrCreateManifestJsonAsync(catalogOverride:catalog));
            File.Delete(brief);
            Assert.Contains("before",await store.ReadOrCreateManifestJsonAsync(catalogOverride:catalog,applyOfficialUpdates:false));
            Assert.False(File.Exists(backup));
            Assert.Contains("after",await store.ReadOrCreateManifestJsonAsync(catalogOverride:catalog));
            Assert.Contains("before",await File.ReadAllTextAsync(backup));
            await catalog.ApplyCatalogJsonAsync(Catalog(null,true),null,CustomWidgetRemoteCatalogService.PrimaryCatalogUrl);
            var cold=new CustomWidgetRemoteCatalogService(Path.Combine(temp.FullName,"cache"),null,
                (item,raw,_,_)=>item.Deprecated && raw is null);
            Assert.True(cold.IsDeprecated("deskbox.probe"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void UnknownRequiredFeature_BlocksImportAndIsNotSilentlyDropped()
    {
        var root=JsonNode.Parse(Original)!.AsObject();
        root["requiredFeatures"]=new JsonArray("future.container");
        root["design"]=new JsonObject { ["accent"]="violet" };
        var json=WidgetFeatureRequirements.Stamp(root.ToJsonString());
        Assert.Contains("future.container",json);
        Assert.True(CustomWidgetManifestParser.IsIncompatibleClientVersion(CustomWidgetManifestParser.Parse(json).Diagnostics));
        Assert.Throws<CustomWidgetIncompatibleVersionException>(()=>CustomWidgetPackageService.ParseAndPrepareImportedManifest(json));
    }

    [Fact]
    public void TableChecks_AppendAndEditOnlyWhenCollectionIsEmpty()
    {
        var manifest=CustomWidgetManifestParser.Parse(WidgetAuthoringRecipes.Get("schedule")).Manifest!;
        var steps=WidgetPreviewAcceptance.Infer(manifest,manifest.State,_=>true,_=>true);
        Assert.Equal(new[] {"table_add","assert","table_edit","assert"},steps.Select(s=>s.Op));
        Assert.Empty(WidgetPreviewAcceptance.Infer(manifest,manifest.State,_=>true,_=>false));
    }

    [Fact]
    public void ChangesToStoredTypesAndRemovedFields_AreDeferred()
    {
        const string raw="""{"schemaVersion":1,"id":"custom.definitions","name":"Test","root":"t","elements":{"t":{"type":"Text","text":"ok"}},"state":{"minutes":0},"collections":{"logs":{"maxItems":20}}}""";
        Assert.False(CustomWidgetDataStore.CompatibleDataDefinitions(raw,raw.Replace(":0",":false")));
        Assert.False(CustomWidgetDataStore.CompatibleDataDefinitions(raw,raw.Replace("20","10")));
        Assert.True(CustomWidgetDataStore.CompatibleDataDefinitions(raw,raw.Replace("20","30")));
    }

    [Fact]
    public void CompatibilityUsesRuntimeLimitsAndBooleanTypesAcrossSchemas()
    {
        static string With(string fields) => Original.Replace("\"root\":", fields + ",\"root\":");
        string large = With("\"collections\":{\"rows\":{\"maxItems\":500}}");
        string standard = With("\"collections\":{\"rows\":{}}");
        string array = With("\"collections\":[{\"name\":\"rows\",\"maxItems\":500}]");
        Assert.True(CustomWidgetDataStore.CompatibleDataDefinitions(
            With("\"state\":{\"x\":false}"), With("\"state\":{\"x\":true}")));
        Assert.False(CustomWidgetDataStore.CompatibleDataDefinitions(large, standard));
        Assert.True(CustomWidgetDataStore.CompatibleDataDefinitions(standard, large));
        Assert.True(CustomWidgetDataStore.CompatibleDataDefinitions(large, array));
        Assert.False(CustomWidgetDataStore.CompatibleDataDefinitions(array, array.Replace("500", "20")));
        var before = CustomWidgetManifestParser.Parse(large).Manifest!;
        var after = CustomWidgetManifestParser.Parse(standard).Manifest!;
        var payload = new CustomWidgetStorePayload();
        payload.Collections["rows"] = Enumerable.Range(0, 300).Select(n => new CustomWidgetRecord { Id = n.ToString() }).ToList();
        var report = CustomWidgetHealthAnalyzer.EvaluateStoreDataSafety(before, payload, after);
        Assert.True(report.HasDataLossRisk);
        Assert.Contains("collections.rows.maxItems", Assert.Single(report.IncompatibleFields));
        Assert.False(CustomWidgetStoreMutator.ApplyExternalDataPushToPayload(payload, after, null, "rows", "prepend",
            [new Dictionary<string, string> { ["id"] = "extra" }]));
        Assert.Equal(300, payload.Collections["rows"].Count);
    }

    [Fact]
    public async Task UpgradeCannotSilentlyShrinkRecordsAndNextPushSurvivesRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CustomWidgetDataStore("saved", dir.FullName);
            string old = Original.Replace("\"root\":", "\"collections\":{\"rows\":{\"maxItems\":800}},\"root\":");
            string next = NewManifest.Replace("\"root\":", "\"collections\":{\"rows\":{}},\"root\":");
            var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(dir.FullName, "cache"), null, (_, _, _, _) => true);
            await catalog.ApplyCatalogJsonAsync(Catalog(next));
            await store.WriteWorkspaceBundleAsync(old);
            var payload = new CustomWidgetStorePayload();
            payload.Collections["rows"] = Enumerable.Range(0, 600).Select(n => new CustomWidgetRecord { Id = n.ToString() }).ToList();
            await store.SaveAsync(payload);
            string result = await store.ReadOrCreateManifestJsonAsync(catalogOverride: catalog);
            Assert.Equal(old, result);
            var loaded = await store.LoadAsync();
            Assert.True(CustomWidgetStoreMutator.ApplyExternalDataPushToPayload(loaded, CustomWidgetManifestParser.Parse(result).Manifest!,
                null, "rows", "prepend", [new Dictionary<string, string> { ["id"] = "extra", ["amount"] = "8" }]));
            await store.SaveAsync(loaded);
            var reopened = await new CustomWidgetDataStore("saved", dir.FullName).LoadAsync();
            Assert.Equal(601, reopened.Collections["rows"].Count);
            Assert.Equal("599", reopened.Collections["rows"][600].Id);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("format", true)]
    [InlineData("timestamp", true)]
    [InlineData("customized", false)]
    [InlineData("local", false)]
    [InlineData("community", false)]
    [InlineData("agent", false)]
    [InlineData("invalid", false)]
    public async Task ExternalEditorSaves_OnlyUnmodifiedOfficialContentUpgrades(string edit, bool upgrades)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CustomWidgetDataStore("saved", dir.FullName);
            var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(dir.FullName, "cache"), null, (_, _, _, _) => true);
            await catalog.ApplyCatalogJsonAsync(Catalog(NewManifest));
            await store.WriteWorkspaceBundleAsync(Original);
            var edited = JsonNode.Parse(Original)!.AsObject();
            switch (edit)
            {
                case "format": break;
                case "timestamp": edited["updatedAtUtc"] = "2026-11-30T09:00:00.0000000+00:00"; break;
                case "customized": edited["isCustomized"] = true; break;
                default: edited["origin"] = edit; break;
            }

            string saved = edit == "invalid" ? "{invalid" : edited.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(store.ManifestPath, saved);
            var reopened = new CustomWidgetDataStore("saved", dir.FullName);
            string result = await reopened.ReadOrCreateManifestJsonAsync(catalogOverride: catalog);
            if (upgrades)
            {
                Assert.Equal("2.0.0", JsonNode.Parse(result)!["version"]!.GetValue<string>());
                Assert.Equal("after", JsonNode.Parse(result)!["elements"]!["line"]!["text"]!.GetValue<string>());
            }
            else
            {
                Assert.Equal(saved, result);
            }
            Assert.Equal(result, await File.ReadAllTextAsync(store.ManifestPath));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("logic")]
    [InlineData("locales")]
    [InlineData("unknown")]
    public async Task OfflineChangesAndUnknownInstallationsAreNeverAdoptedAsOriginals(string changed)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CustomWidgetDataStore("saved", dir.FullName);
            var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(dir.FullName, "cache"), null, (_, _, _, _) => true);
            await catalog.ApplyCatalogJsonAsync(Catalog(NewManifest));
            if (changed == "unknown") await File.WriteAllTextAsync(store.ManifestPath, Original);
            else await store.WriteWorkspaceBundleAsync(Original, "// original", locales:
                CustomWidgetLocaleCatalog.ParseCatalogJson("""{"en-US":{"title":"Original"}}"""));
            string file = changed switch
            {
                "logic" => store.LogicJsPath,
                "locales" => Path.Combine(store.LocalesDirectoryPath, "en-US.json"),
                _ => store.ManifestPath
            };
            string edited = (await File.ReadAllTextAsync(file)).Replace("before", "personal")
                .Replace("original", "personal").Replace("Original", "personal");
            await File.WriteAllTextAsync(file, edited);
            string result = await new CustomWidgetDataStore("saved", dir.FullName).ReadOrCreateManifestJsonAsync(catalogOverride: catalog);
            Assert.Contains("1.0.0", result);
            Assert.Equal(edited, await File.ReadAllTextAsync(file));
            Assert.False(File.Exists(Path.Combine(store.WidgetDirectory, ".prev-official.json")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task InterruptedReleaseRestoresAllSidecarsBeforeLiveLoadAndPreservesReadOnlyPreview()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new CustomWidgetDataStore("saved", dir.FullName);
            var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(dir.FullName, "cache"), null, (_, _, _, _) => true);
            await catalog.ApplyCatalogJsonAsync(Catalog(NewManifest));
            var locales = CustomWidgetLocaleCatalog.ParseCatalogJson("""{"en-US":{"title":"Original"}}""");
            await store.WriteWorkspaceBundleAsync(Original, "// original", locales: locales);
            Assert.Contains("2.0.0", await store.ReadOrCreateManifestJsonAsync(catalogOverride: catalog));
            var pending = Path.Combine(store.WidgetDirectory, ".pending-official.json");
            File.Move(Path.Combine(store.WidgetDirectory, ".prev-official.json"), pending);
            var restarted = new CustomWidgetDataStore("saved", dir.FullName);
            Assert.Contains("2.0.0", await restarted.ReadOrCreateManifestJsonAsync(applyOfficialUpdates: false));
            Assert.True(File.Exists(pending));
            Assert.Equal(Original, await restarted.ReadOrCreateManifestJsonAsync(catalogOverride: catalog));
            Assert.Equal("// original", await restarted.ReadLogicJsOrNullAsync());
            Assert.Equal("Original", restarted.ReadLocaleCatalog().Locales["en-US"]["title"]);
            Assert.False(File.Exists(pending));
            Assert.Contains("2.0.0", await restarted.ReadOrCreateManifestJsonAsync(catalogOverride: catalog));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AutonomousReplay_IncrementsAndChecksLocalStateOnly()
    {
        var graph=CustomWidgetManifestParser.Parse("""
            {"schemaVersion":1,"id":"custom.autotest","name":"Test","state":{"count":1},
             "root":"body","elements":{"body":{"type":"Stack","children":["record","other"]},
             "record":{"type":"Button","text":"Record","onClick":{"type":"state.increment","key":"count","value":2}},
             "other":{"type":"Button","text":"Browse","onClick":{"type":"openUrl","url":"https://example.com"}}}}
            """).Manifest!;
        var steps=WidgetPreviewAcceptance.Infer(graph,graph.State,_=>true);
        Assert.Equal(2,steps.Count);
        Assert.Equal("record",steps[0].Id);
        Assert.Equal("3",steps[1].Value);
        Assert.Empty(WidgetPreviewAcceptance.Infer(graph,graph.State,_=>false));
    }

    [Fact]
    public void AdaptiveAlternatives_KeepSizeAndRespectSelectedScope()
    {
        const string json="""{"root":"body","elements":{"body":{"type":"Stack","children":["time","record"]},"time":{"type":"Text","text":"25"},"record":{"type":"Button","text":"Start"}}}""";
        var reading=new WidgetVisualPlanner.Reading("time","record","body",false,false,0.35);
        var variants=WidgetAdaptiveLayout.Propose(json,reading,[],null,310).ToArray();
        Assert.Equal(3,variants.Length);
        Assert.All(variants,v=>Assert.Null(JsonNode.Parse(v.Manifest)!["defaultSize"]));
        Assert.Contains("collapseBelow",variants.Last().Manifest);
        Assert.Empty(WidgetAdaptiveLayout.Propose(json,reading,[],"time",310));
        Assert.Empty(WidgetAdaptiveLayout.Propose(json,reading with { Occupancy=0.93 },[],null,310));
    }
}
