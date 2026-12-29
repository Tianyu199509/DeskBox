namespace DeskBox.Contracts;

using System.Threading;
using DeskBox.Models;
using DeskBox.Services;

/// <summary>
/// Settings-side surface for app-shell operations: lifecycle (restart,
/// relaunch, shutdown), main-process window openers, tray/snap/raised-band
/// shell state, managed-storage desktop shortcut, diagnostics bundles, and
/// drag-drop permission diagnose/repair. Everything here must run in the
/// main process once the settings UI runs in its own process; the cleanup
/// schedulers degrade to no-ops there because closing the settings window
/// exits that process outright.
/// </summary>
public interface ISettingsAppActions
{
    /// <summary>Forwarded from the host: display topology changed (hot-plug, resolution).</summary>
    event Action? DisplayTopologyChanged;

    /// <summary>Forwarded from the host: the home screen changed.</summary>
    event Action? ScreenHomeChanged;

    /// <summary>Forwarded from the host: auto-start registration or status changed.</summary>
    event Action? AutoStartStateChanged;
    // ── Lifecycle ───────────────────────────────────────────────────

    Task ShutdownForRestartAsync();

    Task ShutdownForUpdateAsync();

    /// <summary>Schedules the app restart that outlives this process.</summary>
    AppRelaunchScheduleResult ScheduleRestartAfterCurrentProcessExit();

    /// <summary>
    /// Relaunches the app at Explorer integrity with the given appended
    /// arguments (drag-drop permission repair chain).
    /// </summary>
    bool TryRelaunchAsExplorerUser(string arguments);

    // ── Main-process window openers ─────────────────────────────────

    void ShowOnboarding(bool resumeProgress = false);

    void ShowDesktopOrganizationWindow(nint ownerWindowHandle = 0);

    /// <summary>True when the main process accepted the request, before any picker completes.</summary>
    Task<bool> RequestWidgetCreationAsync(bool mapFolder);

    void OpenReleaseNotesWindow(
        AppUpdateManifest? manifest,
        string version,
        Func<CancellationToken, Task<AppUpdateManifest?>>? manifestLoader,
        nint ownerWindowHandle = 0);

    Task<AppUpdateManifest?> FetchReleaseNotesManifestAsync(
        string version,
        CancellationToken cancellationToken) =>
        Task.FromResult<AppUpdateManifest?>(null);

    // ── Shell state ─────────────────────────────────────────────────

    void UpdateTrayIcon();

    void SetSnapEnabled(bool value);

    void SetSnapSpacingDips(double value);

    void BringSettingsWindowToRaisedBand(nint windowHandle, string reason);

    void ReleaseRaisedBandGuest(nint windowHandle, string reason);

    /// <summary>In-process memory hygiene after an appearance commit.</summary>
    void ScheduleLightMemoryCleanup();

    /// <summary>In-process memory hygiene after the window hides.</summary>
    void ScheduleSettingsHiddenCleanup();

    // ── Managed-storage desktop shortcut ────────────────────────────

    bool HasManagedStorageDesktopShortcut();

    Task<bool> HasManagedStorageDesktopShortcutAsync() =>
        Task.Run(HasManagedStorageDesktopShortcut);

    Task<bool> CreateManagedStorageDesktopShortcutAsync();

    Task<bool> RemoveManagedStorageDesktopShortcutAsync();

    Task SyncManagedStorageDesktopShortcutAsync(string oldRootPath);

    // ── Diagnostics ─────────────────────────────────────────────────

    /// <summary>Snapshot + bundle export; returns the archive path.</summary>
    Task<string> ExportDiagnosticBundleAsync(string destinationDirectory);

    /// <summary>Snapshot + bundle export with explicit Studio context toggle; returns the archive path.</summary>
    Task<string> ExportDiagnosticBundleAsync(
        string destinationDirectory,
        bool includeStudioRecentContext) =>
        ExportDiagnosticBundleAsync(destinationDirectory);

    /// <summary>Snapshot + bundle export + feedback upload.</summary>
    Task<bool> UploadDiagnosticsForFeedbackAsync(long feedbackId, string tempDirectory);

    AppRuntimeHealthSnapshot? GetRuntimeHealthSnapshot();

    Task ForceExternalStateRecoveryAsync();

    // ── Auto-start ──────────────────────────────────────────────────

    Task<StartupOperationResult> GetAutoStartStatusAsync();

    Task<StartupOperationResult> SetAutoStartEnabledAsync(bool enabled);

    Task<StartupOperationResult> SetStartupPreferenceAsync(StartupPreference preference);

    Task<StartupOperationResult> SwitchAutoStartInstallationAsync(string confirmedPath);

    // ── Drag-drop permissions ───────────────────────────────────────

    DragDropPermissionDiagnostic DiagnoseDragDropPermissions();

    DragDropPermissionRepairResult RepairDragDropPermissions();
}
