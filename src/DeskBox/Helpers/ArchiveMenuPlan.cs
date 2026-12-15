using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Helpers;

internal enum ArchiveAction
{
    Zip, Alternate, SeparateZip, CreateDialog,
    ExtractHere, ExtractNamed, ExtractTo
}

// A click operates on the exact selection used to build the menu, even if
// the folder watcher has since re-sorted the grid or changed the selection.
internal sealed record ArchiveMenuPlan(
    ArchiveTool Tool, string[] Paths, string[] Names, string Parent, bool Extract)
{
    internal string Key => Extract ? "Widget.ExtractAll" : "Widget.CompressTo";
    internal string Name => Paths.Length == 1 ? Names[0] : SafeName(Path.GetFileName(Parent));

    internal static ArchiveMenuPlan? Create(ArchiveTool? tool, IReadOnlyList<WidgetItem> items)
    {
        if (tool is null || items.Count == 0 || items.Any(item => item is WidgetStackItem ||
                string.IsNullOrWhiteSpace(item.Path) || !Path.IsPathFullyQualified(item.Path) ||
                NamespaceShortcutHelper.ResolveKind(item) != NamespaceShortcutKind.None))
            return null;

        string[] paths = items.Select(item => Path.TrimEndingDirectorySeparator(item.Path)).ToArray();
        string? parent = Path.GetDirectoryName(paths[0]);
        if (parent is null || paths.Any(path =>
                !string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase)))
            return null;
        bool extract = items.All(item => !item.IsFolder && !item.IsShortcut && IsArchive(item.Path));
        // No truncation and no response file controlled by a selected filename.
        if (!extract && paths.Sum(p => (long)p.Length + 3) + parent.Length + tool.Executable.Length > 31500)
            return null;

        string[] names = items.Select((item, i) => SafeName(item.IsFolder
            ? Path.GetFileName(paths[i]) : Path.GetFileNameWithoutExtension(paths[i]))).ToArray();
        return new(tool, paths, names, parent, extract);
    }

    private static string SafeName(string name)
    {
        string value = name.TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(value) ? "archive" : value;
    }

    internal static bool IsArchive(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz2" or
        ".xz" or ".txz" or ".cab" or ".iso";

    internal bool StillMatches(IReadOnlyList<WidgetItem> items) =>
        items.Count == Paths.Length && Paths.SequenceEqual(items.Select(i =>
            Path.TrimEndingDirectorySeparator(i.Path)), StringComparer.Ordinal);
}
