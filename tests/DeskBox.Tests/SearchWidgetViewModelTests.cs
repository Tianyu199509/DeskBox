using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class SearchWidgetViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public SearchWidgetViewModelTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.SearchWidgetViewModelTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(140, 140, SearchWidgetLayoutTier.MicroTile)]
    [InlineData(210, 120, SearchWidgetLayoutTier.MicroTile)]
    [InlineData(300, 60, SearchWidgetLayoutTier.CompactBar)]
    [InlineData(460, 80, SearchWidgetLayoutTier.CompactBar)]
    [InlineData(430, 96, SearchWidgetLayoutTier.WideStrip)]
    [InlineData(360, 96, SearchWidgetLayoutTier.WideStrip)]
    [InlineData(360, 130, SearchWidgetLayoutTier.WideStrip)]
    [InlineData(480, 130, SearchWidgetLayoutTier.WideStrip)]
    [InlineData(340, 160, SearchWidgetLayoutTier.MediumCard)]
    [InlineData(480, 160, SearchWidgetLayoutTier.LargeHub)]
    [InlineData(340, 260, SearchWidgetLayoutTier.MediumCard)]
    [InlineData(480, 260, SearchWidgetLayoutTier.LargeHub)]
    public void ResolveLayoutTier_MapsBoundsToExpectedTier(
        double width,
        double height,
        SearchWidgetLayoutTier expectedTier)
    {
        Assert.Equal(expectedTier, SearchWidgetViewModel.ResolveLayoutTier(width, height));
    }

    [Fact]
    public void PrefixTypingAndBackspace_LatchesAndUnlatchesQuickModesCleanly()
    {
        using var vm = CreateViewModel();

        vm.QueryText = "+ ";
        Assert.Equal(SearchQuickMode.Todo, vm.ActiveQuickMode);
        Assert.Equal(string.Empty, vm.QueryText);

        Assert.True(vm.HandleEmptyBackspace());
        Assert.Equal(SearchQuickMode.None, vm.ActiveQuickMode);

        vm.QueryText = "; ";
        Assert.Equal(SearchQuickMode.Note, vm.ActiveQuickMode);
        Assert.Equal(string.Empty, vm.QueryText);

        vm.ToggleQuickMode(SearchQuickMode.Note);
        Assert.Equal(SearchQuickMode.None, vm.ActiveQuickMode);

        vm.QueryText = "> ";
        Assert.Equal(SearchQuickMode.Command, vm.ActiveQuickMode);
        Assert.Equal(string.Empty, vm.QueryText);
    }

    [Fact]
    public void NumericDraftSurvivesHandoff_AndLeavingNoteModeRetainsBody()
    {
        string? query = null;
        using var vm = CreateViewModel(openSearchPopupWithQuery: text => query = text);
        vm.QueryText = "+";
        vm.QueryText = "1+2";
        Assert.False(vm.HasCalcResult);
        vm.OpenFullPopup();
        Assert.Equal(WidgetKind.Todo, SearchQuerySyntaxParser.SplitQuickCreateInput(query!, out var body));
        Assert.Equal("1+2", body);

        vm.QueryText = "；正文";
        vm.ClearQuickMode();
        Assert.Equal(SearchQuickMode.None, vm.ActiveQuickMode);
        Assert.Equal("正文", vm.QueryText);
    }

    [Fact]
    public async Task FailedCalculatorCopyDoesNotAnnounceSuccess()
    {
        using var vm = CreateViewModel(copyText: _ => false);
        WidgetFeedbackRequest? feedback = null;
        vm.FeedbackRequested += (_, e) => feedback = e.Request;
        vm.QueryText = "128*3.5";
        await vm.SubmitAsync();
        Assert.NotNull(feedback);
        Assert.Equal(WidgetFeedbackSeverity.Error, feedback.Severity);
    }

    [Fact]
    public async Task SubmitAsync_RoutesQuickTodoQuickNoteCommandCalcAndRegularQuery()
    {
        string? openedPopupQuery = null;
        int emptyPopupCount = 0;
        var executedActions = new List<string>();
        string? copiedValue = null;
        WidgetFeedbackRequest? feedback = null;

        using var vm = CreateViewModel(
            openSearchPopup: () => emptyPopupCount++,
            openSearchPopupWithQuery: q => openedPopupQuery = q,
            executeSearchAction: actionId =>
            {
                executedActions.Add(actionId);
                return Task.CompletedTask;
            },
            copyText: val => { copiedValue = val; return true; },
            isTodoEnabled: () => true,
            isQuickCaptureEnabled: () => true);

        vm.FeedbackRequested += (_, e) => feedback = e.Request;

        // 1. Empty submit opens popup
        await vm.SubmitAsync();
        Assert.Equal(1, emptyPopupCount);

        // 2. Quick todo latched submit
        vm.ToggleQuickMode(SearchQuickMode.Todo);
        vm.QueryText = "提交搜索桌面入口原型";
        await vm.SubmitAsync();
        Assert.Equal(["quick-todo:提交搜索桌面入口原型"], executedActions);
        Assert.Equal(SearchQuickMode.None, vm.ActiveQuickMode);
        Assert.Equal(string.Empty, vm.QueryText);

        // 3. Quick note latched submit
        vm.ToggleQuickMode(SearchQuickMode.Note);
        vm.QueryText = "默认 Overlay 模式";
        await vm.SubmitAsync();
        Assert.Equal(2, executedActions.Count);
        Assert.Equal("quick-note:默认 Overlay 模式", executedActions[1]);

        // 4. Command latched submit hands off '> ...' to popup
        vm.ToggleQuickMode(SearchQuickMode.Command);
        vm.QueryText = "theme";
        await vm.SubmitAsync();
        Assert.Equal("> theme", openedPopupQuery);

        // 5. Calculator expression copies result and emits feedback
        vm.QueryText = "128*3.5";
        Assert.True(vm.HasCalcResult);
        Assert.Equal("= 448", vm.CalcResultText);
        await vm.SubmitAsync();
        Assert.Equal("448", copiedValue);
        Assert.NotNull(feedback);

        // 6. Regular query hands off directly
        vm.QueryText = "DeskBox";
        await vm.SubmitAsync();
        Assert.Equal("DeskBox", openedPopupQuery);
    }

    [Fact]
    public void UnpinQuery_RemovesPinnedItemEvenAfterRecentHistoryIsCleared()
    {
        var history = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        history.RecordQuery("DeskBox 发版检查");
        history.ToggleFavorite("DeskBox 发版检查");
        history.RecordQuery("临时记录");

        using var vm = CreateViewModel(historyService: history);

        Assert.Single(vm.PinnedQueryItems);
        Assert.Single(vm.RecentQueryItems);

        vm.ClearRecentQueries();
        Assert.Empty(vm.RecentQueryItems);
        Assert.Single(vm.PinnedQueryItems);

        vm.UnpinQuery("DeskBox 发版检查");
        Assert.Empty(vm.PinnedQueryItems);
        Assert.False(history.IsFavorite("DeskBox 发版检查"));
        var reloaded = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        Assert.Empty(reloaded.RecentQueries);
        Assert.Empty(reloaded.FavoriteQueries);
    }

    [Fact]
    public void PrivacyMask_RevealsOnHoverAndMasksCompactCapsule()
    {
        var settingsService = new SettingsService(_tempRoot);
        settingsService.Settings.Search.SearchDesktopPrivacyMask = true;

        var history = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        history.RecordQuery("机密合同草稿");
        history.ToggleFavorite("机密合同草稿");

        using var vm = CreateViewModel(settingsService: settingsService, historyService: history);

        Assert.True(vm.IsPrivacyMaskEnabled);
        Assert.True(vm.EffectivePrivacyMaskActive);
        Assert.All(vm.PinnedQueryItems[0].DisplayText, ch => Assert.Equal('•', ch));

        vm.SetPointerHovering(true);
        Assert.False(vm.EffectivePrivacyMaskActive);
        Assert.Equal("机密合同草稿", vm.PinnedQueryItems[0].DisplayText);

        vm.SetPointerHovering(false);
        Assert.True(vm.EffectivePrivacyMaskActive);

        (string primaryMasked, string fallbackMasked) = vm.BuildCapsuleSummary(hidesSensitiveContent: false);
        Assert.Equal(string.Empty, primaryMasked);
        Assert.False(fallbackMasked.Contains("机密", StringComparison.Ordinal));

        settingsService.Settings.Search.SearchDesktopPrivacyMask = false;
        vm.RefreshState();
        (string primaryVisible, _) = vm.BuildCapsuleSummary(hidesSensitiveContent: false);
        Assert.Contains("机密合同草稿", primaryVisible, StringComparison.Ordinal);

        (string forcedMaskPrimary, _) = vm.BuildCapsuleSummary(hidesSensitiveContent: true);
        Assert.Equal(string.Empty, forcedMaskPrimary);
    }

    [Fact]
    public void Win10CompatibilityAndAppGlyph_UseSafeGlyphs()
    {
        Assert.Equal("\uE890", SearchWidgetContent.ResolvePrivacyMaskGlyph(privacyOn: false, isWindows11OrLater: false));
        Assert.Equal("\uE890", SearchWidgetContent.ResolvePrivacyMaskGlyph(privacyOn: false, isWindows11OrLater: true));
        Assert.Equal("\uE72E", SearchWidgetContent.ResolvePrivacyMaskGlyph(privacyOn: true, isWindows11OrLater: false));
        Assert.Equal("\uED1A", SearchWidgetContent.ResolvePrivacyMaskGlyph(privacyOn: true, isWindows11OrLater: true));

        var appItem = new SearchRecommendationItem
        {
            Kind = SearchResultKind.File,
            Title = "Visual Studio Code",
            DetailPath = @"C:\Program Files\Microsoft VS Code\Code.exe"
        };
        Assert.Equal("\uE71D", SearchWidgetViewModel.ResolveItemGlyph(appItem));
    }

    [Fact]
    public void RecentOpenedFormatting_StripsShortcutExtensionsAndCompactsLocationPaths()
    {
        Assert.Equal("Microsoft Edge", SearchWidgetViewModel.FormatRecentOpenedTitle(new SearchRecommendationItem
        {
            Kind = SearchResultKind.File,
            Title = "Microsoft Edge.lnk",
            DetailPath = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk"
        }));
        Assert.Equal("Docs", SearchWidgetViewModel.FormatRecentOpenedTitle(new SearchRecommendationItem
        {
            Kind = SearchResultKind.File,
            Title = "Docs.URL",
            DetailPath = @"C:\Users\simon\Desktop\Docs.URL"
        }));
        Assert.Equal(".lnk", SearchWidgetViewModel.FormatRecentOpenedTitle(new SearchRecommendationItem
        {
            Kind = SearchResultKind.File,
            Title = ".lnk"
        }));
        Assert.Equal("app用户评价-1.5.3.4.rp", SearchWidgetViewModel.FormatRecentOpenedTitle(new SearchRecommendationItem
        {
            Kind = SearchResultKind.File,
            Title = "app用户评价-1.5.3.4.rp"
        }));

        Assert.Equal("桌面备份", SearchWidgetViewModel.FormatCompactLocation(@"E:\桌面备份", null));
        Assert.Equal("Desktop", SearchWidgetViewModel.FormatCompactLocation(@"C:\Users\simon\Desktop\", null));
        Assert.Equal(@"E:\", SearchWidgetViewModel.FormatCompactLocation(@"E:\", null));
        Assert.Equal("AI工具", SearchWidgetViewModel.FormatCompactLocation("AI工具", @"C:\Desktop\Devin.lnk"));
        Assert.Equal("Desktop", SearchWidgetViewModel.FormatCompactLocation(null, @"C:\Users\simon\Desktop\report.pdf"));

        Assert.Equal(("+", "待办"), SearchWidgetContent.SplitQuickPillText("+ 待办"));
        Assert.Equal((";", "随记"), SearchWidgetContent.SplitQuickPillText("; 随记"));
        Assert.Equal((">", "命令"), SearchWidgetContent.SplitQuickPillText("> 命令"));
        Assert.Equal((string.Empty, "Compact"), SearchWidgetContent.SplitQuickPillText("Compact"));

        var settingsService = new SettingsService(_tempRoot);
        var history = new SearchHistoryService(Path.Combine(_tempRoot, "search-history.json"));
        history.RecordResult(new SearchResultItem
        {
            Kind = SearchResultKind.Folder,
            Title = "给麦mv风格",
            Subtitle = @"E:\桌面备份",
            DetailPath = @"E:\桌面备份"
        });
        history.RecordResult(new SearchResultItem
        {
            Kind = SearchResultKind.File,
            Title = "Microsoft Edge.lnk",
            Subtitle = "常用",
            DetailPath = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk"
        });

        using var vm = CreateViewModel(settingsService: settingsService, historyService: history);
        Assert.Equal(2, vm.RecentOpenedItems.Count);
        Assert.Equal("Microsoft Edge", vm.RecentOpenedItems[0].DisplayTitle);
        Assert.Contains("常用", vm.RecentOpenedItems[0].DisplaySubtitle, StringComparison.Ordinal);
        Assert.Equal("给麦mv风格", vm.RecentOpenedItems[1].DisplayTitle);
        Assert.Contains("桌面备份", vm.RecentOpenedItems[1].DisplaySubtitle, StringComparison.Ordinal);
        Assert.DoesNotContain(@"E:\桌面备份", vm.RecentOpenedItems[1].DisplaySubtitle, StringComparison.Ordinal);

        settingsService.Settings.Search.SearchDesktopPrivacyMask = true;
        vm.RefreshState();
        Assert.All(vm.RecentOpenedItems[0].DisplayTitle, ch => Assert.Equal('•', ch));
        Assert.DoesNotContain("常用", vm.RecentOpenedItems[0].DisplaySubtitle, StringComparison.Ordinal);
        Assert.DoesNotContain("桌面备份", vm.RecentOpenedItems[1].DisplaySubtitle, StringComparison.Ordinal);

        var zhSettings = new SettingsService(_tempRoot);
        zhSettings.Settings.Core.Language = "zh-CN";
        var zhLocalization = new LocalizationService(zhSettings);
        Assert.Equal("全局搜索…", zhLocalization.T("Search.Widget.Placeholder"));
        Assert.Equal("搜索历史", zhLocalization.T("Search.Widget.PinnedAndRecent"));
        Assert.Equal("最近打开", zhLocalization.T("Search.Widget.RecentOpened"));
    }

    private static SearchResponse Results(string query, params SearchResultItem[] items) =>
        new() { Query = query, Groups = [], RankedItems = items, IsComplete = true };

    [Fact]
    public async Task InlineSearch_DefaultSupportsSavedQueriesKeyboardAndExplicitPopup()
    {
        var settings = new SettingsService(_tempRoot);
        Assert.Equal("inline", settings.Settings.Search.SearchDesktopHandoffMode);
        var opened = new List<string>();
        var popups = new List<string>();
        using var vm = CreateViewModel(settings, openSearchPopupWithQuery: popups.Add,
            searchInline: (query, ct) => Task.FromResult(Results(query,
                new() { Kind = SearchResultKind.File, Title = "one" },
                new() { Kind = SearchResultKind.File, Title = "two" })),
            openResult: item => { opened.Add(item.Title); return Task.FromResult(true); });
        vm.RunQuery("  desk  ");
        Assert.Equal("desk", vm.QueryText);
        Assert.False(vm.ShouldTriggerInstantHandoff());
        await vm.SubmitAsync();
        Assert.Equal(0, vm.InlineSelectedIndex);
        Assert.True(vm.MoveInlineSelection(1));
        await vm.SubmitAsync();
        Assert.Equal(new[] { "one", "two" }, opened);
        Assert.Empty(popups);
        vm.OpenFullPopup();
        Assert.Equal("desk", Assert.Single(popups));
        Assert.Empty(vm.InlineResults);
        Assert.False(vm.HasInlineQuery);
    }

    [Fact]
    public async Task InlineSearch_IgnoresLateProviderAndPendingEnterAfterQueryChange()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<SearchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new List<string>();
        using var vm = CreateViewModel(searchInline: (q, token) =>
        {
            if (q == "old") { started.SetResult(token); return late.Task; }
            return Task.FromResult(Results(q, new SearchResultItem { Kind = SearchResultKind.File, Title = q }));
        }, openResult: item => { opened.Add(item.Title); return Task.FromResult(true); });
        vm.QueryText = "old";
        var pending = vm.SubmitAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.QueryText = "new";
        Assert.True(token.IsCancellationRequested);
        await vm.SubmitAsync();
        late.SetResult(Results("old", new SearchResultItem { Kind = SearchResultKind.File, Title = "old" }));
        await pending;
        Assert.Equal("new", Assert.Single(vm.InlineResults).Title);
        Assert.Equal("new", Assert.Single(opened));
        vm.SetInlineSurfaceAvailable(false);
        Assert.False(vm.HasInlineQuery);
        vm.SetInlineSurfaceAvailable(true);
        Assert.True(vm.HasInlineQuery);
        vm.ClearQueryAndMode();
        Assert.Empty(vm.InlineResults);
    }

    [Theory]
    [InlineData("enter", false)]
    [InlineData("instant", true)]
    public async Task InlineSearch_ChangingToExistingHandoffStopsSearch(string mode, bool instant)
    {
        var settings = new SettingsService(_tempRoot);
        var popups = new List<string>();
        using var vm = CreateViewModel(settings, openSearchPopupWithQuery: popups.Add,
            searchInline: (q, _) => Task.FromResult(Results(q)));
        vm.QueryText = "hello";
        Assert.True(vm.HasInlineQuery);
        settings.Settings.Search.SearchDesktopHandoffMode = mode;
        vm.RefreshState();
        Assert.False(vm.HasInlineQuery);
        Assert.Equal(instant, vm.ShouldTriggerInstantHandoff());
        await vm.SubmitAsync();
        Assert.Equal("hello", Assert.Single(popups));
    }

    [Fact]
    public async Task InlineSearch_QuickDraftsAndMathStayLocalAndFallbackNeedsSelection()
    {
        var opened = new List<string>();
        using var vm = CreateViewModel(searchInline: (q, _) => Task.FromResult(Results(q,
            new SearchResultItem { Kind = SearchResultKind.File, Title = q, IsFallback = true })),
            openResult: item => { opened.Add(item.Title); return Task.FromResult(true); },
            isTodoEnabled: () => true, isQuickCaptureEnabled: () => true);
        foreach (string draft in new[] { "+ task", "; note", "2+3" })
        {
            vm.QueryText = draft;
            Assert.False(vm.HasInlineQuery);
            vm.ClearQueryAndMode();
        }
        vm.QueryText = "no local match";
        await vm.SubmitAsync();
        Assert.Empty(opened);
        await vm.SubmitAsync();
        Assert.Equal(vm.QueryText, Assert.Single(opened));
    }

    [Fact]
    public async Task InlineSearch_LimitsResultsAndHonorsPointerSelection()
    {
        var opened = new List<string>();
        var results = Enumerable.Range(1, 25)
            .Select(i => new SearchResultItem { Kind = SearchResultKind.File, Title = $"Doc{i}" })
            .ToArray();
        using var vm = CreateViewModel(searchInline: (q, _) => Task.FromResult(Results(q, results)),
            openResult: item => { opened.Add(item.Title); return Task.FromResult(true); });
        vm.QueryText = "Doc";
        await vm.SubmitAsync();
        Assert.Equal(SearchWidgetViewModel.MaxInlineResults, vm.InlineResults.Count);
        Assert.True(vm.HasMoreInlineResults);
        vm.SelectInlineResult(4);
        await vm.SubmitAsync();
        Assert.Equal("Doc5", opened.Last());
        vm.ClearQueryAndMode();
        await vm.ActivateInlineResultAsync(results[1]);
        Assert.Equal(2, opened.Count);
    }

    [Fact]
    public async Task InlineSearch_RetriesFailureAndDoesNotHandOffEmptyResults()
    {
        int calls = 0;
        var popups = new List<string>();
        using var vm = CreateViewModel(openSearchPopupWithQuery: popups.Add,
            searchInline: (q, _) => ++calls == 1
                ? Task.FromException<SearchResponse>(new InvalidOperationException())
                : Task.FromResult(Results(q)));
        vm.QueryText = "missing";
        await vm.SubmitAsync();
        Assert.Equal(WidgetQueryState.Error, vm.QueryState);
        await vm.SubmitAsync();
        await vm.SubmitAsync();
        Assert.Equal(WidgetQueryState.Ready, vm.QueryState);
        Assert.Empty(vm.InlineResults);
        Assert.Empty(popups);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InlineResultPinsApplyBeforeTheVisibleLimitAndDoNotRequireLearning()
    {
        var settings = new SettingsService(_tempRoot);
        settings.Settings.Search.SearchSaveHistory = false;
        var history = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        var files = Enumerable.Range(0, SearchWidgetViewModel.MaxInlineResults + 1)
            .Select(i => new SearchResultItem { Kind = SearchResultKind.File, Title = $"doc{i}.txt",
                DetailPath = $@"C:\docs\doc{i}.txt" }).ToArray();
        Assert.True(await history.ResultPins.SetAsync(files[^1], true));
        var opened = new List<SearchResultItem>();
        using var vm = CreateViewModel(settings, history,
            searchInline: (q, _) => Task.FromResult(Results(q, files)),
            openResult: item => { opened.Add(item); return Task.FromResult(true); });
        vm.RunQuery("doc");
        await vm.SubmitAsync();
        Assert.Same(files[^1], Assert.Single(opened));
        Assert.Equal(SearchWidgetViewModel.MaxInlineResults, vm.InlineResults.Count);
        Assert.True(vm.HasMoreInlineResults);
        Assert.False(history.HasApplicationChoices);
        Assert.Empty(history.RecentResults);
        Assert.Empty(history.RecentQueries);
    }

    [Fact]
    public async Task PinningAnInlineResultDoesNotRetargetEnter()
    {
        var history = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        var first = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "a.txt", DetailPath = @"C:\Work\a.txt" };
        var second = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "b.txt", DetailPath = @"C:\Work\b.txt" };
        var opened = new List<SearchResultItem>();
        using var vm = CreateViewModel(historyService: history,
            searchInline: (query, _) => Task.FromResult(Results(query, first, second)),
            openResult: item => { opened.Add(item); return Task.FromResult(true); });
        vm.RunQuery("txt");
        await vm.SubmitAsync();
        Assert.Same(first, Assert.Single(opened));
        await vm.SetInlinePinAsync(second, true);
        await vm.SubmitAsync();
        Assert.Same(second, vm.InlineResults[0]);
        Assert.Equal(2, opened.Count);
        Assert.Same(first, opened[1]);
    }

    [Theory]
    [InlineData("remove-other", true, true, true)]
    [InlineData("remove-same", false, true, false)]
    [InlineData("failed-same", true, true, true)]
    [InlineData("failed-clear", true, true, true)]
    [InlineData("remove-other-term", true, true, true)]
    [InlineData("remove-same-term", true, false, false)]
    [InlineData("failed-same-term", true, true, true)]
    [InlineData("failed-clear-terms", true, true, true)]
    [InlineData("stale-term", true, true, true)]
    [InlineData("clear-results", false, true, false)]
    [InlineData("clear-terms", true, false, false)]
    public async Task CleanupOnlyInvalidatesMatchingConfirmedOpens(
        string action, bool keepResult, bool keepQuery, bool keepChoice)
    {
        string path = Path.Combine(_tempRoot, "history.json");
        var history = new SearchHistoryService(path);
        var first = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "budget.txt", DetailPath = @"C:\a\budget.txt" };
        var opening = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "budget.txt", DetailPath = @"C:\b\budget.txt" };
        history.RecordQuery("older");
        history.RecordQuery("budget");
        history.RecordResult(action == "remove-same" || action == "failed-same" ? opening : first);
        var recent = Assert.Single(history.RecentResults);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(historyService: history,
            searchInline: (q, _) => Task.FromResult(Results(q, opening)),
            openResult: _ => { started.TrySetResult(); return finish.Task; });
        vm.RunQuery("budget");
        var pending = vm.SubmitAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool fail = action.StartsWith("failed-", StringComparison.Ordinal);
            using var held = fail ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            var result = action switch
            {
                "remove-other-term" => await history.RemoveRecentQueryAsync("older"),
                "remove-same-term" or "failed-same-term" => await history.RemoveRecentQueryAsync("BUDGET"),
                "stale-term" => await history.RemoveRecentQueryAsync("missing"),
                "clear-terms" or "failed-clear-terms" => await history.ClearRecentHistoryAsync(),
                "clear-results" or "failed-clear" => await history.ClearRecentResultsAsync(),
                _ => await history.RemoveRecentResultAsync(recent)
            };
            Assert.Equal(fail ? SearchHistoryService.RecentChange.WriteFailed :
                action == "stale-term" ? SearchHistoryService.RecentChange.Stale :
                SearchHistoryService.RecentChange.Saved, result);
            if (fail)
            {
                Assert.Same(recent, Assert.Single(history.RecentResults));
                Assert.Contains("budget", history.RecentQueries);
            }
        }
        finally { finish.TrySetResult(true); }
        await pending;

        var saved = new SearchHistoryService(path);
        Assert.Equal(keepResult, saved.RecentResults.Any(r => r.DetailPath == opening.DetailPath));
        Assert.Equal(keepQuery, saved.RecentQueries.Contains("budget"));
        Assert.Equal(keepChoice, saved.HasApplicationChoices);
        if (action == "remove-other") Assert.DoesNotContain(saved.RecentResults, r => r.DetailPath == first.DetailPath);
        if (action == "remove-other-term") Assert.DoesNotContain("older", saved.RecentQueries);
    }

    [Fact]
    public async Task InlineOnlyLearnsConfirmedOpensAndClearDuringShellLaunchWins()
    {
        var history = new SearchHistoryService(Path.Combine(_tempRoot, "history.json"));
        var file = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "report.docx", DetailPath = @"C:\docs\report.docx" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var vm = CreateViewModel(historyService: history,
            searchInline: (q, _) => Task.FromResult(Results(q, file)),
            openResult: item =>
            {
                if (++calls == 1) return Task.FromResult(false);
                if (calls == 2) { started.SetResult(); return finish.Task; }
                return Task.FromResult(true);
            });
        vm.RunQuery("report");
        await vm.SubmitAsync();
        Assert.False(history.HasApplicationChoices);
        Assert.Empty(history.RecentResults);
        var opening = vm.SubmitAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await history.ClearRecentResultsAsync();
        finish.SetResult(true);
        await opening;
        Assert.False(history.HasApplicationChoices);
        Assert.Empty(history.RecentResults);
        Assert.Equal("report", Assert.Single(history.RecentQueries));
        await vm.SubmitAsync();
        Assert.True(history.HasApplicationChoices);
        Assert.Equal(file.DetailPath, Assert.Single(history.RecentResults).DetailPath);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("queries")]
    [InlineData("all")]
    public async Task ClearingQueriesWhileAnInlineOpenIsPendingDoesNotRestoreTheClearedText(string action)
    {
        string path = Path.Combine(_tempRoot, "history.json");
        var history = new SearchHistoryService(path);
        history.RecordQuery("report");
        history.RecordQuery("other");
        var file = new SearchResultItem { Kind = SearchResultKind.File,
            Title = "report.docx", DetailPath = @"C:\docs\report.docx" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(historyService: history,
            searchInline: (q, _) => Task.FromResult(Results(q, file)),
            openResult: _ => { started.TrySetResult(); return finish.Task; });
        vm.RunQuery("report");
        var opening = vm.SubmitAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (action == "remove") Assert.True(history.RemoveRecentQuery("report"));
        else if (action == "queries") history.ClearRecentHistory();
        else history.ClearAllHistory();
        finish.SetResult(true);
        await opening;

        var saved = new SearchHistoryService(path);
        Assert.False(saved.HasApplicationChoices);
        Assert.DoesNotContain("report", saved.RecentQueries);
        if (action == "remove") Assert.Equal("other", Assert.Single(saved.RecentQueries));
        else Assert.Empty(saved.RecentQueries);
        if (action == "all") Assert.Empty(saved.RecentResults);
        else Assert.Equal(file.DetailPath, Assert.Single(saved.RecentResults).DetailPath);

        // An explicit new open after the clear is not stale.
        await vm.SubmitAsync();
        Assert.Contains("report", history.RecentQueries);
    }

    private SearchWidgetViewModel CreateViewModel(
        SettingsService? settingsService = null,
        SearchHistoryService? historyService = null,
        Action? openSearchPopup = null,
        Action<string>? openSearchPopupWithQuery = null,
        Func<string, Task>? executeSearchAction = null,
        Func<string, bool>? copyText = null,
        Func<bool>? isTodoEnabled = null,
        Func<bool>? isQuickCaptureEnabled = null,
        Func<string, CancellationToken, Task<SearchResponse>>? searchInline = null,
        Func<SearchResultItem, Task<bool>>? openResult = null)
    {
        var settings = settingsService ?? new SettingsService(_tempRoot);
        var localization = new LocalizationService(settings);
        var config = new WidgetConfig
        {
            Id = "search-test",
            Name = "Search",
            WidgetKind = WidgetKind.Search
        };

        return new SearchWidgetViewModel(
            config,
            localization,
            settings,
            historyService,
            isEverythingConnected: () => true,
            openSearchPopup: openSearchPopup,
            openSearchPopupWithQuery: openSearchPopupWithQuery,
            executeSearchAction: executeSearchAction,
            copyText: copyText,
            isTodoEnabled: isTodoEnabled,
            isQuickCaptureEnabled: isQuickCaptureEnabled,
            searchInline: searchInline,
            openResult: openResult);
    }
}
