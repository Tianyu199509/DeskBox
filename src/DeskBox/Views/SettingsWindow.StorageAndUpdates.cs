using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices;
using Windows.System;
using WinRT.Interop;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private bool _isStorageMigrationFlowOpen;
    private bool _isStorageMigrationRunning;

    private async Task ChangeManagedStoragePathAsync()
    {
        if (_isStorageMigrationFlowOpen)
        {
            return;
        }

        _isStorageMigrationFlowOpen = true;
        try
        {
            while (true)
            {
                if (SettingsRoot.XamlRoot is null)
                {
                    return;
                }

                string? folderPath = await FolderPickerService.PickFolderAsync(_hWnd);
                if (string.IsNullOrWhiteSpace(folderPath) || _isClosed || SettingsRoot.XamlRoot is null)
                {
                    return;
                }

                string scopedPath = ManagedStoragePathService.ResolvePickedStorageRootPath(
                    folderPath,
                    ManagedStorageMigrationService.TemporaryFolderName);
                string normalizedPath = SettingsService.NormalizeManagedStorageRootPath(scopedPath);
                if (string.Equals(normalizedPath, ViewModel.ManagedStorageRootPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // The desktop organizer sweeps the desktop on every run; a
                // storage root there (or containing Desktop) would re-ingest its
                // own managed folders, so the choice is rejected before any
                // migration is offered.
                if (ManagedStoragePathService.OverlapsDesktop(normalizedPath))
                {
                    await ShowManagedStorageDesktopOverlapDialogAsync();
                    continue;
                }

                var (isSlotValid, _) = await ValidateNonAppDataSlotAndShowErrorAsync(
                    StoragePathSlot.FileWidgetStorage,
                    normalizedPath);
                if (!isSlotValid)
                {
                    continue;
                }

                if (!_widgetActions.IsHostAvailable) return;

                // Fast path: 0 files and no kept orphan folders → instant switch + concise notice.
                try
                {
                    ManagedStorageMigrationResult? emptySwitch =
                        await _widgetActions.TrySwitchEmptyManagedStorageRootAsync(normalizedPath, CancellationToken.None);
                    if (emptySwitch is not null)
                    {
                        ViewModel.UpdateManagedStorageRootPath(emptySwitch.NewRootPath);
                        RefreshManagedStoragePathWarning();
                        RefreshStorageOverviewCards();
                        _ = RefreshQuickAccessAndOrphansAfterMigrationAsync();
                        if (SettingsRoot.XamlRoot is not null)
                        {
                            await ManagedStorageMigrationDialog.ShowEmptySwitchSuccessAsync(
                                SettingsRoot.XamlRoot, _localizationService, emptySwitch.NewRootPath);
                        }
                        return;
                    }
                }
                catch (Exception ex)
                {
                    // Let ConfirmAsync render the structured preview error card & exact blocking path.
                    App.Log($"[ManagedStorageMigration] Empty-switch precheck fell through to confirm dialog: {ex.Message}");
                }

                var confirm = await ManagedStorageMigrationDialog.ConfirmAsync(
                    SettingsRoot.XamlRoot,
                    _localizationService,
                    _widgetActions.GetDefaultManagedStorageWidgetCount(),
                    ViewModel.ManagedStorageRootPath,
                    normalizedPath,
                    token => _widgetActions.PreviewManagedStorageMigrationAsync(normalizedPath, token),
                    token => _widgetActions.CleanupInterruptedMigrationCopiesAsync(normalizedPath, token));
                if (confirm is null) return;
                if (confirm.Choice == StorageMigrationStartChoice.ChooseLocation)
                {
                    continue;
                }

                var outcome = await ManagedStorageMigrationDialog.RunAsync(
                    SettingsRoot.XamlRoot,
                    SettingsRoot.DispatcherQueue,
                    _localizationService,
                    ViewModel.ManagedStorageRootPath,
                    normalizedPath,
                    options => _widgetActions.UpdateDefaultManagedStorageRootAsync(normalizedPath, options),
                    restart: confirm.Choice == StorageMigrationStartChoice.Restart,
                    retainOriginals: confirm.RetainOriginals,
                    includeOrphanFolders: confirm.IncludeOrphanFolders,
                    retrySourceCleanup: token => _widgetActions.RetryManagedStorageSourceCleanupAsync(normalizedPath, token),
                    cleanupInterruptedCopies: token => _widgetActions.CleanupInterruptedMigrationCopiesAsync(normalizedPath, token),
                    onRunningStateChanged: running => _isStorageMigrationRunning = running);
                if (outcome.ChooseLocation)
                {
                    continue;
                }

                ManagedStorageMigrationResult? result = outcome.Migration;
                if (result is not null)
                {
                    ViewModel.UpdateManagedStorageRootPath(result.NewRootPath);
                }

                RefreshManagedStoragePathWarning();
                RefreshStorageOverviewCards();
                _ = RefreshQuickAccessAndOrphansAfterMigrationAsync();
                return;
            }
        }
        finally
        {
            _isStorageMigrationRunning = false;
            _isStorageMigrationFlowOpen = false;
        }
    }

    private async Task RefreshQuickAccessAndOrphansAfterMigrationAsync()
    {
        try
        {
            await ViewModel.RefreshQuickAccessStateAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[ManagedStorageMigration] Quick Access state refresh deferred: {ex.Message}");
        }

        SyncManagedStorageQuickAccessToggleState();
        RefreshManagedStorageDesktopShortcutState();
        await RefreshOrphanFoldersSummaryAsync();
    }

    private async Task ShowManagedStorageDesktopOverlapDialogAsync()
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
            Title = _localizationService.T("Settings.ManagedPath.Error.DesktopOverlapTitle"),
            CloseButtonText = _localizationService.T("Common.Close"),
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = _localizationService.T("Settings.ManagedPath.Error.DesktopOverlapBody"),
                TextWrapping = TextWrapping.Wrap
            }
        };

        await dialog.ShowAsync();
    }

    private void ChangeManagedStoragePathButton_Click(object? sender, RoutedEventArgs e)
    {
        _ = ChangeManagedStoragePathAsync();
    }

    private int _managedStorageWarningRefreshGeneration;
    private int _managedStorageShortcutRefreshGeneration;

    private void RefreshManagedStoragePathWarning()
    {
        _ = RefreshManagedStoragePathWarningAsync();
    }

    private async Task RefreshManagedStoragePathWarningAsync()
    {
        if (_isClosed ||
            !_settingsSectionElements.TryGetValue("AppearanceDetail", out FrameworkElement? el) ||
            el is not Views.SettingsSections.FileWidgetSettingsSection section)
        {
            return;
        }

        int generation = Interlocked.Increment(ref _managedStorageWarningRefreshGeneration);
        string rootPath = ViewModel.ManagedStorageRootPath;
        (bool overlapsDesktop, ManagedStoragePathAssessment assessment) = await Task.Run(() =>
            (
                ManagedStoragePathService.OverlapsDesktop(rootPath),
                ManagedStoragePathService.AssessPath(rootPath)
            ));

        if (_isClosed ||
            generation != Volatile.Read(ref _managedStorageWarningRefreshGeneration) ||
            !string.Equals(rootPath, ViewModel.ManagedStorageRootPath, StringComparison.Ordinal))
        {
            return;
        }

        var warnings = new List<string>();
        if (overlapsDesktop)
        {
            warnings.Add(_localizationService.T("Settings.ManagedPath.Warning.DesktopOverlap"));
        }
        if (assessment.IsSystemDrive)
        {
            warnings.Add(_localizationService.T(assessment.HasSuitableNonSystemDrive
                ? "Settings.ManagedPath.Warning.SystemDrive"
                : "Settings.ManagedPath.Warning.SystemDriveOnly"));
        }
        if (assessment.IsCloudSynced)
        {
            warnings.Add(_localizationService.T("Settings.ManagedPath.Warning.CloudSync"));
        }
        if (assessment.DriveType == DriveType.Removable || assessment.IsTransientBusDrive)
        {
            warnings.Add(_localizationService.T("Settings.ManagedPath.Warning.Removable"));
        }
        else if (assessment.DriveType == DriveType.Network)
        {
            warnings.Add(_localizationService.T("Settings.ManagedPath.Warning.Network"));
        }

        section.SetStoragePathWarning(
            warnings.Count > 0,
            InfoBarSeverity.Warning,
            null,
            string.Join(Environment.NewLine, warnings));
    }

    private void RefreshManagedStorageDesktopShortcutState()
    {
        _ = RefreshManagedStorageDesktopShortcutStateAsync();
    }

    private async Task RefreshManagedStorageDesktopShortcutStateAsync()
    {
        if (_isClosed ||
            !_settingsSectionElements.TryGetValue("AppearanceDetail", out FrameworkElement? el) ||
            el is not Views.SettingsSections.FileWidgetSettingsSection section)
        {
            return;
        }

        int generation = Interlocked.Increment(ref _managedStorageShortcutRefreshGeneration);
        bool hasShortcut;
        try
        {
            hasShortcut = await Task.Run(() => _appActions.HasManagedStorageDesktopShortcut());
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] Desktop shortcut state probe failed: {ex.Message}");
            return;
        }

        if (_isClosed ||
            generation != Volatile.Read(ref _managedStorageShortcutRefreshGeneration))
        {
            return;
        }

        section.SetDesktopShortcutState(hasShortcut);
    }

    private async void AppearanceDetailSection_DesktopShortcutToggled(
        object? sender,
        bool requestedState)
    {
        if (!_settingsSectionElements.TryGetValue("AppearanceDetail", out FrameworkElement? el) ||
            el is not Views.SettingsSections.FileWidgetSettingsSection section)
        {
            return;
        }

        section.SetDesktopShortcutState(requestedState, isEnabled: false);
        try
        {
            bool succeeded = requestedState
                ? await _appActions.CreateManagedStorageDesktopShortcutAsync()
                : await _appActions.RemoveManagedStorageDesktopShortcutAsync();
            if (succeeded)
            {
                section.SetDesktopShortcutState(requestedState, isEnabled: true);
                return;
            }

            section.SetDesktopShortcutState(!requestedState, isEnabled: true);
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.ManagedPath.DesktopShortcut.Title"),
                _localizationService.T("Common.OperationFailedRetry"));
        }
        catch
        {
            section.SetDesktopShortcutState(!requestedState, isEnabled: true);
            throw;
        }
    }

    private void ManagedStorageSettingsViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel.CanInvokeQuickAccessAction) ||
            e.PropertyName == nameof(DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel.ShouldUnpinQuickAccessAction))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(SyncManagedStorageQuickAccessToggleState);
            }
            else
            {
                SyncManagedStorageQuickAccessToggleState();
            }
        }

        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel.SyncMappedWidgetShortcuts) ||
            e.PropertyName == nameof(DeskBox.Features.ManagedStorage.ManagedStorageSettingsViewModel.RootPath))
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(RefreshStorageOverviewCards);
            }
            else
            {
                RefreshStorageOverviewCards();
            }
        }
    }

    private void SyncManagedStorageQuickAccessToggleState()
    {
        if (!_settingsSectionElements.TryGetValue("AppearanceDetail", out FrameworkElement? el) ||
            el is not Views.SettingsSections.FileWidgetSettingsSection section)
        {
            return;
        }

        section.SetQuickAccessState(
            _managedStorageSettingsViewModel.ShouldUnpinQuickAccessAction,
            _managedStorageSettingsViewModel.CanInvokeQuickAccessAction);
    }

    private void OpenManagedStoragePathButton_Click(object? sender, RoutedEventArgs e)
    {
        string path = ViewModel.ManagedStorageRootPath;
        try
        {
            Directory.CreateDirectory(path);
            Services.ShellLaunchService.FireAndForgetOpenPath(path);
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] Failed to open managed storage root '{path}': {ex.Message}");
            _ = ShowInfoDialogAsync(
                _localizationService.T("Settings.Dialog.OpenStorageFailedTitle"),
                _localizationService.Format("Settings.Dialog.OpenStorageFailedBody", ex.Message));
        }
    }

    private async void AppearanceDetailSection_QuickAccessToggled(object? sender, bool requestedPinned)
    {
        if (!_managedStorageSettingsViewModel.CanInvokeQuickAccessAction)
        {
            SyncManagedStorageQuickAccessToggleState();
            return;
        }

        string path = ViewModel.ManagedStorageRootPath;
        bool shouldUnpin = !requestedPinned;

        ViewModel.SetQuickAccessBusy(true);
        try
        {
            QuickAccessOperationResult result = shouldUnpin
                ? await ExplorerQuickAccessHelper.TryUnpinFolderFromQuickAccessAsync(path)
                : await ExplorerQuickAccessHelper.TryPinFolderToQuickAccessAsync(path);

            if (result.Succeeded)
            {
                ViewModel.SetQuickAccessPinState(shouldUnpin ? QuickAccessPinState.NotPinned : QuickAccessPinState.Pinned);
                await Task.Delay(500);
                await ViewModel.RefreshQuickAccessStateAsync();
                return;
            }

            App.Log($"[SettingsWindow] Quick Access operation failed: {result.Error ?? "unknown error"}");
            await ShowInfoDialogAsync(
                shouldUnpin
                    ? _localizationService.T("Settings.Dialog.UnpinQuickAccessFailedTitle")
                    : _localizationService.T("Settings.Dialog.PinQuickAccessFailedTitle"),
                _localizationService.T("Settings.Dialog.QuickAccessOperationFailedBody"));
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] Failed to update Quick Access pin state: {ex}");
            await ShowInfoDialogAsync(
                shouldUnpin
                    ? _localizationService.T("Settings.Dialog.UnpinQuickAccessFailedTitle")
                    : _localizationService.T("Settings.Dialog.PinQuickAccessFailedTitle"),
                _localizationService.T("Settings.Dialog.QuickAccessOperationFailedBody"));
        }
        finally
        {
            ViewModel.SetQuickAccessBusy(false);
            SyncManagedStorageQuickAccessToggleState();
        }
    }

    private void OpenWebsiteButton_Click(object sender, RoutedEventArgs e)
    {
        Services.ShellLaunchService.FireAndForgetOpenPath(ViewModel.OfficialWebsiteLink);
    }

    private void OpenPrivacyPolicyButton_Click(object sender, RoutedEventArgs e)
    {
        Services.ShellLaunchService.FireAndForgetOpenPath("https://deskbox.fun/privacy/");
    }

