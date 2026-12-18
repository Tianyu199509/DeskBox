using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class StudioWorkflowRegressionTests
{
    private const string History = """
    {
      "schemaVersion":1,"name":"Memo","id":"custom.memo","state":{"title":"","body":""},
      "sources":[{"type":"clock","intervalMs":1000}],
      "collections":{"notes":{"maxItems":200}},"root":"root",
      "elements":{
        "root":{"type":"Stack","children":["input","editor","save","history"]},
        "input":{"type":"Input","bind":"state.title"},
        "editor":{"type":"TextArea","bind":"state.body"},
        "save":{"type":"Button","text":"Save","onClick":{"type":"collection.prepend","collection":"notes",
           "value":{"title":"${state.title || 'Untitled'}","content":"${state.body}","time":"${$clock.fullTime}"}}},
        "history":{"type":"List","items":"${notes}","itemTemplate":"row"},
        "row":{"type":"Stack","children":["heading","detail"]},
        "heading":{"type":"Text","text":"${$item.title}"},
        "detail":{"type":"Text","text":"${$item.content || '…'}"}
      }
    }
    """;

    [Fact]
    public async Task PreviewExports_OpenNativelyAndKeepTheOriginalBytes()
    {
        const string manifest = """
        {"id":"user.fork-test","name":"Test","origin":"local","version":"1.0.0","schemaVersion":1,
         "design":{"accent":"teal"},"root":"txt","elements":{"txt":{"type":"Text","text":"test"}},
         "minAppVersion":"1.6.4","requiredFeatures":["design"]}
        """;
        var temp = Directory.CreateTempSubdirectory("deskbox-preview-copy-");
        try
        {
            string path = Path.Combine(temp.FullName,"test.dbxwidget");
            await CustomWidgetPackageService.ExportSharePackageFromBundleAsync(manifest,null,null,path);
            byte[] original = await File.ReadAllBytesAsync(path);
            var bundle = await CustomWidgetPackageService.ReadPackageBundleAsync(path);
            Assert.Equal("1.6.4", bundle.Manifest.MinAppVersion);
            var imported = await CustomWidgetPackageService.ReadWorkshopImportAsync(path,
                () => throw new InvalidOperationException("Same-version imports must not offer a downgraded copy."));
            Assert.Equal("1.6.4", imported.Manifest.MinAppVersion);
            Assert.Equal("community", imported.Manifest.Origin);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));

            string future = Path.Combine(temp.FullName, "future.dbxwidget");
            await CustomWidgetPackageService.ExportSharePackageFromBundleAsync(manifest.Replace("1.6.4", "9.9.9"), null, null, future);
            await Assert.ThrowsAsync<CustomWidgetIncompatibleVersionException>(() => CustomWidgetPackageService.ReadPackageBundleAsync(future));
            await Assert.ThrowsAsync<CustomWidgetIncompatibleVersionException>(() => CustomWidgetPackageService.ReadWorkshopImportAsync(future, () => Task.FromResult(true)));
            Assert.Null(WidgetFeatureRequirements.PreviewExportCopy(manifest.Replace("1.6.4","9.9.9")));
            Assert.Null(WidgetFeatureRequirements.PreviewExportCopy(manifest.Replace("[\"design\"]","[\"unknown\"]")));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void OfficialCatalogDraftAndClientAgreeOnAllTemplates()
    {
        var catalog = new CustomWidgetRemoteCatalogService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var live = catalog.GetMergedOfficialTemplates();
        var doc = JsonNode.Parse(File.ReadAllText(TestPaths.FromRepository("catalog/widget-market.source.json")))!;
        var rows = doc["templates"]!.AsArray();
        Assert.Equal(live.Count, rows.Count);
        foreach (var entry in live)
        {
            var row = rows.Single(r => r!["id"]!.ToString()==entry.Id)!;
            Assert.Equal(entry.CategoryKey,row["category"]!.ToString());
            Assert.True(WidgetFeatureRequirements.MeetsFloor(entry.ManifestJson!,row["minAppVersion"]?.ToString() ?? entry.MinAppVersion));
        }
    }

    [Fact]
    public void InspirationsAreLocalizedPlainTextAndLeaveSizeToTheModel()
    {
        Assert.InRange(StudioInspiration.Topics.Length, 20, 30);
        foreach (var locale in CustomWidgetLocaleCatalog.SupportedLocales)
        {
            var file = TestPaths.FromRepository("src/DeskBox/Strings/" + locale.Code + ".json");
            var text = JsonNode.Parse(File.ReadAllText(file))!;
            var labels = new HashSet<string>();
            var prompts = new HashSet<string>();
            foreach (string topic in StudioInspiration.Topics)
            {
                var key = "CustomWidget.Workshop.Ideas." + topic;
                string label = text[key + ".Label"]!.ToString();
                string prompt = text[key + ".Prompt"]!.ToString();
                Assert.True(label.Trim().Length > 0 && labels.Add(label), file + " " + topic);
                Assert.DoesNotMatch(@"[\p{So}\uD800-\uDFFF\uFE0F]", label);
                Assert.True(prompt.Length > label.Length && prompts.Add(prompt), file + " " + topic);
                Assert.DoesNotMatch(@"\d\s*(?:[×xX*]\s*\d|px|dip)", prompt);
            }
        }
    }

    [Theory]
    [InlineData("collection.prepend")]
    [InlineData("collection.append")]
    public async Task RejectedFormKeepsDraftAndDoesNotCloseUntilSaveSucceeds(string operation)
    {
        using var vm = new CustomWidgetViewModel(
            new WidgetConfig { Id = "test-" + Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Custom },
            new LocalizationService(new SettingsService()), isPreviewOnly: true);
        vm.ApplyPreviewBundle(History, null, preserveRuntimeData: false);
        var requests = new List<string>();
        vm.PopoverCommandRequested += (mode, id) => requests.Add(mode + "/" + id);
        CustomWidgetActionSpec[] actions =
        [
            new(operation, Collection: "notes", ItemFields: new Dictionary<string,string> { ["text"] = "${state.body}" }),
            new("popover.close", PopoverId: "editor")
        ];
        vm.SyncFlatStateValue("body", "  ");
        await vm.ExecuteActionsAsync(actions);
        Assert.Empty(requests);
        Assert.Equal("  ", vm.State["body"]);
        vm.SyncFlatStateValue("body", "my note");
        await vm.ExecuteActionsAsync(actions);
        Assert.Equal("close/editor", Assert.Single(requests));
        Assert.Contains(vm.Collections["notes"], r => r.Fields["text"] == "my note");
    }

    [Fact]
    public void EachBatchIsStableUntilRefreshAndTheDeckHasNoRepeats()
    {
        var deck = new StudioInspiration();
        var seen = new HashSet<string>();
        for (int i = 0; i < StudioInspiration.Topics.Length; i += StudioInspiration.BatchSize)
        {
            string[] before = deck.Current.ToArray();
            Assert.Equal(5, before.Length);
            Assert.Equal(before, deck.Current.ToArray());
            Assert.All(before, item => Assert.True(seen.Add(item)));
            deck.Next();
        }
        Assert.Equal(StudioInspiration.Topics.Length, seen.Count);
    }

    [Fact]
    public void RequestedMinimumIsAppliedToPairedControlsOnlyAndDoesNotRewriteExistingGuards()
    {
        var manifest = JsonNode.Parse("""
          {"state":{"n":0},"elements":{"a":{"type":"Button","onClick":{"type":"state.increment","key":"n","value":250}},
            "b":{"type":"Button","onClick":{"type":"state.increment","key":"n","value":-250}}}}
        """)!.AsObject();
        Assert.False(WidgetNativeAuthoring.From("允许负数").ApplyConstraints(manifest));
        var requested=WidgetNativeAuthoring.From("每次加 250 毫升，旁边可减去一杯，最低为 0。跨天重新计数。");
        Assert.True(requested.NewDay);
        Assert.True(requested.ApplyConstraints(manifest));
        Assert.Equal("${state.n >= 250}",manifest["elements"]!["b"]!["onClick"]!["guard"]!.ToString());
        Assert.False(requested.ApplyConstraints(manifest));
        Assert.False(WidgetNativeAuthoring.HasDateDependency("""{"day":"2026-12-14"}"""));
        Assert.True(WidgetNativeAuthoring.HasDateDependency("${$time.date}"));
    }

    [Fact]
    public void RequestedBlankRowsAreNumberedOnlyWhenExplicitAndNeverReplaceExistingRows()
    {
        var doc=JsonNode.Parse("""
          {"collections":{"rows":{"maxItems":80}},"elements":{"t":{"type":"Table","collection":"rows","columns":[{"key":"slot","type":"text"},{"key":"mon"}]}}}
        """)!.AsObject();
        Assert.False(WidgetNativeAuthoring.From("一周的课表").ApplyConstraints(doc));
        var expected = WidgetNativeAuthoring.From("做一张工作日课表，先列出第 1 至 6 节。");
        Assert.True(expected.ApplyConstraints(doc));
        var rows = doc["collections"]!["rows"]!["seedItems"]!.AsArray();
        Assert.Equal(6,rows.Count);
        Assert.Equal("6",rows[5]!["slot"]!.ToString());
        Assert.All(rows, row=>Assert.Single(row!.AsObject()));
        rows[0]!["mon"]="Music";
        Assert.False(expected.ApplyConstraints(doc));
        Assert.Equal("Music",rows[0]!["mon"]!.ToString());
    }

    [Theory]
    [InlineData("collection.prepend")]
    [InlineData("collection.append")]
    public async Task History_NormalizesAndVerifiesTextRatherThanOnlyCount(string action)
    {
        string raw = History.Replace("collection.prepend", action);
        var compile = CustomWidgetCompilerPipeline.Compile(raw);
        Assert.False(compile.HasHardErrors, string.Join(" / ", compile.HardDiagnostics.Select(d => d.Message)));
        var nodes = JsonNode.Parse(compile.NormalizedManifestJson)!["elements"]!;
        Assert.Equal("notes", nodes["history"]!["items"]!.ToString());
        Assert.Null(nodes["save"]!["onClick"]!["value"]);
        Assert.Equal("${state.body}", nodes["save"]!["onClick"]!["item"]!["content"]!.ToString());
        using var vm = new CustomWidgetViewModel(new WidgetConfig {Id="test-"+Guid.NewGuid().ToString("N"),WidgetKind=WidgetKind.Custom},
            new LocalizationService(new SettingsService()),isPreviewOnly:true)
        {PreviewRuntime=new WidgetPreviewRuntime(),IsUntrustedStagePreview=true,AllowPreviewHostStandIns=false};
        // Existing on-disk manifests bypass generation normalization.
        vm.ApplyPreviewBundle(raw, null, preserveRuntimeData:false);
        Assert.True(vm.IsUntrustedStagePreview);
        var graph = vm.Manifest.EnumerateAllNodes().ToDictionary(n => n.Id!);
        Assert.Equal("notes", graph["history"].Items);
        var plan = WidgetCreationIntent.Read("还是始终展示暂无内容").Infer(vm.Manifest, vm.State, _=>true, _=>true);
        Assert.Contains("record_fields",plan.Planned);
        Assert.Contains("record_visible",plan.Planned);
        Assert.Empty(plan.Unverified);
        Assert.Equal(2,plan.Steps.Count(s => s.Op=="assert" && s.Args.TryGetProperty("containsText",out _)));
        foreach (var step in plan.Steps)
        {
            if (step.Op == "reload") vm.ApplyPreviewManifestJson(raw, preserveRuntimeData: true);
            else if (step.Op != "assert")
                Assert.Null(await WidgetPreviewRuntime.ActAsync(vm,step,graph[step.Id!]));
            else if (step.Id is null) Assert.Null(WidgetPreviewRuntime.CheckState(step, vm));
        }
        Assert.Contains("record_reload", plan.Planned);
        Assert.Equal(2, vm.Collections["notes"].Count);
        var first = vm.Collections["notes"][action == "collection.prepend" ? 1 : 0];
        Assert.Equal("Check1",first.GetField("title"));
        Assert.Equal("Check2",first.GetField("content"));
        var assertion = plan.Steps.Last(s=>s.Op=="assert" && s.Args.TryGetProperty("field",out var field) &&
            field.GetString()=="content" && s.Value=="Check2");
        first.Fields.Remove("content");
        Assert.Equal("missing_record_field", WidgetPreviewRuntime.CheckState(assertion,vm));
    }

    [Fact]
    public void EmptySaveIsRejectedAndCanonicalFieldsWinOverAliases()
    {
        var bad=CustomWidgetManifestParser.Parse("""{"schemaVersion":1,"root":"b","id":"custom.x","name":"test","elements":{"b":{"type":"Button","onClick":{"type":"collection.prepend","collection":"notes"}}}}""");
        Assert.Contains(bad.Diagnostics,d=>d.IsError && d.Code=="collection.missingItem");
        var doc=JsonNode.Parse(History)!;
        doc["elements"]!["save"]!["onClick"]!["item"]=new JsonObject{["text"]="correct"};
        var parsed=CustomWidgetManifestParser.Parse(doc.ToJsonString()).Manifest!;
        Assert.Equal("correct",parsed.EnumerateAllNodes().Single(n=>n.Id=="save").OnClick[0].ItemFields!["text"]);
        Assert.Null(CustomWidgetManifestParser.LiteralCollectionReference("${state.source}", _=>true));
        Assert.Null(CustomWidgetManifestParser.LiteralCollectionReference("${unknown}", _=>false));
        Assert.Equal("notes", CustomWidgetManifestParser.LiteralCollectionReference("${collections.notes}", key=>key=="notes"));
    }

    [Fact]
    public void LocalChecksForSourcedWidgetsStayIsolatedAndPreserveExistingHistory()
    {
        var model=CustomWidgetManifestParser.Parse(History).Manifest!;
        var remote=CustomWidgetManifestParser.Parse(History.Replace("\"clock\"", "\"httpJson\",\"id\":\"feed\",\"url\":\"https://example.com/feed.json\"")).Manifest!;
        Assert.Contains(remote.Sources, item => item.Type == "httpJson");
        var runtime=new WidgetPreviewRuntime { Fixtures=new WidgetPreviewFixtures(remote,"en-US",DateTimeOffset.UtcNow) };
        Assert.Equal("isolated_no_live_data",runtime.Fixtures.Sources[0]!["mode"]!.ToString());
        Assert.True(runtime.Check("state.set"));
        Assert.False(runtime.Check("http.request"));
        var goal=WidgetCreationIntent.Read("加上保存按钮，和历史便签");
        Assert.True(goal.Records);
        Assert.Contains("collection.prepend",goal.Guidance(true));
        Assert.DoesNotContain("No save button",goal.PrimitiveHint());
        var noWrite=goal.Infer(model,model.State,_=>true,_=>false);
        Assert.Empty(noWrite.Steps);
        Assert.Contains("record_entry",noWrite.Unverified);
    }

    [Fact]
    public void StarterExamples_DoNotAccumulateOnAUsersDraft()
    {
        string[] prompts=["One\nTwo","Three\nFour"];
        Assert.Equal(prompts[1],StudioWorkspaceLayout.PickExample("One\r\nTwo",prompts[1],prompts));
        Assert.Equal("Custom\nThree\nFour",StudioWorkspaceLayout.PickExample("Custom\r\nOne\r\nTwo",prompts[1],prompts));
        Assert.Equal("Custom\nOne\nTwo",StudioWorkspaceLayout.PickExample("Custom",prompts[0],prompts));
    }

    [Theory]
    [InlineData("我想在桌面上看每周的课表，能直接改课程名。",560,400)]
    [InlineData("我想记下每笔支出，能看到合计，也能改错。",420,400)]
    [InlineData("做一张 380×260 的课表",380,260)]
    [InlineData("给我做个记账本，尺寸保持不变",280,400)]
    public void InitialSizesRespectExplicitSizesAndGiveTablesRoom(string request,int w,int h) =>
        Assert.Equal((w,h), WidgetNativeAuthoring.From(request).InitialSize(request,280,400));

    [Theory]
    [InlineData("project")]
    [InlineData("ledger")]
    [InlineData("schedule")]
    public void MarketInspectionStillDescribesEditableTables(string id)
    {
        var bundle = new CustomWidgetTemplateBundle(id, WidgetAuthoringRecipes.Get(id));
        var response = WidgetRemix.DescribeMarketTemplate(bundle);
        var parsed = JsonNode.Parse(response[response.IndexOf('{')..])!;
        Assert.Equal("1.6.3", parsed["minAppVersion"]!.ToString());
        var table = parsed["elements"]!.AsArray().Single(o => o!["type"]!.ToString() == "Table")!;
        Assert.True(table["interactive"]!.GetValue<bool>());
        Assert.True(table["allowAdd"]!.GetValue<bool>());
        Assert.True(table["allowImport"]!.GetValue<bool>());
        Assert.NotEmpty(table["columns"]!.AsArray());
        Assert.All(table["columns"]!.AsArray(), col => Assert.True(col!["editable"]!.GetValue<bool>()));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("ledger")]
    [InlineData("schedule")]
    public void RetiredPreviewManifestsStillOpenWithoutInstalledTemplates(string id)
    {
        var old = JsonNode.Parse(File.ReadAllText(TestPaths.FromRepository(
            $"tests/DeskBox.Tests/Fixtures/RetiredTableManifests/{id}.json")))!.AsObject();
        Assert.Equal("deskbox." + id, old["id"]!.ToString());
        Assert.Equal("1.6.4", old["minAppVersion"]!.ToString());
        old["isCustomized"]=false;
        old["updatedAtUtc"]="2026-12-14T00:00:00Z";
        Assert.False(CustomWidgetManifestParser.IsIncompatibleClientVersion(CustomWidgetManifestParser.Parse(old.ToJsonString()).Diagnostics));
        Assert.Equal("1.6.3",JsonNode.Parse(WidgetFeatureRequirements.Stamp(old.ToJsonString()))!["minAppVersion"]!.ToString());
        old["isCustomized"]=true;
        Assert.Equal(old.ToJsonString(), WidgetFeatureRequirements.NormalizePreviewMinimum(old.ToJsonString()));
        Assert.False(CustomWidgetManifestParser.IsIncompatibleClientVersion(CustomWidgetManifestParser.Parse(old.ToJsonString()).Diagnostics));
        old["isCustomized"]=false;
        old["name"]="Different";
        Assert.Equal(old.ToJsonString(), WidgetFeatureRequirements.NormalizePreviewMinimum(old.ToJsonString()));
        Assert.False(CustomWidgetManifestParser.IsIncompatibleClientVersion(CustomWidgetManifestParser.Parse(old.ToJsonString()).Diagnostics));
        old["minAppVersion"]="9.9.9";
        Assert.True(CustomWidgetManifestParser.IsIncompatibleClientVersion(CustomWidgetManifestParser.Parse(old.ToJsonString()).Diagnostics));
    }

    [Fact]
    public void InspectionHintsOnlyUseVisibleContent()
    {
        var spec = new CustomWidgetNodeSpec
        {
            Type = "Input", Id = "private_id", NodePath = "#private_id", Bind = "state.secret"
        };
        var ctx = new CustomWidgetEvaluationContext();
        Assert.Empty(DeskBox.Controls.WidgetContents.CustomWidgetNativeRenderer.ResolveNodeInspectionSummary(spec, ctx));
        Assert.Equal("New item", DeskBox.Controls.WidgetContents.CustomWidgetNativeRenderer.ResolveNodeInspectionSummary(
            spec with { Placeholder = "New item" }, ctx));
    }

    [Fact]
    public void CatalogVersionAndGroupingAreStable()
    {
        foreach (var entry in new CustomWidgetRemoteCatalogService(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).GetMergedOfficialTemplates())
        {
            var id=entry.Id;
            Assert.Equal("1.0.1",entry.Version);
            if(id is "sys-pulse" or "weather-desk" or "news-rss")Assert.Equal("live",entry.CategoryKey);
            if(id is "focus-dial" or "hydration" or "todo-agenda" or "pomodoro")Assert.Equal("habits",entry.CategoryKey);
        }
    }
}
