using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;

namespace DeskBox.Tests;

public sealed class InlineRenameAndNarrowTitleTests
{
    [Fact]
    public void FiveCharacterNameExpandsBeyondTrimmedLabelAndShiftsAtRightEdge()
    {
        var layout = RenameEditorLayout.Place(100, 50, 42, 75, 12, 280, false);
        Assert.Equal(87, layout.Width);
        Assert.Equal(13, layout.Left);
    }

    [Fact]
    public void ListEditorFitsHostNarrowerThanMinimum()
    {
        var layout = RenameEditorLayout.Place(68, 35, 50, 100, 12, 280, true);
        Assert.Equal(68, layout.Width);
        Assert.Equal(0, layout.Left);
    }

    [Fact]
    public void LongNamesRespectEditorMaximum()
    {
        var layout = RenameEditorLayout.Place(600, 50, 42, 450, 12, 280, false);
        Assert.Equal(280, layout.Width);
        Assert.Equal(0, layout.Left);
    }

    [Fact]
    public void NewFolderFollowsReplacementAfterWatcherRefresh()
    {
        var original = new WidgetItem { Path = @"C:\a\新建文件夹" };
        var replacement = new WidgetItem { Path = @"C:\A\新建文件夹" };
        var sibling = new WidgetItem { Path = @"C:\B\新建文件夹" };
        Assert.Same(replacement, RenameTargetPolicy.ResolveCurrent([sibling, replacement], original.Path));
        Assert.Null(RenameTargetPolicy.ResolveCurrent([sibling], original.Path));
    }

    [Theory]
    [InlineData(110, 3, true)]
    [InlineData(200, 3, false)]
    [InlineData(110, 1, false)]
    public void OverflowFollowsAvailableWidthAndConfiguredButtonCount(int width, int count, bool overflow)
    {
        Assert.Equal(overflow, TitleActionLayout.NeedsNarrowActions(width, count, 28, 14));
    }
}
