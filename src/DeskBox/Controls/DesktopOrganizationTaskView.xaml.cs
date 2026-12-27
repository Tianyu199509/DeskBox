using System.IO;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

public sealed partial class DesktopOrganizationTaskView : UserControl
{
    private readonly DesktopOrganizationPointerDragController _dragController = new();
    private DesktopOrganizationWorkbenchSession? _session;
    private DesktopOrganizationPlan? _lastExecutionPlan;
    private bool _updatingSources;
    private readonly List<DesktopOrganizationRetainedItem> _runtimeRetainedItems = [];
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _executionCts;
    private string? _lastHistoryId;
    private int _scanGeneration;
    private bool _isExecuting;
    private bool _closeAfterExecutionStops;
    private bool _hasCompletedExecution;
    private bool _isScanning;
    private DesktopOrganizationCoordinator? _coordinator;
    private bool? _pendingRecovery;

    public DesktopOrganizationTaskView()
    {
        InitializeComponent();
        ApplyStaticLocalization();
        WirePointerDragController();
        Loaded += TaskView_Loaded;
        Unloaded += TaskView_Unloaded;
        ActualThemeChanged += TaskView_ActualThemeChanged;
    }

    public event EventHandler? CloseRequested;

    public event EventHandler? OrganizationCompleted;

    public event EventHandler? OrganizationUndone;

    public bool IsExecutionRunning => _isExecuting;

    private DesktopOrganizationWorkbenchSession Session =>
        _session ??= new DesktopOrganizationWorkbenchSession(
            (basePlan, optionalPaths) => Coordinator.CreatePreviewPlanWithOptionalItems(basePlan, optionalPaths),
            () => Coordinator.GetActiveFileWidgetsById());

    public bool HasActiveUserCustomizations =>
        !_hasCompletedExecution &&
        !_isScanning &&
        !_isExecuting &&
        _session?.EffectivePlan is not null &&
        _session.HasActiveUserCustomizations;