#if DESKBOX_STORE
    public ImageSource? SupportHeartIcon => null;
    public ImageSource? SupportWechatIcon => null;
    public ImageSource? SupportAlipayIcon => null;
#else
    private static ImageSource SupportIcon(string name) =>
        new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri($"ms-appx:///Assets/SupportIcons/{name}.svg"));
    public ImageSource SupportHeartIcon => SupportIcon("heart-color");
    public ImageSource SupportWechatIcon => SupportIcon("wechat");
    public ImageSource SupportAlipayIcon => SupportIcon("alipay");
#endif

    private async void ShowStoreSupportDialogButton_Click(object sender, RoutedEventArgs e)
    {
#if DESKBOX_STORE
        await Task.CompletedTask;
#else
        if (SettingsRoot.XamlRoot is null ||
            ViewModel.StoreSupportCardVisibility != Visibility.Visible)
        {
            return;
        }

        string culture = _localizationService.CurrentCultureName;
        SupportStoreBadge.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
            new Uri($"ms-appx:///Assets/Support/store-badge-{culture}.png"));
        SupportDeskBoxDialog.XamlRoot = SettingsRoot.XamlRoot;
        SupportDeskBoxDialog.RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot);
        try
        {
            await SupportDeskBoxDialog.ShowAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }
