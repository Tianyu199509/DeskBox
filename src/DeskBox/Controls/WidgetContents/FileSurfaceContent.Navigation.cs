using System.Numerics;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    internal const int FolderNavigationSpringBackDelayMs = 500;
    private static readonly TimeSpan FolderNavigationLoadingDelay =
        TimeSpan.FromSeconds(1);
    private CancellationTokenSource? _folderNavigationLoadingDelayCancellation;
    private DispatcherTimer? _folderNavigationSpringBackTimer;
    private ContentControl? _highlightedFolderNavigationButton;
    private bool _isFolderNavigationOperationActive;

    private void InitializeFolderNavigationPresentation()
    {
        SizeChanged += FolderPathSpaceChanged;
        Root.PreviewKeyDown += FolderNavigationKeyDown;
        Root.PointerPressed += FolderHistoryPointerPressed;
        _folderStrip.PreviewKeyDown += FolderNavigationKeyDown;
        _folderStrip.PointerPressed += FolderHistoryPointerPressed;
        AutomationProperties.SetName(
            FolderNavigationLoadingRing,
            T("Widget.FolderNavigation.Loading"));
    }

    private async Task ActivateItemAsync(WidgetItem item)
    {
        CancelPendingSlowClickRename();
        HideAllNameExpansions();

        if (TryBlockTransferOpen(item))
        {
            return;
        }

        bool isStackPopoverItem = IsItemInStackPopover(item);
        bool isFolderShortcut =
            FolderNavigationPathPolicy.IsFolderShortcutCandidate(item);
        bool isExternalFolderShortcut =
            isFolderShortcut &&
            !string.IsNullOrWhiteSpace(item.TargetPath) &&
            ShortcutTargetProbe.Classify(item.TargetPath) is
                ShortcutTargetKind.Unc or
                ShortcutTargetKind.NetworkDrive or
                ShortcutTargetKind.UriOrShellNamespace or
                ShortcutTargetKind.Unknown;
        bool shouldNavigateInside =
            ViewModel.IsEmbeddedFolderNavigationEnabled &&
            !isExternalFolderShortcut &&
            (isFolderShortcut || (!isStackPopoverItem && item.IsFolder));
        if (!shouldNavigateInside)
        {
            await OpenFileItemAsync(item);
            return;
        }

        if (_isFolderNavigationOperationActive)
        {
            return;
        }

        string? previousFolderPath = ViewModel.CurrentFolderPath;
        bool navigated = await RunFolderNavigationOperationAsync(
            beforeItemsReplaced => isFolderShortcut
                ? ViewModel.NavigateIntoFolderShortcutAsync(
                    item,
                    beforeItemsReplaced: () =>
                    {
                        if (isStackPopoverItem)
                        {
                            // Only hide the independent popover when the
                            // embedded navigation is about to replace the
                            // main surface. An external or unverifiable
                            // shortcut remains a normal Shell-open item.
                            CloseStackPopover();
                        }

                        beforeItemsReplaced();
                    })
                : ViewModel.NavigateIntoFolderAsync(
                    item,
                    beforeItemsReplaced),
            navigatingUp: false);
        if (!navigated)
        {
            if (isFolderShortcut)
            {
                // Broken, non-filesystem, external-root and unverifiable
                // shortcuts retain the normal Windows Shell behavior.
                await OpenFileItemAsync(item);
                return;
            }

            ShowFeedback(new WidgetFeedbackRequest(
                T("Widget.FolderNavigation.Unavailable"),
                WidgetFeedbackSeverity.Warning,
                "folder-navigation-unavailable"));
            return;
        }

        if (FolderNavigationPathPolicy.ArePathsEqual(
                previousFolderPath,
                ViewModel.CurrentFolderPath))
        {
            if (isFolderShortcut)
            {
                // A shortcut back to the directory already displayed cannot
                // produce an in-widget navigation change. Preserve a visible
                // activation result by handing the original .lnk to Shell.
                await OpenFileItemAsync(item);
            }

            return;
        }
    }

    private Task NavigateUpFromSurfaceAsync() =>
        NavigateFromSurfaceAsync(ViewModel.NavigateUpAsync, navigatingUp: true);

    private Task NavigateHistoryFromSurfaceAsync(bool forward) =>
        NavigateFromSurfaceAsync(prepare => ViewModel.NavigateHistoryAsync(forward, prepare), !forward);

    private Task NavigatePathAsync(string path)
    {
        if (ViewModel.TryGetRootNavigationFolderTarget(out string root, out _) &&
            FolderNavigationPathPolicy.ArePathsEqual(path, root))
        {
            if (ViewModel.IsFolderReturnPending)
            {
                return ApplyFolderOpenBehaviorChangeAsync();
            }
            return NavigateFromSurfaceAsync(ViewModel.ResetFolderNavigationToMappedRootAsync, true);
        }
        return NavigateFromSurfaceAsync(prepare => ViewModel.NavigateToAncestorAsync(path, prepare), true);
    }

    private async Task NavigateFromSurfaceAsync(Func<Action, Task<bool>> operation, bool navigatingUp)
    {
        if (_isDisposed || _isFolderNavigationOperationActive)
        {
            return;
        }

        if (!await RunFolderNavigationOperationAsync(operation, navigatingUp))
        {
            if (!_isDisposed)
            {
                ShowFeedback(new WidgetFeedbackRequest(
                    T("Widget.FolderNavigation.Unavailable"),
                    WidgetFeedbackSeverity.Warning,
                    "folder-navigation-unavailable"));
            }
        }
    }

    internal async Task ApplyFolderOpenBehaviorChangeAsync()
    {
        ViewModel.EndTemporaryBrowse();
        bool switched = await RunFolderNavigationOperationAsync(
            ViewModel.RefreshFolderOpenBehaviorAsync, navigatingUp: true);
        if (_isDisposed)
        {
            return;
        }
        if (!switched && ViewModel.IsFolderReturnPending)
        {
            ShowFeedback(new(T("Widget.FolderNavigation.RetryRoot"),
                WidgetFeedbackSeverity.Warning, "folder-navigation-retry-root"));
        }
        if (!switched) UpdateEmptyState();
    }

    private async Task<bool> RunFolderNavigationOperationAsync(
        Func<Action, Task<bool>> operation,
        bool navigatingUp)
    {
        if (_isDisposed || _isFolderNavigationOperationActive)
        {
            return false;
        }

        string? previousPath = ViewModel.CurrentFolderPath;
        bool wasDeep = ViewModel.RenderedItems.Count >= 4096;
        SaveFolderViewport();
        _viewportRevision++;
        _isFolderNavigationOperationActive = true;
        FileItemsViewport.IsHitTestVisible = false;
        // Keep routed DragOver/Drop on the confirmed path during spring navigation.
        _folderStrip.IsHitTestVisible = _lastSpring is not null;

        var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token);
        CancellationTokenSource? previous = Interlocked.Exchange(
            ref _folderNavigationLoadingDelayCancellation,
            delayCancellation);
        previous?.Cancel();
        _ = ShowDelayedFolderNavigationLoadingAsync(delayCancellation);

        try
        {
            bool committed = await operation(() => _cutClipboardPaths = []);
            if (committed && !_isDisposed &&
                !FolderNavigationPathPolicy.ArePathsEqual(previousPath, ViewModel.CurrentFolderPath))
            {
                CompleteFolderNavigationVisuals(navigatingUp, navigatingUp ? previousPath : null);
                if (wasDeep) App.ScheduleLightMemoryCleanup(completedHeavyOperation: true);
            }
            return committed;
        }
        finally
        {
            delayCancellation.Cancel();
            if (ReferenceEquals(
                    Interlocked.CompareExchange(
                        ref _folderNavigationLoadingDelayCancellation,
                        null,
                        delayCancellation),
                    delayCancellation))
            {
                SetFolderNavigationLoadingVisible(false);
            }

            delayCancellation.Dispose();
            FileItemsViewport.IsHitTestVisible = true;
            _folderStrip.IsHitTestVisible = true;
            _isFolderNavigationOperationActive = false;
        }
    }

    private async Task ShowDelayedFolderNavigationLoadingAsync(
        CancellationTokenSource delayCancellation)
    {
        try
        {
            await Task.Delay(
                FolderNavigationLoadingDelay,
                delayCancellation.Token);
            if (_isDisposed ||
                !ReferenceEquals(
                    _folderNavigationLoadingDelayCancellation,
                    delayCancellation))
            {
                return;
            }

            SetFolderNavigationLoadingVisible(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SetFolderNavigationLoadingVisible(bool visible)
    {
        FolderNavigationLoadingRing.IsActive = visible;
        FolderNavigationLoadingOverlay.Visibility = visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CompleteFolderNavigationVisuals(bool navigatingUp, string? exitedFolderPath)
    {
        // New items already start uncut. A second cut-state sweep over the
        // whole directory would also refresh every realized tile again.
        ClearSelection();
        QueueFolderViewportRestore(exitedFolderPath, directoryChanged: true);
        AnimateFolderNavigation(navigatingUp);
    }

    private void ScrollExitedFolderIntoView(string exitedFolderPath)
    {
        if (_isDisposed || _isFolderNavigationOperationActive)
        {
            return;
        }

        WidgetItem? folder = ViewModel.Items.FirstOrDefault(item =>
            string.Equals(
                item.Path,
                exitedFolderPath,
                StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            return;
        }

        ListViewBase activeView = GetActiveItemsView();
        if (!activeView.Items.Contains(folder))
        {
            int index = ViewModel.DisplayedItems.TakeWhile(item => !ReferenceEquals(item, folder)).Count();
            ViewModel.EnsureRenderWindowCoversViewport(index + 1);
        }
        if (activeView.Items.Contains(folder))
        {
            // Keep the return location visible without selecting the folder
            // again or overwriting a selection made after navigation finished.
            activeView.ScrollIntoView(folder);
        }
    }

    private void AnimateFolderNavigation(bool navigatingUp)
    {
        // Direct the motion cue at the path, keeping every file readable
        // and stationary throughout keyboard, history and pointer navigation.
        if (!WindowsCompatibilityService.AreAnimationsEnabled || !_folderStrip.IsLoaded ||
            _lastSpring is not null) return;

        ElementCompositionPreview.SetIsTranslationEnabled(_folderStrip, true);
        var visual = ElementCompositionPreview.GetElementVisual(_folderStrip);
        using var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(80);
        slide.InsertKeyFrame(0, new Vector3(navigatingUp ? -3 : 3, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero);
        visual.StartAnimation("Translation", slide);
    }

    private (Win32Helper.POINT Point, FolderLocation Target)? _lastSpring;

    private FolderLocation? StationaryDropTarget(int x, int y)
    {
        if (_lastSpring is not { } spring)
        {
            return null;
        }
        if (!FolderNavigationDrop.IsStationary(x, y, spring.Point.X, spring.Point.Y))
        {
            _lastSpring = null;
            return null;
        }
        return _isFolderNavigationOperationActive ||
            FolderNavigationPathPolicy.ArePathsEqual(spring.Target.Path, ViewModel.CurrentFolderPath)
            ? spring.Target : null;
    }

    internal bool NavigationBlocksDrop => _isFolderNavigationOperationActive && _lastSpring is null;

    private async Task<bool> ValidatePathDropAsync(FolderNavigationDrop navigation)
    {
        string? mapping = ViewModel.MappedFolderPath;
        bool available = await Task.Run(() => navigation.IsAvailable(mapping));
        if (!_isDisposed && !_isImportBusy && available &&
            FolderNavigationPathPolicy.ArePathsEqual(mapping, ViewModel.MappedFolderPath))
        {
            return true;
        }
        if (!_isDisposed)
        {
            ShowFeedback(new(T("Widget.CannotMoveToFolder"), WidgetFeedbackSeverity.Warning,
                "navigation-drop-unavailable"));
        }
        return false;
    }

    internal bool AllowsNavigationDrop(WidgetItem? item) =>
        !_isFolderNavigationOperationActive ||
        (_lastSpring is { } spring && item is FolderNavigationDrop &&
         FolderNavigationPathPolicy.ArePathsEqual(spring.Target.Path, item.Path));

    private FolderLocation? ResolvePathDrop(ContentControl button)
    {
        if (!_folderTargets.TryGetValue(button, out var target))
        {
            return null;
        }
        var held = _lastSpring is not null && Win32Helper.GetCursorPos(out var point)
            ? StationaryDropTarget(point.X, point.Y) : null;
        return held ?? (_isFolderNavigationOperationActive ? null : target);
    }

    internal WidgetItem? TryResolveFolderNavigationDropTarget(
        int screenX, int screenY, out ContentControl? hit)
    {
        hit = null;
        if (_isDisposed)
        {
            return null;
        }

        var held = StationaryDropTarget(screenX, screenY);
        if (held is not null)
        {
            hit = _folderTargets.FirstOrDefault(pair =>
                FolderNavigationPathPolicy.ArePathsEqual(pair.Value.Path, held.Path)).Key;
            return new FolderNavigationDrop(held, ViewModel.MappedFolderPath);
        }
        if (_isFolderNavigationOperationActive || !ViewModel.CanNavigateUp ||
            !IsScreenPointInsideElement(_folderStrip, screenX, screenY))
        {
            return null;
        }
        foreach (var (button, location) in _folderTargets)
        {
            if (IsScreenPointInsideElement(button, screenX, screenY))
            {
                hit = button;
                return new FolderNavigationDrop(location, ViewModel.MappedFolderPath);
            }
        }
        return null;
    }

    private void ObserveFolderNavigationSpringBack(ContentControl? button)
    {
        if (button is null || ResolvePathDrop(button) is not { } target ||
            _isFolderNavigationOperationActive || _isImportBusy || !ViewModel.CanNavigateUp)
        {
            CancelFolderNavigationSpringBack();
            return;
        }

        if (_lastSpring is not null && FolderNavigationPathPolicy.ArePathsEqual(target.Path, ViewModel.CurrentFolderPath))
        {
            // A drop without pointer movement still belongs to the folder just opened.
            button = _folderTargets.LastOrDefault(entry =>
                FolderNavigationPathPolicy.ArePathsEqual(entry.Value.Path, target.Path)).Key ?? button;
        }
        if (!ReferenceEquals(button, _highlightedFolderNavigationButton))
        {
            _folderNavigationSpringBackTimer?.Stop();
            SetHighlightedFolderNavigationButton(button);
        }
        if (FolderNavigationPathPolicy.ArePathsEqual(target.Path, ViewModel.CurrentFolderPath))
        {
            _folderNavigationSpringBackTimer?.Stop();
            return;
        }

        if (_folderNavigationSpringBackTimer is null)
        {
            _folderNavigationSpringBackTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(FolderNavigationSpringBackDelayMs)
            };
            _folderNavigationSpringBackTimer.Tick += FolderNavigationSpringBackTimer_Tick;
        }
        if (!_folderNavigationSpringBackTimer.IsEnabled)
        {
            _folderNavigationSpringBackTimer.Start();
        }
    }

    private async void FolderNavigationSpringBackTimer_Tick(object? sender, object e)
    {
        _folderNavigationSpringBackTimer?.Stop();
        if (_isDisposed || _isImportBusy || !ViewModel.CanNavigateUp || _isFolderNavigationOperationActive ||
            _highlightedFolderNavigationButton is not { } button || !_folderTargets.TryGetValue(button, out var target) ||
            !Win32Helper.IsAnyMouseButtonDown() ||
            !Win32Helper.GetCursorPos(out Win32Helper.POINT cursor) ||
            !IsScreenPointInsideElement(button, cursor.X, cursor.Y))
        {
            ClearHighlightedFolderNavigationButton();
            return;
        }

        try
        {
            // Navigation may put a different ancestor under a stationary cursor.
            // Repeated OLE DragOver messages must not walk it all the way to root.
            _lastSpring = (cursor, target);
            await NavigatePathAsync(target.Path);
            if (!FolderNavigationPathPolicy.ArePathsEqual(target.Path, ViewModel.CurrentFolderPath))
            {
                _lastSpring = null;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[FileSurface] Spring-back navigate failed: {ex}");
        }
        finally
        {
            ClearHighlightedFolderNavigationButton();
        }
    }

    private void CancelFolderNavigationSpringBack()
    {
        _folderNavigationSpringBackTimer?.Stop();
        ClearHighlightedFolderNavigationButton();
    }

    private void SetHighlightedFolderNavigationButton(ContentControl? button)
    {
        if (ReferenceEquals(_highlightedFolderNavigationButton, button))
        {
            return;
        }

        if (_highlightedFolderNavigationButton is { } previous)
        {
            previous.BorderBrush = null;
            previous.BorderThickness = new Thickness(0);
        }

        _highlightedFolderNavigationButton = button;
        if (button is not null)
        {
            button.BorderBrush = ResolveBrush("AccentFillColorDefaultBrush");
            button.BorderThickness = new Thickness(1.5);
        }
    }

    private void ClearHighlightedFolderNavigationButton() =>
        SetHighlightedFolderNavigationButton(null);

    private void FolderPath_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearFolderDropTarget();
        ClearStackMemberDropTarget();
        ResetExternalDropPreview();

        if (sender is not ContentControl button || ResolvePathDrop(button) is not { } target ||
            _isImportBusy)
        {
            CancelFolderNavigationSpringBack();
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        string targetPath = target.Path;
        string targetName = target.Name;
        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            // Whole-stack tile headers are projections, not filesystem transfers;
            // still allow 500ms spring-back on Up without advertising a file drop.
            ObserveFolderNavigationSpringBack(button);
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        IReadOnlyList<string> hoverPaths = GetEffectiveHoverPaths(payload);
        if (!payload.HasSurfacePathData ||
            HasTransferConflict(hoverPaths, targetPath) ||
            IsUnsafeFolderDrop(hoverPaths, targetPath) ||
            AreAllSourcesAlreadyInDestinationLexically(hoverPaths, targetPath))
        {
            CancelFolderNavigationSpringBack();
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        ObserveFolderNavigationSpringBack(button);

        DeskBox.Services.DragDrop.NativeFileOleSession.Current?.WatchFolder(targetPath);
        FileDropIntent intent = payload.IsInternalReorder
            ? ResolveElevatedInternalFolderIntent(hoverPaths, targetPath)
            : ResolveSurfaceDropIntent(
                payload.DataView,
                e.AllowedOperations,
                destinationFolderPath: targetPath,
                sourcePathsOverride: hoverPaths);
        DataPackageOperation op = ToDataPackageOperation(intent);
        if (payload.IsDeskBoxFileDrag)
        {
            ApplyDeskBoxFileDragFeedback(e, op, FormatDropCaption(intent, targetName));
        }
        else if (!HasActiveHostShellDragWindow())
        {
            ApplyExternalDragOperationVisuals(e, op, FormatDropCaption(intent, targetName));
        }
        else
        {
            SuppressExternalDragOperationBadge(e, hasShellVisual: true);
            e.AcceptedOperation = op;
        }
    }

    private void FolderNavigationTarget_DragLeave(object sender, DragEventArgs e)
    {
        if (_lastSpring is not null && Win32Helper.GetCursorPos(out var point))
        {
            _ = StationaryDropTarget(point.X, point.Y);
        }
        CancelFolderNavigationSpringBack();
    }

    private async void FolderPath_Drop(object sender, DragEventArgs e)
    {
        await HandleFolderNavigationButtonDropAsync(e, (ContentControl)sender);
    }

    private async Task HandleFolderNavigationButtonDropAsync(DragEventArgs e, ContentControl button)
    {
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        CancelFolderNavigationSpringBack();
        var target = ResolvePathDrop(button);
        _lastSpring = null;
        StopInteractiveAutoScroll();

        if (target is null || _isImportBusy)
        {
            ResetDragPayloadCache();
            return;
        }

        string targetPath = target.Path;
        string targetName = target.Name;
        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!payload.HasSurfacePathData || !string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            ResetDragPayloadCache();
            return;
        }

        _activeDragHandledAsStackMembership = payload.IsInternalReorder;
        var targetFolder = new FolderNavigationDrop(target, ViewModel.MappedFolderPath);
        var drop = CaptureSurfaceDrop(e, targetPath);
        if (RouteLocalFileDrop(e, payload, drop, targetFolder)) return;
        var dataView = e.DataView;
        var deferral = e.GetDeferral();
        try
        {
            using DroppedFileBatch batch = await GetSurfaceDropFilesAsync(dataView);
            if (batch.Files.Count == 0)
            {
                return;
            }

            bool containsTemp = batch.Files.Any(static f => f.ForceManagedCopy);
            string[] batchPaths = batch.Files.Select(static f => f.Path).ToArray();
            try
            {
                FileDropIntent intent = payload.IsInternalReorder && !containsTemp
                    ? ResolveElevatedInternalFolderIntent(batchPaths, targetPath,
                        controlDown: drop.Keys.HasFlag(DragDropModifiers.Control),
                        shiftDown: drop.Keys.HasFlag(DragDropModifiers.Shift),
                        altDown: drop.Keys.HasFlag(DragDropModifiers.Alt))
                    : ResolveSurfaceDropIntent(
                        dataView,
                        drop.Allowed,
                        forceCopy: containsTemp,
                        destinationFolderPath: targetPath,
                        sourcePathsOverride: batchPaths,
                        probeBudget: PathOriginClassifier.DefaultDropProbeBudget,
                        drop: drop);
                if (intent == FileDropIntent.None)
                {
                    return;
                }

                bool move = intent == FileDropIntent.Move;
                string? sourceWidgetId = TryGetString(
                    dataView.Properties,
                    DeskBoxDragData.SourceWidgetIdProperty);
                FolderImportOutcome folderOutcome = await ImportNativeDroppedFilesIntoFolderAsync(
                    batch.Files,
                    targetFolder,
                    move: move,
                    intentOverride: intent == FileDropIntent.Shortcut ? FileDropIntent.Shortcut : null,
                    sourceWidgetIdOverride: sourceWidgetId);
                if (folderOutcome.Imported)
                {
                    DataPackageOperation desiredOp = ToDataPackageOperation(intent);
                    int reqCount = batch.Files.Count(static f => !f.ForceManagedCopy);
                    e.AcceptedOperation = ResolveSafeDropCompletionOperation(
                        desiredOp,
                        payload.IsDeskBoxFileDrag,
                        reqCount,
                        folderOutcome.CompletedCount,
                        drop.Allowed.HasFlag(DataPackageOperation.Copy));
                    e.AcceptedOperation = DeskBoxDragData.ResolveFileDropCompletionFeedbackOperation(
                        dataView,
                        e.AcceptedOperation,
                        drop.Allowed);
                }

                if (folderOutcome.CompletedCount > 0 &&
                    !folderOutcome.ShowedDedicatedWarning &&
                    intent is FileDropIntent.Move or FileDropIntent.Copy)
                {
                        // Navigation drops only display a receipt. Keep the one-time
                        // educational hints for ordinary surface drops.
                    TryShowSubfolderDropHudReceipt(
                        intent,
                        batchPaths,
                        payload.IsDeskBoxFileDrag,
                        moved: move,
                        folderOutcome.CompletedCount,
                        folderOutcome.UndoHistoryId,
                        sourceWidgetId,
                        targetPath,
                        containsTemp,
                        hadExplicitModifierOrChoice: true,
                        autoProtectedExternalCopy: false,
                        fallbackMessage: intent == FileDropIntent.Copy
                            ? _localizationService.Format(
                                "Widget.CopiedToFolder",
                                targetFolder.Name,
                                folderOutcome.CompletedCount)
                            : null);
                }
            }
            finally
            {
                Platform.DropStagingFileOps.CleanupConsumedStagedPaths(batchPaths);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[FileSurface] Folder navigation drop failed: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
        }
        finally
        {
            if (_activeImportCancellation is not null)
            {
                CancelAndResetTrackedImport();
            }

            ResetDragPayloadCache();
            deferral.Complete();
        }
    }

    private void StopFolderNavigationVisuals()
    {
        _lastSpring = null;
        CancelFolderNavigationSpringBack();
        if (_folderNavigationSpringBackTimer is not null)
        {
            _folderNavigationSpringBackTimer.Tick -= FolderNavigationSpringBackTimer_Tick;
            _folderNavigationSpringBackTimer = null;
        }
    }
}
