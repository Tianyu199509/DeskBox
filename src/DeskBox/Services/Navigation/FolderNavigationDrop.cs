using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Transient, explicit directory destination. Never falls back to the surface path.</summary>
internal sealed partial class FolderNavigationDrop : WidgetItem
{
    private readonly string? _mapping;
    private readonly string _destination;

    internal FolderNavigationDrop(FolderLocation target, string? mapping)
    {
        _mapping = mapping;
        _destination = Path = target.Path;
        Name = target.Name;
        IsFolder = true;
    }

    // A path can disappear or a junction can change while a right-drop menu is open.
    internal bool IsAvailable(string? currentMapping) =>
        !string.IsNullOrWhiteSpace(_mapping) &&
        FolderNavigationPathPolicy.ArePathsEqual(_mapping, currentMapping) &&
        FolderNavigationPathPolicy.ArePathsEqual(Path, _destination) &&
        FolderNavigationPathPolicy.TryResolve(_destination, _mapping, null, out var resolved) &&
        FolderNavigationPathPolicy.ArePathsEqual(_destination, resolved.TargetPath);

    internal static bool IsStationary(int x, int y, int originX, int originY) =>
        Math.Abs((long)x - originX) < 6 && Math.Abs((long)y - originY) < 6;
}
