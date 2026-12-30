using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private bool _isAppDataMigrationBusy;
    private int _storageOverviewRefreshGeneration;
    private string? _cachedEffectiveAppDataRootPath;

    private void RefreshStorageOverviewCards()
    {
        _ = RefreshStorageOverviewCardsAsync();
    }

    private async Task RefreshStorageOverviewCardsAsync()
    {
        if (_isClosed || !_settingsSectionElements.ContainsKey("Maintenance"))
        {
            return;
        }

        string fileWidgetRoot = ViewModel.ManagedStorageRootPath;
        if (StorageOverviewFileWidgetCard is { } fileCard)
        {
            fileCard.Description = fileWidgetRoot;
            ToolTipService.SetToolTip(fileCard, fileWidgetRoot);
        }

        RefreshStorageOverviewBackupResetState();
        RefreshStorageOverviewExportCard();

        if (StorageOverviewAppDataCard is { } appDataCardInitial &&
            string.IsNullOrWhiteSpace(_cachedEffectiveAppDataRootPath))
        {
            string fallbackRoot = DeskBoxDataPathService.Current.RootPath;
            appDataCardInitial.Description = fallbackRoot;
            ToolTipService.SetToolTip(appDataCardInitial, fallbackRoot);
        }

        if (StorageOverviewExpander is { } expanderInitial &&
            string.IsNullOrWhiteSpace(expanderInitial.Description as string))
        {
            expanderInitial.Description = _localizationService.Format(
                "Settings.StorageOverview.CollapsedSummaryFallback",
                fileWidgetRoot);
        }

        int generation = Interlocked.Increment(ref _storageOverviewRefreshGeneration);
        AppDataStorageOverviewSnapshot? overview;
        try
        {
            overview = await _dataActions.GetAppDataStorageOverviewAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[StorageOverview] Failed to load app-data overview: {ex.Message}");
            return;
        }

        if (_isClosed ||
            overview is null ||
            generation != Volatile.Read(ref _storageOverviewRefreshGeneration) ||
            !_settingsSectionElements.ContainsKey("Maintenance"))
        {
            return;
        }

        _cachedEffectiveAppDataRootPath = overview.EffectiveRootPath;
        string totalDataText = ViewModel.FormatBytes(overview.TotalBytes);

        if (StorageOverviewExpander is { } expander)
        {
            expander.Description = _localizationService.Format(
                "Settings.StorageOverview.CollapsedSummary",
                ViewModel.ManagedStorageRootPath,
                totalDataText);
        }

        if (StorageOverviewAppDataCard is { } resolvedAppDataCard)
        {
            resolvedAppDataCard.Description = overview.EffectiveRootPath;
            ToolTipService.SetToolTip(resolvedAppDataCard, overview.EffectiveRootPath);
            string usageSummary = _localizationService.Format(
                "Settings.StorageOverview.AppData.UsageSummary",
                totalDataText,
                ViewModel.FormatBytes(overview.ClipboardBytes),
                ViewModel.FormatBytes(overview.QuickCaptureBytes),
                ViewModel.FormatBytes(overview.TodoBytes),
                ViewModel.FormatBytes(overview.CustomWidgetsBytes),
                ViewModel.FormatBytes(overview.CacheAndOtherBytes));
            InfoTip.SetBodyAppendix(resolvedAppDataCard, usageSummary);
        }

        if (StorageOverviewResetAppDataButton is { } resetAppDataButton)
        {
            resetAppDataButton.Visibility = overview.IsCustomRoot ? Visibility.Visible : Visibility.Collapsed;
        }

        bool hasLegacyCopy = !string.IsNullOrWhiteSpace(overview.LegacyCopyRootPath) && overview.LegacyCopyBytes > 0;
        if (StorageOverviewLegacyCopyCard is { } legacyCard)
        {
            legacyCard.Visibility = hasLegacyCopy ? Visibility.Visible : Visibility.Collapsed;
        }

        if (StorageOverviewLegacyCopyInfoBar is { } legacyInfoBar)
        {
            if (hasLegacyCopy)
            {
                legacyInfoBar.Title = _localizationService.T("Settings.StorageOverview.AppData.LegacyCopyTitle");
                legacyInfoBar.Message = _localizationService.Format(
                    "Settings.StorageOverview.AppData.LegacyCopyBody",
                    overview.LegacyCopyRootPath!,
                    ViewModel.FormatBytes(overview.LegacyCopyBytes));
                legacyInfoBar.IsOpen = true;
                legacyInfoBar.Visibility = Visibility.Visible;
            }
            else
            {
                legacyInfoBar.IsOpen = false;
                legacyInfoBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RefreshStorageOverviewBackupResetState()
    {
        if (StorageOverviewResetBackupButton is { } resetBackupBtn)
        {
            bool hasCustomBackupDir = !string.IsNullOrWhiteSpace(_backupSettingsViewModel.State.LocalDirectory) ||
                                      !string.IsNullOrWhiteSpace(_settingsService.Settings.Backup.AutomaticBackupDirectory);
            resetBackupBtn.Visibility = hasCustomBackupDir ? Visibility.Visible : Visibility.Collapsed;
        }

        if (StorageOverviewBackupCard is { } backupCard)
        {
            ToolTipService.SetToolTip(backupCard, _backupSettingsViewModel.LocalDirectoryDisplayText);
        }
    }

    private void RefreshStorageOverviewExportCard()
    {
        string exportRoot = _managedStorageSettingsViewModel.EffectiveCustomWidgetExportRootPath;
        if (StorageOverviewExportCard is { } exportCard)
        {
            exportCard.Description = exportRoot;
            ToolTipService.SetToolTip(exportCard, exportRoot);
        }

        if (StorageOverviewResetExportButton is { } resetExportBtn)
        {
            resetExportBtn.Visibility = _managedStorageSettingsViewModel.IsCustomWidgetExportRootCustomized
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void StorageOverviewOpenFileWidgetFolderButton_Click(object sender, RoutedEventArgs e)
    {
        OpenManagedStoragePathButton_Click(sender, e);
    }

    private void StorageOverviewOpenAppDataFolderButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _cachedEffectiveAppDataRootPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = DeskBoxDataPathService.Current.RootPath;
        }

        try
        {
            Directory.CreateDirectory(path);
            ShellLaunchService.FireAndForgetOpenPath(path);
        }
        catch (Exception ex)
        {
            App.Log($"[StorageOverview] Failed to open app-data folder '{path}': {ex.Message}");
            _ = ShowInfoDialogAsync(
                _localizationService.T("Settings.Dialog.OpenStorageFailedTitle"),
                _localizationService.Format("Settings.Dialog.OpenStorageFailedBody", ex.Message));
        }
    }

    private async void StorageOverviewChangeAppDataButton_Click(object sender, RoutedEventArgs e)
    {
        await RunChangeAppDataRootFlowAsync(resetToDefault: false);
    }

    private async void StorageOverviewResetAppDataButton_Click(object sender, RoutedEventArgs e)
    {
        await RunChangeAppDataRootFlowAsync(resetToDefault: true);
    }

    private async Task RunChangeAppDataRootFlowAsync(bool resetToDefault)
    {
        if (_isAppDataMigrationBusy || SettingsRoot.XamlRoot is null)
        {
            return;
        }

        _isAppDataMigrationBusy = true;
        if (StorageOverviewChangeAppDataButton is { } changeBtn)
        {
            changeBtn.IsEnabled = false;
        }

        if (StorageOverviewResetAppDataButton is { } resetBtn)
        {
            resetBtn.IsEnabled = false;
        }

        bool restartScheduled = false;
        try
        {
            while (true)
            {
                if (_isClosed || SettingsRoot.XamlRoot is null)
                {
                    return;
                }

                string? pickedFolder = null;
                if (!resetToDefault)
                {
                    pickedFolder = await FolderPickerService.PickFolderAsync(_hWnd);
                    if (string.IsNullOrWhiteSpace(pickedFolder) || _isClosed || SettingsRoot.XamlRoot is null)
                    {
                        return;
                    }
                }

                AppDataRootTargetPreview? preview = await _dataActions.PreviewAppDataRootChangeAsync(
                    pickedFolder,
                    isResetToDefault: resetToDefault);
                if (preview is null || _isClosed || SettingsRoot.XamlRoot is null)
                {
                    return;
                }

                if (!preview.IsValid)
                {
                    await ShowStorageValidationProblemDialogAsync(preview.Problem, preview.ConflictingPath);
                    if (resetToDefault)
                    {
                        return;
                    }

                    continue;
                }

                string currentDisplayed = _cachedEffectiveAppDataRootPath ?? DeskBoxDataPathService.Current.RootPath;
                if (string.Equals(preview.NormalizedTargetPath, currentDisplayed, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                bool connectExisting = false;
                if (!resetToDefault && preview.ExistingProfileDetected)
                {
                    if (preview.ExistingProfileSchemaTooNew)
                    {
                        await ShowInfoDialogAsync(
                            _localizationService.T("Settings.StorageOverview.AppData.ExistingSchemaTooNewTitle"),
                            _localizationService.T("Settings.StorageOverview.AppData.ExistingSchemaTooNewBody"));
                        continue;
                    }

                    ContentDialogResult existingChoice = await ShowDialogWhenFreeAsync(() => new ContentDialog
                    {
                        XamlRoot = SettingsRoot.XamlRoot,
                        RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                        Title = _localizationService.T("Settings.StorageOverview.AppData.ExistingProfileTitle"),
                        PrimaryButtonText = _localizationService.T("Settings.StorageOverview.AppData.ConnectExistingButton"),
                        SecondaryButtonText = _localizationService.T("Settings.StorageOverview.AppData.OverwriteWithCurrentButton"),
                        CloseButtonText = _localizationService.T("Common.Cancel"),
                        DefaultButton = ContentDialogButton.Primary,
                        Content = new TextBlock
                        {
                            Text = _localizationService.Format(
                                "Settings.StorageOverview.AppData.ExistingProfileBody",
                                preview.NormalizedTargetPath),
                            TextWrapping = TextWrapping.Wrap
                        }
                    });

                    if (existingChoice is not ContentDialogResult.Primary and not ContentDialogResult.Secondary)
                    {
                        return;
                    }

                    connectExisting = existingChoice == ContentDialogResult.Primary;
                }

                if (!connectExisting && !preview.HasSufficientSpace)
                {
                    long needed = preview.SourceBytes + Math.Max(64L * 1024 * 1024, preview.SourceBytes / 20);
                    string freeText = preview.TargetAvailableFreeSpaceBytes is long free
                        ? ViewModel.FormatBytes(free)
                        : "0 B";
                    await ShowInfoDialogAsync(
                        _localizationService.T("Settings.StorageOverview.AppData.InsufficientSpaceTitle"),
                        _localizationService.Format(
                            "Settings.StorageOverview.AppData.InsufficientSpaceBody",
                            ViewModel.FormatBytes(needed),
                            freeText));
                    if (resetToDefault)
                    {
                        return;
                    }

                    continue;
                }

                if (resetToDefault || !preview.ExistingProfileDetected)
                {
                    string confirmTitleKey = resetToDefault
                        ? "Settings.StorageOverview.AppData.ConfirmResetTitle"
                        : "Settings.StorageOverview.AppData.ConfirmChangeTitle";
                    string confirmBodyKey = resetToDefault
                        ? "Settings.StorageOverview.AppData.ConfirmResetBody"
                        : "Settings.StorageOverview.AppData.ConfirmChangeBody";

                    ContentDialogResult confirmResult = await ShowDialogWhenFreeAsync(() => new ContentDialog
                    {
                        XamlRoot = SettingsRoot.XamlRoot,
                        RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                        Title = _localizationService.T(confirmTitleKey),
                        PrimaryButtonText = _localizationService.T("Settings.StorageOverview.AppData.ConfirmActionButton"),
                        CloseButtonText = _localizationService.T("Common.Cancel"),
                        DefaultButton = ContentDialogButton.Primary,
                        Content = new TextBlock
                        {
                            Text = _localizationService.Format(
                                confirmBodyKey,
                                preview.NormalizedTargetPath,
                                preview.SourceFileCount,
                                ViewModel.FormatBytes(preview.SourceBytes)),
                            TextWrapping = TextWrapping.Wrap
                        }
                    });

                    if (confirmResult != ContentDialogResult.Primary || _isClosed || SettingsRoot.XamlRoot is null)
                    {
                        return;
                    }
                }

                AppDataRootCommitResult? commitResult = await _dataActions.CommitAppDataRootChangeAsync(
                    new AppDataRootCommitRequest(
                        TargetRootPath: preview.NormalizedTargetPath,
                        ConnectExistingProfile: connectExisting,
                        ResetToDefault: resetToDefault));
                if (commitResult is null || !commitResult.Succeeded)
                {
                    string reason = commitResult?.ErrorDetail ?? commitResult?.ErrorCode ?? _localizationService.T("Common.OperationFailedRetry");
                    await ShowInfoDialogAsync(
                        _localizationService.T("Settings.StorageOverview.AppData.FailedTitle"),
                        _localizationService.Format("Settings.StorageOverview.AppData.FailedBody", reason));
                    return;
                }

                AppRelaunchScheduleResult relaunch = _appActions.ScheduleRestartAfterCurrentProcessExit();
                if (!relaunch.Started)
                {
                    await ShowInfoDialogAsync(
                        _localizationService.T("Settings.DataBackup.RestartFailedTitle"),
                        _localizationService.Format(
                            "Settings.DataBackup.RestartFailedBody",
                            relaunch.ErrorMessage ?? string.Empty));
                    return;
                }

                restartScheduled = true;
                await _appActions.ShutdownForRestartAsync();
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[StorageOverview] AppDataRoot change failed: {ex}");
            if (!restartScheduled && !_isClosed && SettingsRoot.XamlRoot is not null)
            {
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.StorageOverview.AppData.FailedTitle"),
                    _localizationService.Format("Settings.StorageOverview.AppData.FailedBody", ex.Message));
            }
        }
        finally
        {
            _isAppDataMigrationBusy = false;
            if (!restartScheduled && !_isClosed)
            {
                if (StorageOverviewChangeAppDataButton is { } changeBtnAfter)
                {
                    changeBtnAfter.IsEnabled = true;
                }

                if (StorageOverviewResetAppDataButton is { } resetBtnAfter)
                {
                    resetBtnAfter.IsEnabled = true;
                }
            }
        }
    }

    private async void StorageOverviewCleanupLegacyCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null || _isAppDataMigrationBusy)
        {
            return;
        }

        AppDataStorageOverviewSnapshot? overview = await _dataActions.GetAppDataStorageOverviewAsync();
        if (overview is null ||
            string.IsNullOrWhiteSpace(overview.LegacyCopyRootPath) ||
            overview.LegacyCopyBytes <= 0 ||
            _isClosed ||
            SettingsRoot.XamlRoot is null)
        {
            await RefreshStorageOverviewCardsAsync();
            return;
        }

        ContentDialogResult confirm = await ShowDialogWhenFreeAsync(() => new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
            Title = _localizationService.T("Settings.StorageOverview.AppData.CleanupConfirmTitle"),
            PrimaryButtonText = _localizationService.T("Settings.StorageOverview.AppData.CleanupLegacyButton"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = _localizationService.Format(
                    "Settings.StorageOverview.AppData.CleanupConfirmBody",
                    overview.LegacyCopyRootPath,
                    ViewModel.FormatBytes(overview.LegacyCopyBytes)),
                TextWrapping = TextWrapping.Wrap
            }
        });

        if (confirm != ContentDialogResult.Primary || _isClosed || SettingsRoot.XamlRoot is null)
        {
            return;
        }

        if (StorageOverviewCleanupLegacyCopyButton is { } cleanupBtn)
        {
            cleanupBtn.IsEnabled = false;
        }

        try
        {
            AppDataLegacyCopyCleanupResult? cleanup = await _dataActions.CleanupLegacyAppDataCopyAsync();
            await RefreshStorageOverviewCardsAsync();
            if (cleanup is null || _isClosed || SettingsRoot.XamlRoot is null)
            {
                return;
            }

            string body = cleanup.RemainingLockedFiles > 0
                ? _localizationService.Format(
                    "Settings.StorageOverview.AppData.CleanupPartialBody",
                    ViewModel.FormatBytes(cleanup.FreedBytes),
                    cleanup.RemainingLockedFiles)
                : _localizationService.Format(
                    "Settings.StorageOverview.AppData.CleanupDoneBody",
                    ViewModel.FormatBytes(cleanup.FreedBytes));
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.StorageOverview.AppData.CleanupDoneTitle"),
                body);
        }
        finally
        {
            if (!_isClosed && StorageOverviewCleanupLegacyCopyButton is { } cleanupBtnAfter)
            {
                cleanupBtnAfter.IsEnabled = true;
            }
        }
    }

    private async void StorageOverviewOpenExportFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((_settingsService.HasPendingSave ||
                 _settingsService.Settings.FileWidget.CustomWidgetExportRootPath != _settingsService.CommittedExportRoot) &&
                !await _settingsService.FlushPendingSaveAsync()) return;
            string path = SettingsService.NormalizeCustomWidgetExportRootPath(_settingsService.CommittedExportRoot);
            using var directory = ManagedOutputDirectory.Pin(path, create: true);
            ShellLaunchService.FireAndForgetOpenPath(path);
        }
        catch (Exception ex)
        {
            App.Log($"[StorageOverview] Failed to open export folder hr=0x{ex.HResult:X8}");
            _ = ShowInfoDialogAsync(
                _localizationService.T("Settings.Dialog.OpenStorageFailedTitle"),
                _localizationService.Format("Settings.Dialog.OpenStorageFailedBody", ex.Message));
        }
    }

    private async void StorageOverviewChangeExportButton_Click(object sender, RoutedEventArgs e)
    {
        while (SettingsRoot.XamlRoot is not null && !_isClosed)
        {
            string? folderPath = await FolderPickerService.PickFolderAsync(_hWnd);
            if (string.IsNullOrWhiteSpace(folderPath) || _isClosed || SettingsRoot.XamlRoot is null)
            {
                return;
            }

            var (isValid, normalizedPath) = await ValidateNonAppDataSlotAndShowErrorAsync(
                StoragePathSlot.CustomWidgetExport,
                folderPath);
            if (!isValid)
            {
                continue;
            }

            _managedStorageSettingsViewModel.SetCustomWidgetExportRootPath(normalizedPath);
            RefreshStorageOverviewExportCard();
            return;
        }
    }

    private void StorageOverviewResetExportButton_Click(object sender, RoutedEventArgs e)
    {
        _managedStorageSettingsViewModel.SetCustomWidgetExportRootPath(string.Empty);
        RefreshStorageOverviewExportCard();
    }

    private async Task<(bool IsValid, string NormalizedPath)> ValidateNonAppDataSlotAndShowErrorAsync(
        StoragePathSlot targetSlot,
        string candidatePath)
    {
        AppDataStorageOverviewSnapshot? overview = null;
        try
        {
            overview = await _dataActions.GetAppDataStorageOverviewAsync();
        }
        catch
        {
        }

        string activeAppData = overview?.EffectiveRootPath ?? DeskBoxDataPathService.Current.RootPath;
        string activeBackup = _backupSettingsViewModel.State.EffectiveLocalDirectory;
        if (string.IsNullOrWhiteSpace(activeBackup))
        {
            string configuredBackup = _settingsService.Settings.Backup.AutomaticBackupDirectory;
            activeBackup = !string.IsNullOrWhiteSpace(configuredBackup)
                ? configuredBackup
                : Path.Combine(DeskBoxDataPathService.Current.RecoveryDirectory, "automatic");
        }

        var snapshot = new StoragePathSlotSnapshot(
            FileWidgetStorageRoot: ViewModel.ManagedStorageRootPath,
            AppDataRoot: activeAppData,
            AutomaticBackupRoot: activeBackup,
            CustomWidgetExportRoot: _managedStorageSettingsViewModel.EffectiveCustomWidgetExportRootPath);

        StoragePathValidationResult validation = await Task.Run(() =>
            StoragePathMutualExclusionValidator.ValidateCandidate(
                targetSlot,
                candidatePath,
                snapshot,
                AppDistributionService.Current.IsMicrosoftStore));

        if (!validation.IsValid)
        {
            await ShowStorageValidationProblemDialogAsync(validation.Problem, validation.ConflictingPath);
            return (false, validation.NormalizedPath);
        }

        return (true, validation.NormalizedPath);
    }

    private async Task ShowStorageValidationProblemDialogAsync(
        StoragePathValidationProblem problem,
        string? conflictingPath)
    {
        if (_isClosed || SettingsRoot.XamlRoot is null)
        {
            return;
        }

        string conflictDisplay = conflictingPath ?? string.Empty;
        string body = problem switch
        {
            StoragePathValidationProblem.DesktopOverlap =>
                _localizationService.T("Settings.ManagedPath.Error.DesktopOverlapBody"),
            StoragePathValidationProblem.StoreVirtualizedAppData =>
                _localizationService.T("Widget.DropBlocked.StoreVirtualizedAppData"),
            StoragePathValidationProblem.OverlapsFileWidgetStorage =>
                _localizationService.Format("Settings.StorageOverview.Validation.OverlapsFileWidget", conflictDisplay),
            StoragePathValidationProblem.OverlapsAppDataRoot =>
                _localizationService.Format("Settings.StorageOverview.Validation.OverlapsAppData", conflictDisplay),
            StoragePathValidationProblem.OverlapsAutomaticBackup =>
                _localizationService.Format("Settings.StorageOverview.Validation.OverlapsBackup", conflictDisplay),
            StoragePathValidationProblem.OverlapsCustomWidgetExport =>
                _localizationService.Format("Settings.StorageOverview.Validation.OverlapsExport", conflictDisplay),
            StoragePathValidationProblem.RemovableOrTransientDrive or StoragePathValidationProblem.NetworkPath =>
                _localizationService.T("Settings.StorageOverview.Validation.RemovableOrNetwork"),
            StoragePathValidationProblem.CloudSyncedDirectory =>
                _localizationService.Format("Settings.StorageOverview.Validation.CloudSync", conflictDisplay),
            StoragePathValidationProblem.ReparsePointInChain or StoragePathValidationProblem.LowIntegrityAppData =>
                _localizationService.T("Settings.StorageOverview.Validation.ReparseOrVirtualized"),
            _ =>
                _localizationService.T("Settings.StorageOverview.Validation.DriveOrSystemRoot"),
        };

        string title = problem == StoragePathValidationProblem.DesktopOverlap
            ? _localizationService.T("Settings.ManagedPath.Error.DesktopOverlapTitle")
            : _localizationService.T("Settings.StorageOverview.Validation.Title");

        await ShowInfoDialogAsync(title, body);
    }
}
