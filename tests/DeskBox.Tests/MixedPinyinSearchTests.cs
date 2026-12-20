using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class MixedPinyinSearchTests
{
    [Theory]
    [InlineData("WPS文字", "wpswz")]
    [InlineData("WPS 文字", "WPSWZ")]
    [InlineData("WPS表格", "wpsbg")]
    [InlineData("应用 WPS 文字", "wpswz")]
    [InlineData("应用 WPS 文字", "yywpswz")]
    [InlineData("WPS文字", "wpswenzi")]
    [InlineData("WPS文字", "wpsw")]
    [InlineData("WPS文字", "wz")]
    public void MixedShortcutMatches(string title, string term)
    {
        Assert.NotEqual(SettingsSearchMatcher.NoMatch, SettingsSearchMatcher.GetScore(
            new[] { term }, title, "", "", includeSynonyms: false));
    }

    [Theory]
    [InlineData("WPS表格", "wpswz")]
    [InlineData("WPS文字", "wpswzx")]
    [InlineData("WPS文字", "wpszw")]
    public void UnrelatedInitialsDoNotMatch(string title, string term)
    {
        Assert.Equal(SettingsSearchMatcher.NoMatch, SettingsSearchMatcher.GetScore(
            new[] { term }, title, "", "", includeSynonyms: false));
    }
}
