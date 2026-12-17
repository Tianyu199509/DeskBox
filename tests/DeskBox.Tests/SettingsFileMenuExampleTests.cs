using DeskBox.Controls;
using DeskBox.Models;

namespace DeskBox.Tests;

public class SettingsFileMenuExampleTests
{
    [Theory]
    [InlineData((int)FileMenuExample.Folder, "Widget.OpenWith", false)]
    [InlineData((int)FileMenuExample.Folder, "Common.Paste", true)]
    [InlineData((int)FileMenuExample.File, "Common.Paste", false)]
    [InlineData((int)FileMenuExample.Folder, "Widget.Stack.Start", false)]
    [InlineData((int)FileMenuExample.Folder, "Widget.Stack.RemoveItem", false)]
    [InlineData((int)FileMenuExample.RecycleBin, "Widget.EmptyRecycleBin", true)]
    [InlineData((int)FileMenuExample.RecycleBin, "Widget.CompressTo", false)]
    [InlineData((int)FileMenuExample.File, "Widget.EmptyRecycleBin", false)]
    [InlineData((int)FileMenuExample.File, "Widget.OpenWith", true)]
    [InlineData((int)FileMenuExample.Multiple, "Widget.OpenWith", false)]
    [InlineData((int)FileMenuExample.Multiple, "Widget.Stack.Start", true)]
    [InlineData((int)FileMenuExample.Multiple, "Widget.Stack.RemoveItem", false)]
    [InlineData((int)FileMenuExample.StackMember, "Widget.Stack.RemoveItem", true)]
    [InlineData((int)FileMenuExample.Application, "Widget.RunAsAdministrator", true)]
    [InlineData((int)FileMenuExample.Archive, "Widget.ExtractAll", true)]
    public void Example_FiltersBuiltInCommands(int type, string id, bool show)
    {
        Assert.Equal(show, FileMenuExamples.Includes((FileMenuExample)type, id, false));
    }

    [Fact]
    public void EveryBuiltInCommand_HasAnEditableContext()
    {
        foreach (string id in FileMenuPreferences.Commands)
            Assert.Contains(Enum.GetValues<FileMenuExample>(), kind => FileMenuExamples.Includes(kind, id, false));
        Assert.False(FileMenuExamples.Includes(FileMenuExample.Archive, "Widget.CompressTo", true));
        Assert.True(FileMenuExamples.Includes(FileMenuExample.Archive, "Widget.CompressTo", false));
    }

    [Fact]
    public void ReorderingFilteredCommands_PreservesUnseenSlotsAndPlacements()
    {
        var menu = FileMenuPreferences.Normalize("Icons", [
            new() { Id = "Widget.CompressTo", Placement = "Hidden" },
            new() { Id = "Widget.OpenWith", Placement = "More" },
            new() { Id = "shell:abc", Placement = "Apps" },
            new() { Id = "Widget.CopyPath", Placement = "Main" }
        ]);
        string[] order = ["Widget.CopyPath", "Widget.CompressTo"];
        var updated = menu.UpdateRows(order, "Widget.CopyPath", "Hidden");
        Assert.Equal("Widget.CopyPath", updated.Entries[0].Id);
        Assert.Equal("Widget.CompressTo", updated.Entries[3].Id);
        Assert.Equal("Hidden", updated.Entries[0].Placement);
        Assert.Equal("Hidden", updated.Entries[3].Placement);
        Assert.Equal(menu.Entries[1], updated.Entries[1]);
        Assert.Equal(menu.Entries[2], updated.Entries[2]);
        var reset = updated.UpdateRows(order.Reverse().ToArray(), reset: true);
        Assert.Equal("Icons", reset.Layout);
        Assert.Equal("Main", reset.PlacementOf("Widget.CompressTo"));
        Assert.Equal("More", reset.PlacementOf("Widget.CopyPath"));
        Assert.Equal("More", reset.PlacementOf("Widget.OpenWith"));
        Assert.Equal(menu.Entries[2], reset.Entries[2]);
        var added = updated.UpdateRows(["shell:new", "shell:abc"], "shell:new", "Main");
        Assert.Equal("Main", added.PlacementOf("shell:new"));
        Assert.Equal("Apps", added.PlacementOf("shell:abc"));
        Assert.Equal(added.Entries.Count, added.Entries.Select(e => e.Id).Distinct().Count());
    }

    [Theory]
    [InlineData(11.5, 10, 16, 0.5, 11.5)]
    [InlineData(13.25, 10, 16, 0.5, 13.5)]
    [InlineData(29, 24, 56, 2, 30)]
    [InlineData(101, 0, 100, 2, 100)]
    [InlineData(-5, 0, 100, 2, 0)]
    [InlineData(double.NaN, 0, 100, 2, 56)]
    public void NumberBox_CommitsInTheSameStepsAsTheEditor(double input, double low, double high, double step, double expected)
    {
        Assert.Equal(expected, SettingsMetric.Normalize(input, 56, low, high, step));
    }
}