#endif
    }

    private void ShowSupportQr_Click(object sender, RoutedEventArgs e)
    {
#if !DESKBOX_STORE
        if (sender is not Button anchor || ViewModel.StoreSupportCardVisibility != Visibility.Visible)
        {
            return;
        }

        bool isWechat = anchor == WechatSupportOption;
        SupportQrHeading.Text = _localizationService.T(isWechat
            ? "Settings.Dialog.SupportScanWechat"
            : "Settings.Dialog.SupportScanAlipay");
        SupportQrImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(isWechat
            ? "ms-appx:///Assets/Support/support-wechat.png"
            : "ms-appx:///Assets/Support/support-alipay.png"));
        SupportQrFlyout.ShowAt(anchor);
#endif
    }

    private void CloseSupportQr_Click(object sender, RoutedEventArgs e) => SupportQrFlyout.Hide();

    private void CloseSupportDialog_Click(object sender, RoutedEventArgs e) => SupportDeskBoxDialog.Hide();

    private async void OpenMicrosoftStoreButton_Click(object sender, RoutedEventArgs e)
    {
        await LaunchMicrosoftStoreAsync(SettingsViewModel.SupportBadgeStoreLinks);
    }

    private async Task LaunchMicrosoftStoreAsync((string App, string Web) links)
    {
        try
        {
            bool launched = await Launcher.LaunchUriAsync(new Uri(links.App));
            if (launched)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] Failed to launch Microsoft Store app: {ex}");
        }

        Services.ShellLaunchService.FireAndForgetOpenPath(links.Web);
    }

    private void SwitchUpdateRoute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor) return;
        var menu = new MenuFlyout();
        foreach (Uri route in ViewModel.DownloadRoutes)
        {
            var item = new MenuFlyoutItem { Text = route.Host, IsEnabled = route.Host != ViewModel.CurrentDownloadHost };
            item.Click += async (_, _) =>
            {
                try
                {
                    if (!await ViewModel.SwitchUpdateRouteAsync(route.Host) && ViewModel.IsDownloadingUpdate)
                        ViewModel.UpdateDetailText = _localizationService.T("Settings.Update.SwitchUnavailable");
                }
                catch (Exception ex)
                {
                    App.Log($"[Update] Route switch failed: {ex.Message}");
                    ViewModel.UpdateDetailText = _localizationService.T("Settings.Update.SwitchUnavailable");
                }
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(anchor);
    }

    private async void OneClickUpdateButton_Click(object sender, RoutedEventArgs e) =>
        await RunOneClickUpdateFlowAsync(ViewModel.DirectUpdateButtonVersion);

    // Toast / activation requests do not constitute consent to close the app.
    public Task RunOneClickUpdateFlowAsync() => RunOneClickUpdateFlowAsync(null);

    private async Task RunOneClickUpdateFlowAsync(string? approvedVersion)
    {
        if (_isClosed || !ViewModel.IsOneClickActionEnabled)
        {
            return;
        }

        ViewModel.SetUpdateActionActive(true);
        try
        {
            if (ViewModel.IsUpdateDownloaded)
            {
                await InstallDownloadedUpdateAsync(approvedVersion);
                return;
            }

            AppUpdateDownloadResult? downloadResult = await ViewModel.OneClickUpdateActionAsync();
            if (downloadResult is { Success: true } && ViewModel.IsUpdateDownloaded)
            {
                await InstallDownloadedUpdateAsync(approvedVersion);
            }
            else if (downloadResult is { Success: false, FailureKind: not AppUpdateDownloadFailureKind.Cancelled })
            {
                await ShowDownloadFailureDialogAsync(downloadResult);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] One-click update flow failed unexpectedly: {ex}");
            await ShowInstallStartFailedDialogAsync(
                _localizationService.T("Settings.Update.InstallStartFailedBody"));
        }
        finally
        {
            ViewModel.SetUpdateActionActive(false);
        }
    }

    private async Task<bool> ConfirmUpdateRestartAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T("Settings.Update.InstallConfirmTitle"),
            Content = new TextBlock
            {
                Text = _localizationService.T("Settings.Update.InstallConfirmBody"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = _localizationService.T("Settings.Update.OneClick.Install"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        // Routed through the coordinator: a toast "update now" click can
        // reach this flow while another dialog is already open, and a
        // raw ShowAsync would throw and be swallowed as a silent no-op.
        // Being displaced here reads as Cancel — the install simply does
        // not start.
        return await ShowDialogWhenFreeAsync(() => dialog) == ContentDialogResult.Primary;
    }

    private async Task InstallDownloadedUpdateAsync(string? approvedVersion = null)
    {
        if (_isClosed || SettingsRoot.XamlRoot is null ||
            ViewModel.DownloadedInstallerPath is not { } confirmedPath || !File.Exists(confirmedPath))
        {
            return;
        }

        if (!HasUpdateRestartConsent(approvedVersion, ViewModel.DirectUpdateButtonVersion) &&
            !await ConfirmUpdateRestartAsync())
        {
            return;
        }

        if (_isClosed || !await CreatePreUpdateRecoverySnapshotAsync())
        {
            return;
        }

        var result = ViewModel.StartDownloadedUpdateInstall(confirmedPath);
        if (!result.Success)
        {
            if (result.BlockedByPolicy)
            {
                await ShowUpdateInstallResultDialogAsync("blocked-by-policy");
                return;
            }

            await ShowInstallStartFailedDialogAsync(
                result.ErrorMessage ?? _localizationService.T("Settings.Update.InstallStartFailedBody"));
            return;
        }

        // Older main processes did not include ownership in their IPC receipt.
        if (!result.ShutdownScheduled) await _appActions.ShutdownForUpdateAsync();
    }

    internal static bool HasUpdateRestartConsent(string? approvedVersion, string? offeredVersion) =>
        !string.IsNullOrWhiteSpace(approvedVersion) &&
        string.Equals(approvedVersion, offeredVersion, StringComparison.OrdinalIgnoreCase);

    private async Task ShowInstallStartFailedDialogAsync(string message)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        ContentDialogResult choice = await ShowDialogWhenFreeAsync(() =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                Title = _localizationService.T("Settings.Update.InstallStartFailedTitle"),
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap
                },
                CloseButtonText = _localizationService.T("Common.Close"),
                DefaultButton = ContentDialogButton.Close
            };

            bool canRetryDownload = ViewModel.CanRetryMissingUpdateDownload;
            if (canRetryDownload)
            {
                dialog.PrimaryButtonText = _localizationService.T("Settings.Update.OneClick.Retry");
                dialog.DefaultButton = ContentDialogButton.Primary;
                if (ViewModel.CanOpenManualUpdateDownload)
                {
                    dialog.SecondaryButtonText = ViewModel.UpdateFallbackActionText;
                }
            }
            else if (ViewModel.CanOpenManualUpdateDownload)
            {
                dialog.PrimaryButtonText = ViewModel.UpdateFallbackActionText;
                dialog.DefaultButton = ContentDialogButton.Primary;
            }

            return dialog;
        });

        if (choice == ContentDialogResult.Primary && ViewModel.CanRetryMissingUpdateDownload)
        {
            AppUpdateDownloadResult? retryResult = await ViewModel.DownloadAvailableUpdateAsync();
            if (retryResult is { Success: true } && ViewModel.IsUpdateDownloaded)
            {
                await InstallDownloadedUpdateAsync();
            }
            else if (retryResult is { Success: false, FailureKind: not AppUpdateDownloadFailureKind.Cancelled })
            {
                await ShowDownloadFailureDialogAsync(retryResult);
            }

            return;
        }

        if ((choice == ContentDialogResult.Primary || choice == ContentDialogResult.Secondary) &&
            ViewModel.CanOpenManualUpdateDownload)
        {
            OpenManualUpdateDownload();
        }
    }

    private async Task ShowDownloadFailureDialogAsync(AppUpdateDownloadResult initialResult)
    {
        AppUpdateDownloadResult? result = initialResult;
        while (result is { Success: false, FailureKind: not AppUpdateDownloadFailureKind.Cancelled } &&
               SettingsRoot.XamlRoot is not null)
        {
            // Raised from a download continuation, so it can land while the
            // user already has a dialog open on this window; the coordinator
            // retries briefly instead of crashing on the second ShowAsync.
            ContentDialogResult choice = await ShowDialogWhenFreeAsync(BuildDownloadFailureDialog);
            if (choice == ContentDialogResult.Secondary)
            {
                OpenManualUpdateDownload();
                return;
            }

            if (choice != ContentDialogResult.Primary)
            {
                return;
            }

            result = await ViewModel.DownloadAvailableUpdateAsync();
            if (result is { Success: true } && ViewModel.IsUpdateDownloaded)
            {
                await InstallDownloadedUpdateAsync();
                return;
            }
        }
    }

    private ContentDialog BuildDownloadFailureDialog()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T("Settings.Update.DownloadFailedTitle"),
            Content = new TextBlock
            {
                Text = _localizationService.Format(
                    "Settings.Update.DownloadFailedBody",
                    ViewModel.UpdateDetailText),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = _localizationService.T("Settings.Update.OneClick.Retry"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (ViewModel.CanOpenManualUpdateDownload)
        {
            dialog.SecondaryButtonText = ViewModel.UpdateFallbackActionText;
        }

        return dialog;
    }

    private async Task<bool> CreatePreUpdateRecoverySnapshotAsync()
    {
        try
        {
            var result = await _backupCommands.CreateSnapshotNowAsync();
            if (_isClosed || _backupCommands.IsStopping) return false;
            string? snapshotPath = result.ArchivePath;
            if (!string.IsNullOrWhiteSpace(snapshotPath))
            {
                return true;
            }

            await ShowInfoDialogAsync(
                _localizationService.T("Settings.Update.PreUpdateBackupFailedTitle"),
                _localizationService.T("Settings.Update.PreUpdateBackupFailedBody"));
        }
        catch (OperationCanceledException) when (_backupCommands.IsStopping) { }
        catch (Exception ex)
        {
            App.Log($"[Update] Failed to create pre-update recovery snapshot: {ex}");
            if (_isClosed || _backupCommands.IsStopping) return false;
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.Update.PreUpdateBackupFailedTitle"),
                _localizationService.Format("Settings.Update.PreUpdateBackupFailedBodyWithError", ex.Message));
        }

        return false;
    }

    private void OpenManualUpdateDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        OpenManualUpdateDownload();
    }

    private void OpenManualUpdateDownload()
    {
        string url = ViewModel.ManualUpdateDownloadUrl;
        if (AppUpdateManifest.IsSafeWebUrl(url))
        {
            Services.ShellLaunchService.FireAndForgetOpenPath(url);
        }
    }

    private void DismissUpdateActivity_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.DismissUpdateActivity();
    }

    /// <summary>
    /// Scrolls the update status card into view. Called after the tray and
    /// toast paths land on the About section so the update entry point is on
    /// screen without hunting for it.
    /// </summary>
    public void BringUpdateStatusIntoView()
    {
        if (_isClosed)
        {
            return;
        }

        // Section navigation may still be mid-layout; a queued pass runs
        // after the frame has composed the target panel. The About panel is
        // instantiated lazily with its section template: on a cold
        // navigation (update-state push arriving before the section was
        // ever opened) the named field is still null. Dereferencing it
        // inside the DispatcherQueue callback threw a NullReferenceException
        // that XAML stowed and the whole host process died with it
        // (0xc000027b, batch R10) — null-guard and retry one layout tick.
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
            {
                return;
            }

            if (UpdateCheckActionsPanel is { } panel)
            {
                panel.StartBringIntoView();
                return;
            }

            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed)
                {
                    UpdateCheckActionsPanel?.StartBringIntoView();
                }
            });
        });
    }

    public void QueueUpdateInstallResultDialog(string outcome)
    {
        if (SettingsRoot.XamlRoot is not null)
        {
            _ = ShowUpdateInstallResultDialogAsync(outcome);
            return;
        }

        RoutedEventHandler? loadedHandler = null;
        loadedHandler = (_, _) =>
        {
            SettingsRoot.Loaded -= loadedHandler;
            _ = ShowUpdateInstallResultDialogAsync(outcome);
        };
        SettingsRoot.Loaded += loadedHandler;
    }

    internal readonly record struct UpdateInstallResultDialogSpec(
        string TitleKey,
        string BodyKey,
        bool OfferManualDownload = true,
        bool OfferMicrosoftStoreSecondaryAction = false);

    internal static UpdateInstallResultDialogSpec ResolveUpdateInstallResultDialog(string? outcome)
    {
        if (string.Equals(outcome, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateInstallResultDialogSpec(
                "Settings.Update.InstallCancelledTitle",
                "Settings.Update.InstallCancelledBody",
                OfferManualDownload: true,
                OfferMicrosoftStoreSecondaryAction: false);
        }

        if (string.Equals(outcome, "blocked-by-policy", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateInstallResultDialogSpec(
                "Settings.Update.InstallBlockedByPolicyTitle",
                "Settings.Update.InstallBlockedByPolicyBody",
                OfferManualDownload: true,
                OfferMicrosoftStoreSecondaryAction: true);
        }

        string body = App.NormalizeUpdateInstallOutcome(outcome) switch
        {
            "path-mismatch" => "Settings.Update.InstallPathMismatchBody",
            "access-denied" => "Settings.Update.InstallAccessDeniedBody",
            "files-in-use" => "Settings.Update.InstallFilesInUseBody",
            "verification-failed" => "Settings.Update.InstallVerificationFailedBody",
            _ => "Settings.Update.InstallFailedBody"
        };
        return new UpdateInstallResultDialogSpec("Settings.Update.InstallFailedTitle", body);
    }

    private async Task ShowUpdateInstallResultDialogAsync(string outcome)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        UpdateInstallResultDialogSpec spec = ResolveUpdateInstallResultDialog(outcome);
        string primaryButtonText = spec.OfferManualDownload
            ? ViewModel.UpdateFallbackActionText
            : string.Empty;
        string secondaryButtonText = spec.OfferMicrosoftStoreSecondaryAction
            ? _localizationService.T("Settings.Dialog.SupportStoreButton")
            : string.Empty;

        // Queued from the updater process exit path, so it can land while a
        // user dialog is open; route through the same coordinator as the
        // download-failure retry dialog.
        ContentDialogResult choice = await ShowDialogWhenFreeAsync(() => new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T(spec.TitleKey),
            Content = new TextBlock
            {
                Text = _localizationService.T(spec.BodyKey),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = primaryButtonText,
            SecondaryButtonText = secondaryButtonText,
            CloseButtonText = _localizationService.T("Common.Close"),
            DefaultButton = ContentDialogButton.Close
        });

        if (choice == ContentDialogResult.Primary && spec.OfferManualDownload)
        {
            OpenManualUpdateDownload();
        }
        else if (choice == ContentDialogResult.Secondary && spec.OfferMicrosoftStoreSecondaryAction)
        {
            await LaunchMicrosoftStoreAsync(SettingsViewModel.UpdatePolicyStoreLinks);
        }
    }

    private void ViewReleaseNotesButton_Click(object sender, RoutedEventArgs e)
    {
        // The button is always visible: when no check has produced a
        // manifest yet the window still opens and resolves its manifest
        // lazily inside itself. Routed through App's single flight so the
        // settings button and the automatic/toast openers can never show
        // two release-notes windows at once.
        AppUpdateManifest? manifest = ViewModel.LatestUpdateManifest;
        // No cross-process ownership: the release-notes window lives in the
        // main process while this HWND dies with the settings host — an
        // owner here made Windows destroy the child window too (batch R6).
        _appActions.OpenReleaseNotesWindow(
            manifest,
            ViewModel.AppVersion,
            manifest is null ? ViewModel.FetchLatestManifestForReleaseNotesAsync : null,
            0);
    }
}
