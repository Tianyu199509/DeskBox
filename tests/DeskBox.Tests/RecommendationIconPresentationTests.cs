using System.Xml.Linq;
using DeskBox.Controls.Search;
using DeskBox.Models;

namespace DeskBox.Tests;

public sealed class RecommendationIconPresentationTests
{
    [Fact]
    public void OnlySingleAppsUsePlaceholdersAndClearingDropsTheSourceAndHandler()
    {
        var control = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/Search/RecommendedAppsGridControl.xaml.cs"));
        Assert.Contains("clear ? null : Item.Icon", control);
        Assert.Contains("Miniature ? null : FileIconArtwork.Current[FileIconArtwork.Kind.Application]", control);
        Assert.Contains("if (clear) Image.ImageFailed -= FileIconArtwork.OnImageFailed", control);
        Assert.Contains("source is null ? Visibility.Collapsed : Visibility.Visible", control);
    }

    [Fact]
    public void Slots_UseCurrentItemReferences_AndOnlyTheFirstFourFolderMembers()
    {
        var apps = Enumerable.Range(0, 5)
            .Select(i => new SearchResultItem { Kind = SearchResultKind.File, Title = $"App{i}.exe" })
            .ToArray();
        var app = RecommendedGridEntry.CreateApp("top", apps[0]);
        var folder = RecommendedGridEntry.CreateFolder("folder", "Folder", apps);

        Assert.Same(apps[0], RecommendationIconSlots.GetSlotItem(app, 0));
        Assert.Null(RecommendationIconSlots.GetSlotItem(app, 1));
        for (int i = 0; i < 4; i++)
        {
            Assert.Same(apps[i], RecommendationIconSlots.GetSlotItem(folder, i));
        }
        Assert.Null(RecommendationIconSlots.GetSlotItem(folder, 4));
        Assert.Same(apps[4], RecommendationIconSlots.GetSlotItem(apps[4], 0)); // Open overlay
        Assert.Null(RecommendationIconSlots.GetSlotItem(null, 0));
        var smaller = RecommendedGridEntry.CreateFolder("folder", "Folder", apps[..2]);
        Assert.Null(RecommendationIconSlots.GetSlotItem(smaller, 2));
    }

    [Theory]
    [InlineData("RecommendedAppsGridControl")]
    [InlineData("RecommendationFolderOverlayControl")]
    public void Placeholder_UsesTheSameImageWithoutInterceptingDrag(string control)
    {
        var xaml = XDocument.Load(TestPaths.FromRepository($"src/DeskBox/Controls/Search/{control}.xaml"));
        XName name = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name";
        XElement Find(string part) => xaml.Descendants().Single(e => (string?)e.Attribute(name) == part);
        Assert.DoesNotContain(xaml.Descendants(), e => (string?)e.Attribute(name) == "AppIconPlaceholder");
        var placeholder = Find("SingleAppIcon");
        Assert.Equal("False", (string?)placeholder.Attribute("IsHitTestVisible"));
        Assert.Equal("Raw", (string?)placeholder.Attribute("AutomationProperties.AccessibilityView"));
        if (control == "RecommendedAppsGridControl")
        {
            Assert.Same(Find("SingleIconHost"), placeholder.Parent);
        }
    }

    [Fact]
    public void Progress_UpdatesOnlyMatchingRealizedSlots_WithoutReplayingEntrance()
    {
        var popup = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SearchPopupWindow.xaml.cs"));
        var callback = popup[popup.IndexOf("private void OnRecommendationIconsResolved(", StringComparison.Ordinal)..
            popup.IndexOf("private void OnRecommendationLayoutUpdated(", StringComparison.Ordinal)];
        Assert.Contains("RecommendedAppsGrid.RefreshIcons(changedItems)", callback, StringComparison.Ordinal);
        Assert.DoesNotContain("AnimateEntrance", callback, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatePanelVisibility", callback, StringComparison.Ordinal);

        var grid = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/Search/RecommendedAppsGridControl.xaml.cs"));
        var refresh = grid[grid.IndexOf("internal void Refresh(IReadOnlySet", StringComparison.Ordinal)..
            grid.IndexOf("internal void Clear(FrameworkElement", StringComparison.Ordinal)];
        Assert.Contains("changedItems.Contains(slot.Item)", refresh, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(card.DataContext, binding.Owner)", refresh, StringComparison.Ordinal);
        Assert.DoesNotContain("VisualTreeHelper", refresh, StringComparison.Ordinal);
        Assert.DoesNotContain("FindVisualChild", refresh, StringComparison.Ordinal);
        Assert.Contains("_realizedIcons.Clear(card)", grid, StringComparison.Ordinal);
        Assert.Contains("_realizedIcons.ClearAll()", grid, StringComparison.Ordinal);
    }
}
