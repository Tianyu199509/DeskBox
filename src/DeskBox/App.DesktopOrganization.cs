using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.DesktopOrganization;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private DesktopOrganizationWindow? _desktopOrganizationWindow;

    private void HandleDesktopOrganizationNotificationActivation(
        IReadOnlyDictionary<string, string> notificationArguments)
    {
        if (notificationArguments.TryGetValue("action", out string? action) &&
            notificationArguments.TryGetValue("historyId", out string? historyId) &&
            !string.IsNullOrWhiteSpace(historyId))
        {
            if (string.Equals(action, "undo", StringComparison.OrdinalIgnoreCase))
            {
                _ = UndoDesktopOrganizationFromNotificationAsync(historyId);
                return;
            }

            if (string.Equals(action, "clean-public-shortcut", StringComparison.OrdinalIgnoreCase))
            {
                _ = CleanupPublicDesktopShortcutFromNotificationAsync(historyId);
                return;
            }
        }

        _ = RaiseTrayWidgetsAsync();
    }

    private void ShowDesktopShortcutAutoUpdateNotification(
        DesktopShortcutAutoUpdateCompleted completed)
    {
        if (UiDispatcherQueue is { HasThreadAccess: false } dispatcherQueue)
        {
            dispatcherQueue.TryEnqueue(() =>
                ShowDesktopShortcutAutoUpdateNotification(completed));
            return;
        }

        if (LocalizationService is null || IsShuttingDown)
        {
            return;
        }

        string title = LocalizationService.T("DesktopOrganization.ShortcutUpdate.Notification.Title");
        string body = completed.RequiresPublicDesktopCleanup
            ? LocalizationService.Format(
                "DesktopOrganization.ShortcutUpdate.Notification.Body.PublicCleanupNeeded",
                completed.ShortcutDisplayName,
                completed.PrimaryWidgetName)
            : completed.UpdatedWidgetCount > 1
                ? LocalizationService.Format(
                    "DesktopOrganization.ShortcutUpdate.Notification.Body.Multiple",
                    completed.ShortcutDisplayName,
                    completed.UpdatedWidgetCount)
                : LocalizationService.Format(
                    "DesktopOrganization.ShortcutUpdate.Notification.Body.Single",
                    completed.ShortcutDisplayName,
                    completed.PrimaryWidgetName);

        var actions = new List<NativeAppNotificationAction>(2)
        {
            new(
                LocalizationService.T("DesktopOrganization.Notification.Undo"),
                new Dictionary<string, string>
                {
                    ["type"] = "desktop-organization",
                    ["action"] = "undo",
                    ["historyId"] = completed.HistoryId
                })
        };

        if (completed.RequiresPublicDesktopCleanup)
        {
            actions.Add(new NativeAppNotificationAction(
                LocalizationService.T("DesktopOrganization.ShortcutUpdate.Notification.CleanPublic"),
                new Dictionary<string, string>
                {
                    ["type"] = "desktop-organization",
                    ["action"] = "clean-public-shortcut",
                    ["historyId"] = completed.HistoryId
                }));
        }

        string tagSuffix = completed.HistoryId.Length > 8
            ? completed.HistoryId[..8]
            : completed.HistoryId;
        string notificationTag = $"sc-upd-{tagSuffix}";

        if (_nativeNotificationService?.TryShow(
                title,
                body,
                new Dictionary<string, string>
                {
                    ["type"] = "desktop-organization",
                    ["historyId"] = completed.HistoryId
                },
                actions,
                options: new NativeAppNotificationOptions(
                    Tag: notificationTag,
                    Group: DesktopOrganizationNotificationGroup)) != true &&
            _trayHost is { IsCreated: true })
        {
            try
            {
                _trayHost.ShowNotification(
                    title,
                    body,
                    TrayBalloonIconKind.Info,
                    customIconHandle: null,
                    largeIcon: true,
                    sound: false,
                    respectQuietTime: true,
                    realtime: false,
                    timeout: TimeSpan.FromSeconds(8));
            }
            catch (Exception ex)
            {
                Log($"[DesktopShortcutAutoUpdate] Tray notification failed: {ex.Message}");
            }
        }
    }

    private async Task CleanupPublicDesktopShortcutFromNotificationAsync(string historyId)
    {
        try
        {
            OrganizationHistoryEntry? history = SettingsService.OrganizationHistory.Entries
                .FirstOrDefault(entry =>
                    string.Equals(entry.Id, historyId, StringComparison.Ordinal) &&
                    string.Equals(entry.ActionType, OrganizationActionType.ShortcutAutoUpdate, StringComparison.Ordinal) &&
                    !entry.IsUndone);
            string? sourcePath = history?.Items.FirstOrDefault()?.SourcePath;
            if (string.IsNullOrWhiteSpace(sourcePath) ||
                !File.Exists(sourcePath) ||
                !DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(sourcePath))
            {
                return;
            }

            IntPtr ownerHwnd = TrayHostWindowHandle;
            if (ownerHwnd == IntPtr.Zero)
            {
                ownerHwnd = Win32Helper.GetForegroundWindow();
            }

            if (ownerHwnd == IntPtr.Zero)
            {
                // Non-zero sentinel activates interactive FOFX_SHOWELEVATIONPROMPT
                // while SanitizeShellOwnerWindow safely passes IntPtr.Zero to SetOwnerWindow.
                ownerHwnd = new IntPtr(-1);
            }

            if (FileService is not null)
            {
                await FileService.DeleteEntriesWithShellAsync(
                    [sourcePath],
                    recycle: true,
                    ownerHandle: ownerHwnd,
                    onOutcome: null);
                if (!File.Exists(sourcePath) && OrganizerService is not null)
                {
                    await OrganizerService.ShortcutAutoUpdate.MarkDesktopSourceRemovedAsync(history!.Id);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[DesktopShortcutAutoUpdate] Public desktop cleanup failed: {ex}");
        }
    }

    public DesktopOrganizationWindow ShowDesktopOrganizationWindow(IntPtr ownerHwnd = default)
    {
        CancelBackgroundMemoryCleanup();
        if (_desktopOrganizationWindow is null)
        {
            EnsureXamlLoopLifelineIfNoOtherWindows();
            var window = new DesktopOrganizationWindow();
            _desktopOrganizationWindow = window;
            ThemeService.TrackWindow(window);
            window.OrganizationCompleted += DesktopOrganizationWindow_StateChanged;
            window.OrganizationUndone += DesktopOrganizationWindow_StateChanged;
            window.Closed += DesktopOrganizationWindow_Closed;
        }

        if (ownerHwnd != IntPtr.Zero)
        {
            _desktopOrganizationWindow.SetOwner(ownerHwnd);
        }

        _desktopOrganizationWindow.ShowWindow();
        return _desktopOrganizationWindow;
    }

    private void DesktopOrganizationWindow_StateChanged(object? sender, EventArgs e)
    {
        // Deep review R13-2 (D8 census): the smoke-harness branch was never
        // consumed (no smoke drives the desktop-organization window) and
        // the retail push no-ops safely without the IPC server.
        _inProcessFallbackSettingsWindow?.RefreshDesktopOrganizationState();
        _ = PushSettingsIpcEventAsync(SettingsIpcMethods.HostDesktopOrgRefresh, null);
    }

    private void DesktopOrganizationWindow_Closed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        if (sender is not DesktopOrganizationWindow window)
        {
            return;
        }

        window.OrganizationCompleted -= DesktopOrganizationWindow_StateChanged;
        window.OrganizationUndone -= DesktopOrganizationWindow_StateChanged;
        window.Closed -= DesktopOrganizationWindow_Closed;
        if (ReferenceEquals(_desktopOrganizationWindow, window))
        {
            _desktopOrganizationWindow = null;
        }

#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
        RefreshInProcessSettingsDesktopOrganizationForSmoke();
#endif
        _inProcessFallbackSettingsWindow?.RefreshDesktopOrganizationState();
        _ = PushSettingsIpcEventAsync(SettingsIpcMethods.HostDesktopOrgRefresh, null);
        ScheduleLightMemoryCleanup(completedHeavyOperation: true);
        ScheduleBackgroundMemoryCleanup("desktop-organization-closed");
    }
}
