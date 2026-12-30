using System.Threading;
using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Settings-host app facade over the IPC pipe (batch 3c-2). Lifecycle and
/// window-opener members run in the main process; the cleanup schedulers are
/// no-ops in the host process (closing its window exits the process); the
/// display/screen-home events arrive as pushes.
/// </summary>
public sealed class RemoteSettingsAppActions : ISettingsAppActions
{
    private readonly SettingsIpcClient _client;
    private readonly uint _mainProcessId;

    public RemoteSettingsAppActions(
        SettingsIpcClient client,
        uint mainProcessId = 0,
        Func<Action, bool>? tryEnqueueOnUi = null)
    {
        _client = client;
        _mainProcessId = mainProcessId;
        _tryEnqueueOnUi = tryEnqueueOnUi;
        _client.EventReceived += OnEventReceived;
    }

    /// <summary>
    /// Marshals push-event raises off the pipe read-loop thread: display
    /// settings handlers build thread-affine DispatcherQueueTimers straight
    /// from these events. Injected (batch R11) so the facade stays free of
    /// global dispatcher access; a null injector raises inline (tests).
    /// </summary>
    private readonly Func<Action, bool>? _tryEnqueueOnUi;

    private void RaiseOnUi(Action raise)
    {
        if (_tryEnqueueOnUi is { } enqueue)
        {
            enqueue(raise);
        }
        else
        {
            raise();
        }
    }

    /// <summary>
    /// Window-opener senders grant the MAIN process the foreground right
    /// first: the host window is the foreground process, and a background
    /// process's SetForegroundWindow is refused by the OS — the opened
    /// onboarding/organization/release-notes window used to appear BEHIND
    /// the large settings window with nothing but a flashing taskbar button
    /// (batch R9).
    /// </summary>
    private void GrantMainProcessForegroundRight()
    {
        if (_mainProcessId == 0)
        {
            return;
        }

        try
        {
            Platform.Win32Helper.AllowSetForegroundWindow(_mainProcessId);
        }
        catch
        {
            // Best-effort: a refused grant only costs the focus race, never
            // the window itself.
        }
    }

    public event Action? DisplayTopologyChanged;

    public event Action? ScreenHomeChanged;

    public event Action? AutoStartStateChanged;

    private void OnEventReceived(string method, string? payload)
    {
        switch (method)
        {
            case SettingsIpcMethods.AppDisplayTopologyChanged:
                // Batch R11: raised on the pipe read-loop thread — the
                // display-settings section's handlers build a
                // DispatcherQueueTimer straight from this event, a
                // thread-affine WinRT object, so the un-marshalled raise
                // threw RPC_E_WRONG_THREAD and the external refresh died
                // silently.
                RaiseOnUi(() => DisplayTopologyChanged?.Invoke());
                break;
            case SettingsIpcMethods.AppScreenHomeChanged:
                RaiseOnUi(() => ScreenHomeChanged?.Invoke());
                break;
            case SettingsIpcMethods.AppAutoStartStateChanged:
                RaiseOnUi(() => AutoStartStateChanged?.Invoke());
                break;
        }
    }

    public Task ShutdownForRestartAsync() =>
        RequestVoidAsync(SettingsIpcMethods.AppShutdownForRestart);

    public Task ShutdownForUpdateAsync() =>
        RequestVoidAsync(SettingsIpcMethods.AppShutdownForUpdate);

