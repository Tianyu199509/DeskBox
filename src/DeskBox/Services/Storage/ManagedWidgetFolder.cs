using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services.Storage;

/// <summary>Default storage names are independent of UI language and widget titles.</summary>
internal static class ManagedWidgetFolder
{
    private const string BaseName = "deskbox";
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    internal static DirectoryInfo Create(string root, WidgetLayoutSettingsSlice layout)
    {
        Directory.CreateDirectory(root);
        foreach (string name in AvailableNames(root, layout))
        {
            var folder = new DirectoryInfo(Path.Combine(root, name));
            // A competing create must not turn an unrelated folder into a managed one.
            if (Kernel32NativeMethods.CreateDirectory(StorageMigrationNativeMethods.Extended(folder.FullName), 0))
            {
                ManagedStorageOwnershipFileOps.RegisterManagedFolders(
                    root, [name], ManagedStorageMigrationService.TemporaryFolderName);
                return folder;
            }

            int error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorAlreadyExists or ErrorFileExists))
            {
                throw new IOException($"Could not create '{folder.FullName}'.", new Win32Exception(error));
            }
        }

        throw new IOException($"No available widget folder in '{root}'.");
    }

    internal static string GetPreviewName(string root, WidgetLayoutSettingsSlice layout)
    {
        var existing = layout.Widgets.FirstOrDefault(widget =>
            widget.WidgetKind == WidgetKind.File && widget.FollowsDefaultStoragePath &&
            !layout.DeletedWidgetIds.Contains(widget.Id) &&
            ManagedStoragePathService.IsDirectChildOfRoot(widget.MappedFolderPath, root));
        return existing is null
            ? AvailableNames(root, layout).First()
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(existing.MappedFolderPath!));
    }

    internal static IEnumerable<string> AvailableNames(string root, WidgetLayoutSettingsSlice layout)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var widget in layout.Widgets.Where(widget => widget.WidgetKind == WidgetKind.File))
        {
            if (widget.FollowsDefaultStoragePath && !string.IsNullOrWhiteSpace(widget.ManagedFolderName))
                reserved.Add(widget.ManagedFolderName);
            if (ManagedStoragePathService.IsDirectChildOfRoot(widget.MappedFolderPath, root))
                reserved.Add(Path.GetFileName(Path.TrimEndingDirectorySeparator(widget.MappedFolderPath!)));
        }

        for (int index = 1; index < int.MaxValue; index++)
        {
            string name = index == 1 ? BaseName : BaseName + index.ToString(CultureInfo.InvariantCulture);
            if (!reserved.Contains(name) && !Path.Exists(Path.Combine(root, name)))
                yield return name;
        }
    }
}
