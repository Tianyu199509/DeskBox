namespace DeskBox.Services;

using System.Threading;
using DeskBox.Contracts;
using DeskBox.Models;

/// <summary>
/// In-process default of <see cref="ISettingsAppActions"/>: the app-shell
/// facade. Holds the App instance injected at construction (never a global
/// lookup) and forwards every member to the same App surface the settings
/// window reached for inline before the facade.
/// </summary>
public sealed class InProcessSettingsAppActions : ISettingsAppActions
{
    private readonly App _app;
    private readonly LocalizationService _localizationService;
    private FeedbackService? _feedbackService;

    private FeedbackService FeedbackService => _feedbackService ??= new FeedbackService(
        localeProvider: () => _localizationService.CurrentCultureName);

    public InProcessSettingsAppActions(App app, LocalizationService localizationService)
    {
        _app = app;
        _localizationService = localizationService;
        // Forwarded eagerly for the facade's lifetime: the settings window is
        // the only consumer and re-subscribes per Loaded/Unloaded on the
        // facade event, not the App event.
        _app.DisplayTopologyChanged += OnDisplayTopologyChanged;
        _app.ScreenHomeChanged += OnScreenHomeChanged;
        StartupService.StateChanged += OnAutoStartStateChanged;
    }

    public event Action? DisplayTopologyChanged;

    public event Action? ScreenHomeChanged;

    public event Action? AutoStartStateChanged;

    private void OnDisplayTopologyChanged() => DisplayTopologyChanged?.Invoke();

    private void OnScreenHomeChanged() => ScreenHomeChanged?.Invoke();

    private void OnAutoStartStateChanged() => AutoStartStateChanged?.Invoke();

    public Task ShutdownForRestartAsync() => _app.ShutdownForRestartAsync();

    public Task ShutdownForUpdateAsync() => _app.ShutdownForUpdateAsync();

    public AppRelaunchScheduleResult ScheduleRestartAfterCurrentProcessExit() =>
        AppRelaunchService.ScheduleAfterCurrentProcessExit();

    public bool TryRelaunchAsExplorerUser(string arguments) =>
        DragDropPermissionService.TryRelaunchAsExplorerUser(
            NormalizeAwaitParentExitArguments(arguments, Environment.ProcessId));