    public AppRelaunchScheduleResult ScheduleRestartAfterCurrentProcessExit()
    {
        (bool ok, string? payload, _) = SettingsIpcShell.RequestSyncSafe(_client, SettingsIpcMethods.AppScheduleRestart);
        return ok && SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.AppRelaunchScheduleResult)
            is { } schedule
                ? schedule
                : new AppRelaunchScheduleResult(false, "schedule request failed");
    }

    public bool TryRelaunchAsExplorerUser(string arguments)
    {
        (bool ok, _, _) = SettingsIpcShell.RequestSyncSafe(
            _client,
            SettingsIpcMethods.AppRelaunchAsExplorerUser,
            arguments);
        return ok;
    }

    public void ShowOnboarding(bool resumeProgress = false)
    {
        // Fire-and-forget: the main process builds a heavy window; blocking
        // the host UI thread on that reads as a frozen settings page.
        GrantMainProcessForegroundRight();
        _ = RequestVoidAsync(SettingsIpcMethods.AppShowOnboarding, SettingsIpcPayload.EncodeBoolean(resumeProgress));
    }

    public void ShowDesktopOrganizationWindow(nint ownerWindowHandle = 0)
    {
        // Fire-and-forget on purpose: the main process builds a heavy window
        // and scans the desktop before this command would answer; blocking
        // the host UI thread on that reads as a frozen settings page.
        GrantMainProcessForegroundRight();
        _ = _client.RequestAsync(
            SettingsIpcMethods.AppShowDesktopOrgWindow,
            ((long)ownerWindowHandle).ToString());
    }

    public async Task<bool> RequestWidgetCreationAsync(bool mapFolder)
    {
        GrantMainProcessForegroundRight();
        (bool accepted, _, _) = await _client.RequestAsync(
            SettingsIpcMethods.AppRequestWidgetCreation, mapFolder ? "folder" : "file");
        return accepted;
    }

    public void OpenReleaseNotesWindow(
        AppUpdateManifest? manifest,
        string version,
        Func<CancellationToken, Task<AppUpdateManifest?>>? manifestLoader,
        nint ownerWindowHandle = 0)
    {
        // Fire-and-forget, same rationale as ShowOnboarding.
        GrantMainProcessForegroundRight();
        _ = RequestVoidAsync(
            SettingsIpcMethods.AppOpenReleaseNotes,
            SettingsIpcPayload.Encode(
                new SettingsIpcReleaseNotes(
                    manifest is null
                        ? null
                        : SettingsIpcPayload.Encode(manifest, SettingsIpcJsonContext.Default.AppUpdateManifest),
                    version,
                    AllowLazyFetch: manifestLoader is not null,
                    OwnerHwnd: ownerWindowHandle),
                SettingsIpcJsonContext.Default.SettingsIpcReleaseNotes));
    }

    // Fire-and-forget notifications (batch R10): these ride VM property
    // setters and restore-defaults chains that run on the UI thread. A
    // blocking roundtrip there parks the thread in the COM modal loop,
    // which stops pumping window messages — the window then ignores the
    // X button and WM_CLOSE while the awaited IPC never returns, wedging
    // the host for good (dump-proven on RestoreDefaultPreferencesAsync →
    // SetSnapEnabled, batch R10 acceptance). Nothing reads their outcome.
    public void UpdateTrayIcon() =>
        _ = NotifyWithoutBlockingAsync(
            SettingsIpcMethods.AppUpdateTrayIcon,
            payload: null,
            nameof(UpdateTrayIcon));

    public void SetSnapEnabled(bool value) =>
        _ = NotifyWithoutBlockingAsync(
            SettingsIpcMethods.AppSetSnapEnabled,
            SettingsIpcPayload.EncodeBoolean(value),
            nameof(SetSnapEnabled));

    public void SetSnapSpacingDips(double value) =>
        _ = NotifyWithoutBlockingAsync(
            SettingsIpcMethods.AppSetSnapSpacing,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            nameof(SetSnapSpacingDips));

    private Task NotifyWithoutBlockingAsync(string method, string? payload, string caller) =>
        SettingsIpcShell.NotifyWithoutBlockingAsync(_client, method, payload, caller);

    public void ScheduleLightMemoryCleanup()
    {
        // No-op in the host process: closing its window exits the process,
        // which releases everything the scheduler would reclaim.
    }

    public void ScheduleSettingsHiddenCleanup()
    {
        // No-op in the host process (see ScheduleLightMemoryCleanup).
    }

    // Band notifications stay fire-and-forget like the trio above: the
    // raise-band variant runs inside the host's pushed-event handler on
    // the UI thread, where a blocking roundtrip deadlocked against the
    // main process's concurrent push (dump-proven, batch R10).
    public void BringSettingsWindowToRaisedBand(nint windowHandle, string reason) =>
        _ = NotifyWithoutBlockingAsync(
            SettingsIpcMethods.AppRaiseBand,
            SettingsIpcPayload.Encode(
                new SettingsIpcStringPair(((long)windowHandle).ToString(), reason),
                SettingsIpcJsonContext.Default.SettingsIpcStringPair),
            nameof(BringSettingsWindowToRaisedBand));

    public void ReleaseRaisedBandGuest(nint windowHandle, string reason) =>
        _ = NotifyWithoutBlockingAsync(
            SettingsIpcMethods.AppReleaseBand,
            SettingsIpcPayload.Encode(
                new SettingsIpcStringPair(((long)windowHandle).ToString(), reason),
                SettingsIpcJsonContext.Default.SettingsIpcStringPair),
            nameof(ReleaseRaisedBandGuest));

    public bool HasManagedStorageDesktopShortcut()
    {
        (bool ok, string? payload, _) = SettingsIpcShell.RequestSyncSafe(_client, SettingsIpcMethods.AppHasShortcut);
        return ok && SettingsIpcPayload.DecodeBoolean(payload);
    }

    public async Task<bool> HasManagedStorageDesktopShortcutAsync()
    {
        (bool ok, string? payload, _) = await _client
            .RequestAsync(SettingsIpcMethods.AppHasShortcut)
            .ConfigureAwait(false);
        return ok && SettingsIpcPayload.DecodeBoolean(payload);
    }

    public async Task<bool> CreateManagedStorageDesktopShortcutAsync()
    {
        (bool ok, _, _) = await _client.RequestAsync(SettingsIpcMethods.AppCreateShortcut);
        return ok;
    }

    public async Task<bool> RemoveManagedStorageDesktopShortcutAsync()
    {
        (bool ok, _, _) = await _client.RequestAsync(SettingsIpcMethods.AppRemoveShortcut);
        return ok;
    }

    public Task SyncManagedStorageDesktopShortcutAsync(string oldRootPath) =>
        RequestVoidAsync(SettingsIpcMethods.AppSyncShortcut, oldRootPath);

    public Task<string> ExportDiagnosticBundleAsync(string destinationDirectory) =>
        ExportDiagnosticBundleAsync(destinationDirectory, includeStudioRecentContext: true);

    public async Task<string> ExportDiagnosticBundleAsync(
        string destinationDirectory,
        bool includeStudioRecentContext)
    {
        string wirePayload = includeStudioRecentContext
            ? destinationDirectory
            : SettingsIpcPayload.Encode(
                new SettingsIpcExportDiagnostics(destinationDirectory, IncludeStudioRecentContext: false),
                SettingsIpcJsonContext.Default.SettingsIpcExportDiagnostics);
        try
        {
            Task<(bool Ok, string? Payload, string? Error)> ipcTask = _client.RequestAsync(
                SettingsIpcMethods.AppExportDiagnostics,
                wirePayload);
            Task completed = await Task.WhenAny(ipcTask, Task.Delay(TimeSpan.FromSeconds(15)))
                .ConfigureAwait(false);
            if (ReferenceEquals(completed, ipcTask))
            {
                (bool ok, string? payload, string? error) = await ipcTask.ConfigureAwait(false);
                if (ok && !string.IsNullOrEmpty(payload))
                {
                    return payload;
                }

                App.Log($"[DiagnosticsBundle] Main IPC export failed ({error ?? "empty payload"}); exporting emergency host bundle.");
                return await new DeskBoxDiagnosticsBundleService()
                    .ExportEmergencyFromHostAsync(
                        destinationDirectory,
                        $"MainIpcFailed:{error ?? "empty"}",
                        includeStudioRecentContext: includeStudioRecentContext)
                    .ConfigureAwait(false);
            }

            App.Log("[DiagnosticsBundle] Main IPC export timed out after 15s; exporting emergency host bundle.");
            return await new DeskBoxDiagnosticsBundleService()
                .ExportEmergencyFromHostAsync(
                    destinationDirectory,
                    "MainIpcTimeout15s",
                    includeStudioRecentContext: includeStudioRecentContext)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.Log($"[DiagnosticsBundle] Main IPC export threw ({ex.Message}); exporting emergency host bundle.");
            return await new DeskBoxDiagnosticsBundleService()
                .ExportEmergencyFromHostAsync(
                    destinationDirectory,
                    $"MainIpcException:{ex.GetType().Name}",
                    includeStudioRecentContext: includeStudioRecentContext)
                .ConfigureAwait(false);
        }
    }

    public async Task<bool> UploadDiagnosticsForFeedbackAsync(long feedbackId, string tempDirectory)
    {
        // tempDirectory is ignored: the main side exports into its own
        // scratch directory (the host's temp path is unreachable there).
        (bool ok, _, _) = await _client.RequestAsync(
            SettingsIpcMethods.AppUploadDiagnostics,
            feedbackId.ToString());
        return ok;
    }

    public AppRuntimeHealthSnapshot? GetRuntimeHealthSnapshot()
    {
        (bool ok, string? payload, _) = SettingsIpcShell.RequestSyncSafe(_client, SettingsIpcMethods.AppRuntimeHealth);
        return ok
            ? SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.AppRuntimeHealthSnapshot)
            : null;
    }

    public Task ForceExternalStateRecoveryAsync() =>
        RequestVoidAsync(SettingsIpcMethods.AppForceExternalRecovery);

    public async Task<StartupOperationResult> GetAutoStartStatusAsync()
    {
        (bool ok, string? payload, string? error) = await _client.RequestAsync(
            SettingsIpcMethods.AppGetAutoStartStatus);
        return ok && SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.StartupOperationResult)
            is { } result
                ? result
                : new StartupOperationResult(
                    StartupRegistrationState.BlockedOrFailed,
                    error ?? "autostart status request failed");
    }

    public Task<StartupOperationResult> SetAutoStartEnabledAsync(bool enabled) =>
        UpdateAutoStartAsync(SettingsIpcMethods.AppSetAutoStartEnabled, SettingsIpcPayload.EncodeBoolean(enabled));

    public Task<StartupOperationResult> SetStartupPreferenceAsync(StartupPreference preference) =>
        UpdateAutoStartAsync(SettingsIpcMethods.AppSetStartupPreference, preference.ToString());

    public Task<StartupOperationResult> SwitchAutoStartInstallationAsync(string confirmedPath) =>
        UpdateAutoStartAsync(SettingsIpcMethods.AppSwitchAutoStartInstallation, confirmedPath);

    private async Task<StartupOperationResult> UpdateAutoStartAsync(string method, string value)
    {
        (bool ok, string? payload, string? error) = await _client.RequestAsync(method, value);
        return ok && SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.StartupOperationResult)
            is { } result
                ? result
                : new StartupOperationResult(
                    StartupRegistrationState.BlockedOrFailed,
                    error ?? "autostart update request failed");
    }

    public DragDropPermissionDiagnostic DiagnoseDragDropPermissions()
    {
        (bool ok, string? payload, _) = SettingsIpcShell.RequestSyncSafe(_client, SettingsIpcMethods.AppDiagnoseDragDrop);
        return SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.DragDropPermissionDiagnostic)
            ?? new DragDropPermissionDiagnostic(
                DragDropDiagnosticSeverity.Error,
                DragDropDiagnosticIssue.None,
                "Diagnose unavailable",
                "The main process did not answer the diagnose request.",
                "Unknown",
                "Unknown",
                "Unknown",
                "Unknown",
                "Unknown",
                "Unknown",
                false,
                false,
                false,
                false,
                false,
                false,
                false);
    }

    public DragDropPermissionRepairResult RepairDragDropPermissions()
    {
        (bool ok, string? payload, _) = SettingsIpcShell.RequestSyncSafe(_client, SettingsIpcMethods.AppRepairDragDrop);
        return SettingsIpcPayload.Decode(payload, SettingsIpcJsonContext.Default.DragDropPermissionRepairResult)
            ?? new DragDropPermissionRepairResult(false, false, 0, "repair request failed", false);
    }

    private Task RequestVoidAsync(string method, string? payload = null) =>
        SettingsIpcShell.RequestVoidAsync(_client, method, payload);
}
