using DeskBox.Features.Interaction;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using static DeskBox.Models.FileMenuPreferences;

namespace DeskBox.Tests;

public sealed class FileMenuPreferencesTests
{
    [Fact]
    public void Defaults_KeepCommonOperationsInOrderAndSecondaryCommandsUnderMore()
    {
        var menu = Read(new AppSettings().FileWidget);
        Assert.Equal(Labels, menu.Layout);
        Assert.Equal(["Common.Cut", "Common.Copy", "Common.Paste", "Common.Rename",
            "Widget.Menu.Share", "Widget.MoveToRecycleBin"], Toolbar);
        Assert.Equal(["Widget.ShowInExplorer", "Widget.CopyPath", "Widget.CreateShortcut"],
            menu.Ordered(Commands.Reverse(), id => id, More));
        Assert.Equal(Main, menu.PlacementOf("Widget.CompressTo"));
        Assert.Equal(Main, menu.PlacementOf("Common.Properties"));
        Assert.Equal(Apps, menu.PlacementOf("shell:unknown"));
    }

    [Fact]
    public void InvalidSettings_CannotHideOpenOrOverrideTheClassicEscapeOrCreateACommand()
    {
        var menu = Normalize("bad", [
            null!,
            new() { Id = null! },
            new() { Id = "Widget.Open", Placement = Hidden },
            new() { Id = "Widget.Menu.Classic", Placement = Hidden },
            new() { Id = "Widget.CopyPath", Placement = Apps },
            new() { Id = "Widget.CopyPath", Placement = Main },
            new() { Id = "shell:a", Placement = More },
            new() { Id = "shell:", Placement = Hidden }
        ]);
        Assert.Equal(Labels, menu.Layout);
        Assert.Equal(Commands.Length + 1, menu.Entries.Count);
        Assert.Equal(More, menu.PlacementOf("Widget.CopyPath"));
        Assert.Equal(Apps, menu.PlacementOf("shell:a"));
        Assert.Equal(Main, menu.PlacementOf("Widget.Menu.Classic"));
        Assert.Empty(menu.Ordered(new[] { "shell:a" }, id => id, Main));
    }

    [Fact]
    public async Task Editor_OrderHiddenExtensionsAndClassicModeSurviveSettingsReload()
    {
        string root = Directory.CreateTempSubdirectory("menu-preferences-").FullName;
        try
        {
            var settings = new SettingsService(root);
            var editor = new InteractionSettingsViewModel(new InteractionSettingsCoordinator(settings), key => key);
            editor.FileItemContextMenuEnabled = true;
            editor.SetFileMenu(new(Icons, [
                new() { Id = "Widget.CopyPath", Placement = Main },
                new() { Id = "Common.Properties", Placement = Hidden },
                new() { Id = "Widget.ShowInExplorer", Placement = Main },
                new() { Id = "shell:git", Placement = Hidden }
            ]));
            await settings.SaveAsync();
            var reloaded = new SettingsService(root);
            await reloaded.LoadAsync();
            var menu = Read(reloaded.Settings.FileWidget);
            Assert.True(reloaded.Settings.FileWidget.FileItemSystemContextMenuEnabled);
            Assert.Equal(Icons, menu.Layout);
            Assert.Equal(Hidden, menu.PlacementOf("shell:git"));
            Assert.Equal(["Widget.CopyPath", "Widget.ShowInExplorer"],
                menu.Ordered(new[] { "Widget.ShowInExplorer", "Common.Properties", "Widget.CopyPath" }, id => id, Main));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ShellCommands_AttachChildrenBySessionTokenAndDeduplicateOverlappingItems()
    {
        var items = ShellContextMenuProxy.ParseExtensions([
            "1\t0\t1\tExample (&X)\texample\t",
            "2\t1\t0\tA && B\tchild\t",
            "3\t0\t0\tA && B\t\t",
            "4\t0\t0\tPrevious versions\tpreviousversions\t"
        ]);
        Assert.Equal(2, items.Count);
        Assert.Equal("Example", items[0].Label);
        Assert.Equal("shell:example", items[0].Id);
        Assert.False(items[0].IsSystem);
        Assert.Equal("A & B", Assert.Single(items[0].Children).Label);
        Assert.Equal(2, items[0].Children[0].Token);
        Assert.True(items[1].IsSystem);
    }

    [Theory]
    [InlineData("1\t2\t0\tName\tverb\t")]
    [InlineData("2\t0\t0\tName\tverb\t")]
    [InlineData("1\t0\t0\tName\tverb")]
    public void ShellCommands_RejectMalformedOrUnrelatedSessionEntries(string input) =>
        Assert.Throws<InvalidDataException>(() => ShellContextMenuProxy.ParseExtensions([input]));
}
