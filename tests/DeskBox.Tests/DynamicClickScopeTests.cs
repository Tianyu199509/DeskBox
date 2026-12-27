using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class DynamicClickScopeTests
{
    private static readonly nint[] Windows = [11, 12, 11, 21, 22, 0];

    private static IReadOnlyList<IntPtr> Click(nint hwnd, string? scope) =>
        DynamicClickScope.Select(Windows, hwnd, scope, h => h,
            h => h is 11 or 12 ? 1 : h is 21 or 22 ? 2 : 0);

    [Theory]
    [InlineData("Single", "12", "21")]
    [InlineData("CurrentDisplay", "12,11", "21,22")]
    [InlineData("AllDisplays", "12,11,21,22", "21,11,12,22")]
    [InlineData("Group", "12,11,21,22", "21,11,12,22")]
    [InlineData("unknown", "12,11", "21,22")]
    [InlineData(null, "12,11", "21,22")]
    public void ClickGrantChangesWithTheNewActiveWindowAndDeduplicatesSharedHosts(
        string? scope, string firstExpected, string secondExpected)
    {
        var first = WidgetTemporaryRaiseLeasePolicy.Acquire(default, Click(12, scope));
        var second = WidgetTemporaryRaiseLeasePolicy.Acquire(first, Click(21, scope));
        Assert.Equal(firstExpected, string.Join(",", first.ActiveWindowHandles));
        Assert.Equal(secondExpected, string.Join(",", second.ActiveWindowHandles));
        Assert.False(WidgetTemporaryRaiseLeasePolicy.OwnsGeneration(second, first.Generation));
        Assert.Equal(second, WidgetTemporaryRaiseLeasePolicy.Release(second, first.Generation));
    }

    [Fact]
    public void UnknownScreenAndRemovedWindowsCannotWidenTheScope()
    {
        Assert.Empty(Click(0, "AllDisplays"));
        Assert.Empty(Click(999, "CurrentDisplay"));
        Assert.Empty(Click(999, "AllDisplays"));
        Assert.Equal(new nint[] { 11 }, DynamicClickScope.Select(Windows, 11,
            "CurrentDisplay", h => h, _ => 0));
    }

    [Fact]
    public void OnlyGlobalRevealsAndAuthorizedReplacementsCanAdoptNewGroupHosts()
    {
        var session = new WidgetPresentation();
        session.Begin([1]);
        Assert.False(session.MayInherit(2, replacingRaisedSurface: false));
        Assert.True(session.MayInherit(2, replacingRaisedSurface: true));
        Assert.True(session.MayInherit(1, replacingRaisedSurface: false));
        session.Begin([1], global: true);
        Assert.True(session.MayInherit(2, replacingRaisedSurface: false));
        session.Begin([]);
        Assert.False(session.MayInherit(2, replacingRaisedSurface: false));
    }

    [Fact]
    public void CreationPresentationNeverReassertsAPassiveSiblingOrKeepsAClosedMember()
    {
        var session = new WidgetPresentation();
        session.Begin(Click(11, "Single"));
        Assert.True(session.Contains(11));
        Assert.False(session.Contains(12));
        var stale = session.RequestExit(false)!.Value;
        session.Forget(11);
        session.Join(13);
        Assert.False(session.Contains(11));
        Assert.True(session.Contains(13));
        Assert.False(session.ConsumeExit(stale, false));
    }
}
