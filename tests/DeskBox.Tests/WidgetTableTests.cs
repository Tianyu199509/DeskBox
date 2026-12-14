using System.Globalization;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class WidgetTableTests
{
    [Theory]
    [InlineData("做一个可排序的表格","project")]
    [InlineData("账单明细表","ledger")]
    [InlineData("表格 排序","project")]
    [InlineData("DataGrid","project")]
    [InlineData("用表格显示最近支出","ledger")]
    [InlineData("editable table","project")]
    [InlineData("排班表","schedule")]
    [InlineData("课程表","schedule")]
    public void Discovery_ProvidesRunnableRecipe(string query, string recipe)
    {
        Assert.Equal(recipe, WidgetAuthoringRecipes.Choose(query));
        Assert.Equal(WidgetAuthoringRecipes.Intent(query), CustomWidgetCapabilityRegistry.Search(query).First().Id);
        string prompt = CustomWidgetArchetypeCatalog.SelectPromptBlueprintBlock(null, query, true);
        Assert.Contains(WidgetAuthoringRecipes.Get(recipe), prompt);
        var parsed = CustomWidgetCompilerPipeline.Compile(WidgetAuthoringRecipes.Get(recipe));
        Assert.False(parsed.HasHardErrors, string.Join(", ", parsed.HardDiagnostics.Select(x => x.Message)));
    }

    [Fact]
    public async Task NodeDirectory_AndSchema_CoverAllNativeTypes()
    {
        using var schema = JsonDocument.Parse(CustomWidgetTemplates.ManifestJsonSchema);
        var names = schema.RootElement.GetProperty("$defs").GetProperty("nodeSpec").GetProperty("properties")
            .GetProperty("type").GetProperty("enum").EnumerateArray().Select(x => x.GetString()).ToArray();
        foreach (string name in CustomWidgetManifestParser.AllSupportedNodeTypes)
        {
            Assert.Contains(name, names);
            string? response = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
                $$"""{"jsonrpc":"2.0","method":"tools/call","id":1,"params":{"name":"deskbox_get_capability_spec","arguments":{"query":"{{name}}"} } }""");
            Assert.NotNull(response);
            Assert.Contains(name, response);
            Assert.DoesNotContain("No capability matched", response);
        }
        Assert.Null(WidgetAuthoringRecipes.Choose("不要表格"));
    }

    [Fact]
    public void Gallery_IsUsableWithoutGeneratedCode()
    {
        var loc = new LocalizationService(new SettingsService());
        var cards = DeskBox.Controls.Studio.StudioStartGalleryView.BuildWorkshopGallerySpecs(CustomWidgetRemoteCatalogService.Shared,loc)
            .Where(card=>card.Id is "project" or "ledger" or "schedule").ToArray();
        Assert.Equal(3, cards.Length);
        foreach (var card in cards)
        {
            var report = CustomWidgetCompilerPipeline.Compile(card.ManifestJson,card.LogicJs,card.Locales);
            Assert.False(report.HasHardErrors, string.Join(", ", report.HardDiagnostics.Select(x => x.Message)));
            Assert.DoesNotContain("CustomWidget.Table.", card.ManifestJson);
        }
    }

    [Theory]
    [InlineData("""{"columns":"*,*"}""")]
    [InlineData("""{"columns":[{"header":"Amount"}]}""")]
    [InlineData("""{"columns":[{"key":"n","template":"txt"}]}""")]
    [InlineData("""{"columns":[{"key":"n","type":"status","editable":true}]}""")]
    [InlineData("""{"editable":true}""")]
    [InlineData("""{"allowAdd":true}""")]
    public void StrictTableChecks_PreserveLegacyLoad(string body)
    {
        string json = """{"schemaVersion":1,"id":"custom.test","name":"Test","collections":{"data":{}},"root":"main","elements":{"main":{"type":"Table","collection":"data",""" +
            body[1..] + "}}";
        Assert.NotNull(CustomWidgetManifestParser.Parse(json).Manifest);
        Assert.Contains(CustomWidgetCompilerPipeline.Compile(json).HardDiagnostics, d => d.Code == "table.invalid");
    }

    [Fact]
    public void Validation_ReportsMissingFieldsAndAutoWiring()
    {
        string json = WidgetAuthoringRecipes.Get("ledger");
        var report = CustomWidgetCompilerPipeline.Compile(json,
            sampleDataJson: """{"collections":{"bills":[{"name":"Rice","amout":22}]}}""");
        Assert.Contains(report.SoftDiagnostics, x => x.Code == "table.field_not_in_sample" && x.Message.Contains("amount"));
        var wrong = CustomWidgetCompilerPipeline.Compile(json.Replace("\"collection\":\"bills\"", "\"collection\":\"bils\""));
        Assert.Contains(wrong.SoftDiagnostics, x => x.Code == "table.binding");
    }

    private static CustomWidgetTableColumnSpec[] Columns() =>
    [
        new("product", "商品") { Priority = 9 },
        new("day", "日期") { CellType = "date" },
        new("cost", "金额") { CellType = "currency", Priority = 8, Aggregate = "sum" }
    ];

    [Fact]
    public void Import_NormalizesAndValidatesBeforeChangingData()
    {
        var cols = Columns();
        var rows = WidgetTableImport.Parse("商品,日期,金额\r\n\"A, \"\"B\"\"\",2026-12-13,10.5\r\n001,2026-12-14,2", cols, 10);
        Assert.Equal("A, \"B\"", rows[0].GetField("product"));
        Assert.Equal("001", rows[1].GetField("product"));
        Assert.Equal("$12.50", WidgetTableData.Aggregate(cols[2], rows, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("001", WidgetTableImport.Parse("product\tcost\n001\t2", cols, 1).Single().GetField("product"));
        Assert.Equal("1", WidgetTableImport.Parse("""[{"product":"abc","cost":1}]""", cols, 1).Single().GetField("cost"));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,cost\nok,3\nbad,no", cols, 20));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,cost\nok,3\nbad,1", cols, 1));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,unknown\n1,2", cols, 2));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,商品\n1,2", cols, 2));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,day\n1,2026-02-31", cols, 2));
        Assert.Throws<FormatException>(() => WidgetTableImport.Parse("product,cost\n\"1,2", cols, 2));
        Assert.True(WidgetTableData.Compare(cols[2],"2","11") < 0);
        Assert.Equal(new[]{0,2}, WidgetTableData.Visible(cols,220));
        Assert.Equal(new[]{0,1,2}, WidgetTableData.Visible(cols,560));
    }

    [Fact]
    public void ColumnFilters_CombineRangesAndExactStatusBeforeSumming()
    {
        var cols = Columns();
        var rows = WidgetTableImport.Parse("商品,日期,金额\nA,2026-12-01,11\nB,2026-12-13,18\nC,2026-12-15,5", cols, 4);
        WidgetTableFilter[] filters = [new(cols[1], "2026-12-13", ""), new(cols[2], "8", "18")];
        Assert.All(filters, f => Assert.True(f.Valid));
        var matching = rows.Where(r => filters.All(f => f.Matches(r))).ToList();
        Assert.Equal("B", Assert.Single(matching).GetField("product"));
        Assert.Equal("$18.00", WidgetTableData.Aggregate(cols[2], matching, CultureInfo.GetCultureInfo("en-US")));
        Assert.False(new WidgetTableFilter(cols[2], "12","9").Valid);
        Assert.False(new WidgetTableFilter(cols[1], "2026-02-29","").Valid);
        var status = new CustomWidgetTableColumnSpec("state","Status") { CellType = "status" };
        rows[0].Fields["state"] = "inactive";
        Assert.False(new WidgetTableFilter(status,"active","").Matches(rows[0]));
    }

    [Fact]
    public async Task Import_ReadsWholeFileOrRejectsIt()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(root, "table.csv");
            var text = "product,cost\n" + string.Concat(Enumerable.Repeat(new string('x', 100) + ",18\n", 500));
            await File.WriteAllTextAsync(path, text);
            Assert.Equal(text, await WidgetTableImport.ReadFileAsync(path));
            await File.WriteAllTextAsync(path, new string('A', WidgetTableImport.MaxChars + 1));
            await Assert.ThrowsAsync<FormatException>(() => WidgetTableImport.ReadFileAsync(path));
            await File.WriteAllBytesAsync(path, [0x00,0x11]);
            await Assert.ThrowsAsync<FormatException>(() => WidgetTableImport.ReadFileAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void StagePreview_CanShowAnExplicitlyEmptyCollection()
    {
        var settings = new SettingsService();
        using var vm = new CustomWidgetViewModel(
            new WidgetConfig { Id = Guid.NewGuid().ToString("N"), Name = "Test", WidgetKind = WidgetKind.Custom },
            new LocalizationService(settings), settingsService:settings, isPreviewOnly:true);
        vm.ApplyPreviewManifestJson(WidgetAuthoringRecipes.Get("project"));
        Assert.True(vm.ApplyPreviewSampleDataJson("""{"collections":{"tasks":[{"task":"A"}]}}"""));
        Assert.Single(vm.CollectionsInternal["tasks"]);
        Assert.True(vm.ApplyPreviewSampleDataJson("""{"collections":{"tasks":[]}}"""));
        Assert.Empty(vm.CollectionsInternal["tasks"]);
    }

    [Fact]
    public async Task Edits_UseStableIdentityAndRejectStaleSnapshots_AndUndo()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string id = Guid.NewGuid().ToString("N");
            var store = new CustomWidgetDataStore(id, folder);
            await store.WriteWorkspaceBundleAsync(WidgetAuthoringRecipes.Get("ledger"), null, locales:null);
            var settings = new SettingsService();
            using var vm = new CustomWidgetViewModel(new WidgetConfig { Id = id, Name = "Ledger", WidgetKind = WidgetKind.Custom },
                new LocalizationService(settings), store:store, dispatcherQueue:null, settingsService:settings);
            await vm.InitializeAsync();
            var a = new CustomWidgetRecord();
            a.Fields["name"] = "A";
            var b = new CustomWidgetRecord();
            b.Fields["name"] = "B";
            var added = await vm.CommitTableAsync("bills", [a,b]);
            Assert.NotNull(added);
            Assert.Null(await vm.CommitTableAsync("missing",[a]));
            var updated = b.Clone();
            updated.Fields["name"] = "C";
            var undo = await vm.CommitTableAsync("bills",[updated], b.Clone());
            Assert.NotNull(undo);
            Assert.Null(await vm.CommitTableAsync("bills",[updated], b.Clone()));
            Assert.Null(await vm.CommitTableAsync("bills",[],undo:added));
            Assert.Equal("C",vm.CollectionsInternal["bills"].Single(x=>x.Id==b.Id).GetField("name"));
            Assert.NotNull(await vm.CommitTableAsync("bills",[],undo:undo));
            Assert.Equal("B",vm.CollectionsInternal["bills"].Single(x=>x.Id==b.Id).GetField("name"));
        }
        finally { Directory.Delete(folder,true); }
    }
}
