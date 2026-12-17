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

    internal static bool CanSelect(IReadOnlyList<SearchResultItem> items) =>
        items.Count > 0 && items.All(IsFileSystemCandidate);

    internal static async Task<SearchFileMenuSelection?> CreateAsync(IEnumerable<SearchResultItem> items)
    {
        SearchResultItem[] results = items.ToArray();
        return await CheckAsync(results) ? new SearchFileMenuSelection(results) : null;
    }

    // Keep result icons and WinUI objects on the dispatcher. Shortcuts and
    // command availability only need immutable path and kind snapshots.
    internal static Task<bool> CheckAsync(IReadOnlyList<SearchResultItem> items)
    {
        if (!CanSelect(items)) return Task.FromResult(false);
        var paths = items.Select(r => (r.Kind, Path: r.DetailPath!)).ToArray();
        string key = string.Join('\0', paths.Select(p => $"{p.Kind}:{p.Path}"));
        return MenuChecks.RunAsync(key, () => paths.All(p =>
            p.Kind == SearchResultKind.Folder ? Directory.Exists(p.Path) : File.Exists(p.Path)), false, 3000);
    }

    internal static bool MayElevate(SearchResultItem item) =>
        item.Kind == SearchResultKind.File && item.DetailPath is { Length: > 0 } path &&
        (ShortcutHelper.IsShellLinkPath(path) || ElevatedFileLauncher.ExecutableExtensions.Contains(Path.GetExtension(path)));

    internal static Task<bool> CanElevateAsync(SearchResultItem item) =>
        MayElevate(item) && item.DetailPath is { } path
            ? AdminChecks.RunAsync(path, () => ElevatedFileLauncher.CanRunAsAdministrator(path), false, 3000)
            : Task.FromResult(false);

    private static bool IsFileSystemCandidate(SearchResultItem item) =>
        item.Kind is SearchResultKind.File or SearchResultKind.Folder &&
        !string.IsNullOrWhiteSpace(item.DetailPath) && Path.IsPathFullyQualified(item.DetailPath);
}
