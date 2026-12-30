using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class SearchApplicationCatalogTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-AppSearch-");
    private const string CalculatorId = "Example.Calculator_12345!App";

    [Fact]
    public async Task LargeUserMenu_DoesNotLimitCommonOrPackagedMatchesToRecommendationSlots()
    {
        string user = Directory.CreateDirectory(Path.Combine(_root.FullName, "user", "Programs")).FullName;
        string common = Directory.CreateDirectory(Path.Combine(_root.FullName, "common", "Programs")).FullName;
        for (int i = 0; i < 85; i++)
        {
            Shortcut(user, $"Local{i:D2}");
            Shortcut(common, $"Common{i:D2}");
        }
        string tail = Shortcut(Path.Combine(common, "Network"), "Tailscale");
        Shortcut(user, "卸载网盘");
        Shortcut(common, "A UnInStAlL");
        Shortcut(common, "A 卸載");
        var catalog = new SearchApplicationCatalog(
            [user, Directory.GetParent(user)!.FullName],
            [common, Directory.GetParent(common)!.FullName],
            () => [("计算器", CalculatorId), ("Broken", "invalid")]);
        using var engine = CreateEngine(catalog);

        var recommendations = await engine.GetRecommendationsAsync();
        Assert.Equal(40, recommendations.Count);
        Assert.Contains(recommendations, item => item.Title.StartsWith("Local", StringComparison.Ordinal));
        Assert.Contains(recommendations, item => item.Title.StartsWith("Common", StringComparison.Ordinal));
        Assert.Contains(recommendations, item => item.AppUserModelId == CalculatorId);
        Assert.DoesNotContain(recommendations, item => SearchApplication.IsUninstaller(item.Title));
        Assert.DoesNotContain(recommendations, item => item.DetailPath == tail);

        var all = await engine.SearchAsync("app:");
        Assert.Equal(175, all.RankedItems.Count);
        Assert.Equal(tail, (await engine.SearchAsync("tail")).RankedItems[0].DetailPath);
        Assert.Equal(tail, Assert.Single((await engine.SearchAsync("app:tail")).RankedItems).DetailPath);
        Assert.Single((await engine.SearchAsync("app:uninstall")).RankedItems);
        Assert.Empty((await engine.SearchAsync("app:broken")).RankedItems);
    }

    [Fact]
    public async Task ExplicitLiteralSearchFindsTheParametrizedShortcutInsteadOfCreatingANote()
    {
        string target = Path.Combine(_root.FullName, "browser.exe");
        File.WriteAllText(target, string.Empty);
        foreach (var name in new[] { "Edge", ";edge", ";edge beta" })
        {
            var result = ShortcutNativeBackend.WriteShortcut(Path.Combine(_root.FullName, name + ".lnk"),
                new ShortcutInfo(target, "--profile=" + name, string.Empty, _root.FullName, string.Empty, 0));
            Assert.True(result.Success, result.Detail);
        }
        using var engine = CreateEngine(new SearchApplicationCatalog([_root.FullName], [], () => []));
        var matches = (await engine.SearchAsync("\";edge\"")).RankedItems;
        Assert.Equal(";edge.lnk", matches[0].Title);
        Assert.DoesNotContain(matches, item => item.Kind == SearchResultKind.Action || item.IsFallback);
        Assert.Empty((await engine.SearchAsync("\";non-existent\"")).RankedItems);
    }

    [Fact]
    public async Task PackagedResult_HasNativeIdentityLaunchTargetAndHistoryWithoutFakeFile()
    {
        using var engine = CreateEngine(new SearchApplicationCatalog([], [],
            () => [("计算器", CalculatorId), ("Paint.NET", "Example.Paint_12345!App")]));
        var app = Assert.Single((await engine.SearchAsync("app:jsq")).RankedItems);
        Assert.Equal(SearchResultKind.PackagedApp, app.Kind);
        Assert.Equal("计算器", app.AppDisplayName);
        Assert.True(SearchSettingsSlice.MatchesCategory(app, SearchSettingsSlice.CategoryApp));
        Assert.False(SearchSettingsSlice.MatchesCategory(app, SearchSettingsSlice.CategoryFile));
        Assert.Null(app.DetailPath);
        Assert.Equal(@"shell:AppsFolder\" + CalculatorId, app.LaunchTarget);
        Assert.True(FileMetaService.CanEnrich(app));
        Assert.Equal("Paint.NET", Assert.Single((await engine.SearchAsync("app:paint")).RankedItems).AppDisplayName);
        var historyPath = Path.Combine(_root.FullName, "history.json");
        new SearchHistoryService(historyPath).RecordResult(app);
        var recent = Assert.Single(new SearchHistoryService(historyPath).RecentResults);
        Assert.True(recent.IsApplication);
        Assert.Equal(CalculatorId, recent.AppUserModelId);
        Assert.Equal(AppRecommendationIdentity.GetCanonicalKey(app),
            AppRecommendationIdentity.ResolveKeys(recent.DetailPath, recent.Title, recent.AppUserModelId).CanonicalKey);
    }

    [Fact]
    public async Task FailedAppsFolder_StillReturnsShortcutsAndFiltersUninstallersFromHistoryAndWidgets()
    {
        var catalog = new SearchApplicationCatalog([], [_root.FullName], () => throw new InvalidOperationException());
        string launch = Shortcut(_root.FullName, "Cloud");
        string uninstall = Shortcut(_root.FullName, "Cloud Uninstall");
        var settings = CreateSettings();
        settings.Settings.Widgets.Add(new WidgetConfig
        {
            Name = "Apps", WidgetKind = WidgetKind.File,
            Items = [new WidgetItemConfig { Path = uninstall }]
        });
        using var engine = CreateEngine(catalog, settings);
        var history = new SearchHistoryService(Path.Combine(_root.FullName, "history.json"));
        history.RecordResult(new SearchResultItem
        {
            Kind = SearchResultKind.File, Title = "卸载程序.lnk", DetailPath = Path.Combine(_root.FullName, "卸载程序.lnk")
        });
        using var meta = new FileMetaService();
        using var vm = CreatePopup(engine, settings, history, meta);
        await vm.LoadRecommendationsAsync();
        Assert.Equal(launch, Assert.Single(vm.RecommendedEntries).AppItem!.DetailPath);
        Assert.True(await vm.EnsureQueryResultsAsync("cloud"));
        Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal(launch, vm.SelectedItem!.LaunchTarget);
        Assert.True(await vm.EnsureQueryResultsAsync("uninstall"));
        Assert.Equal(uninstall, vm.SelectedItem!.LaunchTarget);
    }

    [Fact]
    public async Task SharedFileShortcutsFollowTheEditorFromRecommendationsToPublishedResults()
    {
        Shortcut(_root.FullName, "Cloud");
        var settings = CreateSettings();
        using var engine = CreateEngine(new SearchApplicationCatalog([], [_root.FullName], () => []), settings);
        var history = new SearchHistoryService(Path.Combine(_root.FullName, "history.json"));
        using var meta = new FileMetaService();
        using var vm = CreatePopup(engine, settings, history, meta);
        string? input = "";
        vm.ReadCommandInput = () => input;
        await vm.LoadRecommendationsAsync();
        var app = Assert.Single(vm.RecommendedEntries).AppItem!;
        Assert.True(vm.CanUseItem(app));
        Assert.False(vm.CanUseResult(app));

        input = null; // The window is hidden or composition is in progress.
        Assert.False(vm.CanUseItem(app));
        input = "cloud"; // The editor has advanced ahead of the debounced query.
        Assert.False(vm.CanUseItem(app));
        Assert.False(vm.CanUseRecommendation(app));
        Assert.True(await vm.EnsureQueryResultsAsync(input));
        Assert.True(vm.CanUseItem(vm.SelectedItem!));
        Assert.False(vm.CanUseRecommendation(app));
        input = "";
        Assert.False(vm.CanUseItem(vm.SelectedItem!));
        Assert.False(vm.CanUseRecommendation(app));
        await vm.EnsureQueryResultsAsync(input);
        Assert.True(vm.CanUseItem(Assert.Single(vm.RecommendedEntries).AppItem!));
    }

    [Fact]
    public async Task MatchBeforeDedup_PreservesAliasesAndRespectsDisabledAppSearch()
    {
        string target = Path.Combine(_root.FullName, "Shared.exe");
        File.WriteAllText(target, string.Empty);
        foreach (string name in new[] { "A Uninstall", "A shared launcher", "Tailscale" })
        {
            var write = ShortcutNativeBackend.WriteShortcut(Path.Combine(_root.FullName, name + ".lnk"),
                new ShortcutInfo(target, string.Empty, string.Empty, _root.FullName, string.Empty, 0));
            Assert.True(write.Success, write.Detail);
        }

        var settings = CreateSettings();
        using var engine = CreateEngine(new SearchApplicationCatalog([_root.FullName], [], () => []), settings);
        Assert.Equal("A shared launcher.lnk", Assert.Single(await engine.GetRecommendationsAsync()).Title);
        Assert.Equal("Tailscale.lnk", (await engine.SearchAsync("tail")).RankedItems[0].Title);
        settings.Settings.Search.SearchCategoryLayout = SearchSettingsSlice.SetCategorySearchEnabled(
            settings.Settings.Search.SearchCategoryLayout, SearchSettingsSlice.CategoryApp, false);
        Assert.DoesNotContain((await engine.SearchAsync("tail")).RankedItems, item => item.IsApplication);
        Assert.Equal("Tailscale.lnk", Assert.Single((await engine.SearchAsync("app:tail")).RankedItems).Title);
    }

    [Fact]
    public async Task EnterWhileSearching_UsesLatestQueryAndSharesOneUninterruptedScan()
    {
        int calls = 0;
        using var gate = new ManualResetEventSlim();
        var catalog = new SearchApplicationCatalog([], [_root.FullName], () =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(TimeSpan.FromSeconds(2));
            return [("计算器", CalculatorId)];
        });
        Shortcut(_root.FullName, "Earlier");
        string target = Shortcut(_root.FullName, "Tailscale");
        var settings = CreateSettings();
        using var engine = CreateEngine(catalog, settings);
        using var meta = new FileMetaService();
        using var vm = CreatePopup(engine, settings, new SearchHistoryService(Path.Combine(_root.FullName, "h.json")), meta);
        Task<bool> stale = vm.EnsureQueryResultsAsync("earlier");
        Task<bool> current = vm.EnsureQueryResultsAsync("tail");
        gate.Set();
        Assert.False(await stale);
        Assert.True(await current);
        Assert.Equal(target, vm.SelectedItem!.LaunchTarget);
        Assert.Equal(1, calls);
        Assert.True(await vm.EnsureQueryResultsAsync("app:计算器"));
        Assert.Equal(CalculatorId, vm.SelectedItem!.AppUserModelId);
        Assert.False(await vm.EnsureQueryResultsAsync("app:non-existent"));
    }

    private SettingsService CreateSettings()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        settings.Settings.SearchEverythingEnabled = false;
        return settings;
    }

    private SearchEngineService CreateEngine(SearchApplicationCatalog catalog, SettingsService? settings = null)
    {
        settings ??= CreateSettings();
        return new SearchEngineService(settings, new LocalizationService(settings), new EverythingSearchService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes"))))
        {
            ApplicationCatalog = catalog
        };
    }

    private SearchPopupViewModel CreatePopup(SearchEngineService engine, SettingsService settings,
        SearchHistoryService history, FileMetaService meta) =>
        new(engine, settings, new LocalizationService(settings), history, meta,
            new SearchRecommendationLayoutService(Path.Combine(_root.FullName, "layout.json")));

    private static string Shortcut(string root, string name)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, name + ".lnk");
        File.WriteAllText(path, string.Empty);
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
