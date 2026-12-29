using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Windows.System;

namespace DeskBox.Tests;

public sealed class SearchPopupQuickCreateTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-QuickEntry-");

    [Theory]
    [InlineData("+", WidgetKind.Todo, "")]
    [InlineData("＋", WidgetKind.Todo, "")]
    [InlineData("+打电话", WidgetKind.Todo, "打电话")]
    [InlineData("＋明天开会  ", WidgetKind.Todo, "明天开会  ")]
    [InlineData(";", WidgetKind.QuickCapture, "")]
    [InlineData("；", WidgetKind.QuickCapture, "")]
    [InlineData(";明天提醒我开会", WidgetKind.QuickCapture, "明天提醒我开会")]
    [InlineData("；随记 两行  ", WidgetKind.QuickCapture, "随记 两行  ")]
    [InlineData("待办 ", WidgetKind.Todo, "")]
    [InlineData("待办　你好", WidgetKind.Todo, "你好")]
    [InlineData("  待办  明天 上午开会  ", WidgetKind.Todo, "明天 上午开会  ")]
    [InlineData("TODO call back", WidgetKind.Todo, "call back")]
    [InlineData("td ", WidgetKind.Todo, "")]
    [InlineData("+ ", WidgetKind.Todo, "")]
    [InlineData("随记 ", WidgetKind.QuickCapture, "")]
    [InlineData("随记　随记 你好", WidgetKind.QuickCapture, "随记 你好")]
    [InlineData("速记 灵感", WidgetKind.QuickCapture, "灵感")]
    [InlineData("note Hello", WidgetKind.QuickCapture, "Hello")]
    [InlineData("; ", WidgetKind.QuickCapture, "")]
    public void OnlyConsumeTheLeadingCommand(string raw, WidgetKind kind, string expected)
    {
        Assert.Equal(kind, SearchQuerySyntaxParser.SplitQuickCreateInput(raw, out var body));
        Assert.Equal(expected, body);
        using var popup = CreatePopup(out var settings);
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings);
        Assert.True(popup.TryBeginQuickCreate(raw, out var popupBody));
        widget.QueryText = raw;
        Assert.Equal(kind, popup.QuickCreateKind);
        Assert.Equal(kind == WidgetKind.Todo ? SearchQuickMode.Todo : SearchQuickMode.Note, widget.ActiveQuickMode);
        Assert.Equal(expected, popupBody);
        Assert.Equal(popupBody, widget.QueryText);
        Assert.False(widget.ShouldTriggerInstantHandoff());
        Assert.False(widget.HasInlineQuery);
        Assert.Equal(popup.CanSubmitQuickCreate(popupBody), widget.CanSaveDraft);
        Assert.Equal(popup.ScheduleDraft.Current.Title, widget.ScheduleDraft.Current.Title);
    }

    [Theory]
    [InlineData(";edge", "edge beta", ";edge beta")]
    [InlineData("；工作", "工作", "；工作")]
    [InlineData("＋  任务", "任务", "＋  任务")]
    [InlineData("+", "1+2", "+1+2")]
    [InlineData("NOTE hello", "Hi", "NOTE Hi")]
    [InlineData("待办　明天", "周报", "待办　周报")]
    public async Task ExplicitLiteralSearchRetainsPrefixThroughResumeAndPopupHandoff(
        string input, string edited, string expected)
    {
        using var popup = CreatePopup(out var settings);
        Assert.True(popup.TryBeginQuickCreate(input, out _));
        popup.RememberDraft(edited, edited.Length);
        popup.EndQuickCreate();
        Assert.Null(popup.QuickCreatePrefix);
        Assert.True(popup.ResumeDraft(popup.Session.Draft!));
        string encoded = Assert.IsType<string>(SearchQuickCreate.LiteralQuery(popup.QuickCreatePrefix, edited));
        popup.EndQuickCreate();
        Assert.False(popup.TryBeginQuickCreate(encoded, out _));
        Assert.False(popup.TrySubmitQuickCreate(edited, false));
        var parsed = SearchQuerySyntaxParser.Parse(encoded);
        Assert.Equal(expected, parsed.EffectiveQuery);
        Assert.True(parsed.IsLiteral);
        Assert.False(parsed.IsQuickNoteIntent || parsed.IsQuickTodoIntent);

        var providers = new List<string>();
        var handedOff = new List<string>();
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings, openSearchPopupWithQuery: handedOff.Add,
            searchInline: (query, _) =>
            {
                providers.Add(query);
                return Task.FromResult(new SearchResponse { Query = query, Groups = [], RankedItems = [], IsComplete = true });
            });
        widget.QueryText = input;
        widget.QueryText = edited;
        Assert.True(widget.IsQuickCreating);
        Assert.False(widget.HasInlineQuery || widget.HasCalcResult);
        Assert.Empty(providers);
        Assert.True(widget.SearchLiteral());
        Assert.False(widget.CanSearchLiteral || widget.IsQuickCreating || widget.HasCalcResult);
        Assert.Equal(encoded, widget.QueryText);
        await widget.SubmitAsync();
        Assert.Equal(encoded, Assert.Single(providers));
        widget.OpenFullPopup();
        Assert.Equal(encoded, Assert.Single(handedOff));
        widget.RunQuery(encoded);
        Assert.False(widget.IsQuickCreating);
        widget.ClearQueryAndMode();
        widget.QueryText = ";";
        Assert.True(widget.IsQuickCreating);
    }

    [Fact]
    public void LiteralSearchInCompactWidgetHandsOffOnlyOnRequest()
    {
        using var popup = CreatePopup(out var settings);
        var handedOff = new List<string>();
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings, openSearchPopupWithQuery: handedOff.Add);
        widget.QueryText = ";edge";
        Assert.Empty(handedOff);
        widget.SearchLiteral();
        Assert.Equal("\";edge\"", Assert.Single(handedOff));
        Assert.False(widget.HasQueryText || widget.HasActiveQuickMode);
        Assert.False(widget.SearchLiteral());
        Assert.False(SearchQuerySyntaxParser.Parse("\"two words\"").IsLiteral);
        Assert.False(SearchQuerySyntaxParser.Parse("\"C:\\Program Files\"").IsLiteral);
    }

    [Theory]
    [InlineData("待办")]
    [InlineData("待办事项 ")]
    [InlineData("我的待办 明天")]
    [InlineData("随记")]
    [InlineData("待办:开会")]
    [InlineData("note：Meeting")]
    [InlineData("app: todo example")]
    [InlineData(@"/todo abc")]
    [InlineData(@"T:\work files")]
    [InlineData("~/Documents")]
    [InlineData("+1+2")]
    [InlineData("+ 1+2")]
    [InlineData("   ")]
    public void LiteralSearchScopesPathsAndCalculatorStayInSearch(string text)
    {
        Assert.Null(SearchQuerySyntaxParser.SplitQuickCreateInput(text, out var body));
        Assert.Equal(text, body);
    }

    [Theory]
    [InlineData("+", false, "quick-todo:随记 正文")]
    [InlineData("＋", true, "quick-todo-open:随记 正文")]
    [InlineData("待办 ", true, "quick-todo-open:随记 正文")]
    [InlineData(";", true, "quick-note-open:随记 正文")]
    [InlineData("；", false, "quick-note:随记 正文")]
    [InlineData("随记 ", true, "quick-note-open:随记 正文")]
    public async Task PopupAndWidget_SaveTheSameLiteralDraft(string trigger, bool open, string command)
    {
        using var popup = CreatePopup(out var settings);
        var actions = new List<string>();
        popup.ActionRequested += (_, id) => actions.Add(id);
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings,
            openSearchPopupWithQuery: _ => throw new InvalidOperationException("Unexpected handoff"),
            executeSearchAction: id => { actions.Add(id); return Task.CompletedTask; });
        Assert.True(popup.TryBeginQuickCreate(trigger, out var body));
        widget.QueryText = trigger;
        Assert.Empty(body);
        Assert.False(widget.CanSaveDraft);
        await widget.SubmitAsync(open);
        Assert.True(widget.IsQuickCreating);
        Assert.Empty(actions);
        widget.QueryText = "随记 正文";
        Assert.True(popup.TrySubmitQuickCreate(widget.QueryText, open));
        await widget.SubmitAsync(open);
        Assert.Equal([command, command], actions);
        Assert.False(widget.IsQuickCreating);
        Assert.Empty(widget.QueryText);
    }

    [Theory]
    [InlineData("；记录", WidgetKind.QuickCapture)]
    [InlineData("随记 记录", WidgetKind.QuickCapture)]
    [InlineData("+任务", WidgetKind.Todo)]
    [InlineData("待办 任务", WidgetKind.Todo)]
    public void DisabledFeatureOrPreferenceKeepsInputLiteralOnBothSurfaces(string input, WidgetKind kind)
    {
        using var popup = CreatePopup(out var settings);
        using var widget = new SearchWidgetViewModel(new WidgetConfig { WidgetKind = WidgetKind.Search },
            new LocalizationService(settings), settings);
        for (int i = 0; i < 2; i++)
        {
            settings.Settings.Search.SearchQuickCreateTodoEnabled = i == 1 || kind != WidgetKind.Todo;
            settings.Settings.Search.SearchQuickCreateNoteEnabled = i == 1 || kind != WidgetKind.QuickCapture;
            if (i == 1) FeatureWidgetSettings.SetEnabled(settings.Settings, kind, false);
            widget.QueryText = input;
            Assert.False(widget.IsQuickCreating);
            Assert.Equal(input, widget.QueryText);
            Assert.False(popup.TryBeginQuickCreate(input, out var literal));
            Assert.Equal(input, literal);
            widget.ClearQueryAndMode();
        }
    }

    [Theory]
    [InlineData(VirtualKey.Back)]
    [InlineData(VirtualKey.Delete)]
    public void HoldingDeleteConsumesTheTextThenTheMode(VirtualKey key)
    {
        using var popup = CreatePopup(out _);
        Assert.True(popup.TryBeginQuickCreate("待办 你好", out string body));
        foreach (string beforeKey in new[] { body, "你", "" })
        {
            if (SearchPopupSurfacePolicy.ShouldExitQuickCreate(key, beforeKey))
            {
                Assert.Empty(beforeKey);
                popup.EndQuickCreate();
            }
            else
            {
                Assert.NotEmpty(beforeKey);
                Assert.Equal(WidgetKind.Todo, popup.QuickCreateKind);
            }
        }
        Assert.Null(popup.QuickCreateKind);
        Assert.False(popup.TrySubmitQuickCreate("你好", false));
    }

    [Theory]
    [InlineData("待办 ", false, "quick-todo:随记 你好")]
    [InlineData("待办 ", true, "quick-todo-open:随记 你好")]
    [InlineData("随记 ", false, "quick-note:随记 你好")]
    [InlineData("随记 ", true, "quick-note-open:随记 你好")]
    public void SaveUsesLiteralBodyAndNeverExecutesStaleResults(string trigger, bool open, string action)
    {
        using var popup = CreatePopup(out _);
        var requests = new List<string>();
        popup.ActionRequested += (_, id) => requests.Add(id);
        popup.Query = "earlier";
        Assert.True(popup.TryBeginQuickCreate(trigger, out string body));
        Assert.Empty(body);
        Assert.Empty(popup.Query);
        Assert.False(popup.IsSearching);
        Assert.False(popup.IsQueryActive);
        Assert.False(popup.TryBeginQuickCreate("随记 你好", out _));
        Assert.False(popup.TrySubmitQuickCreate("", open));
        Assert.False(popup.TrySubmitQuickCreate("　 ", open));
        Assert.True(popup.TrySubmitQuickCreate(" 随记 你好  ", open));
        Assert.Equal(action, Assert.Single(requests));
        popup.OnPopupHidden();
        Assert.Null(popup.QuickCreateKind);
    }

    [Fact]
    public void EscapeKeepsBodyAndDisabledFeaturesDoNotCaptureInputOrSave()
    {
        using var popup = CreatePopup(out var settings);
        Assert.True(popup.TryBeginQuickCreate("随记 项目进度", out string body));
        Assert.True(SearchPopupSurfacePolicy.ShouldExitQuickCreate(VirtualKey.Escape, body));
        popup.EndQuickCreate();
        popup.Query = body;
        Assert.Equal("项目进度", popup.Query);
        settings.Settings.Search.SearchQuickCreateNoteEnabled = false;
        Assert.False(popup.TryBeginQuickCreate("随记 你好", out string literal));
        Assert.Equal("随记 你好", literal);
        Assert.True(popup.TryBeginQuickCreate("待办 ", out _));
        FeatureWidgetSettings.SetEnabled(settings.Settings, WidgetKind.Todo, false);
        Assert.False(popup.TrySubmitQuickCreate("明天", false));
        popup.EndQuickCreate();
        Assert.False(popup.TryBeginQuickCreate("待办 ", out _));
    }

    [Fact]
    public void FooterFitsBelowInputWithoutResults()
    {
        var layout = new SearchPopupLayoutState(HasQuery: true, IsSearching: false, ResultCount: 0,
            ShowFilterBar: false, ShowSortHeader: false, ShowEverythingBanner: false,
            ShowRecommendations: false, RecommendationEntryCount: 0, ShowAllHiddenRecommendationsHint: false,
            ShowNoResults: false, ShowFooter: true);
        Assert.Equal(SearchPopupSurfacePolicy.CapsuleOnlyHeightLogical + SearchPopupSurfacePolicy.FooterHeightLogical,
            SearchPopupSurfacePolicy.ComputeDesiredLogicalHeight(layout, 1080));
    }

    [Fact]
    public void ClearRequestEntersTodoButSearchAndNoteKeepTheirIntent()
    {
        using var popup = CreatePopup(out var settings);
        const string input = "明天下午3点提醒我开会，sallo周会";
        Assert.False(popup.TryBeginQuickCreate("明天下午3点会议纪要", out _));
        Assert.False(popup.TryBeginQuickCreate("今天的提醒", out _));
        Assert.False(popup.TryBeginQuickCreate("今天提醒设置", out _));
        Assert.False(popup.TryBeginQuickCreate("明天开会不用提醒", out _));
        Assert.False(popup.TryBeginQuickCreate("明天3点提醒我开会.docx", out _));
        Assert.True(popup.TryBeginQuickCreate("随记 " + input, out _));
        Assert.Equal(WidgetKind.QuickCapture, popup.QuickCreateKind);
        popup.EndQuickCreate();
        Assert.True(popup.TryBeginQuickCreate(input, out string body));
        Assert.Equal(input, body);
        Assert.Equal(WidgetKind.Todo, popup.QuickCreateKind);
        Assert.Equal("sallo 周会", popup.ScheduleDraft.Current.Title);
        Assert.True(popup.CanSubmitQuickCreate(body));
        popup.EndQuickCreate();
        settings.Settings.Todo.TodoRecognizeTime = false;
        Assert.False(popup.TryBeginQuickCreate(input, out _));
        Assert.True(popup.TryBeginQuickCreate("+ " + input, out _));
        Assert.False(popup.ScheduleDraft.Current.Visible);
    }

    [Fact]
    public void DraftResumeRetainsChoicesAndDoesNotSilentlySubmitAnAmbiguousTime()
    {
        using var popup = CreatePopup(out _);
        Assert.True(popup.TryBeginQuickCreate("明天3点提醒我开会", out var body));
        Assert.False(popup.TrySubmitQuickCreate(body, false));
        var later = popup.ScheduleDraft.Current.Alternative;
        Assert.Equal(15, later!.Value.Hour);
        popup.ScheduleDraft.SetDue(later, true);
        popup.ScheduleDraft.SetReminder(45);
        popup.RememberDraft(body, 5);
        popup.EndQuickCreate();
        Assert.True(popup.ResumeDraft(popup.Session.Draft!));
        Assert.True(popup.CanSubmitQuickCreate(body + "！"));
        Assert.Equal(later, popup.ScheduleDraft.Current.Due);
        Assert.Equal(45, popup.ScheduleDraft.Current.Offset);
        Assert.True(popup.TrySubmitQuickCreate(body, true));
        Assert.Null(popup.Session.Draft);
    }

    private SearchEngineService? _engine;
    private readonly FileMetaService _meta = new();

    private SearchPopupViewModel CreatePopup(out SettingsService settings)
    {
        settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var locale = new LocalizationService(settings);
        _engine = new SearchEngineService(settings, locale, new EverythingSearchService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "notes"))))
        {
            ApplicationCatalog = new SearchApplicationCatalog([], [], () => [])
        };
        return new SearchPopupViewModel(_engine, settings, locale,
            new SearchHistoryService(Path.Combine(_root.FullName, "history.json")), _meta,
            new SearchRecommendationLayoutService(Path.Combine(_root.FullName, "layout.json")));
    }

    public void Dispose()
    {
        _engine?.Dispose();
        _meta.Dispose();
        _root.Delete(recursive: true);
    }
}
