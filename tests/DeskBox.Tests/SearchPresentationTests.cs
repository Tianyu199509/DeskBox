using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class SearchPresentationTests
{
    [Theory]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, false, false, true)]
    public void SingleClick_RequiresUnmodifiedPrimarySelection(
        bool enabled, bool primary, bool modified, bool batch, bool expected)
    {
        Assert.Equal(expected, SearchResultSelectionPolicy.CanArmSingleClick(enabled, primary, modified, batch));
    }

    [Fact]
    public void SingleClick_DragThresholdAndSecondPressCannotAlsoLaunch()
    {
        Assert.True(SearchResultSelectionPolicy.IsClickDistance(0, 0));
        Assert.True(SearchResultSelectionPolicy.IsClickDistance(-6, 3));
        Assert.False(SearchResultSelectionPolicy.IsClickDistance(8, 0));
        Assert.False(SearchResultSelectionPolicy.IsClickDistance(6, -6));
        Assert.True(SearchResultSelectionPolicy.IsRepeatedActivation("app:Edge", "app:edge", 500, 500));
        Assert.False(SearchResultSelectionPolicy.IsRepeatedActivation("app:Edge", "app:edge", 501, 500));
        Assert.False(SearchResultSelectionPolicy.IsRepeatedActivation("file:A", "file:B", 15, 500));
        Assert.False(SearchResultSelectionPolicy.IsRepeatedActivation(null, "file:B", 15, 500));
    }

    [Fact]
    public void FollowPointer_UsesOneScreenPerOpeningAndLeavesSavedPositionAlone()
    {
        PointInt32 pointer = new(-1600, -200);
        PointInt32 moved = new(-2190, -400);
        var placement = SearchPopupSurfacePolicy.ResolveAnchor(pointer, null, 500, 300);
        Assert.Equal(pointer, placement.Display);
        Assert.Null(placement.Origin);
        var screen = new RectInt32(-2560, -520, 2560, 1440);
        var small = SearchPopupSurfacePolicy.ResolveAnchoredWindowBounds(screen, 1.5, 100,
            placement.Origin?.X, placement.Origin?.Y);
        var large = SearchPopupSurfacePolicy.ResolveAnchoredWindowBounds(screen, 1.5, 800,
            placement.Origin?.X, placement.Origin?.Y);
        Assert.Equal(small.X, large.X);
        Assert.Equal(small.Y, large.Y);
        Assert.Equal(screen.X + (screen.Width - large.Width) / 2, large.X);
        Assert.InRange(large.Y + large.Height, screen.Y, screen.Y + screen.Height);
        var dragged = SearchPopupSurfacePolicy.ResolveAnchor(pointer, moved, 500, 300);
        Assert.Equal(moved, dragged.Display);
        Assert.Equal(moved, dragged.Origin);
        var restored = SearchPopupSurfacePolicy.ResolveAnchor(null, moved, 500, 300);
        Assert.Equal(new PointInt32(500, 300), restored.Origin);
        Assert.Null(SearchPopupSurfacePolicy.ResolveAnchor(null, null, 500, null).Origin);
    }

    [Theory]
    [InlineData("compact", 38, 20)]
    [InlineData("standard", 46, 24)]
    [InlineData("large", 56, 32)]
    [InlineData("future", 46, 24)]
    [InlineData(null, 46, 24)]
    public void ResultMetrics_MeasureTheSameRowsThatAreRendered(string? key, int stride, int icon)
    {
        var metrics = SearchResultMetrics.For(key);
        Assert.Equal(stride, metrics.Stride);
        Assert.Equal(icon, metrics.Icon);
        Assert.True(metrics.InlineHeight > metrics.InlineIcon);
        var query = new SearchPopupLayoutState(HasQuery: true, IsSearching: false,
            ResultCount: 2, ShowFilterBar: false, ShowSortHeader: false,
            ShowEverythingBanner: false, ShowRecommendations: false, RecommendationEntryCount: 0,
            ShowAllHiddenRecommendationsHint: false, ShowNoResults: false, ShowFooter: false,
            ResultStride: metrics.Stride);
        Assert.Equal(stride,
            SearchPopupSurfacePolicy.ComputeDesiredLogicalHeight(query with { ResultCount = 3 }, 1080)
            - SearchPopupSurfacePolicy.ComputeDesiredLogicalHeight(query, 1080));
    }

    [Theory]
    [InlineData(0, false, false, 255)]
    [InlineData(0, true, false, 1)]
    [InlineData(0.001, true, false, 1)]
    [InlineData(0.5, true, false, 128)]
    [InlineData(1, true, false, 255)]
    [InlineData(0, true, true, 255)]
    [InlineData(double.NaN, true, false, 255)]
    public void SolidSurface_OnlyOptInAffectsAlpha(double opacity, bool follow, bool contrast, int alpha)
    {
        var color = Color.FromArgb(255, 10, 20, 30);
        var result = SearchPopupSurfacePolicy.SolidPlate(color, opacity, follow, contrast);
        Assert.Equal(Color.FromArgb((byte)alpha, 10, 20, 30), result);
    }

    [Fact]
    public void ImageTransparency_IsIndependentOfMaterialAndScrim()
    {
        var settings = new AppSettings { WidgetBackgroundDim = 30, WidgetOpacity = 0.55 };
        Assert.Equal(0d, settings.WidgetBackgroundImageTransparency);
        settings.WidgetBackgroundImageTransparency = 105;
        Assert.Equal(100d, settings.WidgetShell.WidgetBackgroundImageTransparency);
        settings.WidgetBackgroundImageTransparency = double.NaN;
        Assert.Equal(0d, settings.WidgetShell.WidgetBackgroundImageTransparency);
        settings.SearchResultDensity = "invalid-value";
        settings.Search.Normalize();
        Assert.Equal("standard", settings.SearchResultDensity);
        Assert.Equal(30d, settings.WidgetBackgroundDim);
        Assert.Equal(0.55, settings.WidgetOpacity);
    }
}
