using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services.DragDrop;

// The native source augments the Move setting on Windows 10. In every other
// mode the original WinUI source remains the only owner of the gesture.
internal static class Win10FileDragPolicy
{
    internal const int SelectionLimit = 256;

    internal static bool Enabled => Supported(WindowsCompatibilityService.OsBuild);

    internal static bool Supported(int build) =>
        build >= 19041 && build < WindowsCompatibilityService.Windows11Build;

    internal static bool IsPromotedContact(nuint extra) =>
        (extra & 0xFFFFFF00u) == 0xFF515700u;

    internal static bool IsMousePress(uint device, nuint extra, int digitizer, bool mousePointer)
    {
        if (IsPromotedContact(extra)) return false;
        // IMDT_MOUSE / IMDT_TOUCHPAD. Do not treat a reported touch/pen
        // as a mouse just because a mouse happens to be present too.
        return device switch
        {
            2 or 16 => true,
            0 => mousePointer || (digitizer & 15) == 0,
            _ => false
        };
    }

    // A Ctrl override requested before the drag begins cannot become an
    // implicit move if the button or modifier goes up during preparation.
    internal static uint AllowedEffects(bool control) => control ? 1u : 3u;

    internal static bool StayedOnRow(Windows.Foundation.Point point, double width, double height) =>
        point.X >= 0 && point.X < width && point.Y >= 0 && point.Y < height;

    // An HWND clip is half open. The first excluded pixel is ceil(end),
    // not floor(end), at fractional DPI. Use the same rule for the viewport.
    internal static int PixelBoundary(double dip, double scale) => checked((int)Math.Ceiling(dip * scale));

    // A destructive effect requires a known file manager. This check can veto
    // a transfer but it can neither invent a Drop nor delete a source.
    internal static bool CanDeliver(uint allowed, uint feedback, uint keys, OutboundMoveTargetTrust trust)
    {
        uint operation = feedback & 7;
        if (allowed is not (1 or 3) || operation == 0 || (operation & ~allowed) != 0) return false;
        if ((keys & 8) != 0 && operation != 1) return false;
        return operation == 1 || (allowed == 3 && operation is 2 or 3 &&
            trust is OutboundMoveTargetTrust.DesktopOrDeskBox or OutboundMoveTargetTrust.ExplorerFolderWindow);
    }

    internal static bool Eligible(string action, bool elevated, bool mouse, bool popover, bool busy,
        bool stack, bool blockedOrigin, bool knownPaths) =>
        !elevated && mouse && !popover && !busy && !stack && !blockedOrigin && knownPaths &&
        string.Equals(action, SettingsService.ManagedDragOutActionMove, StringComparison.Ordinal);

    internal static bool CanResume(int armed, int current, nint initialOwner, nint owner,
        string? initialFolder, string? folder, bool disposed, bool down, bool escaped) =>
        armed == current && initialOwner != 0 && initialOwner == owner &&
        string.Equals(initialFolder, folder, StringComparison.OrdinalIgnoreCase) &&
        !disposed && down && !escaped;

    // No filesystem calls on the layout or hit-test path.
    internal static bool LocalForm(string? path) =>
        path is { Length: >= 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
        path[2] == '\\' && path.AsSpan(2).IndexOfAny(':', '/', '\0') < 0;

    internal static bool Matches(string? path, string directory)
    {
        if (!LocalForm(path) || !LocalForm(directory)) return false;
        var span = path.AsSpan();
        var name = Path.GetFileName(span);
        return name.Length != 0 && name[^1] is not ('.' or ' ') &&
            Path.GetDirectoryName(span).Equals(Path.TrimEndingDirectorySeparator(directory.AsSpan()),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SameFolder(string? folder, IReadOnlyList<string> paths)
    {
        if (!LocalForm(folder) || paths.Count is < 1 or > SelectionLimit) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string path in paths)
                if (!Matches(path, folder!) || !seen.Add(path) ||
                    !Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    // All classification that probes a drive, registry or file runs away from
    // layout/hit testing. A warm verdict only decides who handles the press;
    // it never authorizes a drop or substitutes for a fresh identity check.
    internal static bool CanUseFolder(string folder)
    {
        if (!LocalForm(folder)) return false;
        try
        {
            return new DriveInfo(folder[..3]).DriveType == DriveType.Fixed &&
                DesktopOutboundDropCoordinator.IsConfirmedLocalSource(folder) &&
                Directory.Exists(folder) &&
                !FileItemDragPackage.IsProtectedCopyOnlySource([folder]) &&
                !FileItemDragPackage.IsDefaultCopySpecialMediaSource([folder]);
        }
        catch (Exception) { return false; }
    }

    internal static bool CanUseItem(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                return false;
            string[] candidate = [path];
            return !FileItemDragPackage.ContainsAppExecutionAliasSource(candidate) &&
                !FileItemDragPackage.IsProtectedCopyOnlySource(candidate) &&
                !FileItemDragPackage.IsDefaultCopySpecialMediaSource(candidate);
        }
        catch (Exception) { return false; }
    }

    internal static bool NormalSelection(IReadOnlyList<string> paths, string folder)
    {
        if (!SameFolder(folder, paths) || !CanUseFolder(folder)) return false;
        try
        {
            foreach (string path in paths)
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    return false;
            return !FileItemDragPackage.ContainsAppExecutionAliasSource(paths) &&
                !FileItemDragPackage.IsProtectedCopyOnlySource(paths) &&
                !FileItemDragPackage.IsDefaultCopySpecialMediaSource(paths);
        }
        catch (Exception) { return false; }
    }
}