    internal static string NormalizeAwaitParentExitArguments(string? arguments, int currentProcessId)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return string.Empty;
        }

        const string flag = "--await-parent-exit ";
        string trimmed = arguments.Trim();
        if (!trimmed.StartsWith(flag, StringComparison.Ordinal))
        {
            return trimmed;
        }

        string rest = trimmed[flag.Length..].TrimStart();
        int spaceIndex = rest.IndexOf(' ');
        string pidToken = spaceIndex >= 0 ? rest[..spaceIndex] : rest;
        if (!int.TryParse(pidToken, out _))
        {
            return trimmed;
        }

        string suffix = spaceIndex >= 0 ? rest[spaceIndex..] : string.Empty;
        return $"{flag}{currentProcessId}{suffix}";
    }

    public void ShowOnboarding(bool resumeProgress = false) =>
        _app.ShowOnboarding(resumeProgress);

    public void ShowDesktopOrganizationWindow(nint ownerWindowHandle = 0) =>
        _app.ShowDesktopOrganizationWindow((IntPtr)ownerWindowHandle);

    public Task<bool> RequestWidgetCreationAsync(bool mapFolder) =>
        Task.FromResult(_app.TryQueueSettingsWidgetCreation(mapFolder));

    public void OpenReleaseNotesWindow(
        AppUpdateManifest? manifest,
        string version,
        Func<CancellationToken, Task<AppUpdateManifest?>>? manifestLoader,
        nint ownerWindowHandle = 0) =>
        _app.OpenAppReleaseNotesWindow(
            manifest,
            version,
            manifestLoader,
            (IntPtr)ownerWindowHandle);

    public Task<AppUpdateManifest?> FetchReleaseNotesManifestAsync(
        string version,
        CancellationToken cancellationToken) =>
        _app.LoadReleaseNotesManifestForVersionAsync(version, cancellationToken);

    public void UpdateTrayIcon() => _app.UpdateTrayIcon();

    public void SetSnapEnabled(bool value) =>
        DeskBox.Platform.UiDispatch.RunOrDefer(() => _app.ResizeGuideOverlay.IsSnapEnabled = value);

    public void SetSnapSpacingDips(double value) =>
        DeskBox.Platform.UiDispatch.RunOrDefer(() => _app.ResizeGuideOverlay.SnapSpacingDips = value);

    public void BringSettingsWindowToRaisedBand(nint windowHandle, string reason) =>
        DeskBox.Platform.UiDispatch.RunOrDefer(
            () => _app.WidgetManager?.BringAuxiliaryWindowToFront((IntPtr)windowHandle, reason));

    public void ReleaseRaisedBandGuest(nint windowHandle, string reason) =>
        DeskBox.Platform.UiDispatch.RunOrDefer(
            () => _app.WidgetManager?.ReleaseRaisedBandGuest((IntPtr)windowHandle, reason));

    public void ScheduleLightMemoryCleanup() => App.ScheduleLightMemoryCleanup();

    public void ScheduleSettingsHiddenCleanup() =>
        App.ScheduleBackgroundMemoryCleanup("settings-hidden");

    public bool HasManagedStorageDesktopShortcut() =>
        _app.ManagedStorageDesktopShortcutService.HasShortcut();

    public Task<bool> CreateManagedStorageDesktopShortcutAsync() =>
        _app.ManagedStorageDesktopShortcutService.CreateAsync();

    public Task<bool> RemoveManagedStorageDesktopShortcutAsync() =>
        _app.ManagedStorageDesktopShortcutService.RemoveAsync();

    public Task SyncManagedStorageDesktopShortcutAsync(string oldRootPath) =>
        _app.ManagedStorageDesktopShortcutService.SyncAsync(oldRootPath);

    public Task<string> ExportDiagnosticBundleAsync(string destinationDirectory) =>
        ExportDiagnosticBundleAsync(destinationDirectory, includeStudioRecentContext: true);

    public async Task<string> ExportDiagnosticBundleAsync(
        string destinationDirectory,
        bool includeStudioRecentContext)
    {
        DeskBoxDiagnosticSnapshot snapshot = await _app.CreateDiagnosticSnapshotSafeAsync(TimeSpan.FromSeconds(2));
        return await _app.DiagnosticsBundleService.ExportAsync(
            destinationDirectory,
            snapshot,
            DeskBoxDataPathService.Current.LogFilePath,
            includeStudioRecentContext: includeStudioRecentContext);
    }

    public async Task<bool> UploadDiagnosticsForFeedbackAsync(long feedbackId, string tempDirectory)
    {
        string archivePath = await ExportDiagnosticBundleAsync(
            tempDirectory,
            includeStudioRecentContext: false);
        try
        {
            DeskBoxFeedbackDiagnosticsStatus status = await FeedbackService.UploadDiagnosticsAsync(
                feedbackId,
                archivePath,
                CancellationToken.None);
            return status == DeskBoxFeedbackDiagnosticsStatus.Uploaded;
        }
        finally
        {
            try { File.Delete(archivePath); }
            catch (Exception ex)
            {
                App.Log($"[Feedback] Temp diagnostics cleanup failed: {ex.Message}");
            }
        }
    }

    public AppRuntimeHealthSnapshot? GetRuntimeHealthSnapshot()
    {
        if (DeskBox.Platform.UiDispatch.HasAccess)
        {
            return _app.DiagnosticsService?.GetRuntimeHealthSnapshot(
                _app.EverythingSearchService,
                _app.WidgetManager?.GetFolderWatcherHealthSnapshots());
        }

        try
        {
            IReadOnlyList<FolderWatcherHealthSnapshot>? watcherSnapshots = DeskBox.Platform.UiDispatch
                .RunAsync(() => Task.FromResult<IReadOnlyList<FolderWatcherHealthSnapshot>?>(
                    _app.WidgetManager?.GetFolderWatcherHealthSnapshots()))
                .WaitAsync(TimeSpan.FromSeconds(2))
                .GetAwaiter()
                .GetResult();
            return _app.DiagnosticsService?.GetRuntimeHealthSnapshot(
                _app.EverythingSearchService,
                watcherSnapshots);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            return _app.DiagnosticsService?.GetRuntimeHealthSnapshot(
                _app.EverythingSearchService,
                null);
        }
    }

    public Task ForceExternalStateRecoveryAsync() =>
        DeskBox.Platform.UiDispatch.RunAsync(_app.ForceExternalStateRecoveryAsync);

    public Task<StartupOperationResult> GetAutoStartStatusAsync() =>
        _app.GetAutoStartStatusAsync();

    public Task<StartupOperationResult> SetAutoStartEnabledAsync(bool enabled) =>
        _app.SetAutoStartEnabledAsync(enabled);

    public Task<StartupOperationResult> SetStartupPreferenceAsync(StartupPreference preference) =>
        _app.SetStartupPreferenceAsync(preference);

    public Task<StartupOperationResult> SwitchAutoStartInstallationAsync(string confirmedPath) =>
        _app.SwitchAutoStartInstallationAsync(confirmedPath);

    public DragDropPermissionDiagnostic DiagnoseDragDropPermissions() =>
        DragDropPermissionService.Diagnose(_localizationService);

    public DragDropPermissionRepairResult RepairDragDropPermissions() =>
        DragDropPermissionService.Repair(_app.SettingsService);
}
