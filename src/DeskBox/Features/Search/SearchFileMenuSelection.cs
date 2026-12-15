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

    private static readonly BoundedPathProbe<bool> MenuChecks = new();
    private static readonly BoundedPathProbe<bool> AdminChecks = new();

    // Only strings and result kinds cross to the worker. WidgetItem/Icon
    // construction must stay on the originating dispatcher.
    internal static async Task<SearchFileMenuSelection?> CreateAsync(IEnumerable<SearchResultItem> items)
    {
        SearchResultItem[] results = items.ToArray();
        if (results.Length == 0 || !results.All(IsFileSystemCandidate)) return null;
        var paths = results.Select(r => (r.Kind, Path: r.DetailPath!)).ToArray();
        string key = string.Join('\0', paths.Select(p => $"{p.Kind}:{p.Path}"));
        bool available = await MenuChecks.RunAsync(key, () =>
            paths.All(p => Exists(p.Kind, p.Path)), false, 3000);
        return available ? new SearchFileMenuSelection(results) : null;
    }

    internal static Task<bool> CanElevateAsync(SearchResultItem item) =>
        item.Kind == SearchResultKind.File && item.DetailPath is { Length: > 0 } path
            ? AdminChecks.RunAsync(path, () => ElevatedFileLauncher.CanRunAsAdministrator(path), false, 3000)
            : Task.FromResult(false);

    internal static SearchFileMenuSelection? Create(IEnumerable<SearchResultItem> items)
    {
        SearchResultItem[] results = items.ToArray();
        return results.Length > 0 && results.All(r => IsFileSystemCandidate(r) && Exists(r.Kind, r.DetailPath!))
            ? new SearchFileMenuSelection(results)
            : null;
    }

    private static bool IsFileSystemCandidate(SearchResultItem item) =>
        item.Kind is SearchResultKind.File or SearchResultKind.Folder &&
        !string.IsNullOrWhiteSpace(item.DetailPath) && Path.IsPathFullyQualified(item.DetailPath);

    private static bool Exists(SearchResultKind kind, string path) =>
        kind == SearchResultKind.Folder ? Directory.Exists(path) : File.Exists(path);
}
