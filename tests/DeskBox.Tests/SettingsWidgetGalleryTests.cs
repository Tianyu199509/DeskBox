using System.Globalization;
using DeskBox.Views.SettingsSections;

namespace DeskBox.Tests;

public sealed class SettingsWidgetGalleryTests
{
    private static WidgetGalleryEntry Entry(string id, string title, bool visible, long created, long modified) =>
        new(id, title, visible, "日常", "旧模板", "Café 半小时", "hash", created, modified, "stamp", "zh-CN");

    private static readonly WidgetGalleryEntry[] Sample =
    [
        Entry("b", "Note", false, 1, 3),
        Entry("a", "Note", true, 1, 2),
        Entry("c", "Album", true, 2, 1)
    ];

    private static string[] Select(GalleryOrder order, GalleryFilter filter = GalleryFilter.All, string term = "") =>
        WidgetGalleryEntry.Select(Sample, term, filter, order, CultureInfo.GetCultureInfo("en-US"))
            .Select(x => x.Id).ToArray();

    [Fact]
    public void VisibilityFilteringAndSortingDoNotConfuseDuplicateTitles()
    {
        Assert.Equal(["c","a","b"], Select(GalleryOrder.Created));
        Assert.Equal(["b","a","c"], Select(GalleryOrder.Modified));
        Assert.Equal(["c","a","b"], Select(GalleryOrder.Name));
        Assert.Equal(["c","a"], Select(GalleryOrder.Created, GalleryFilter.Visible));
        Assert.Equal(["b"], Select(GalleryOrder.Created, GalleryFilter.Hidden));
        foreach (var order in Enum.GetValues<GalleryOrder>())
        {
            var toggled = Sample.Select(item => item with { IsEnabled = !item.IsEnabled }).Reverse();
            Assert.Equal(Select(order), WidgetGalleryEntry.Select(toggled, "", GalleryFilter.All, order,
                CultureInfo.GetCultureInfo("en-US")).Select(item => item.Id));
        }
    }

    [Theory]
    [InlineData("  NOTE ", 2)]
    [InlineData("旧模板", 3)]
    [InlineData("日常", 3)]
    [InlineData("cafe", 3)]
    [InlineData("半小时", 3)]
    [InlineData("missing", 0)]
    public void SearchIncludesHiddenMetadataAndNormalizesUserText(string query, int expected) =>
        Assert.Equal(expected, Select(GalleryOrder.Created, term: query).Length);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(430, 1)]
    [InlineData(436, 2)]
    [InlineData(659, 2)]
    [InlineData(660, 3)]
    [InlineData(756, 3)]
    [InlineData(884, 4)]
    [InlineData(1400, 5)]
    public void FillsAvailableWidthWithoutMakingCardsTooNarrow(double width, int columns) =>
        Assert.Equal(columns, WidgetGalleryEntry.Columns(width));
}
