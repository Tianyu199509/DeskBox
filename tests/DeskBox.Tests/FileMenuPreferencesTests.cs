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
        var parsed = ShellContextMenuProxy.ParseExtensions([
            "1\t0\t1\tExample (&X)\texample\t0102",
            "2\t1\t0\tA && B\tchild\t0304",
            "3\t0\t0\tA && B\texample-duplicate\t",
            "4\t0\t0\tPrint\tprint\t"
        ]);
        var items = ShellContextMenuProxy.SelectModernCommands(parsed, [@"C:\a.txt"], (_, _) => true);
        Assert.Equal(2, items.Count);
        Assert.Equal("Example", items[0].Label);
        Assert.Equal("shell:example", items[0].Id);
        Assert.False(items[0].IsSystem);
        Assert.Equal("A & B", Assert.Single(items[0].Children).Label);
        Assert.Equal(2, items[0].Children[0].Token);
        Assert.Equal(new byte[] { 1, 2 }, items[0].Icon);
        Assert.Equal(new byte[] { 3, 4 }, items[0].Children[0].Icon);
        Assert.True(items[1].IsSystem);
        Assert.Equal(4, items[1].Token);
    }

    [Fact]
    public void ModernMenu_FiltersLegacyAnonymousAndSelfCommandsWithoutMatchingTranslatedLabels()
    {
        var parsed = ShellContextMenuProxy.ParseExtensions([
            "1\t0\t0\tA\tpreviousversions\t",
            "2\t0\t0\tB\t\t0102",
            "3\t0\t0\tC\t{8a7e4c10-5b92-4d3e-9a11-2f6c8b40e101}\t0102",
            "4\t0\t0\tD\t{8A7E4C20-5B92-4D3E-9A11-2F6C8B40E201}\t0102",
            "5\t0\t0\tE\twindows.share\t",
            "6\t0\t0\tF\tlegacy\t0102",
            "7\t0\t0\tG\t{318aceb2-a8b4-4790-aa38-1cc85b96facc}\t",
            "8\t0\t0\tH\tregistered\t",
            "9\t0\t0\tI\tpintohomefile\t",
            "10\t0\t0\tJ\trotate90\t"
        ]);
        var items = ShellContextMenuProxy.SelectModernCommands(parsed, [@"C:\image.png"],
            (path, verb) => verb == "registered" || Guid.TryParse(verb, out _));
        Assert.Equal([7, 8, 9, 10], items.Select(i => i.Token));
        Assert.False(items[0].IsSystem);
        Assert.False(items[1].IsSystem);
        Assert.NotNull(items[2].SystemGlyph);
        Assert.NotEqual(items[2].SystemGlyph, items[3].SystemGlyph);
    }

    [Fact]
    public void WildcardEditors_StayOnTextFilesAndCannotLeakAcrossMixedSelections()
    {
        var parsed = ShellContextMenuProxy.ParseExtensions([
            "1\t0\t0\tA\t{ca6cc9f1-867a-481e-951e-a28c5e4f01ea}\t",
            "2\t0\t0\tB\t{e6950302-61f0-4feb-97db-855e30d4a991}\t",
            "3\t0\t0\tC\t{91050a55-b5aa-4030-bafb-e005c19ec52a}\t"
        ]);
        bool Registered(string _, string id) => id != parsed[2].Verb;
        Assert.Equal(2, ShellContextMenuProxy.SelectModernCommands(parsed, ["a.txt", "b.ts"], Registered).Count);
        Assert.Empty(ShellContextMenuProxy.SelectModernCommands(parsed, ["a.png"], Registered));
        Assert.Empty(ShellContextMenuProxy.SelectModernCommands(parsed, ["a.txt", "b.PDF"], Registered));
    }

    [Theory]
    [InlineData("Test.lnk")]
    [InlineData("Test.URL")]
    [InlineData("Test.exe")]
    [InlineData("Test.cmd")]
    public void ModernMenu_DoesNotOfferWildcardEditorsForShortcutOrExecutableSelections(string name)
    {
        var parsed = ShellContextMenuProxy.ParseExtensions([
            "1\t0\t0\tGeneric editor\t{318aceb2-a8b4-4790-aa38-1cc85b96facc}\t0102",
            "2\t0\t0\tText view\tregistered\t",
            "3\t0\t0\tAdd to favorites\tpintohomefile\t"
        ]);
        Assert.Empty(ShellContextMenuProxy.SelectModernCommands(parsed, [name], (_, _) => true));
        Assert.Empty(ShellContextMenuProxy.SelectModernCommands(parsed, ["file.txt", name], (_, _) => true));
    }

    [Theory]
    [InlineData("1\t2\t0\tName\tverb\t")]
    [InlineData("2\t0\t0\tName\tverb\t")]
    [InlineData("1\t0\t0\tName\tverb")]
    public void ShellCommands_RejectMalformedOrUnrelatedSessionEntries(string input) =>
        Assert.Throws<InvalidDataException>(() => ShellContextMenuProxy.ParseExtensions([input]));
}
