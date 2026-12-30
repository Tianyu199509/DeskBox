using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class SearchSessionMemoryTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        private long _now = TimeSpan.TicksPerDay;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(double minutes) => _now += TimeSpan.FromMinutes(minutes).Ticks;
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-SearchSession-");
    private string Store => Path.Combine(_root.FullName, "history.json");

    private static SearchPosition Position(string query = "产品截图") => new(
        query, SearchSettingsSlice.CategoryImage, ResultSortColumn.Date, false, SearchResultFilter.All,
        @"path:C:\art\screen.png", 8, 600, 287, true, true);

    [Fact]
    public void Session_ExpiresDraftAndWorkingSetIndependentlyAndClearsOnLock()
    {
        var clock = new Clock();
        var memory = new SearchSessionMemory(clock);
        memory.RememberDraft(WidgetKind.Todo, "核对金额", 3);
        memory.AcceptCalculation("12 * 2", 24);
        memory.RememberPosition(Position());
        memory.RememberCategory(SearchInlineScope.Images);
        memory.MarkDropped([@"C:\Art\screen.png", @"C:\Art\other.png"]);
        Assert.Equal(3, memory.Draft!.Caret);
        Assert.Equal(Position(), memory.Position);
        Assert.True(memory.WasUsed(@"c:\art\SCREEN.png"));
        Assert.Equal(SearchInlineScope.Images, memory.Category);
        clock.Advance(3);
        Assert.Null(memory.Answer);
        Assert.Null(memory.Position);
        Assert.Equal(SearchInlineScope.None, memory.Category);
        Assert.False(memory.WasUsed(@"C:\art\screen.png"));
        Assert.Equal("核对金额", memory.Draft!.Body);
        clock.Advance(7);
        Assert.Null(memory.Draft);
        memory.RememberDraft(WidgetKind.QuickCapture, "memo", 9);
        Assert.Equal(4, memory.Draft!.Caret);
        memory.AcceptCalculation("1+2", 3);
        memory.RememberCategory(SearchInlineScope.Videos);
        memory.MarkDropped(["file"]);
        memory.Clear();
        Assert.Null(memory.Draft);
        Assert.Null(memory.Position);
        Assert.Null(memory.Answer);
        Assert.False(memory.WasUsed("file"));
        Assert.Equal(SearchInlineScope.None, memory.Category);
    }

    [Fact]
    public void PendingClearExpiresOnlyEarlierStateEvenWhenClockHasNotAdvanced()
    {
        var memory = new SearchSessionMemory(new Clock());
        memory.RememberDraft(WidgetKind.QuickCapture, "earlier", 2);
        memory.AcceptCalculation("7+8", 15);
        memory.RememberCategory(SearchInlineScope.Documents);
        memory.MarkDropped(["earlier", "both"]);
        long first = memory.BeginClear();
        memory.RememberDraft(WidgetKind.Todo, "later", 3);
        memory.RememberPosition(Position("later query"));
        memory.MarkDropped(["both", "later"]);
        long second = memory.BeginClear();
        memory.RememberCategory(SearchInlineScope.Images);

        memory.ClearThrough(first);
        Assert.Equal("later", memory.Draft!.Body);
        Assert.Equal(Position("later query"), memory.Position);
        Assert.Null(memory.Answer);
        Assert.Equal(SearchInlineScope.Images, memory.Category);
        Assert.False(memory.WasUsed("earlier"));
        Assert.True(memory.WasUsed("both"));
        Assert.True(memory.WasUsed("later"));

        memory.ClearThrough(second);
        Assert.Null(memory.Draft);
        Assert.Null(memory.Position);
        Assert.False(memory.WasUsed("later"));
        Assert.Equal(SearchInlineScope.Images, memory.Category);
    }

    [Theory]
    [InlineData("clip: hello")]
    [InlineData("剪贴板：hello")]
    [InlineData("待办 记下这句话")]
    [InlineData("随记 草稿")]
    [InlineData("验证码 123456")]
    [InlineData("password: 123")]
    [InlineData("123456")]
    [InlineData("\";123456\"")]
    [InlineData("\"；  １２３４５６\"")]
    [InlineData("\"+1234\"")]
    [InlineData("\"＋ 12345678\"")]
    [InlineData("\"  NOte  123456  \"")]
    [InlineData("\"待办　123456\"")]
    [InlineData("\";password: example\"")]
    [InlineData("\"＋验证码 123456\"")]
    [InlineData("https://example.org/a?token=abc")]
    [InlineData("sk-test-123456789012345678901234567890")]
    public void PrivateAndCommandInputsDoNotEnterSearchOrLearning(string input)
    {
        var history = new SearchHistoryService(Store);
        history.RecordQuery(input);
        history.Session.RememberPosition(Position(input));
        Assert.Null(history.Session.Position);
        Assert.Empty(history.RecentQueries);
        Assert.Null(history.PrepareApplicationChoice(input, Launcher("Bash")));
    }

    [Fact]
    public void LiteralShortcutSearchCanStillBeRememberedAndReopened()
    {
        var history = new SearchHistoryService(Store);
        const string query = "\";edge\"";
        history.RecordQuery(query);
        history.Session.RememberPosition(Position(query));
        Assert.Equal(Position(query), history.Session.Position);
        Assert.Equal(query, Assert.Single(new SearchHistoryService(Store).RecentQueries));
    }

    [Fact]
    public void DraftAndResultDetailsNeverSerializeAndASeparateSearchDoesNotDestroyDraft()
    {
        var history = new SearchHistoryService(Store);
        history.Session.RememberDraft(WidgetKind.QuickCapture, "private draft", 2);
        history.Session.RememberPosition(Position("private draft"));
        Assert.Null(history.Session.Position);
        history.Session.RememberPosition(Position("other search"));
        history.Session.MarkDropped([@"C:\art\file.png"]);
        history.RecordQuery("regular");
        Assert.Equal("private draft", history.Session.Draft!.Body);
        string json = File.ReadAllText(Store);
        Assert.DoesNotContain("private draft", json);
        Assert.DoesNotContain("other search", json);
        Assert.DoesNotContain("file.png", json);
        var reloaded = new SearchHistoryService(Store);
        Assert.Null(reloaded.Session.Draft);
        Assert.Null(reloaded.Session.Position);
        history.ClearRecentHistory();
        Assert.Null(history.Session.Draft);
        Assert.Null(history.Session.Position);
    }

    [Fact]
    public void LearnedLaunch_RequiresRepeatedAcceptanceIsKeywordSpecificAndDecays()
    {
        var history = new SearchHistoryService(Store);
        var app = Launcher("Git GUI");
        var choice = history.PrepareApplicationChoice(" GIT ", app)!.Value;
        var now = DateTimeOffset.UtcNow;
        history.ConfirmApplicationChoice(choice, now);
        Assert.Null(history.PreferredApplication("git", now));
        history.ConfirmApplicationChoice(choice, now);
        var reloaded = new SearchHistoryService(Store);
        string id = SearchResultRanker.GetIdentityKey(app);
        Assert.Equal(id, reloaded.PreferredApplication("git", now));
        Assert.Equal(id, reloaded.PreferredApplication("app:GIT", now));
        Assert.Null(reloaded.PreferredApplication("git bash", now));
        Assert.Null(reloaded.PreferredApplication("git", now.AddDays(45)));
        Assert.Null(reloaded.PrepareApplicationChoice("git", Launcher("Git Uninstall")));
        Assert.Null(reloaded.PrepareApplicationChoice("file:git", app));
        var pending = reloaded.PrepareApplicationChoice("git", app)!.Value;
        reloaded.ClearApplicationChoices();
        reloaded.ConfirmApplicationChoice(pending);
        Assert.False(reloaded.HasApplicationChoices);
        Assert.Null(new SearchHistoryService(Store).PreferredApplication("git"));
    }

    [Fact]
    public async Task RealQuery_PromotesLearnedChoiceOnlyWhileEnabledAndPresent()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        var gui = Launcher("Git GUI");
        var choice = history.PrepareApplicationChoice("git", gui)!.Value;
        history.ConfirmApplicationChoice(choice);
        history.ConfirmApplicationChoice(choice);
        using var engine = Engine(settings, history);
        Assert.Equal("Git GUI.lnk", (await engine.SearchAsync("git")).RankedItems[0].Title);
        settings.Settings.Search.SearchSaveHistory = false;
        Assert.Equal("Git Bash.lnk", (await engine.SearchAsync("git")).RankedItems[0].Title);
        settings.Settings.Search.SearchSaveHistory = true;
        File.Delete(gui.DetailPath!);
        Assert.DoesNotContain((await engine.SearchAsync("git")).RankedItems, i => i.Title == gui.Title);
        using var refreshed = Engine(settings, history);
        Assert.DoesNotContain((await refreshed.SearchAsync("git")).RankedItems, i => i.Title == gui.Title);
    }

    [Fact]
    public async Task Restore_RequeriesAndSelectsByIdentityWithoutRetargetingAMissingFile()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        var gui = Launcher("Git GUI");
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        vm.SelectedTab = vm.Tabs.Single(t => t.Id == SearchSettingsSlice.CategoryFile);
        vm.RememberTab(vm.SelectedTab.Id);
        vm.SortColumn = ResultSortColumn.Name;
        vm.SortAscending = false;
        vm.SelectedItem = vm.CurrentResults.Single(item => item.DetailPath == gui.DetailPath);
        vm.SelectedIndex = vm.CurrentResults.IndexOf(vm.SelectedItem);
        vm.RememberOnHide("git", "git", 1, 280, true, true);
        vm.OnPopupHidden();
        var saved = history.Session.Position!;
        Assert.Equal(280, saved.ScrollOffset);
        Assert.Equal(SearchInlineScope.Files, history.Session.Category);
        Assert.Equal(string.Empty, vm.Query);
        await vm.ResumeSearchAsync(saved);
        Assert.Equal(gui.DetailPath, vm.SelectedItem!.DetailPath);
        Assert.Equal(ResultSortColumn.Name, vm.SortColumn);
        Assert.False(vm.SortAscending);
        Assert.Equal(SearchSettingsSlice.CategoryFile, vm.SelectedTab!.Id);
        vm.OnPopupHidden();
        var stale = saved with { SelectedIdentity = "path:missing" };
        history.Session.RememberPosition(stale);
        await vm.ResumeSearchAsync(stale);
        Assert.Null(vm.SelectedItem);
        Assert.False(await vm.EnsureQueryResultsAsync("git"));
    }

    [Fact]
    public async Task DraftResume_DoesNotSearchTextAndSaveOrExplicitClearDiscardsIt()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(vm.TryBeginQuickCreate("待办 你好", out var body));
        vm.RememberOnHide("", body, 1, 0, false, false);
        vm.OnPopupHidden();
        Assert.Equal(1, vm.Session.Draft!.Caret);
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        vm.RememberOnHide("git", "git", 3, 5, false, false);
        vm.OnPopupHidden();
        Assert.True(vm.ResumeDraft(vm.Session.Draft!));
        Assert.Equal(string.Empty, vm.Query);
        Assert.True(vm.TrySubmitQuickCreate(body, true));
        vm.RememberOnHide("", body, 1, 0, false, false);
        Assert.Null(vm.Session.Draft);
        Assert.Equal("git", vm.Session.Position!.Query);
    }

    [Fact]
    public async Task Ans_UsesOnlyAcceptedValueAndReplaysTheOriginalOperands()
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var engine = Engine(settings, history);
        Assert.False(SearchCalculatorEvaluator.TryEvaluate("ans * 2", out _));
        Assert.False(SearchCalculatorEvaluator.TryEvaluate("answer", out _, 12));
        Assert.False(SearchCalculatorEvaluator.TryEvaluate("2ans", out _, 12));
        Assert.False(SearchCalculatorEvaluator.TryEvaluate("ans / 0", out _, 12));
        Assert.True(SearchCalculatorEvaluator.TryEvaluate("ANS^2", out var square, -3));
        Assert.Equal(9, square.NumericValue);
        history.Session.AcceptCalculation("12800 × 0.35", 4480);
        var result = await engine.SearchAsync("ans × 2");
        Assert.Equal("copy-calc:8960", result.RankedItems[0].ActionId);
        Assert.Equal(4480, history.Session.Answer);
        history.Session.AcceptCalculation("ans × 2", result.RankedItems[0].CalculationValue!.Value);
        Assert.Equal(8960, history.Session.Answer);
        Assert.True(SearchCalculatorEvaluator.TryEvaluate(history.Session.Position!.Query, out var restored));
        Assert.Equal(8960, restored.NumericValue);
    }

    [Fact]
    public void DraftCannotBecomeQueryHistoryOrALearnedKeywordWhenLeavingTheEditor()
    {
        var history = new SearchHistoryService(Store);
        history.Session.RememberDraft(WidgetKind.QuickCapture, "密码 abc", 2);
        Assert.Null(history.Session.Draft);
        history.Session.RememberDraft(WidgetKind.QuickCapture, "project", 4);
        history.RecordQuery("project");
        Assert.Empty(history.RecentQueries);
        Assert.Null(history.PrepareApplicationChoice("project", Launcher("Example")));
        history.Session.RememberPosition(Position("Project notes") with { TabId = SearchSettingsSlice.CategoryClipboard });
        Assert.Null(history.Session.Position);
    }

    [Fact]
    public async Task DesktopCalculatorAndPopupShareAcceptedAnswerAndForgetItOnClear()
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings, history, copyText: _ => true);
        widget.QueryText = "6*7";
        Assert.Null(history.Session.Answer);
        await widget.SubmitAsync();
        Assert.Equal(42, history.Session.Answer);
        widget.QueryText = "ans + 8";
        Assert.Equal("= 50", widget.CalcResultText);
        await widget.SubmitAsync();
        Assert.Equal(50, history.Session.Answer);
        Assert.Equal("= 50", widget.CalcResultText);
        history.Session.Clear();
        Assert.False(widget.HasCalcResult);
    }

    [Fact]
    public async Task ResumeIsCancelledWhenTheUserTypesANewQuery()
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var gate = new ManualResetEventSlim();
        using var engine = Engine(settings, history, gate);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        history.Session.RememberPosition(Position("git"));
        var restore = vm.ResumeSearchAsync(history.Session.Position!);
        Assert.False(restore.IsCompleted);
        var current = vm.EnsureQueryResultsAsync("app:bash");
        gate.Set();
        Assert.True(await current);
        await restore;
        Assert.Equal("app:bash", vm.Query);
        Assert.Equal("Git Bash.lnk", vm.SelectedItem!.Title);
        Assert.Equal(SearchSettingsSlice.CategoryAll, vm.SelectedTab!.Id);
    }

    [Theory]
    [InlineData("app:bash")]
    [InlineData("应用：bash")]
    [InlineData("bash")]
    public async Task CompletedImageResumeDoesNotHideNewApplicationResults(string query)
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        history.Session.RememberPosition(Position("git"));
        await vm.ResumeSearchAsync(history.Session.Position!);
        var image = vm.SelectedTab!;
        Assert.Equal(SearchSettingsSlice.CategoryImage, image.Id);
        Assert.Empty(vm.CurrentResults);
        await vm.RefreshSearchAsync();
        Assert.Same(image, vm.SelectedTab);

        Assert.True(await vm.EnsureQueryResultsAsync(query));
        Assert.Same(image, vm.Tabs.Single(tab => tab.Id == image.Id));
        Assert.False(image.IsSelected);
        Assert.Equal(SearchSettingsSlice.CategoryAll, Assert.Single(vm.Tabs, tab => tab.IsSelected).Id);
        Assert.Equal("Git Bash.lnk", vm.SelectedItem!.Title);
        Assert.Contains(vm.SelectedItem, vm.CurrentResults);
    }

    [Fact]
    public async Task UserSelectionSurvivesPlainSearchButYieldsToAnExplicitScope()
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        history.Session.RememberPosition(Position("git") with { TabId = SearchSettingsSlice.CategoryFile });
        await vm.ResumeSearchAsync(history.Session.Position!);
        Assert.True(await vm.EnsureQueryResultsAsync("bash"));
        Assert.Equal(SearchSettingsSlice.CategoryFile, vm.SelectedTab!.Id);
        vm.SelectedTab = vm.Tabs.Single(tab => tab.Id == SearchSettingsSlice.CategoryImage);
        Assert.False(await vm.EnsureQueryResultsAsync("git"));
        Assert.Equal(SearchSettingsSlice.CategoryImage, vm.SelectedTab.Id);
        await vm.EnsureQueryResultsAsync("doc:missing");
        Assert.Equal(SearchSettingsSlice.CategoryAll, vm.SelectedTab!.Id);
        Assert.Null(vm.SelectedItem);
    }

    [Fact]
    public void ScopeRoundTripKeepsTheExactEditorTextIncludingBoundarySpaces()
    {
        const string text = "  Cloud  ";
        foreach (var scope in Enum.GetValues<SearchInlineScope>())
        {
            var query = SearchPopupSurfacePolicy.ComposeQuery(scope, text);
            Assert.Equal((scope, text), SearchPopupSurfacePolicy.RestoreInput(query));
        }

        foreach (var query in new[] { "app:", "app:   ", "应用：云", "apps: Cloud", "\"app:Cloud\"", @"C:\Cloud" })
        {
            var restored = SearchPopupSurfacePolicy.RestoreInput(query);
            Assert.Equal(query, SearchPopupSurfacePolicy.ComposeQuery(restored.Scope, restored.Text));
        }
    }

    [Theory]
    [InlineData("app:bash ")]
    [InlineData("app:  bash")]
    [InlineData("app:  bash  ")]
    public async Task ResumingScopedSearchLeavesTheRestoredRowActionable(string query)
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        Launcher("Git Bash Extra");
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(await vm.EnsureQueryResultsAsync(query));
        Assert.Equal(2, vm.CurrentResults.Count);
        vm.SelectedItem = vm.CurrentResults[1];
        vm.SelectedIndex = 1;
        string? selectedPath = vm.SelectedItem.DetailPath;
        vm.RememberOnHide(query, query[4..], 0, 0, true, false);
        vm.OnPopupHidden();

        var position = Assert.IsType<SearchPosition>(history.Session.Position);
        var input = SearchPopupSurfacePolicy.RestoreInput(position.Query);
        vm.ReadCommandInput = () => SearchPopupSurfacePolicy.ComposeQuery(input.Scope, input.Text);
        await vm.ResumeSearchAsync(position);
        Assert.Equal(query, vm.ReadCommandInput());
        Assert.Equal(selectedPath, vm.SelectedItem!.DetailPath);
        Assert.Equal(1, vm.SelectedIndex);
        Assert.True(vm.CanUseItem(vm.SelectedItem));
    }

    [Fact]
    public async Task RestoringScopedQueryDoesNotReapplyAnIncompatibleSavedTab()
    {
        var history = new SearchHistoryService(Store);
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        history.Session.RememberPosition(Position("app:bash") with { SelectedIdentity = null });
        await vm.ResumeSearchAsync(history.Session.Position!);
        Assert.Equal(SearchSettingsSlice.CategoryAll, vm.SelectedTab!.Id);
        Assert.Equal("Git Bash.lnk", Assert.Single(vm.CurrentResults).Title);
    }

    [Fact]
    public async Task ClearingHistoryDuringBatchStopsLaterItemsFromRestoringIt() =>
        await CheckBatchHistoryAsync("alphazzz", autoHide: true, remember: false, clearAfterFirst: true);

    [Theory]
    [InlineData("alphazzz", true, true)]
    [InlineData("alphazzz", false, true)]
    [InlineData("456712", true, false)]
    [InlineData("password", true, false)]
    [InlineData("protected draft", true, false)]
    [InlineData("protected draft", false, false)]
    public async Task BatchPrivacySurvivesTheFirstItemHidingThePopup(string query, bool autoHide, bool remember) =>
        await CheckBatchHistoryAsync(query, autoHide, remember, clearAfterFirst: false);

    private async Task CheckBatchHistoryAsync(string query, bool autoHide, bool remember, bool clearAfterFirst)
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        settings.Settings.QuickCaptureEnabled = true;
        settings.Settings.Search.SearchSaveHistory = true;
        settings.Settings.Search.SearchEverythingEnabled = false;
        settings.Settings.Search.SearchIncludeDeskBoxContent = true;
        settings.Settings.Search.SearchIncludeWebFallback = false;
        settings.Settings.Search.SearchPopupAutoHide = autoHide;
        var history = new SearchHistoryService(Store);
        var notes = new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes")));
        foreach (var suffix in new[] { "one", "two", "three" }) await notes.AddItemAsync($"{query} {suffix}");
        if (query == "protected draft") history.Session.RememberDraft(WidgetKind.QuickCapture, query, 2);
        using var engine = new SearchEngineService(settings, new LocalizationService(settings),
            new EverythingSearchService(settings), notes)
        {
            ApplicationCatalog = new SearchApplicationCatalog([], [], () => []), History = history
        };
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        int opened = 0;
        vm.ContentRequested += (_, _) =>
        {
            if (++opened != 1) return;
            if (autoHide) vm.OnPopupHidden();
            if (clearAfterFirst) history.ClearAllHistory();
        };
        await vm.EnsureQueryResultsAsync(query);
        var items = vm.CurrentResults.Where(item => item.Kind == SearchResultKind.QuickCapture).ToArray();
        Assert.Equal(3, items.Length);
        vm.ExecuteBatch(items);
        Assert.Equal(3, opened);
        var cold = new SearchHistoryService(Store);
        Assert.Equal(remember ? 3 : 0, cold.RecentResults.Count);
        if (remember) Assert.Equal(query, Assert.Single(cold.RecentQueries));
        else Assert.Empty(cold.RecentQueries);
    }

    [Fact]
    public async Task DisplayedCommandsRequireThePublishedQueryDuringDebounceAndProviderWait()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        settings.Settings.QuickCaptureEnabled = true;
        settings.Settings.Search.SearchEverythingEnabled = false;
        settings.Settings.Search.SearchIncludeClipboard = true;
        settings.Settings.Search.SearchIncludeDeskBoxContent = true;
        var history = new SearchHistoryService(Store);
        var notes = new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes")));
        await notes.AddItemAsync("Alphazzz first");
        await notes.AddItemAsync("Betazzz second");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool block = false;
        using var engine = new SearchEngineService(settings, new LocalizationService(settings),
            new EverythingSearchService(settings), notes, clipboardItemsProvider: async cancellation =>
            {
                if (block)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(cancellation);
                }
                return [];
            }) { ApplicationCatalog = new SearchApplicationCatalog([], [], () => []) };
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        string? input = "Alphazzz";
        vm.ReadCommandInput = () => input;
        Assert.True(await vm.EnsureQueryResultsAsync(input));
        var first = Assert.Single(vm.CurrentResults, i => i.Kind == SearchResultKind.QuickCapture);
        vm.SelectedItem = first;
        Assert.True(vm.CanUseResult(first));
        var opened = new List<SearchResultItem>();
        vm.ContentRequested += (_, item) => opened.Add(item);

        // IME composition and the gap before the TextBox updates Query.
        input = null;
        Assert.False(vm.ExecuteSelectedItem());
        input = "Betazzz";
        Assert.False(vm.CanUseResults);
        Assert.False(vm.ExecuteSelectedItem());
        Assert.False(vm.ExecuteItem(first));
        vm.ExecuteBatch([first]);

        block = true;
        var waiting = vm.EnsureQueryResultsAsync(input);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsSearching);
            Assert.Contains(first, vm.CurrentResults);
            Assert.False(vm.ExecuteSelectedItem());
            Assert.False(vm.ExecuteItem(first));
            vm.ExecuteBatch([first]);
            vm.HasMoreResults = true; // Old page advertised more rows while changing query.
            await vm.LoadMoreResultsAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(vm.IsLoadingMore);
            Assert.Empty(opened);
            Assert.Empty(history.RecentQueries);
            Assert.Empty(history.RecentResults);
        }
        finally { release.TrySetResult(); }

        Assert.True(await waiting);
        var second = Assert.Single(vm.CurrentResults, i => i.Kind == SearchResultKind.QuickCapture);
        Assert.NotSame(first, second);
        Assert.False(vm.ExecuteItem(first));
        vm.ExecuteBatch([second, first]);
        Assert.Empty(opened);
        vm.SelectedItem = second;
        Assert.True(vm.ExecuteSelectedItem());
        Assert.Same(second, Assert.Single(opened));
        Assert.Equal("Betazzz", Assert.Single(history.RecentQueries));
        Assert.Equal(second.Title, Assert.Single(history.RecentResults).Title);
    }

    private sealed class PausedEnter : SynchronizationContext
    {
        internal TaskCompletionSource<Action> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d, object? state) => Ready.TrySetResult(() => d(state));
    }

    [Theory]
    [InlineData("refresh", "provider")]
    [InlineData("refresh", "file-before")]
    [InlineData("refresh", "file-after")]
    [InlineData("retype", "provider")]
    [InlineData("reopen", "provider")]
    [InlineData("retype", "file-before")]
    [InlineData("reopen", "file-after")]
    public async Task EnterBelongsToTheInputRequestRatherThanTheProviderPage(string mode, string refresh)
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        using var gate = new ManualResetEventSlim();
        using var engine = Engine(settings, history, gate);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        const string query = "app:bash";
        vm.Query = query;
        Assert.True(vm.IsSearching);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int completed = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsSearching) && !vm.IsSearching &&
                Interlocked.Increment(ref completed) == 2) refreshed.TrySetResult();
        };
        Task reload = Task.CompletedTask;
        if (refresh == "provider") vm.RefreshActiveSearchAndTabs(rerunSearch: true);
        if (refresh == "file-before") reload = vm.RefreshSearchAsync();
        var paused = new PausedEnter();
        var prior = SynchronizationContext.Current;
        Task<bool> enter;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            enter = vm.EnsureQueryResultsAsync(query);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prior);
            if (refresh == "file-after") reload = vm.RefreshSearchAsync();
            gate.Set();
        }

        // Delay the Enter continuation until the settings or file-operation
        // refresh has run. Both pages must finish without cancelling Enter.
        var resume = await paused.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(refreshed.Task, reload).WaitAsync(TimeSpan.FromSeconds(5));
        if (mode != "refresh")
        {
            if (mode == "reopen") vm.OnPopupHidden();
            else vm.Query = "git";
            Assert.True(await vm.EnsureQueryResultsAsync(query));
        }
        Assert.True(vm.CanUseResults);
        Assert.Equal("Git Bash.lnk", vm.SelectedItem!.Title);
        resume();
        Assert.Equal(mode == "refresh", await enter);
    }

    [Fact]
    public async Task InFlightInputBlocksFileCommandsAndLeavingQuickCreateRestoresTheGate()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        var file = Assert.IsType<SearchResultItem>(vm.SelectedItem);
        Assert.True(vm.CanChangePin(file));
        vm.ReadCommandInput = () => "file:other";
        Assert.False(vm.CanChangePin(file));
        Assert.False(vm.CanUseResult(file));
        Assert.False(vm.OpenSelectedLocation());
        Assert.True(vm.TryBeginQuickCreate(";draft", out var body));
        Assert.Equal("draft", body);
        Assert.False(vm.ExecuteItem(file));
        Assert.Empty(history.RecentQueries);
        Assert.Empty(history.RecentResults);
        vm.EndQuickCreate();
        vm.ReadCommandInput = () => "git";
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        Assert.True(vm.CanUseResult(vm.SelectedItem!));
    }

    [Fact]
    public async Task PointerActivationRequiresCurrentTextAndThePublishedResult()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        var selected = Assert.IsType<SearchResultItem>(vm.SelectedItem);
        Assert.True(vm.CanActivateDisplayedResult("git", selected));
        Assert.False(vm.CanActivateDisplayedResult("changed", selected));
        vm.Query = "app:bash";
        Assert.False(vm.CanActivateDisplayedResult("app:bash", selected));
        Assert.False(vm.CanActivateDisplayedResult("git", selected));
        Assert.True(await vm.EnsureQueryResultsAsync("app:bash"));
        Assert.True(vm.CanActivateDisplayedResult("app:bash", vm.SelectedItem!));
        vm.OnPopupHidden();
        Assert.False(vm.CanActivateDisplayedResult("app:bash", selected));
    }

    [Fact]
    public async Task PinningAnApplicationReordersPopupWithoutRetargetingSelectionOrOverridingExplicitSort()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        Launcher("Git GUI");
        using var engine = Engine(settings, history);
        using var meta = new FileMetaService();
        using var vm = Popup(engine, settings, history, meta);
        Assert.True(await vm.EnsureQueryResultsAsync("git"));
        Assert.Equal("Git Bash.lnk", vm.SelectedItem!.Title);
        var previous = vm.SelectedItem;
        var gui = vm.CurrentResults.Single(r => r.Title == "Git GUI.lnk");
        Assert.True(vm.CanChangePin(gui));
        await SetPinAndWaitForRefreshAsync(true, gui);
        Assert.Same(gui, vm.CurrentResults[0]);
        Assert.Same(previous, vm.SelectedItem);
        vm.SelectedTab = vm.Tabs.Single(t => t.Id == SearchSettingsSlice.CategoryFile);
        vm.SortColumn = ResultSortColumn.Name;
        vm.SortAscending = true;
        Assert.Equal("Git Bash.lnk", vm.CurrentResults[0].Title);
        vm.SortColumn = ResultSortColumn.Relevance;
        Assert.Equal("Git GUI.lnk", vm.CurrentResults[0].Title);
        await SetPinAndWaitForRefreshAsync(false, previous);
        Assert.Equal("Git Bash.lnk", vm.CurrentResults[0].Title);
        vm.OnPopupHidden();
        Assert.False(vm.CanChangePin(gui));

        async Task SetPinAndWaitForRefreshAsync(bool pin, SearchResultItem expected)
        {
            // Persistence completes before a posted UI callback on another context.
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(vm.HasCurrentResults) && !vm.IsBatchUpdatingResults &&
                    vm.CurrentResults.FirstOrDefault() == expected)
                    refreshed.TrySetResult();
            }
            vm.PropertyChanged += Changed;
            try
            {
                Assert.True(await history.ResultPins.SetAsync(gui, pin));
                Assert.Equal(pin, history.ResultPins.IsPinned(gui));
                await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { vm.PropertyChanged -= Changed; }
        }
    }

    private SearchPopupViewModel Popup(SearchEngineService engine, SettingsService settings,
        SearchHistoryService history, FileMetaService meta) =>
        new(engine, settings, new LocalizationService(settings), history, meta,
            new SearchRecommendationLayoutService(Path.Combine(_root.FullName, "layout.json")));

    private SearchResultItem Launcher(string stem)
    {
        string path = Path.Combine(_root.FullName, stem + ".lnk");
        File.WriteAllText(path, "");
        return new SearchResultItem { Title = Path.GetFileName(path), Kind = SearchResultKind.File, DetailPath = path };
    }

    private SearchEngineService Engine(SettingsService settings, SearchHistoryService history, ManualResetEventSlim? gate = null)
    {
        Launcher("Git Bash");
        settings.Settings.Search.SearchEverythingEnabled = false;
        return new SearchEngineService(settings, new LocalizationService(settings), new EverythingSearchService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes"))))
        {
            ApplicationCatalog = new SearchApplicationCatalog([_root.FullName], [], () =>
            {
                gate?.Wait(TimeSpan.FromSeconds(2));
                return [];
            }),
            History = history
        };
    }

    public void Dispose() => _root.Delete(recursive: true);
}
