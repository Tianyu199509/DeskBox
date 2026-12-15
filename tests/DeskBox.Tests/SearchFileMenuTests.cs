using DeskBox.Controls.WidgetContents;
using DeskBox.Features.Interaction;
using DeskBox.Features.Search;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SearchFileMenuTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-SearchMenu-");

    [Fact]
    public async Task AdminMenuCapability_UsesTheCapturedExecutableAndRejectsMissingOrNonExecutableFiles()
    {
        var executable = MakeFile("menu.exe");
        Assert.True(await SearchFileMenuSelection.CanElevateAsync(executable));
        Assert.False(await SearchFileMenuSelection.CanElevateAsync(MakeFile("menu.txt")));
        File.Delete(executable.DetailPath!);
        Assert.False(await SearchFileMenuSelection.CanElevateAsync(executable));
    }

    [Fact]
    public void ReopenedPaletteRejectsPreviousAsyncMenuResults()
    {
        var palette = new DeskBox.Views.SearchCommandPalette();
        int first = palette.Open();
        Assert.True(palette.IsCurrent(first));
        palette.Close();
        Assert.False(palette.IsCurrent(first));
        int second = palette.Open();
        Assert.False(palette.IsCurrent(first));
        Assert.True(palette.IsCurrent(second));
    }

    [Fact]
    public async Task MenuProbe_FreezesSelectionAndRechecksExistenceOnEachOpen()
    {
        var file = MakeFile("menu.txt");
        var folder = new SearchResultItem { Kind = SearchResultKind.Folder, Title = "Folder", DetailPath = _root.FullName };
        var input = new List<SearchResultItem> { file, folder };
        var pending = SearchFileMenuSelection.CreateAsync(input);
        input.Clear();
        var menu = await pending;
        Assert.NotNull(menu);
        Assert.Equal(new[] { file.DetailPath, folder.DetailPath }, menu.Paths);
        File.Delete(file.DetailPath!);
        Assert.Null(await SearchFileMenuSelection.CreateAsync([file, folder]));
        Assert.Null(await SearchFileMenuSelection.CreateAsync([new SearchResultItem
            { Kind = SearchResultKind.File, Title = "Wrong kind", DetailPath = folder.DetailPath }]));
    }

    [Fact]
    public void SameSelectionReadsLiveWidgetPreferencesAndShiftOnlyOverridesSingleItem()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var editor = new InteractionSettingsViewModel(new InteractionSettingsCoordinator(settings), key => key);
        var file = MakeFile("A.txt");
        var folder = new SearchResultItem { Kind = SearchResultKind.Folder, Title = "Folder", DetailPath = _root.FullName };
        var single = SearchFileMenuSelection.Create([file])!;
        var directory = SearchFileMenuSelection.Create([folder])!;
        var multiple = SearchFileMenuSelection.Create([file, folder])!;
        var widget = settings.Settings.FileWidget;

        Assert.False(single.UseSystemMenu(widget, false));
        Assert.True(single.UseSystemMenu(widget, true));
        Assert.True(directory.Files[0].IsFolder);
        editor.FileItemContextMenuEnabled = true;
        Assert.True(single.UseSystemMenu(widget, false));
        Assert.True(directory.UseSystemMenu(widget, false));
        Assert.False(multiple.UseSystemMenu(widget, true));
        Assert.False(multiple.UseSystemMenu(widget, false));
        Assert.Null(multiple.CommonParent);
    }

    [Fact]
    public void FileSelectionFreezesPathsAndNeverFollowsShortcutTargets()
    {
        var link = MakeFile("Alpha.LNK");
        var url = MakeFile("Beta.url");
        var file = MakeFile("Gamma.txt");
        var source = new List<SearchResultItem> { link, url, file };
        var selected = SearchFileMenuSelection.Create(source)!;
        source.Clear();
        Assert.Equal(new[] { link.DetailPath, url.DetailPath, file.DetailPath }, selected.Paths);
        Assert.Equal(_root.FullName, selected.CommonParent);
        Assert.All(selected.Files.Take(2), item =>
        {
            Assert.True(item.IsShortcut);
            Assert.Empty(item.TargetPath);
        });
        Assert.False(selected.Files[2].IsShortcut);
        Assert.Equal(file.DetailPath, selected.Files[2].TargetPath);
    }

    [Theory]
    [InlineData(SearchResultKind.Action)]
    [InlineData(SearchResultKind.Clipboard)]
    [InlineData(SearchResultKind.PackagedApp)]
    [InlineData(SearchResultKind.Todo)]
    [InlineData(SearchResultKind.QuickCapture)]
    public void MixedResultsNeverExposeShellCommandsEvenWithAFilePath(SearchResultKind kind)
    {
        var file = MakeFile("Real.txt");
        var other = new SearchResultItem { Kind = kind, Title = "Other", DetailPath = file.DetailPath };
        Assert.Null(SearchFileMenuSelection.Create([file, other]));
        Assert.Null(SearchFileMenuSelection.Create([other]));
        File.Delete(file.DetailPath!);
        Assert.Null(SearchFileMenuSelection.Create([file]));
    }

    [Fact]
    public void CreateShortcutUsesTheGridNamingAndCollisionRulesWithoutChangingSource()
    {
        var source = MakeFile("Test.url");
        const string content = "[InternetShortcut]\r\nURL=https://example.org/\r\n";
        File.WriteAllText(source.DetailPath!, content);
        var file = SearchFileMenuSelection.Create([source])!.Files[0];
        FileSurfaceContent.CreateShortcutNextToItem(file, "Shortcut");
        FileSurfaceContent.CreateShortcutNextToItem(file, "Shortcut");
        var copies = Directory.GetFiles(_root.FullName, "*.url");
        Assert.Equal(3, copies.Length);
        Assert.Contains(Path.Combine(_root.FullName, "Test - Shortcut.url"), copies);
        Assert.All(copies, path => Assert.Equal(content, File.ReadAllText(path)));
    }

    [Fact]
    public void ResultsAndSettingsUseTheSharedMenuAndPreserveSearchOnlyActions()
    {
        string Read(string path) => File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + path));
        string results = Read("Views/SearchPopupWindow.ResultsAndPreview.cs");
        string menu = Read("Views/SearchPopupWindow.FileMenu.cs");
        Assert.Contains("FileMenuPreferences.Read(settings)", results);
        Assert.Contains("FileItemMenuBuilder.CreateItemFlyout(", results);
        Assert.Contains("FileItemMenuBuilder.CreateMultiSelectionFlyout(", results);
        Assert.Contains("OpenSelectionAsync = () => OpenSelectedItemsWithGuardAsync(selection.Results)", menu);
        Assert.Contains("Search.Menu.AttachToTodo", results);
        Assert.Contains("Search.Menu.SaveToNote", results);
        Assert.Contains("_resultShellMenuOpen", Read("Views/SearchPopupWindow.CategoryTabs.cs"));
        Assert.Contains("await ShellContextMenuProxy.ShowAsync(", menu);
        Assert.Contains("Settings.Search.ResultMenu.Title", Read("Views/SettingsSections/SearchSettingsSection.xaml"));
        Assert.Contains("SettingsSectionNavigationRequestedEventArgs(\"FileMenuSettings\")",
            Read("Views/SettingsSections/SearchSettingsSection.xaml.cs"));
        Assert.Contains(SettingsSearchCatalog.Entries, entry => entry.SectionTag == "SearchSettings" &&
            entry.HeaderKey == "Settings.Search.ResultMenu.Title");
    }

    private SearchResultItem MakeFile(string name)
    {
        string path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, string.Empty);
        return new SearchResultItem { Kind = SearchResultKind.File, Title = name, DetailPath = path };
    }

    public void Dispose() => _root.Delete(recursive: true);
}
