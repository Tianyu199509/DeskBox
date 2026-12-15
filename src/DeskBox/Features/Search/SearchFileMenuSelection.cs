using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Features.Search;

/// <summary>Freeze the right-click selection so a provider refresh cannot retarget an open menu.</summary>
internal sealed class SearchFileMenuSelection
{
    private SearchFileMenuSelection(SearchResultItem[] results)
    {
        Results = results;
        Files = results.Select(result =>
        {
            var path = result.DetailPath!;
            bool folder = result.Kind == SearchResultKind.Folder;
            bool shortcut = !folder && ShortcutHelper.IsShortcutPath(path);
            return new WidgetItem
            {
                Name = result.Title,
                Path = path,
                TargetPath = shortcut ? string.Empty : path,
                IsFolder = folder,
                IsShortcut = shortcut,
                Icon = result.Icon as BitmapImage
            };
        }).ToArray();
        Paths = Files.Select(file => file.Path).ToArray();
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Paths[0]));
        if (!string.IsNullOrEmpty(parent) && Paths.All(path =>
                string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)),
                    parent, StringComparison.OrdinalIgnoreCase)))
        {
            CommonParent = parent;
        }
    }

    internal SearchResultItem[] Results { get; }
    internal WidgetItem[] Files { get; }
    internal string[] Paths { get; }
    internal string? CommonParent { get; }
    internal bool UseSystemMenu(FileWidgetSettingsSlice fileWidget, bool shiftPressed) =>
        Files.Length == 1 && (fileWidget.FileItemSystemContextMenuEnabled || shiftPressed);

    internal static SearchFileMenuSelection? Create(IEnumerable<SearchResultItem> items)
    {
        SearchResultItem[] results = items.ToArray();
        return results.Length > 0 && results.All(IsExistingFileSystemItem)
            ? new SearchFileMenuSelection(results)
            : null;
    }

    private static bool IsExistingFileSystemItem(SearchResultItem item) =>
        !string.IsNullOrWhiteSpace(item.DetailPath) &&
        Path.IsPathFullyQualified(item.DetailPath) &&
        (item.Kind switch
        {
            SearchResultKind.File => File.Exists(item.DetailPath),
            SearchResultKind.Folder => Directory.Exists(item.DetailPath),
            _ => false
        });
}
