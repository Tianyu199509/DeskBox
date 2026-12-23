using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.ShellIntegration;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinRT.Interop;

namespace DeskBox;

public partial class App
{
    private ShellContextMenuStateWriter? _shellMenuStateWriter;
    private ShellContextMenuCommandServer? _shellMenuCommandServer;
    private DirectShellSparsePackageRegistrar? _sparsePackageRegistrar;
    private bool? _lastShellContextMenuEnabled;
    private Window? _activeShellMoreWidgetsWindow;
    // 0 = not shown yet, 1 = shown or being shown (see ShowElevatedShellCommandRejectionNoticeOnce).
    private int _shellMenuElevatedRejectionNoticeShown;

    private void StartShellContextMenuRuntime()
    {
        if (_shellMenuCommandServer is not null || IsShuttingDown)
        {
            return;
        }

        _sparsePackageRegistrar = new DirectShellSparsePackageRegistrar(DistributionService, log: Log);
        _shellMenuStateWriter = new ShellContextMenuStateWriter(
            BuildCurrentShellMenuStateDocument,
            () => ShellContextMenuStateWriter.ResolveDefaultStateFilePaths(DeskBoxDataPathService.Current),
            Log);

        bool initialEnabled = SettingsService.Settings.Core.EnableShellContextMenu;
        _lastShellContextMenuEnabled = initialEnabled;
        _shellMenuStateWriter.WriteSnapshot(force: true);
        ScheduleShellMenuStateRefreshWhileShellUnresolved();

        ScreenHomeChanged += OnShellMenuSourceChanged;
        SettingsService.SettingsChanged += OnShellMenuSourceChanged;
        SettingsService.LocalPersistCompleted += OnShellMenuLocalPersistCompleted;
        SettingsService.LayoutPersistCompleted += OnShellMenuSourceChanged;
        SettingsService.ExternalSnapshotApplied += OnShellMenuExternalSnapshotApplied;
        LocalizationService.LanguageChanged += OnShellMenuSourceChanged;
        if (WidgetManager is { } widgetManager)
        {
            widgetManager.QuickCaptureFileWidgetTargetChanged += OnShellMenuSourceChanged;
            widgetManager.NativeWidgetVisibilityChanged += OnShellMenuVisibilityChanged;
        }

        _shellMenuCommandServer = new ShellContextMenuCommandServer(
            DeskBoxDataPathService.Current.ShellIpcPipeName,
            (envelope, _) => UiDispatch.RunAsync(() => HandleShellContextMenuCommandAsync(envelope)),
            Log);
        _shellMenuCommandServer.Start();

        if (!SuppressFileMutatingStartup && !DeskBoxDataPathService.Current.IsDevelopmentRoot)
        {
            string appDir = AppContext.BaseDirectory;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (!IsShuttingDown && _sparsePackageRegistrar is { } registrar)
                    {
                        await registrar.ReconcileAsync(
                            SettingsService.Settings.Core.EnableShellContextMenu,
                            appDir).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Log($"[ShellMenu] Startup Sparse MSIX reconcile warning: {ex.Message}");
                }
            });
        }
    }

    // Up to five minutes of refreshes, one per re-probe interval, while the shell is missing.
    private const int ShellMenuShellResolveMaxRefreshes = 60;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _shellMenuShellResolveTimer;

    // DeskBox can be up before Explorer (logon autostart, an elevated scheduled task). The
    // first snapshot then cannot say whether an elevated DeskBox must hide its file commands:
    // the shell probe found no shell to compare against. Keep rewriting the snapshot until the
    // probe resolves. The command gate re-probes on its own; this only keeps the menu in sync.
    private void ScheduleShellMenuStateRefreshWhileShellUnresolved()
    {
        if (_shellMenuShellResolveTimer is not null ||
            IsShuttingDown ||
            DragDropPermissionService.IsShellElevationResolvedCached() ||
            !DragDropPermissionService.IsCurrentProcessElevatedCached())
        {
            return;
        }

        Log("[ShellMenu] Shell elevation not resolved yet (no Explorer); file-command visibility refreshes when the shell answers");
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer = UiDispatcherQueue.CreateTimer();
        _shellMenuShellResolveTimer = timer;
        timer.Interval = TimeSpan.FromMilliseconds(DragDropPermissionService.UnknownExplorerReprobeIntervalMs);
        int refreshes = 0;
        timer.Tick += (sender, _) =>
        {
            // Building the snapshot is what re-probes the shell (rate-limited by the service).
            _shellMenuStateWriter?.WriteSnapshot();
            refreshes++;
            if (IsShuttingDown ||
                refreshes >= ShellMenuShellResolveMaxRefreshes ||
                DragDropPermissionService.IsShellElevationResolvedCached())
            {
                sender.Stop();
                _shellMenuShellResolveTimer = null;
            }
        };
        timer.Start();
    }

    private void ShutdownShellContextMenuRuntime()
    {
        CloseActiveShellMoreWidgetsWindow();

        if (_shellMenuShellResolveTimer is { } resolveTimer)
        {
            _shellMenuShellResolveTimer = null;
            resolveTimer.Stop();
        }

        if (SettingsService is not null)
        {
            ScreenHomeChanged -= OnShellMenuSourceChanged;
            SettingsService.SettingsChanged -= OnShellMenuSourceChanged;
            SettingsService.LocalPersistCompleted -= OnShellMenuLocalPersistCompleted;
            SettingsService.LayoutPersistCompleted -= OnShellMenuSourceChanged;
            SettingsService.ExternalSnapshotApplied -= OnShellMenuExternalSnapshotApplied;
        }

        if (LocalizationService is not null)
        {
            LocalizationService.LanguageChanged -= OnShellMenuSourceChanged;
        }

        if (WidgetManager is { } widgetManager)
        {
            widgetManager.QuickCaptureFileWidgetTargetChanged -= OnShellMenuSourceChanged;
            widgetManager.NativeWidgetVisibilityChanged -= OnShellMenuVisibilityChanged;
        }

        // Write final cold-state snapshot so exited menu displays neutral "显隐格子" ("Show / hide widgets").
        if (_shellMenuStateWriter is { } stateWriter && SettingsService is not null && LocalizationService is not null)
        {
            var coldWriter = new ShellContextMenuStateWriter(
                () => BuildCurrentShellMenuStateDocument(widgetsVisibilityOverride: null, useNeutralWhenExited: true),
                () => ShellContextMenuStateWriter.ResolveDefaultStateFilePaths(DeskBoxDataPathService.Current),
                Log);
            coldWriter.WriteSnapshot(force: true);
        }

        if (_shellMenuCommandServer is { } server)
        {
            _shellMenuCommandServer = null;
            _ = server.DisposeAsync().AsTask();
        }
    }

    private void OnShellMenuLocalPersistCompleted(long _) => OnShellMenuSourceChanged();

    private void OnShellMenuExternalSnapshotApplied(AppSettings _, AppSettings __) => OnShellMenuSourceChanged();

    private void OnShellMenuVisibilityChanged(bool _) => OnShellMenuSourceChanged();

    private void OnShellMenuSourceChanged()
    {
        if (IsShuttingDown || SettingsService is null)
        {
            return;
        }

        if (UiDispatcherQueue is { HasThreadAccess: true }) WidgetManager?.RefreshDisconnectedCount();
        else if (WidgetManager?.HiddenOnDisconnectedScreens > 0)
            UiDispatcherQueue?.TryEnqueue(() => WidgetManager?.RefreshDisconnectedCount());
        _shellMenuStateWriter?.WriteSnapshot();

        bool currentEnabled = SettingsService.Settings.Core.EnableShellContextMenu;
        if (_lastShellContextMenuEnabled == currentEnabled)
        {
            return;
        }

        _lastShellContextMenuEnabled = currentEnabled;
        if (!DeskBoxDataPathService.Current.IsDevelopmentRoot &&
            _sparsePackageRegistrar is { } registrar)
        {
            string appDir = AppContext.BaseDirectory;
            _ = Task.Run(async () =>
            {
                try
                {
                    await registrar.ReconcileAsync(currentEnabled, appDir).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"[ShellMenu] Live Sparse MSIX reconcile warning: {ex.Message}");
                }
            });
        }
    }

    private ShellMenuStateDocument BuildCurrentShellMenuStateDocument() =>
        BuildCurrentShellMenuStateDocument(widgetsVisibilityOverride: null, useNeutralWhenExited: false);

    private ShellMenuStateDocument BuildCurrentShellMenuStateDocument(
        bool? widgetsVisibilityOverride,
        bool useNeutralWhenExited)
    {
        DeskBoxDataPathService dataPaths = DeskBoxDataPathService.Current;
        bool enabled = SettingsService?.Settings.Core.EnableShellContextMenu ?? !DistributionService.IsMicrosoftStore;
        bool elevatedAboveShell = DragDropPermissionService.IsCurrentProcessElevatedAboveShellCached();
        string channel = (DistributionService.IsMicrosoftStore || DistributionService.IsStorePackageIdentity)
            ? "Store"
            : "Direct";
        string? rawMruId = SettingsService?.Settings.QuickCapture.LastQuickCaptureFileWidgetId;
        IReadOnlyList<QuickCaptureFileWidgetTarget> targets =
            WidgetManager?.GetQuickCaptureFileWidgetTargets() ?? [];
        bool? widgetsVisible = useNeutralWhenExited
            ? null
            : (widgetsVisibilityOverride ?? WidgetManager?.HasVisibleWidgets);

        var entries = new ShellMenuWidgetEntry[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            QuickCaptureFileWidgetTarget target = targets[i];
            entries[i] = new ShellMenuWidgetEntry(target.WidgetId, target.Name);
        }

        return new ShellMenuStateDocument(
            SchemaVersion: 1,
            Channel: channel,
            Enabled: enabled,
            InstanceScope: dataPaths.InstanceScope,
            PipeName: dataPaths.ShellIpcPipeName,
            ActivationEventName: dataPaths.ActivationEventName,
            PendingImportsDir: Path.Combine(
                dataPaths.RootPath,
                ShellContextMenuConstants.PendingImportsSubdirectoryName),
            ExePath: AppExecutablePath.ResolveMainExecutablePath(),
            MruWidgetId: string.IsNullOrWhiteSpace(rawMruId) ? null : rawMruId.Trim(),
            Widgets: entries,
            Strings: ShellContextMenuStateWriter.BuildLocalizedStrings(LocalizationService.T, widgetsVisible),
            HiddenDisplayWidgets: !useNeutralWhenExited && WidgetManager?.HiddenOnDisconnectedScreens is > 0
                ? LocalizationService.Format("DisplayScope.Find", WidgetManager.HiddenOnDisconnectedScreens) : null,
            SuppressFileOperations: ShellContextMenuCommandGate.ShouldSuppressFileOperations(
                useNeutralWhenExited,
                elevatedAboveShell));
    }

    internal async Task<bool> DrainPendingShellContextMenuCommandsAsync()
    {
        if (IsShuttingDown)
        {
            return false;
        }

        ShellContextMenuCommandServer? server = _shellMenuCommandServer;
        if (server is null)
        {
            return false;
        }

        IReadOnlyList<string> queueDirs =
            ShellContextMenuCommandServer.ResolvePendingQueueDirectories(DeskBoxDataPathService.Current);
        int drained = await server.DrainPendingQueueDirectoriesAsync(queueDirs);
        return drained > 0;
    }

    private async Task<ShellCommandResult> HandleShellContextMenuCommandAsync(ShellContextMenuCommandEnvelope command)
    {
        ShellCommandResult result;
        bool sourceRetained = false;
        try
        {
            result = await DispatchShellCommandAsync(command);
        }
        catch (Exception ex)
        {
            result = ex is FileService.IFileTransferWithCompletedResults partial && partial.CompletedResults.Count > 0
                ? ShellCommandResult.Partial : ShellCommandResult.Unknown;
            sourceRetained = ex is FileService.FileTransferSourceCleanupException ||
                ex.InnerException is FileService.FileTransferSourceCleanupException;
            Log($"[ShellMenu] action={command.Action} outcome={result}: {ex.Message}");
        }

        if (result is ShellCommandResult.Partial or ShellCommandResult.Unknown)
            DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                "shell-import-incomplete", LocalizationService.T(sourceRetained
                    ? "ShellMenu.Notice.SourceRetained" : "Widget.Error.OperationIncomplete"),
                DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), SettingsService);
        return result;
    }

    private async Task<ShellCommandResult> DispatchShellCommandAsync(ShellContextMenuCommandEnvelope command)
    {
        if (IsShuttingDown || command is null || string.IsNullOrWhiteSpace(command.Action))
        {
            return ShellCommandResult.Rejected;
        }

        string action = command.Action.Trim();
        string[] paths = command.Paths ?? [];

        // Authoritative gate: both the named pipe and the cold-start queue land here,
        // so the transport that carried a command never decides whether it is served.
        if (ShellContextMenuCommandGate.ShouldReject(
                action,
                SettingsService?.Settings.Core.EnableShellContextMenu ?? !DistributionService.IsMicrosoftStore,
                DragDropPermissionService.IsCurrentProcessElevatedAboveShellCached(),
                out string rejectReason))
        {
            Log($"[ShellMenu] Rejected action={action} items={paths.Length} reason={rejectReason}");
            if (rejectReason == ShellContextMenuCommandGate.ReasonElevatedAboveShell)
            {
                ShowElevatedShellCommandRejectionNoticeOnce();
            }

            return ShellCommandResult.Rejected;
        }

        if ((ShellContextMenuCommandGate.IsFileMutatingAction(action) || action == ShellContextMenuConstants.ActionCreateManagedWidget) && WidgetManager is null)
            return ShellCommandResult.NotStartedTransient;

        ShellCommandResult result = ShellCommandResult.Completed;
        Log($"[ShellMenu] Dispatching action={action} items={paths.Length} hasTarget={!string.IsNullOrWhiteSpace(command.TargetWidgetId)}");

        switch (action)
        {
            case ShellContextMenuConstants.ActionSendToWidget:
            {
                result = ShellCommandResult.Rejected;
                if (WidgetManager is { } wm &&
                    !string.IsNullOrWhiteSpace(command.TargetWidgetId) &&
                    paths.Length > 0)
                {
                    result = await wm.ImportShellSelectionAsync(command.TargetWidgetId, paths);
                    _shellMenuStateWriter?.WriteSnapshot();
                }
                break;
            }

            case ShellContextMenuConstants.ActionMoreWidgets:
            {
                result = ShellCommandResult.Rejected;
                if (WidgetManager is { } wm && paths.Length > 0)
                {
                    string? selectedWidgetId = await PromptMoreWidgetsTargetSelectionAsync(wm);
                    if (!string.IsNullOrWhiteSpace(selectedWidgetId))
                    {
                        result = await wm.ImportShellSelectionAsync(selectedWidgetId, paths);
                        _shellMenuStateWriter?.WriteSnapshot();
                    }
                }
                break;
            }

            case ShellContextMenuConstants.ActionCreateWidgetAndImport:
            {
                if (WidgetManager is { } wm)
                {
                    (_, result) = await wm.CreateAndImportShellSelectionAsync(paths);
                    _shellMenuStateWriter?.WriteSnapshot();
                }
                break;
            }

            case ShellContextMenuConstants.ActionMapFolders:
            {
                const int MaxMappedFolders = 10;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int mappedCount = 0;
                foreach (string rawPath in paths)
                {
                    if (mappedCount >= MaxMappedFolders || seen.Count >= 32)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(rawPath))
                    {
                        continue;
                    }

                    string trimmed = rawPath.Trim();
                    if (seen.Add(trimmed) && Directory.Exists(trimmed))
                    {
                        if (await TryCreateFolderWidgetCoreAsync(trimmed) == FolderMappingOutcome.Completed) mappedCount++;
                    }
                }
                int requested = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count();
                result = mappedCount == 0 ? ShellCommandResult.Rejected :
                    mappedCount == requested ? ShellCommandResult.Completed : ShellCommandResult.Partial;
                _shellMenuStateWriter?.WriteSnapshot();
                break;
            }

            case ShellContextMenuConstants.ActionOrganizeDesktop:
            {
                ShowDesktopOrganizationWindow();
                break;
            }

            case ShellContextMenuConstants.ActionCreateManagedWidget:
            {
                if (WidgetManager is { } wm)
                {
                    await wm.CreateManagedWidgetAsync();
                    _shellMenuStateWriter?.WriteSnapshot();
                }
                break;
            }

            case ShellContextMenuConstants.ActionToggleWidgets:
            {
                await ToggleTrayWidgetsAsync("shell-context-menu");
                _shellMenuStateWriter?.WriteSnapshot();
                break;
            }

            case ShellContextMenuConstants.ActionDisplayRecovery:
                ShowSettings("Displays");
                break;

            case ShellContextMenuConstants.ActionOpenSettings:
            {
                ShowSettingsViaHost(null, null);
                break;
            }
            default:
                return ShellCommandResult.Rejected;
        }

        if (result == ShellCommandResult.Rejected && action == ShellContextMenuConstants.ActionSendToWidget)
            DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                HintId: "shell-import-incomplete", Message: LocalizationService.T("Widget.Error.OperationIncomplete"),
                Severity: DesktopToastSeverity.Warning, Priority: DesktopToastPriority.ContextualGuide), SettingsService);
        return result;
    }

    // The gate would otherwise be log-only: a queued command's file is removed before
    // the handler runs, so the user would just see a menu that does nothing. Once per
    // session is enough to explain the mode.
    private void ShowElevatedShellCommandRejectionNoticeOnce()
    {
        if (LocalizationService is not { } localization)
        {
            return;
        }

        // Claim first so two rejections racing on two threads show one toast; release the
        // claim when the HUD preempts us, so the session's single explanation is not spent
        // on a toast nobody saw.
        if (Interlocked.CompareExchange(ref _shellMenuElevatedRejectionNoticeShown, 1, 0) != 0)
        {
            return;
        }

        if (!DesktopToastHudService.Shared.TryShow(
                new DesktopToastRequest(
                    HintId: "shell-menu-elevated-file-ops-rejected",
                    Message: localization.T("ShellMenu.Notice.ElevatedFileOperationRejected"),
                    Severity: DesktopToastSeverity.Warning,
                    Priority: DesktopToastPriority.ContextualGuide,
                    DurationMs: 9000),
                SettingsService))
        {
            Volatile.Write(ref _shellMenuElevatedRejectionNoticeShown, 0);
        }
    }

    private void CloseActiveShellMoreWidgetsWindow()
    {
        Window? active = Interlocked.Exchange(ref _activeShellMoreWidgetsWindow, null);
        if (active is null)
        {
            return;
        }

        if (UiDispatcherQueue is { HasThreadAccess: false } queue)
        {
            _ = queue.TryEnqueue(() =>
            {
                try { active.Close(); } catch { }
            });
            return;
        }

        try
        {
            active.Close();
        }
        catch
        {
        }
    }

    private Task<string?> PromptMoreWidgetsTargetSelectionAsync(WidgetManager widgetManager)
    {
        IReadOnlyList<QuickCaptureFileWidgetTarget> targets = widgetManager.GetQuickCaptureFileWidgetTargets();
        if (targets.Count == 0 || IsShuttingDown)
        {
            return Task.FromResult<string?>(null);
        }

        CloseActiveShellMoreWidgetsWindow();
        EnsureXamlLoopLifelineIfNoOtherWindows();

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window();
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);
        AppBranding.ApplyWindowIcon(appWindow);

        string title = LocalizationService.T("ShellMenu.MoreWidgetsDialog.Title");
        window.Title = title;
        appWindow.Resize(new SizeInt32(420, 460));
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        DisplayArea displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        RectInt32 workArea = displayArea.WorkArea;
        appWindow.Move(new PointInt32(
            workArea.X + Math.Max(0, (workArea.Width - 420) / 2),
            workArea.Y + Math.Max(0, (workArea.Height - 460) / 2)));

        string? mruId = SettingsService?.Settings.QuickCapture.LastQuickCaptureFileWidgetId;
        var listBox = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            Margin = new Thickness(0, 8, 0, 12),
        };

        int defaultIndex = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            QuickCaptureFileWidgetTarget target = targets[i];
            listBox.Items.Add(new ListViewItem
            {
                Content = string.IsNullOrWhiteSpace(target.Name) ? target.WidgetId : target.Name,
                Tag = target.WidgetId,
            });
            if (!string.IsNullOrWhiteSpace(mruId) &&
                string.Equals(target.WidgetId, mruId, StringComparison.Ordinal))
            {
                defaultIndex = i;
            }
        }
        listBox.SelectedIndex = defaultIndex;

        var confirmButton = new Button
        {
            Content = LocalizationService.T("ShellMenu.MoreWidgetsDialog.Confirm"),
            MinWidth = 96,
        };

        var cancelButton = new Button
        {
            Content = LocalizationService.T("ShellMenu.MoreWidgetsDialog.Cancel"),
            MinWidth = 96,
        };

        void CompleteAndClose(string? resultId)
        {
            tcs.TrySetResult(resultId);
            try { window.Close(); } catch { }
        }

        confirmButton.Click += (_, _) =>
        {
            string? selectedId = (listBox.SelectedItem as ListViewItem)?.Tag as string;
            CompleteAndClose(selectedId);
        };
        cancelButton.Click += (_, _) => CompleteAndClose(null);
        listBox.DoubleTapped += (_, _) =>
        {
            string? selectedId = (listBox.SelectedItem as ListViewItem)?.Tag as string;
            if (!string.IsNullOrWhiteSpace(selectedId))
            {
                CompleteAndClose(selectedId);
            }
        };

        var root = new Grid
        {
            Padding = new Thickness(20),
            RowSpacing = 8,
            FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(LocalizationService.CurrentCultureName)
                ? FlowDirection.RightToLeft
                : FlowDirection.LeftToRight,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerText = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        Grid.SetRow(headerText, 0);
        Grid.SetRow(listBox, 1);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        footer.Children.Add(confirmButton);
        footer.Children.Add(cancelButton);
        Grid.SetRow(footer, 2);

        root.Children.Add(headerText);
        root.Children.Add(listBox);
        root.Children.Add(footer);
        window.Content = root;
        ThemeService?.TrackWindow(window);
        WindowsCompatibilityService.ApplySafeBackdrop(window);

        _activeShellMoreWidgetsWindow = window;
        window.Closed += (_, _) =>
        {
            Interlocked.CompareExchange(ref _activeShellMoreWidgetsWindow, null, window);
            tcs.TrySetResult(null);
        };

        window.Activate();
        Win32Helper.SetForegroundWindow(hwnd);
        return tcs.Task;
    }
}
