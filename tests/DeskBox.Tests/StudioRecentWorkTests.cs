using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioRecentWorkTests
{
    private static ExistingWidgetCardItem Saved(string id, long time, string note = "改成绿色") =>
        new(id, $"格子 {id}", "📖", "读书进度", "{}", true, 2, time, HistoryUtcTicks: time, HistorySummary: note);

    private static StudioPersistedRevision Version(string name) => new()
    {
        RevisionId = name,
        ManifestSha256 = "test",
        ManifestJson = """
            {"schemaVersion":1,"id":"custom.recent","name":"NAME","root":"label","elements":{"label":{"type":"Text","text":"Hello"}}}
            """.Replace("NAME", name, StringComparison.Ordinal),
        ChangeSummary = "继续编辑"
    };

    private static IReadOnlyList<StudioRecentWork> Select(IReadOnlyList<ExistingWidgetCardItem> items,
        StudioDraftSnapshot? draft = null, string query = "") =>
        StudioRecentWork.Select(items, draft, query, "zh-CN", "未完成的草稿", "继续编辑");

    [Fact]
    public void DraftUsesSelectedVersionAndSavedCardsKeepHistoryOrder()
    {
        var first = Version("阅读计数");
        var draft = new StudioDraftSnapshot
        {
            Revisions = [first, Version("新版计数")], SelectedRevisionIndex = 0,
            StartDraftIdea = "帮我记录页数", RefineDraftIdea = "字号加大", UpdatedAtUtcTicks = 2
        };
        var earlier = Saved("a", 10);
        var later = Saved("b", 20);
        var cards = Select([earlier, Saved("notEdited", 0), later], draft);
        Assert.Equal(3, cards.Count);
        Assert.Same(draft, cards[0].Draft);
        Assert.Same(first, cards[0].Revision);
        Assert.Equal("阅读计数", cards[0].Title);
        Assert.Equal("字号加大", cards[0].Summary);
        Assert.Same(later, cards[1].Widget);
        Assert.Same(earlier, cards[2].Widget);
        Assert.Equal(20, cards[1].UpdatedAtUtcTicks);
        Assert.Same(draft, Assert.Single(Select([later], draft, " 记录页数 ")).Draft);
        Assert.Same(draft, Assert.Single(Select([], draft, "阅读计数")).Draft);
    }

    [Fact]
    public void TextOnlyDraftCanBeRestoredAndRepairInstructionsAreNotCardDescriptions()
    {
        var draft = new StudioDraftSnapshot { StartDraftIdea = "做一个便签" };
        var cards = Select([Saved("a", 10, "一键修复体验诊断问题：内容高度超出窗口")], draft);
        Assert.Equal("未完成的草稿", cards[0].Title);
        Assert.Same(draft, cards[0].Draft);
        Assert.Null(cards[0].Revision);
        Assert.Equal("做一个便签", cards[0].Summary);
        Assert.Equal("读书进度", cards[1].Summary);
        Assert.Empty(Select([], draft, "未命中"));
    }

    [Fact]
    public void DraftPreviewUsesTheSameRevisionBoundsAsRestore()
    {
        var first = Version("开头");
        var last = Version("结尾");
        var draft = new StudioDraftSnapshot { Revisions = [first, last], SelectedRevisionIndex = -1 };
        Assert.Same(first, Assert.Single(Select([], draft)).Revision);
        Assert.Same(last, Assert.Single(Select([], draft with { SelectedRevisionIndex = 50 })).Revision);
    }

    [Fact]
    public void SearchIsAppliedBeforeLimitingHistoryToTwentyCards()
    {
        var items = Enumerable.Range(1, 28).Select(i => Saved(i.ToString(), i, i == 1 ? "Only match" : "test")).ToList();
        var cards = Select(items);
        Assert.Equal(20, cards.Count);
        Assert.Equal("28", cards[0].Widget!.Id);
        Assert.Equal("9", cards[^1].Widget!.Id);
        Assert.Equal("1", Assert.Single(Select(items, query: "only MATCH")).Widget!.Id);
        Assert.Equal(3, CustomWidgetWorkshopFlow.ResolveGalleryColumnCount(1280));
        Assert.Equal(2, CustomWidgetWorkshopFlow.ResolveGalleryColumnCount(680));
        Assert.Empty(Select([]));
    }
}
