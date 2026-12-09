using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class WidgetGroupDropHitTestPolicyTests
{
    [Fact]
    public void Contains_AcceptsOnlyTheVisibleTitleRectangle()
    {
        var titleBounds = new RectInt32(120, 80, 240, 42);

        Assert.True(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 180, 100));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 180, 122));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 180, 220));
    }

    [Fact]
    public void Contains_UsesHalfOpenEdges()
    {
        var titleBounds = new RectInt32(10, 20, 30, 40);

        Assert.True(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 10, 20));
        Assert.True(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 39, 59));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 40, 59));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(titleBounds, 39, 60));
    }

    [Fact]
    public void Contains_RejectsMissingOrEmptyTitleBounds()
    {
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(null, 0, 0));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(
            new RectInt32(0, 0, 0, 12),
            0,
            0));
    }

    [Fact]
    public void Contains_SupportsNegativeMonitorCoordinates()
    {
        var titleBounds = new RectInt32(-1920, -50, 300, 40);

        Assert.True(WidgetGroupDropHitTestPolicy.Contains(
            titleBounds,
            -1800,
            -30));
    }

    [Fact]
    public void Contains_CompactIdentityDoesNotIncludeAdjacentCompactActions()
    {
        var compactIdentityBounds = new RectInt32(500, 300, 96, 34);

        Assert.True(WidgetGroupDropHitTestPolicy.Contains(
            compactIdentityBounds,
            560,
            317));
        Assert.False(WidgetGroupDropHitTestPolicy.Contains(
            compactIdentityBounds,
            610,
            317));
    }

    [Fact]
    public void GetCenterZone_InsetsEdgesAndEliminatesTitleToCenterDeadZone()
    {
        RectInt32? zone = WidgetGroupDropHitTestPolicy.GetCenterZone(
            new RectInt32(100, 100, 400, 300),
            minimumSize: 80);

        Assert.Equal(new RectInt32(156, 142, 288, 216), zone);

        // With a top title strip, the center zone begins immediately below the
        // title bar so no horizontal dead band exists between Title and Center.
        var surface = new RectInt32(100, 100, 400, 300);
        var title = new RectInt32(100, 100, 400, 40);
        RectInt32? seamlessZone = WidgetGroupDropHitTestPolicy.GetCenterZone(
            surface,
            title,
            minimumSize: 80,
            maxInset: 36);
        Assert.Equal(new RectInt32(136, 140, 328, 224), seamlessZone);
    }

    [Fact]
    public void GetCenterZone_GrowsToTheMinimumButNeverPastTheSurface()
    {
        RectInt32? zone = WidgetGroupDropHitTestPolicy.GetCenterZone(
            new RectInt32(0, 0, 100, 40),
            minimumSize: 80);

        Assert.Equal(new RectInt32(10, 0, 80, 40), zone);
        Assert.Null(WidgetGroupDropHitTestPolicy.GetCenterZone(null, 80));
        Assert.Null(WidgetGroupDropHitTestPolicy.GetCenterZone(new RectInt32(0, 0, 0, 40), 80));
    }

    [Fact]
    public void ResolveZone_KeepsTheOuterRingForSnappingNotMerging()
    {
        var surface = new RectInt32(100, 100, 400, 300);
        var title = new RectInt32(100, 100, 400, 40);

        // Near the surface edge (where side-by-side arranging happens) the
        // pointer is over the widget but outside every drop zone.
        Assert.Equal(
            WidgetGroupDropZone.None,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 110, 380, 80, 36));
        Assert.Equal(
            WidgetGroupDropZone.None,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 490, 250, 80, 36));
        // Directly below the title bar hits Center with zero dead zone.
        Assert.Equal(
            WidgetGroupDropZone.Center,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 300, 145, 80, 36));
        Assert.Equal(
            WidgetGroupDropZone.Center,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 300, 250, 80, 36));
        Assert.Equal(
            WidgetGroupDropZone.Title,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 110, 120, 80, 36));
    }

    [Fact]
    public void ResolveZone_RetainsEngagedTargetAcrossSurfaceAndReadyJitterMargin()
    {
        var surface = new RectInt32(100, 100, 400, 300);
        var title = new RectInt32(100, 100, 400, 40);

        // Fresh entry near the bottom edge stays None so edge snapping works.
        Assert.Equal(
            WidgetGroupDropZone.None,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 110, 390, 80, 36, stayEngaged: false));

        // Once engaged, moving near the outer edge or within the Ready jitter
        // margin keeps the merge target locked instead of dropping out.
        Assert.Equal(
            WidgetGroupDropZone.Center,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 110, 390, 80, 36, stayEngaged: true, stayOuterMargin: 0));
        Assert.Equal(
            WidgetGroupDropZone.Center,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 100, 405, 80, 36, stayEngaged: true, stayOuterMargin: 8));
        Assert.Equal(
            WidgetGroupDropZone.None,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title, 100, 415, 80, 36, stayEngaged: true, stayOuterMargin: 8));
    }

    [Fact]
    public void ResolveZone_TitleWinsWhereItOverlapsTheCenterZone()
    {
        // A collapsed capsule: the title strip covers the whole surface.
        var capsule = new RectInt32(0, 0, 120, 36);

        Assert.Equal(
            WidgetGroupDropZone.Title,
            WidgetGroupDropHitTestPolicy.ResolveZone(capsule, capsule, 60, 18, 80));
    }

    [Fact]
    public void ResolveZone_HiddenTitleTargetsAreReachableThroughTheCenter()
    {
        var surface = new RectInt32(0, 0, 300, 300);

        Assert.Equal(
            WidgetGroupDropZone.Center,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title: null, 150, 150, 80));
        Assert.Equal(
            WidgetGroupDropZone.None,
            WidgetGroupDropHitTestPolicy.ResolveZone(surface, title: null, 10, 10, 80));
    }

    [Fact]
    public void GetDwell_TitleFastLaneArmsSoonerThanTheCenterZone()
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(100),
            WidgetGroupDropHitTestPolicy.GetDwell(WidgetGroupDropZone.Title));
        Assert.Equal(
            TimeSpan.FromMilliseconds(160),
            WidgetGroupDropHitTestPolicy.GetDwell(WidgetGroupDropZone.Center));
        Assert.Equal(
            TimeSpan.FromMilliseconds(80),
            WidgetGroupDropHitTestPolicy.GetDwell(WidgetGroupDropZone.Center, canJoin: false));
    }
}