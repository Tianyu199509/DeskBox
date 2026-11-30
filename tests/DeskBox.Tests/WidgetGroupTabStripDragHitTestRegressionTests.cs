using DeskBox.Models;

namespace DeskBox.Tests;

/// <summary>
/// Regressions for the group tab strip's drag hit testing.
/// <list type="bullet">
/// <item>Tabs scrolled out of the strip keep their layout rect, so a purely
/// geometric hit test from window coordinates matched tabs the user cannot
/// see (they slide under the action buttons once the strip overflows).</item>
/// <item>The member recorded by a Drop was never cleared when the host did not
/// need it, so a later drop on the title bar outside any tab was routed to
/// whatever tab received the previous drop.</item>
/// </list>
/// The viewport math is a real behavior test. The two hit tests and the hover
/// observation live on a XAML control the test host cannot instantiate, so
/// those are source-text contract pins, not behavior tests.
/// </summary>
public sealed class WidgetGroupTabStripDragHitTestRegressionTests
{
    private const string TabsSourcePath =
        "src/DeskBox/Controls/WidgetGroupTitleSwitcher.Tabs.cs";

    [Fact]
    public void IsPointInsideStripViewport_AcceptsPointsInsideTheViewport_IncludingTheEdges()
    {
        Assert.True(WidgetGroupTabMotion.IsPointInsideStripViewport(0, 0, 320, 28));
        Assert.True(WidgetGroupTabMotion.IsPointInsideStripViewport(160, 14, 320, 28));
        Assert.True(WidgetGroupTabMotion.IsPointInsideStripViewport(320, 28, 320, 28));
        Assert.True(WidgetGroupTabMotion.IsPointInsideStripViewport(319.5, 0.5, 320, 28));
    }

    [Fact]
    public void IsPointInsideStripViewport_RejectsPointsScrolledPastEitherViewportEdge()
    {
        // A tab scrolled out to the right keeps a layout rect under the
        // action buttons; one scrolled out to the left sits under the
        // scroll-back button and whatever precedes the strip.
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(320.01, 14, 320, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(640, 14, 320, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(-0.01, 14, 320, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(-120, 14, 320, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(160, -0.01, 320, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(160, 28.01, 320, 28));
    }

    [Fact]
    public void IsPointInsideStripViewport_RejectsEmptyOrUnlaidOutViewport()
    {
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(0, 0, 0, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(0, 0, 320, 0));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(10, 10, -1, 28));
        Assert.False(WidgetGroupTabMotion.IsPointInsideStripViewport(10, 10, 320, -1));
        Assert.False(
            WidgetGroupTabMotion.IsPointInsideStripViewport(0, 0, double.NaN, 28));
        Assert.False(
            WidgetGroupTabMotion.IsPointInsideStripViewport(0, 0, 320, double.NaN));
    }

    [Fact]
    public void IsPointInsideStripViewport_RejectsNonFinitePoints()
    {
        Assert.False(
            WidgetGroupTabMotion.IsPointInsideStripViewport(double.NaN, 10, 320, 28));
        Assert.False(
            WidgetGroupTabMotion.IsPointInsideStripViewport(10, double.PositiveInfinity, 320, 28));
        Assert.False(
            WidgetGroupTabMotion.IsPointInsideStripViewport(double.NegativeInfinity, 10, 320, 28));
    }

    [Theory]
    [InlineData("internal string? HitTestDropTargetMemberId(", "internal string? HitTestDragSwitchMemberId(")]
    [InlineData("internal string? HitTestDragSwitchMemberId(", "private void TabsView_Drop(")]
    public void TabHitTest_RejectsPointsOutsideTheScrollViewportBeforeMatchingAnyTab(
        string startMarker,
        string endMarker)
    {
        string method = SliceMethod(ReadTabsSource(), startMarker, endMarker);

        int tabsBranch = IndexOfRequired(method, "if (UsesTabs)");
        int viewportGuard = IndexOfRequired(
            method,
            "if (!IsPointInsideTabStripViewport(coordinateSpace, point))");
        int tabLoop = IndexOfRequired(method, "foreach (GroupTab row in _tabs.Values)");

        Assert.True(
            tabsBranch < viewportGuard && viewportGuard < tabLoop,
            "The viewport guard must run inside the tabs branch before any tab is matched.");

        string guardBody = SliceMethod(
            method,
            "if (!IsPointInsideTabStripViewport(coordinateSpace, point))",
            "foreach (GroupTab row in _tabs.Values)");
        Assert.Contains("return null;", guardBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TabStripViewportGuard_IsClampedToTheScrollViewerViewport()
    {
        string helper = SliceMethod(
            ReadTabsSource(),
            "private bool IsPointInsideTabStripViewport(",
            "internal string? HitTestDropTargetMemberId(");

        Assert.Contains(".TransformToVisual(TabsScrollViewer)", helper, StringComparison.Ordinal);
        Assert.Contains("WidgetGroupTabMotion.IsPointInsideStripViewport(", helper, StringComparison.Ordinal);
        Assert.Contains("TabsScrollViewer.ActualWidth,", helper, StringComparison.Ordinal);
        Assert.Contains("TabsScrollViewer.ActualHeight)", helper, StringComparison.Ordinal);
    }

    [Fact]
    public void ObserveDragHoverSwitch_DiscardsMemberRecordedByAnEarlierDrop()
    {
        string method = SliceMethod(
            ReadTabsSource(),
            "private void ObserveDragHoverSwitch(string? targetId, bool native)",
            "internal void ObserveNativeDragHoverMember(");

        int dropRecordReset = IndexOfRequired(method, "_lastDroppedTabMemberId = null;");
        int firstBranch = IndexOfRequired(method, "if (targetId is null ||");

        Assert.True(
            dropRecordReset < firstBranch,
            "The stale drop record must be cleared before any hover target is evaluated.");

        // The Drop handlers still record the member; the host's own Drop
        // handler (which bubbles right after) keeps its same-drop fallback.
        string dropHandler = SliceMethod(
            ReadTabsSource(),
            "private void TabsView_Drop(object sender, DragEventArgs args)",
            "internal string? ConsumePendingOrDroppedTabMemberId()");
        Assert.Contains(
            "_lastDroppedTabMemberId = FindTabMemberUnderDrag(args)",
            dropHandler,
            StringComparison.Ordinal);
    }

    private static string ReadTabsSource() =>
        File.ReadAllText(TestPaths.FromRepository(TabsSourcePath));

    private static string SliceMethod(string source, string startMarker, string endMarker)
    {
        int start = IndexOfRequired(source, startMarker);
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }

    private static int IndexOfRequired(string source, string marker)
    {
        int index = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Missing source marker: {marker}");
        return index;
    }
}
