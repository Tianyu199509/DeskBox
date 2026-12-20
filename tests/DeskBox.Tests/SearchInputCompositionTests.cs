using DeskBox.Features.Search;

namespace DeskBox.Tests;

public sealed class SearchInputCompositionTests
{
    [Theory]
    [InlineData("", "你好", false, true)]
    [InlineData("", "todo: 正式提交", false, true)]
    [InlineData("", "粘贴文字", false, true)]
    [InlineData("上次", "", false, true)]
    [InlineData("上次", "上次", false, false)]
    [InlineData("上次", "上次", true, true)]
    public void OnlyTheCommittedInputCanResumeSearch(
        string initial, string committed, bool debounce, bool expected)
    {
        var input = new SearchInputComposition();
        Assert.False(input.Holding);
        input.Begin(initial, debounce);
        int generation = input.Generation;
        Assert.True(input.Holding);
        Assert.True(input.TryFinish(generation, committed, out bool apply));
        Assert.Equal(expected, apply);
        Assert.False(input.Holding);
        Assert.False(input.TryFinish(generation, committed, out _));
    }

    [Fact]
    public void SuccessivePreeditsAndPopupReuseCannotReplayStaleInput()
    {
        var input = new SearchInputComposition();
        input.Begin("ab", true);
        int first = input.Generation;
        input.Begin("ab新", false);
        Assert.False(input.TryFinish(first, "ab新", out _));
        Assert.True(input.TryFinish(input.Generation, "ab", out bool apply));
        Assert.True(apply);

        input.Begin("ab", false);
        int hidden = input.Generation;
        input.Reset();
        input.Begin("", false);
        Assert.False(input.TryFinish(hidden, "ab旧窗口", out _));
        Assert.True(input.TryFinish(input.Generation, "新窗口", out apply));
        Assert.True(apply);
    }
}