    private void PublicReviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isScanning && !_isExecuting && !_hasCompletedExecution) BeginScan(reviewPublic: true);
    }

    public void BeginScan(bool reviewPublic = false)
    {
        if (!_isExecuting)
        {
            _ = ScanAsync(reviewPublic: reviewPublic);
        }
    }

    public void CancelPendingWork()
    {
        _dragController.CancelActiveDrag();
        _scanCts?.Cancel();
        _executionCts?.Cancel();
    }

    internal bool TryCancelActiveInteraction()
    {
        if (_dragController.CancelActiveDrag())
        {
            return true;
        }

        if (_session?.ClearTileSelection() == true)
        {
            foreach (var card in _targetCards)
            {
                card.RefreshSelectionVisuals();
            }

            return true;
        }

        return false;
    }

    public void CancelExecutionAndCloseWhenSafe()
    {
        if (!_isExecuting)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        _closeAfterExecutionStops = true;
        _executionCts?.Cancel();
        ResultInfo.Severity = InfoBarSeverity.Warning;
        ResultInfo.Title = T("DesktopOrganization.Window.CloseBlocked");
        ResultInfo.Message = string.Empty;
        ResultInfo.IsOpen = true;
    }

    private async Task ScanAsync(bool preserveSelection = false, bool reviewPublic = false)
    {
        PublicReviewInfo.IsOpen = false;
        _dragController.CancelActiveDrag();
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        int generation = ++_scanGeneration;

        bool shouldPreserve = preserveSelection && !_hasCompletedExecution && Session.BasePlan is not null;
        bool includePersonal = !reviewPublic && (Session.BasePlan?.IncludePersonalDesktop ?? true);
        bool includePublic = !reviewPublic && (Session.BasePlan?.IncludePublicDesktop ?? false);
        double scrollOffset = shouldPreserve ? PreviewScrollViewer.VerticalOffset : 0;
        if (!shouldPreserve) ResetPreviewState();
        _isScanning = true;
        SourceSelectionHost.IsEnabled = false;
        PreviewContent.IsEnabled = false;
        MoreButton.IsEnabled = false;
        PreviewContent.Opacity = 0.24;
        ScanBusyPanel.Visibility = Visibility.Visible;
        RefreshButton.IsEnabled = false;
        ExecuteButton.IsEnabled = false;
        UndoButton.IsEnabled = false;
        CompletedUndoButton.IsEnabled = false;
        ChangePathButton.IsEnabled = false;

        try
        {
            var coordinator = Coordinator;
            DesktopOrganizationPlan scanned = await coordinator.BuildPlanAsync(false, cts.Token);
            if (cts.IsCancellationRequested || generation != _scanGeneration) return;

            App app = App.Current;
            var watcher = app.DesktopAutoOrganizationWatcher;
            var pending = watcher is null ? null : await Task.Run(
                () => watcher.GetPendingReviews(scanned.SourceItems), cts.Token);
            if (cts.IsCancellationRequested || generation != _scanGeneration) return;
            bool effectiveIncludePublic = includePublic && !scanned.PublicDesktopUnavailable;
            if (includePersonal != scanned.IncludePersonalDesktop ||
                effectiveIncludePublic != scanned.IncludePublicDesktop)
            {
                scanned = coordinator.CreatePreviewPlanWithOptionalItems(
                    scanned,
                    Array.Empty<string>(),
                    includePersonal,
                    effectiveIncludePublic);
            }

            if (shouldPreserve)
            {
                DesktopOrganizationPreviewReconciliation changes = Session.ApplyRescanPlan(scanned);
                ShowSelectionFeedback(
                    Format("DesktopOrganization.Layout.RefreshChanges", changes.AddedCount, changes.RemovedCount),
                    showPendingLink: false);
            }
            else
            {
                Session.SetInitialPlan(scanned);
            }

            if (pending is not null && pending.Count > 0)
            {
                var paths = pending;
                if (reviewPublic)
                {
                    // Both sources start unchecked. The notification may only
                    // preselect verified pending items, never the rest of the desktop.
                    Session.IncludeItems(paths);
                }
                else if (paths.Count > 0 && !shouldPreserve)
                {
                    PublicReviewInfo.Message = Format("DesktopOrganization.Auto.PublicPending", paths.Count);
                    PublicReviewButton.Content = T("DesktopOrganization.Auto.PublicReview");
                    PublicReviewInfo.IsOpen = true;
                }
            }
            if (reviewPublic && Session.EffectivePlan?.EligibleItemCount == 0)
                ShowSelectionFeedback(T("DesktopOrganization.Auto.PublicEmpty"), showPendingLink: false);

            RenderSessionPlan();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == _scanGeneration && IsLoaded)
                    PreviewScrollViewer.ChangeView(null, scrollOffset, null, disableAnimation: true);
            });
            UpdateRecoveryState();
            var pendingUndo = app.SettingsService.OrganizationHistory.Entries.FirstOrDefault(entry =>
                entry.ActionType == OrganizationActionType.DesktopOrganization && entry.UndoStarted && entry.CanUndo);
            AbandonUndoButton.Visibility = pendingUndo is not null
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (pendingUndo is not null)
            {
                _lastHistoryId = pendingUndo.Id;
                UndoButton.Content = T("DesktopOrganization.Public.ContinueUndo");
                CompletedUndoButton.Content = T("DesktopOrganization.Public.ContinueUndo");
                UndoButton.Visibility = Visibility.Visible;
                ResultInfo.Severity = InfoBarSeverity.Warning;
                ResultInfo.Title = T("DesktopOrganization.Public.UndoPendingTitle");
                ResultInfo.Message = Format("DesktopOrganization.Public.UndoPending",
                    pendingUndo.Items.Count(item => item.IsRestored), pendingUndo.Items.Count(item => !item.IsRestored)) +
                    BuildStuckItemSummary(pendingUndo);
                ResultInfo.IsOpen = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Scan failed: {ex}");
            if (generation != _scanGeneration) return;
            ResultInfo.Severity = InfoBarSeverity.Error;
            ResultInfo.Title = T("DesktopOrganization.Layout.ScanFailed");
            ResultInfo.Message = T(!shouldPreserve ? "DesktopOrganization.Result.FailedBody" : "DesktopOrganization.Layout.ScanPreserved");
            ResultInfo.IsOpen = true;
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts) && generation == _scanGeneration)
            {
                _isScanning = false;
                PreviewContent.Opacity = 1;
                PreviewContent.IsEnabled = true;
                MoreButton.IsEnabled = true;
                ScanBusyPanel.Visibility = Visibility.Collapsed;
                RefreshButton.IsEnabled = true;
                ChangePathButton.IsEnabled = true;
                SourceSelectionHost.IsEnabled = true;
                UndoButton.IsEnabled = true;
                CompletedUndoButton.IsEnabled = true;
                UpdateSummary();
            }
        }
    }

    private void ResetPreviewState()
    {
        _dragController.CancelActiveDrag();
        _session?.SetInitialPlan(null);
        _lastExecutionPlan = null;
        _pendingEmptyCustomBoxRenameId = null;
        ReleasePreviewCards();
        ReleaseRetainedCards();
        ReleaseCompletedCards();
        _completedItems.Clear();
        _restoredItems.Clear();
        CompletedItemsPanel.Children.Clear();
        CompletedViewPanel.Visibility = Visibility.Collapsed;
        TargetSelectionHost.Visibility = Visibility.Visible;
        PreviewScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        SourceSelectionHost.IsEnabled = false;
        TargetSelectionHost.IsEnabled = true;
        RetryPublicButton.Visibility = Visibility.Collapsed;
        _runtimeRetainedItems.Clear();
        _hasCompletedExecution = false;
        _lastHistoryId = null;
        _pendingRecovery = null;
        UndoButton.Visibility = Visibility.Collapsed;
        UndoButton.Content = T("DesktopOrganization.Layout.Undo");
        CompletedUndoButton.Content = T("DesktopOrganization.Layout.Undo");
        AbandonUndoButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Visible;
        ExecuteButton.Visibility = Visibility.Visible;
        RefreshButton.Visibility = Visibility.Visible;
        ResultInfo.IsOpen = false;
        SelectionFeedbackInfo.IsOpen = false;
        ExecutionProgressPanel.Visibility = Visibility.Collapsed;
        ExecutionProgressBar.Value = 0;
        ExecutionProgressText.Text = string.Empty;
        string normalizedRoot = SettingsService.NormalizeManagedStorageRootPath(
            App.Current.SettingsService.Settings.FileWidget.DefaultManagedStorageRootPath);
        UpdateStorageLocationDisplay(normalizedRoot);
    }

    private int _storageAssessmentGeneration;

    private void UpdateStorageLocationDisplay(string storageRootPath)
    {
        StoragePathText.Text = storageRootPath;
        StoragePillPathText.Text = storageRootPath;
        ToolTipService.SetToolTip(
            LocationsButton,
            T("DesktopOrganization.Layout.Locations") + "\n" + storageRootPath);

        int generation = Interlocked.Increment(ref _storageAssessmentGeneration);
        if (string.IsNullOrWhiteSpace(storageRootPath))
        {
            StorageFreeSpaceText.Visibility = Visibility.Collapsed;
            StorageWarningInfo.IsOpen = false;
            return;
        }

        _ = RefreshStorageLocationAssessmentAsync(storageRootPath, generation);
    }

    private async Task RefreshStorageLocationAssessmentAsync(string storageRootPath, int generation)
    {
        (bool overlapsDesktop, ManagedStoragePathAssessment? assessment) = await Task.Run(() =>
        {
            if (ManagedStoragePathService.OverlapsDesktop(storageRootPath))
            {
                return (true, (ManagedStoragePathAssessment?)null);
            }

            return (false, (ManagedStoragePathAssessment?)ManagedStoragePathService.AssessPath(storageRootPath));
        });

        if (!IsLoaded || generation != Volatile.Read(ref _storageAssessmentGeneration))
        {
            return;
        }

        if (overlapsDesktop)
        {
            StorageFreeSpaceText.Visibility = Visibility.Collapsed;
            StorageWarningInfo.Severity = InfoBarSeverity.Error;
            StorageWarningInfo.Message = T("Settings.ManagedPath.Warning.DesktopOverlap");
            StorageWarningInfo.IsOpen = true;
            return;
        }

        if (assessment is not { } resolved)
        {
            return;
        }

        if (resolved.AvailableFreeSpace is { } freeBytes && freeBytes >= 0)
        {
            StorageFreeSpaceText.Text = Format(
                "DesktopOrganization.Layout.FreeSpaceAvailable",
                DesktopOrganizationPreviewSummary.FormatBytes(freeBytes, App.Current.LocalizationService));
            StorageFreeSpaceText.Visibility = Visibility.Visible;
        }
        else
        {
            StorageFreeSpaceText.Visibility = Visibility.Collapsed;
        }

        if (resolved.DriveType == DriveType.Removable || resolved.IsTransientBusDrive)
        {
            StorageWarningInfo.Severity = InfoBarSeverity.Warning;
            StorageWarningInfo.Message = T("Settings.ManagedPath.Warning.Removable");
            StorageWarningInfo.IsOpen = true;
        }
        else if (resolved.DriveType == DriveType.Network)
        {
            StorageWarningInfo.Severity = InfoBarSeverity.Warning;
            StorageWarningInfo.Message = T("Settings.ManagedPath.Warning.Network");
            StorageWarningInfo.IsOpen = true;
        }
        else if (resolved.IsCloudSynced)
        {
            StorageWarningInfo.Severity = InfoBarSeverity.Informational;
            StorageWarningInfo.Message = T("Settings.ManagedPath.Warning.CloudSync");
            StorageWarningInfo.IsOpen = true;
        }
        else
        {
            StorageWarningInfo.IsOpen = false;
        }
    }

    private static DesktopOrganizationCoordinator CreateCoordinator()
    {
        App app = App.Current;
        if (app.WidgetManager is null)
        {
            throw new InvalidOperationException("Widget manager is not available.");
        }

        return new DesktopOrganizationCoordinator(
            app.SettingsService,
            app.FileService,
            app.WidgetManager,
            app.OrganizerService,
            app.LocalizationService);
    }

    // The coordinator and its planner/scanner graph hold no per-call state;
    // one instance per task view session is equivalent to constructing per call.
    private DesktopOrganizationCoordinator Coordinator => _coordinator ??= CreateCoordinator();

    // A UI hint only: the transaction layer re-checks the journal under its
    // gate before any move. Refreshed by UpdateRecoveryState after each scan,
    // execution, undo, or recovery so clicks never hit the disk.
    private bool HasPendingRecovery => _pendingRecovery ??= Coordinator.HasPendingRecovery;

    private static string T(string key) => App.Current.LocalizationService.T(key);

    private static string Format(string key, params object[] values) =>
        App.Current.LocalizationService.Format(key, values);

    private void ApplyStaticLocalization()
    {
        StoragePillPrefixText.Text = T("DesktopOrganization.Layout.StoragePillPrefix");
        PathTitleText.Text = T("DesktopOrganization.Path.Title");
        StorageSectionTitleText.Text = T("DesktopOrganization.Path.SectionTitle");
        StorageSectionDescriptionText.Text = T("DesktopOrganization.Layout.GlobalStorageHelp");
        SourcePathsTitle.Text = T("DesktopOrganization.Layout.SourcePaths");
        ResetSelectionMenuItem.Text = T("DesktopOrganization.Layout.Reset");
        OpenStorageMenuItem.Text = T("DesktopOrganization.Layout.OpenStorageFolder");
        OpenStorageFolderButton.Content = T("DesktopOrganization.Layout.OpenStorageFolder");
        CompletedOpenFolderButton.Content = T("DesktopOrganization.Layout.OpenStorageFolder");
        ToolTipService.SetToolTip(MoreButton, T("DesktopOrganization.Layout.More"));
        AutomationProperties.SetName(MoreButton, T("DesktopOrganization.Layout.More"));
        ViewPendingButton.Content = T("DesktopOrganization.Layout.ViewPending");
        AutomationProperties.SetName(LocationsButton, T("DesktopOrganization.Layout.Locations"));
        ChangePathButton.Content = T("DesktopOrganization.Layout.StorageSettings");
        ScanBusyText.Text = T("DesktopOrganization.Preview.Scanning");
        RefreshButtonText.Text = T("DesktopOrganization.Preview.Refresh");
        ToolTipService.SetToolTip(RefreshButton, T("DesktopOrganization.Preview.Refresh"));
        AutomationProperties.SetName(RefreshButton, T("DesktopOrganization.Preview.Refresh"));
        UndoButton.Content = T("DesktopOrganization.Layout.Undo");
        CompletedUndoButton.Content = T("DesktopOrganization.Layout.Undo");
        CancelButton.Content = T("DesktopOrganization.Window.Cancel");
        RetryPublicButton.Content = T("DesktopOrganization.Layout.RetryRemaining");
        RecoverButton.Content = T("DesktopOrganization.Public.Recover");
        RecoveryInfo.Message = T("DesktopOrganization.Public.RecoveryPending");
        AbandonRecoveryButton.Content = T("DesktopOrganization.Public.AbandonRestore");
        AbandonUndoButton.Content = T("DesktopOrganization.Public.AbandonRestore");
        StayOnDesktopHeaderTitleText.Text = T("DesktopOrganization.Layout.KeptTitle");
        RestoreAllExcludedButton.Content = T("DesktopOrganization.Layout.Include");
        DoneButton.Content = T("DesktopOrganization.Window.Done");
    }

    // The banner counts alone never told users WHICH files kept the restore
    // pending; name the first few so the message is actionable.
    private static string BuildStuckItemSummary(OrganizationHistoryEntry entry)
    {
        List<OrganizationHistoryItem> stuck = entry.Items.Where(item => !item.IsRestored).ToList();
        if (stuck.Count == 0)
        {
            return string.Empty;
        }

        string names = string.Join("、", stuck.Take(3).Select(item => item.Name));
        if (stuck.Count > 3)
        {
            names += " " + Format("DesktopOrganization.Public.AbandonMoreItems", stuck.Count - 3);
        }

        return "\n" + Format("DesktopOrganization.Public.StuckItemSummary", names);
    }
}
