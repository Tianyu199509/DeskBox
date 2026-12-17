using DeskBox.Models;

namespace DeskBox.Services;

internal static class FileHistoryScope
{
    internal static bool Includes(OrganizationHistoryEntry entry, string widgetId, string? directory)
    {
        if (!entry.CanUndo || entry.IsFailed || entry.IsUndone || entry.Items.Count == 0 ||
            !string.Equals(widgetId, entry.WidgetId, StringComparison.Ordinal) ||
            entry.ActionType is not (OrganizationActionType.ManagedDrop or OrganizationActionType.MoveBackToDesktop))
            return false;
        // A batch is indivisible. Never let one matching item grant authority
        // to undo another widget's or a sibling directory's operations.
        return entry.Items.Any(item => !item.IsRestored) && entry.Items.Where(item => !item.IsRestored).All(item =>
            (string.IsNullOrEmpty(item.TargetWidgetId) || item.TargetWidgetId == widgetId) &&
            InFolder(entry.ActionType == OrganizationActionType.MoveBackToDesktop
                ? item.SourcePath : item.DestinationPath, directory));
    }

    internal static bool InFolder(string path, string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(path) &&
        FolderNavigationPathPolicy.ArePathsEqual(Path.GetDirectoryName(path), directory);
}

internal enum FolderEditKind { Layout, Move, Rename, Copy, Delete, Tags }

internal sealed record FolderEditToken(string Id, FolderEditKind Kind, DateTimeOffset Created, string Directory);
