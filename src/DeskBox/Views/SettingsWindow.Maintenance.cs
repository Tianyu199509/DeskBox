using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private void RefreshDragDropPermissionButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.RefreshDragDropPermissionDiagnostic();
    }

    private async void ResyncRuntimeStateButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResyncRuntimeStateAsync();
    }

    private async void RecalibrateLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !button.IsEnabled) return;
        button.IsEnabled = false;
        string message;
        try
        {
            int count = await _widgetActions.RecalibrateDisplayLayoutAsync();
            message = _localizationService.Format("Settings.Displays.Recalibrate.Done", count);
        }
        catch (Exception ex)
        {
            App.Log($"[Displays] Recalibration failed: {ex.Message}");
            message = _localizationService.T("Settings.Displays.Recalibrate.Failed");
        }
        finally { button.IsEnabled = true; }
        if (!_isClosed && SettingsRoot.XamlRoot is not null)
            await ShowInfoDialogAsync(_localizationService.T("Settings.Displays.Recalibrate"), message);
    }

    private async void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        var includeStudioCheckBox = new CheckBox
        {
            IsChecked = true,
            Content = new TextBlock
            {
                Text = _localizationService.T("Settings.Diagnostics.IncludeStudioContext"),
                TextWrapping = TextWrapping.Wrap
            }
        };
        var confirmPanel = new StackPanel { Spacing = 12 };
        confirmPanel.Children.Add(new TextBlock
        {
            Text = _localizationService.T("Settings.Diagnostics.ConfirmBody"),
            TextWrapping = TextWrapping.Wrap
        });
        confirmPanel.Children.Add(includeStudioCheckBox);

        var confirmDialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
            Title = _localizationService.T("Settings.Diagnostics.ConfirmTitle"),
            PrimaryButtonText = _localizationService.T("Settings.Diagnostics.ConfirmExport"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = confirmPanel
        };

        if (await ShowDialogWhenFreeAsync(() => confirmDialog) != ContentDialogResult.Primary ||
            _isClosed ||
            SettingsRoot.XamlRoot is null)
        {
            return;
        }

        bool includeStudioRecentContext = includeStudioCheckBox.IsChecked == true;

        FolderPickResult pick = await FolderPickerService.PickFolderWithOutcomeAsync(
            _hWnd,
            "Settings.ExportDiagnostics");
        string? folderPath = pick.Folder;
        if (pick.Outcome == FolderPickOutcome.Failed)
        {
            string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktopPath) && Directory.Exists(desktopPath))
            {
                App.Log($"[DiagnosticsBundle] Folder picker failed (hr=0x{pick.HResult:X8}); falling back to Desktop.");
                folderPath = desktopPath;
            }
        }

        if (string.IsNullOrWhiteSpace(folderPath) || _isClosed || SettingsRoot.XamlRoot is null)
        {
            return;
        }

        if (Services.DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(folderPath))
        {
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.Diagnostics.FailedTitle"),
                _localizationService.T("Widget.DropBlocked.StoreVirtualizedAppData"));
            return;
        }

        ExportDiagnosticsButton.IsEnabled = false;
        try
        {
            string archivePath = await _appActions.ExportDiagnosticBundleAsync(
                folderPath,
                includeStudioRecentContext);
            ShellLaunchService.FireAndForgetRevealInExplorer(archivePath);
            if (!_isClosed && SettingsRoot.XamlRoot is not null)
            {
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.Diagnostics.SuccessTitle"),
                    _localizationService.Format("Settings.Diagnostics.SuccessBody", archivePath));
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DiagnosticsBundle] Export failed: {ex}");
            if (!_isClosed && SettingsRoot.XamlRoot is not null)
            {
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.Diagnostics.FailedTitle"),
                    _localizationService.Format("Settings.Diagnostics.FailedBody", ex.Message));
            }
        }
        finally
        {
            if (!_isClosed)
            {
                ExportDiagnosticsButton.IsEnabled = true;
            }
        }
    }

    private async void RepairDragDropPermissionButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        var result = ViewModel.RepairDragDropPermission();
        if (result.RequiresStartupSettings)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                Title = _localizationService.T("Settings.AutoStart.Title"),
                PrimaryButtonText = _localizationService.T(
                    "Settings.AutoStart.OpenSystemSettings"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                Content = new TextBlock
                {
                    Text = _localizationService.T(
                        "Settings.AutoStart.WindowsDisabled"),
                    TextWrapping = TextWrapping.Wrap
                }
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await OpenStartupAppsSettingsAsync();
            }

            return;
        }

        if (result.NeedsRelaunch)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                Title = _localizationService.T("Settings.DragDropPermission.RelaunchTitle"),
                PrimaryButtonText = _localizationService.T("Settings.DragDropPermission.RelaunchButton"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                Content = new TextBlock
                {
                    Text = _localizationService.T("Settings.DragDropPermission.RelaunchBody"),
                    TextWrapping = TextWrapping.Wrap
                }
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                string relaunchArgs = $"--await-parent-exit {Environment.ProcessId}";
                if (await Task.Run(() => _appActions.TryRelaunchAsExplorerUser(relaunchArgs)))
                {
                    // Same trap as the elevation notice: a bare inline
                    // Application.Exit() is deferred through the XAML message
                    // loop and never consumed. The full shutdown path carries
                    // the deadline and Environment.Exit fallbacks.
                    await _appActions.ShutdownForRestartAsync();
                }
                else
                {
                    await ShowInfoDialogAsync(
                        _localizationService.T("Settings.DragDropPermission.RelaunchFailedTitle"),
                        _localizationService.T("Settings.DragDropPermission.RelaunchFailedBody"));
                }
            }

            return;
        }

        await ShowInfoDialogAsync(
            _localizationService.T(result.Success
                ? "Settings.DragDropPermission.RepairCompleteTitle"
                : "Settings.DragDropPermission.RepairFailedTitle"),
            result.Success
                ? _localizationService.Format("Settings.DragDropPermission.RepairCompleteBody", result.RepairedCount)
                : result.FailureMessage);
    }

    private async void OpenUacSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        IntPtr ownerHwnd = _hWnd;
        await Task.Run(() => DragDropPermissionService.OpenUserAccountControlSettings(ownerHwnd));
    }

    private async void ExportDataBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null || _backupCommands.IsStopping)
        {
            return;
        }

        bool includeClipboard = false;
        ContentDialogResult dialogResult = await ShowDialogWhenFreeAsync(() =>
        {
            Brush? cardBg = NeutralInteractionBrush.ResolveThemedResource("CardBackgroundFillColorDefaultBrush", SettingsRoot);
            Brush? cardBorder = NeutralInteractionBrush.ResolveThemedResource("CardStrokeColorDefaultBrush", SettingsRoot);
            Brush? secondaryFg = NeutralInteractionBrush.ResolveThemedResource("TextFillColorSecondaryBrush", SettingsRoot);

            var includeClipboardCheckBox = new CheckBox
            {
                Content = _localizationService.T("Settings.DataBackup.ExportIncludeClipboard"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                IsChecked = includeClipboard
            };
            includeClipboardCheckBox.Checked += (_, _) => includeClipboard = true;
            includeClipboardCheckBox.Unchecked += (_, _) => includeClipboard = false;

            var optionCard = new Border
            {
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = cardBg,
                BorderBrush = cardBorder,
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        includeClipboardCheckBox,
                        new TextBlock
                        {
                            Text = _localizationService.T("Settings.DataBackup.ExportIncludeClipboardNote"),
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = secondaryFg,
                            FontSize = 12.5,
                            LineHeight = 19,
                            Margin = new Thickness(28, 0, 0, 0)
                        }
                    }
                }
            };

            return new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                Title = _localizationService.T("Settings.DataBackup.ExportOptionsTitle"),
                PrimaryButtonText = _localizationService.T("Settings.DataBackup.ExportChooseFolderButton"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                Content = new StackPanel
                {
                    Spacing = 12,
                    MinWidth = 360,
                    MaxWidth = 440,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = _localizationService.T("Settings.DataBackup.ExportOptionsSubtitle"),
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = secondaryFg,
                            FontSize = 13,
                            LineHeight = 19
                        },
                        optionCard
                    }
                }
            };
        });
        if (dialogResult != ContentDialogResult.Primary ||
            _isClosed ||
            _backupCommands.IsStopping)
        {
            return;
        }
        string? folderPath = await FolderPickerService.PickFolderAsync(_hWnd);
        if (string.IsNullOrWhiteSpace(folderPath) || _isClosed || _backupCommands.IsStopping)
        {
            return;
        }

        if (Services.DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(folderPath))
        {
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.FailedTitle"),
                _localizationService.T("Widget.DropBlocked.StoreVirtualizedAppData"));
            return;
        }

        ExportDataBackupButton.IsEnabled = false;
        try
        {
            string backupPath = await _backupCommands.ExportAsync(folderPath, includeClipboard: includeClipboard);
            if (_isClosed || _backupCommands.IsStopping) return;
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.SuccessTitle"),
                _localizationService.Format("Settings.DataBackup.SuccessBody", backupPath));
            ShellLaunchService.FireAndForgetRevealInExplorer(backupPath);
        }
        catch (OperationCanceledException) when (_backupCommands.IsStopping) { }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Manual export failed: {ex}");
            if (_isClosed || _backupCommands.IsStopping) return;
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.FailedTitle"),
                _localizationService.Format("Settings.DataBackup.FailedBody", ex.Message));
        }
        finally
        {
            if (!_isClosed && !_backupCommands.IsStopping) ExportDataBackupButton.IsEnabled = true;
        }
    }

    private async void RestoreDataBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        string? backupPath;
        try
        {
            backupPath = await FileOpenPickerService.PickSingleFileAsync(
                _hWnd,
                [".zip"],
                PickerLocationId.DocumentsLibrary);
        }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Restore picker failed: {ex}");
            if (!_isClosed && SettingsRoot.XamlRoot is not null)
            {
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.DataBackup.RestoreFailedTitle"),
                    _localizationService.Format("Settings.DataBackup.RestoreFailedBody", FormatBackupError(ex)));
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(backupPath) || _isClosed || SettingsRoot.XamlRoot is null)
        {
            return;
        }

        await RestoreDataBackupFromPathAsync(backupPath);
    }

    private async Task RestoreDataBackupFromPathAsync(string archivePath)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        RestoreDataBackupButton.IsEnabled = false;
        ExportDataBackupButton.IsEnabled = false;
        bool restartScheduled = false;
        try
        {
            DeskBoxRestorePreparation preparation = await _restoreActions.PrepareRestoreAsync(
                archivePath);
            string integrityWarning = preparation.HasIntegrityManifest
                ? string.Empty
                : $"\n\n{_localizationService.T("Settings.DataBackup.LegacyIntegrityWarning")}";
            string newerVersionWarning = preparation.IsFromNewerAppVersion
                ? $"\n\n{_localizationService.Format(
                    "Settings.DataBackup.RestoreNewerVersionWarning",
                    preparation.AppVersion)}"
                : string.Empty;
            var dialog = new ContentDialog
            {
                XamlRoot = SettingsRoot.XamlRoot,
                RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
                Title = _localizationService.T("Settings.DataBackup.RestoreConfirmTitle"),
                PrimaryButtonText = _localizationService.T("Settings.DataBackup.RestoreConfirmButton"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock
                {
                    Text = _localizationService.Format(
                        "Settings.DataBackup.RestoreConfirmBody",
                        preparation.BackupCreatedAtUtc.ToLocalTime().ToString("g"),
                        preparation.AppVersion,
                        preparation.FileCount,
                        ViewModel.FormatBytes(preparation.TotalUncompressedBytes),
                        integrityWarning + newerVersionWarning),
                    TextWrapping = TextWrapping.Wrap
                }
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                await _restoreActions.CancelPendingRestoreAsync();
                return;
            }

            // The pending marker was written before this dialog opened;
            // persist the confirmation now so a crash, hidden window, or
            // exit between here and the relaunch discards the restore at
            // the next launch instead of applying it unconfirmed.
            if (!await _restoreActions.ConfirmPendingFullRestoreAsync())
            {
                await _restoreActions.CancelPendingRestoreAsync();
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.DataBackup.RestoreFailedTitle"),
                    _localizationService.Format("Settings.DataBackup.RestoreFailedBody", string.Empty));
                return;
            }

            AppRelaunchScheduleResult relaunch = _appActions.ScheduleRestartAfterCurrentProcessExit();
            if (!relaunch.Started)
            {
                await _restoreActions.CancelPendingRestoreAsync();
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.DataBackup.RestartFailedTitle"),
                    _localizationService.Format(
                        "Settings.DataBackup.RestartFailedBody",
                        relaunch.ErrorMessage ?? string.Empty));
                return;
            }

            restartScheduled = true;
            await _appActions.ShutdownForRestartAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Restore preparation failed: {ex}");
            if (!restartScheduled)
            {
                await _restoreActions.CancelPendingRestoreAsync();
            }
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.RestoreFailedTitle"),
                _localizationService.Format("Settings.DataBackup.RestoreFailedBody", FormatBackupError(ex)));
        }
        finally
        {
            if (!restartScheduled && !_isClosed)
            {
                RestoreDataBackupButton.IsEnabled = true;
                ExportDataBackupButton.IsEnabled = true;
            }
        }
    }

    private async void CreateBackupSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backupCommands.IsStopping) return;
        CreateBackupSnapshotButton.IsEnabled = false;
        RefreshBackupSnapshotsButton.IsEnabled = false;
        try
        {
            var result = await _backupCommands.CreateSnapshotNowAsync();
            if (_isClosed || _backupCommands.IsStopping) return;
            string? snapshotPath = result.ArchivePath;
            if (snapshotPath is null)
            {
                await ShowInfoDialogAsync(
                    _localizationService.T("Settings.DataBackup.FailedTitle"),
                    _localizationService.Format(
                        "Settings.DataBackup.FailedBody",
                        result.Error ?? _localizationService.T("Settings.DataBackup.Snapshots.Empty")));
                return;
            }

            await RefreshBackupSnapshotInventoryAsync();
            ShellLaunchService.FireAndForgetRevealInExplorer(snapshotPath);
        }
        catch (OperationCanceledException) when (_backupCommands.IsStopping) { }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Immediate snapshot failed: {ex}");
            if (_isClosed || _backupCommands.IsStopping) return;
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.FailedTitle"),
                _localizationService.Format("Settings.DataBackup.FailedBody", ex.Message));
        }
        finally
        {
            if (!_isClosed && !_backupCommands.IsStopping)
            {
                CreateBackupSnapshotButton.IsEnabled = true;
                RefreshBackupSnapshotsButton.IsEnabled = true;
            }
        }
    }

    private async void ChangeAutomaticBackupDirectoryButton_Click(object sender, RoutedEventArgs e)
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

        if (!_backupSettingsViewModel.IsValidLocalDirectory(
                folderPath,
                out string? rejectionReasonKey))
        {
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.AutomaticBackupDirectory.InvalidTitle"),
                _localizationService.T(rejectionReasonKey ?? "Settings.DataBackup.AutomaticBackupDirectory.InvalidPath"));
            return;
        }

        var (isSlotValid, validatedBackupPath) = await ValidateNonAppDataSlotAndShowErrorAsync(
            StoragePathSlot.AutomaticBackup,
            folderPath);
        if (!isSlotValid)
        {
            return;
        }

        _backupSettingsViewModel.UpdateLocalDirectory(validatedBackupPath);
        await RefreshBackupSnapshotInventoryAsync();
        await RefreshStorageOverviewCardsAsync();
    }

    private async void ResetAutomaticBackupDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        _backupSettingsViewModel.UpdateLocalDirectory(string.Empty);
        await RefreshBackupSnapshotInventoryAsync();
        await RefreshStorageOverviewCardsAsync();
    }

    private void OpenBackupFolderButton_Click(object sender, RoutedEventArgs e)
    {
        // With a custom folder configured, open it directly; otherwise keep the
        // pre-existing behavior of opening the recovery root that contains the
        // default "automatic" snapshot folder.
        string directory = _backupSettingsViewModel.State.LocalOpenDirectory;
        Directory.CreateDirectory(directory);
        ShellLaunchService.FireAndForgetRevealInExplorer(directory);
    }

    private async void RefreshBackupSnapshotsButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshBackupSnapshotInventoryAsync();
    }

    private async Task RefreshBackupSnapshotInventoryAsync()
    {
        if (_isRefreshingBackupSnapshots || BackupSnapshotsList is null)
        {
            return;
        }

        _isRefreshingBackupSnapshots = true;
        RefreshBackupSnapshotsButton.IsEnabled = false;
        try
        {
            IReadOnlyList<DeskBoxBackupSnapshotInfo> snapshots =
                await _restoreActions.GetSnapshotInventoryAsync();
            var rows = snapshots.Select(snapshot =>
            {
                string kind = snapshot.Kind == "pre-restore"
                    ? _localizationService.T("Settings.DataBackup.Snapshots.PreRestore")
                    : _localizationService.T("Settings.DataBackup.Snapshots.Automatic");
                string status = snapshot.IsReadable
                    ? _localizationService.T("Settings.DataBackup.Snapshots.Readable")
                    : _localizationService.T("Settings.DataBackup.Snapshots.Unreadable");
                string title = $"{kind} · {snapshot.CreatedAtUtc.ToLocalTime():g}";
                string details = $"{ViewModel.FormatBytes(snapshot.SizeBytes)} · {status}\n{Path.GetFileName(snapshot.Path)}";
                return new BackupSnapshotListItem(snapshot.Path, title, details, snapshot.IsReadable);
            }).ToArray();

            BackupSnapshotsList.ItemsSource = rows.Cast<object>().ToArray();
            BackupSnapshotSummaryText.Text = rows.Length == 0
                ? _localizationService.T("Settings.DataBackup.Snapshots.Empty")
                : _localizationService.Format(
                    "Settings.DataBackup.Snapshots.Summary",
                    rows.Length,
                    ViewModel.FormatBytes(snapshots.Sum(snapshot => snapshot.SizeBytes)),
                    snapshots[0].CreatedAtUtc.ToLocalTime().ToString("g"));
            if (AutomaticBackupEntryCard is { } card)
            {
                card.Description = BackupSnapshotSummaryText.Text;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Snapshot inventory failed: {ex}");
            BackupSnapshotsList.ItemsSource = null;
            BackupSnapshotSummaryText.Text = _localizationService.Format(
                "Settings.DataBackup.FailedBody",
                ex.Message);
        }
        finally
        {
            RefreshBackupSnapshotsButton.IsEnabled = true;
            _isRefreshingBackupSnapshots = false;
        }
    }

    private async void RestoreSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BackupSnapshotListItem item } && item.CanRestore)
        {
            await RestoreDataBackupFromPathAsync(item.Path);
        }
    }

    private async void DeleteSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null || sender is not Button { DataContext: BackupSnapshotListItem item })
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T("Settings.DataBackup.Snapshots.DeleteConfirmTitle"),
            PrimaryButtonText = _localizationService.T("Settings.DataBackup.Snapshots.Delete"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = _localizationService.Format(
                    "Settings.DataBackup.Snapshots.DeleteConfirmBody",
                    item.Title),
                TextWrapping = TextWrapping.Wrap
            }
        };

        if (await ShowDialogWhenFreeAsync(() => dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await _restoreActions.DeleteSnapshotAsync(item.Path);
            await RefreshBackupSnapshotInventoryAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[DataBackup] Snapshot deletion failed: {ex}");
            await ShowInfoDialogAsync(
                _localizationService.T("Settings.DataBackup.FailedTitle"),
                _localizationService.Format("Settings.DataBackup.FailedBody", ex.Message));
        }
    }

    private async void CheckAttachmentHealthButton_Click(object sender, RoutedEventArgs e)
    {
        CheckAttachmentHealthButton.IsEnabled = false;
        AttachmentHealthSummaryText.Text = _localizationService.T("Settings.AttachmentHealth.Checking");
        try
        {
            DeskBoxAttachmentHealthReport report = await _restoreActions.ScanAttachmentHealthAsync();
            string key = report.UnreadableStoreCount > 0
                ? "Settings.AttachmentHealth.Partial"
                : report.IsHealthy
                    ? "Settings.AttachmentHealth.Healthy"
                    : "Settings.AttachmentHealth.Issues";
            AttachmentHealthSummaryText.Text = _localizationService.Format(
                key,
                report.ReferencedFileCount,
                report.MissingLinkedFiles.Count,
                report.MissingManagedFiles.Count,
                report.OrphanManagedFiles.Count,
                report.UnreadableStoreCount);
        }
        catch (Exception ex)
        {
            App.Log($"[AttachmentHealth] Scan failed: {ex}");
            AttachmentHealthSummaryText.Text = _localizationService.Format(
                "Settings.AttachmentHealth.Failed",
                ex.Message);
        }
        finally
        {
            CheckAttachmentHealthButton.IsEnabled = true;
        }
    }

    private async void RestoreDefaultSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = _localizationService.T("Settings.Dialog.RestoreTitle"),
            PrimaryButtonText = _localizationService.T("Common.Reset"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = _localizationService.T("Settings.Dialog.RestoreBody"),
                TextWrapping = TextWrapping.Wrap
            }
        };

        if (await ShowDialogWhenFreeAsync(() => dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await ViewModel.RestoreDefaultPreferencesAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsWindow] RestoreDefaultPreferences failed: {ex.Message}");
        }
    }

}
