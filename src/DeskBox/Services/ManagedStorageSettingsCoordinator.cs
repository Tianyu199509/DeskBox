using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Settings writer for managed-storage preferences. Existing-data migrations
/// commit the root and widget mappings through the verified migration transaction;
/// the settings window only re-projects that committed value. SetDefaultRootPath
/// remains available for preference-only callers and initial configuration.
/// </summary>
public sealed class ManagedStorageSettingsCoordinator : IManagedStorageSettings
{
    private readonly SettingsService _settings;
    private bool _stopped;

    internal bool IsStopped => _stopped;

    public ManagedStorageSettingsCoordinator(SettingsService settings)
    {
        _settings = settings;
    }

    public ManagedStoragePresentationSettings ReadManagedStoragePresentation()
    {
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        return new ManagedStoragePresentationSettings(
            NormalizeDropAction(fileWidget.ManagedDropAction),
            NormalizeDropAction(fileWidget.ManagedDragOutAction),
            fileWidget.DragOutModifierTipEnabled,
            fileWidget.DragOutResultHintEnabled,
            SettingsService.NormalizeManagedStorageRootPath(
                fileWidget.DefaultManagedStorageRootPath));
    }

    public string ReadDefaultRootPath() =>
        _settings.Settings.FileWidget.DefaultManagedStorageRootPath;

    public string SetDefaultRootPath(string path)
    {
        ThrowIfStopped();
        string normalizedPath = SettingsService.NormalizeManagedStorageRootPath(path);
        _settings.Settings.FileWidget.DefaultManagedStorageRootPath = normalizedPath;
        _settings.SaveDebounced();
        return normalizedPath;
    }

    public bool SetManagedDropAction(string? action)
    {
        ThrowIfStopped();
        string normalized = NormalizeDropAction(action);
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        bool dropSame = string.Equals(
            fileWidget.ManagedDropAction,
            normalized,
            StringComparison.Ordinal);
        bool dragOutSame = string.Equals(
            fileWidget.ManagedDragOutAction,
            normalized,
            StringComparison.Ordinal);
        if (dropSame && dragOutSame)
        {
            return false;
        }

        fileWidget.ManagedDropAction = normalized;
        fileWidget.ManagedDragOutAction = normalized;
        _settings.SaveDebounced();
        return true;
    }

    public bool SetManagedDragOutAction(string? action)
    {
        ThrowIfStopped();
        string normalized = NormalizeDropAction(action);
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        if (string.Equals(
                fileWidget.ManagedDragOutAction,
                normalized,
                StringComparison.Ordinal))
        {
            return false;
        }

        fileWidget.ManagedDragOutAction = normalized;
        _settings.SaveDebounced();
        return true;
    }

    public bool SetDragOutModifierTipEnabled(bool enabled)
    {
        ThrowIfStopped();
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        if (fileWidget.DragOutModifierTipEnabled == enabled)
        {
            return false;
        }

        fileWidget.DragOutModifierTipEnabled = enabled;
        if (enabled)
        {
            DesktopToastHudService.ClearDismissedHints(_settings.DataDirectoryPath);
        }

        _settings.SaveDebounced();
        return true;
    }

    public bool SetDragOutResultHintEnabled(bool enabled)
    {
        ThrowIfStopped();
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        if (fileWidget.DragOutResultHintEnabled == enabled)
        {
            return false;
        }

        fileWidget.DragOutResultHintEnabled = enabled;
        if (enabled)
        {
            DesktopToastHudService.ClearDismissedHints(_settings.DataDirectoryPath);
        }

        _settings.SaveDebounced();
        return true;
    }

    public bool ReadSyncMappedWidgetShortcuts() =>
        _settings.Settings.FileWidget.SyncMappedWidgetShortcuts;

    public bool SetSyncMappedWidgetShortcuts(bool enabled)
    {
        ThrowIfStopped();
        return _settings.UpdateManagedStoragePreferences(sync: enabled);
    }

    public string ReadEffectiveCustomWidgetExportRootPath() =>
        SettingsService.NormalizeCustomWidgetExportRootPath(
            _settings.Settings.FileWidget.CustomWidgetExportRootPath);

    public bool IsCustomWidgetExportRootCustomized() =>
        !string.IsNullOrWhiteSpace(_settings.Settings.FileWidget.CustomWidgetExportRootPath);

    public string SetCustomWidgetExportRootPath(string? path)
    {
        ThrowIfStopped();
        string defaultPath = SettingsService.GetDefaultCustomWidgetExportRootPath();
        string normalized = string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : SettingsService.NormalizeCustomWidgetExportRootPath(path);
        if (!string.IsNullOrEmpty(normalized) &&
            string.Equals(
                Path.TrimEndingDirectorySeparator(normalized),
                Path.TrimEndingDirectorySeparator(defaultPath),
                StringComparison.OrdinalIgnoreCase))
        {
            // Resolution also returns the default for an unsupported path.
            // Only an actual choice of the default may clear a prior root.
            string candidate = Environment.ExpandEnvironmentVariables(path!.Trim());
            if (!Path.IsPathFullyQualified(candidate) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(candidate),
                    Path.TrimEndingDirectorySeparator(defaultPath), StringComparison.OrdinalIgnoreCase))
            {
                _settings.ReportPersistenceFailure(new("export-root",
                    "The selected export folder is unsupported.", DateTimeOffset.UtcNow));
                return ReadEffectiveCustomWidgetExportRootPath();
            }
            normalized = string.Empty;
        }

        _settings.UpdateManagedStoragePreferences(exportRoot: normalized);
        return ReadEffectiveCustomWidgetExportRootPath();
    }

    private static string NormalizeDropAction(string? action) => action switch
    {
        ManagedDropActions.Copy => ManagedDropActions.Copy,
        ManagedDropActions.FollowWindows => ManagedDropActions.FollowWindows,
        _ => ManagedDropActions.Move
    };

    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(_stopped, this);

    internal void Stop() => _stopped = true;
}
