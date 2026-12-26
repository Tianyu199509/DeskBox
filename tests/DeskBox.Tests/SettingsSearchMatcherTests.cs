using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SettingsSearchMatcherTests
{
    [Theory]
    [InlineData("格子层级", "Settings.WidgetLayerMode.Title")]
    [InlineData("前后顺序", "Settings.WidgetLayerMode.Title")]
    [InlineData("收成小条", "Settings.Section.CapsuleMode")]
    [InlineData("文件去哪了？", "Settings.ManagedPath.Title")]
    [InlineData("收纳路径", "Settings.ManagedPath.Title")]
    [InlineData("原文件别动", "Settings.DragBehavior.Group.Title")]
    [InlineData("拖放行为", "Settings.DragBehavior.Group.Title")]
    [InlineData("背景透明", "Settings.Opacity.Title")]
    [InlineData("全透明", "Settings.Opacity.Title")]
    [InlineData("显示密度", "Settings.Density.Title")]
    [InlineData("颜色模式", "Settings.Theme.Title")]
    [InlineData("文件右键菜单", "Settings.FileMenu.Title")]
    [InlineData("拖动按键提示", "Settings.DragOutTips.Group.Title")]
    [InlineData("默认排序方式", "Settings.Search.ResultsView.Title")]
    [InlineData("空闲缓存回收", "Settings.Performance.Mode.Title")]
    [InlineData("开机启动", "Settings.AutoStart.Title")]
    public void AliasesMatchOnlyTheirSettingAheadOfPartialText(string query, string key)
    {
        int alias = SettingsSearchMatcher.GetSettingScore(query, key, "其他标题", "", "");
        int exact = SettingsSearchMatcher.GetSettingScore(query, null, query, "", "");
        int partial = SettingsSearchMatcher.GetSettingScore(query, null, query + "说明", "", "");
        Assert.InRange(alias, exact + 1, partial - 1);
        Assert.Equal(SettingsSearchMatcher.NoMatch, SettingsSearchMatcher.GetScore(query, "其他标题", "", ""));
    }

    [Fact]
    public void LocateWidgetSearchOpensTheDisplayPageDirectly()
    {
        var target = Assert.Single(SettingsSearchCatalog.Entries, e => e.HeaderKey == "DisplayScope.Locate");
        Assert.Equal("Displays", target.SectionTag);
        Assert.True(SettingsSearchMatcher.GetSettingScore("定位格子", target.HeaderKey, "定位格子", "", "")
            < SettingsSearchMatcher.NoMatch);
    }

    [Fact]
    public void MissingWidgetSearchOffersSeparateRecoveryTargets()
    {
        var results = SettingsSearchCatalog.Entries
            .Select(e => (e.HeaderKey, Score: SettingsSearchMatcher.GetSettingScore("格子不见了", e.HeaderKey, "", "", "")))
            .Where(e => e.Score != SettingsSearchMatcher.NoMatch)
            .OrderBy(e => e.Score)
            .Select(e => e.HeaderKey).ToArray();
        Assert.Equal(new[] { "Settings.GlobalHotkey.Title", "Settings.ManagedStorage.OrphanRow.Title", "Settings.Displays.Title" }, results);
    }

    [Fact]
    public void ExactTitleRanksAheadOfOtherMatches()
    {
        int exact = SettingsSearchMatcher.GetScore("透明度", "透明度", "外观 / 窗口材质", "调整背景透明程度");
        int prefix = SettingsSearchMatcher.GetScore("透明", "透明度", "外观 / 窗口材质", "调整背景透明程度");
        int breadcrumb = SettingsSearchMatcher.GetScore("外观", "透明度", "外观 / 窗口材质", "调整背景透明程度");

        Assert.True(exact < prefix);
        Assert.True(prefix < breadcrumb);
    }

    [Fact]
    public void MultipleTermsCanMatchAcrossTitleAndBreadcrumb()
    {
        int score = SettingsSearchMatcher.GetScore(
            "待办 行数",
            "内容展示行数",
            "功能格子 / 待办",
            "控制每条待办内容显示的行数");

        Assert.NotEqual(SettingsSearchMatcher.NoMatch, score);
    }

    [Fact]
    public void DescriptionProvidesFallbackSearchText()
    {
        int score = SettingsSearchMatcher.GetScore(
            "Ctrl+Enter",
            "回车键行为",
            "功能格子 / 随记",
            "使用 Ctrl+Enter 保存当前内容");

        Assert.NotEqual(SettingsSearchMatcher.NoMatch, score);
    }

    [Fact]
    public void MissingTermDoesNotMatch()
    {
        int score = SettingsSearchMatcher.GetScore(
            "天气 透明度",
            "刷新间隔",
            "功能格子 / 天气",
            "控制天气数据的刷新频率");

        Assert.Equal(SettingsSearchMatcher.NoMatch, score);
    }
}
