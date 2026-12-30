using System.Text;
using DeskBox.Controls;
using DeskBox.Features.Search;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace DeskBox.Views;

public sealed partial class SearchPopupWindow
{
    // Multi-selection state: tracks all items selected via rubber-band or Ctrl+click.
    // When non-empty, batch operations (copy/cut/delete) act on these items.
    private readonly HashSet<SearchResultItem> _multiSelectedItems = new();
    private readonly HashSet<SearchResultItem> _rubberBandBaseSelection = new();
    private bool _isRubberBanding;
    private Point _rubberBandStart;
    private Point _rubberBandCurrent;
    private Point _rubberBandPointerInViewport;
    private DispatcherTimer? _rubberBandAutoScrollTimer;
    private bool _suppressMultiSelectSync;
    private int _selectionAnchorIndex = -1;

    private sealed record ResultClick(uint PointerId, SearchResultRowControl Row, SearchResultItem Item, Point Start);
    private ResultClick? _resultClick;
    private string? _lastActivationKey;
    private long _lastActivationTime;

    private bool SingleClickEnabled => _settingsService.Settings.Search.SearchOpenOnSingleClick;

    private static bool IsModifiedClick() =>
        Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Control) ||
        Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Shift) ||
        Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Menu);

    private string? ReadCommandInput() =>
        IsPopupVisible && !_isWindowClosed && !IsQuickCreating && !_searchComposition.Holding &&
        !ImeCompositionGuard.IsActivelyComposing(SearchTextBox) ? GetEffectivePopupQuery() : null;

    private bool CanActivateResult(SearchResultItem item) => _viewModel.CanUseResult(item);

    private long _resultInputRevision;
    private MenuFlyout? _activeResultMenu;

    private bool IsCurrentResultInput(long revision) =>
        revision == _resultInputRevision && _viewModel.CanUseResults;

    // Invalidate requests on the input event itself. Query changes are
    // debounced and a user can edit back to the same text before dispatch.
    private void InvalidateResultActions()
    {
        _resultInputRevision++;
        _fileRequests.Invalidate();
        _resultClick = null;
        _pendingCtrlToggleOffOnRelease = null;
        DisarmDragOutCandidate();
        if (_isRubberBanding) EndRubberBand();
        _activeResultMenu?.Hide();
        if (_commandPalette.IsOpen) CmdBarActionsFlyout.Hide();
        RefreshResultActions();
    }

    private void RefreshResultActions()
    {
        if (IsQuickCreating || CmdBarPrimaryButton is null || CmdBarSecondaryButton is null) return;
        bool available = _viewModel.CanUseResults;
        CmdBarPrimaryButton.IsEnabled = CmdBarSecondaryButton.IsEnabled =
            available && _viewModel.SelectedItem is not null;
        CmdBarPrimaryButton.Opacity = CmdBarSecondaryButton.Opacity = available ? 1 : 0.42;
        SelectionActionBar.IsHitTestVisible = available;
    }


    private void OpenClickedResult(SearchResultItem item)
    {
        if (!SingleClickEnabled || !CanActivateResult(item) ||
            IsAnyPopupFlyoutOpen || _dragOutInProgress || _isExternalFileDragActive || _isRubberBanding ||
            _multiSelectedItems.Count != 0 || IsModifiedClick() ||
            !ReferenceEquals(_viewModel.SelectedItem, item))
            return;

        long now = Environment.TickCount64;
        string key = SearchResultRanker.GetIdentityKey(item);
        if (SearchResultSelectionPolicy.IsRepeatedActivation(
                _lastActivationKey, key, now - _lastActivationTime, Win32Helper.GetDoubleClickTime()))
            return;
        _lastActivationKey = key;
        _lastActivationTime = now;
        _viewModel.ExecuteItem(item);
    }

    // Touch and pen rely on the platform's tap recognizer so scrolling
    // or a long press cannot open the item beneath the contact.
    private void ResultsPanel_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!SingleClickEnabled || e.PointerDeviceType is not (PointerDeviceType.Touch or PointerDeviceType.Pen)) return;
        if (FindItemRow(e.OriginalSource as DependencyObject)?.Item is { } item)
        {
            e.Handled = true;
            OpenClickedResult(item);
        }
    }

    private SearchResultItem? FinishResultClick(PointerRoutedEventArgs e)
    {
        var click = _resultClick;
        _resultClick = null;
        if (click is null || click.PointerId != e.Pointer.PointerId ||
            !ReferenceEquals(click.Row.Item, click.Item) || !click.Row.IsLoaded) return null;

        var point = e.GetCurrentPoint(ResultsPanel);
        // Files capture the pointer on the panel. Hit-test the original
        // row even when the routed release source is the scroll viewer.
        if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed ||
            point.Properties.IsMiddleButtonPressed ||
            !SearchResultSelectionPolicy.IsClickDistance(
                point.Position.X - click.Start.X, point.Position.Y - click.Start.Y) ||
            !new Rect(0, 0, ResultsPanel.ActualWidth, ResultsPanel.ActualHeight).Contains(point.Position) ||
            !new Rect(0, 0, click.Row.ActualWidth, click.Row.ActualHeight)
                .Contains(e.GetCurrentPoint(click.Row).Position)) return null;
        return click.Item;
    }

    private void ResultsPanel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _resultClick = null;
        _fileRequests.Invalidate();
        var point = e.GetCurrentPoint(ResultsPanel);
        if (!_viewModel.CanUseResults) return;
        var source = e.OriginalSource as DependencyObject;
        var row = FindItemRow(source);
        var item = ResolveResultItem(source);
        if (item is not null && !CanActivateResult(item)) return;
        _suppressNextSearchRightTap = false;

        bool isCtrlPressed = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Control);
        bool isShiftPressed = Win32Helper.IsAsyncKeyPressed(Windows.System.VirtualKey.Shift);
        bool isLeft = point.Properties.IsLeftButtonPressed;
        bool isRight = !isLeft && point.Properties.IsRightButtonPressed;

        // Ctrl-click / Shift-click on a row: modify or preserve multi-selection
        // WITHOUT returning early before _dragOutCandidate is armed so Ctrl+Drag
        // (Copy) and Shift+Drag (Move) work just like Windows Explorer.
        _pendingCtrlToggleOffOnRelease = null;
        bool modifierHandledSelection = false;
        if (item is not null && isLeft && (isCtrlPressed || isShiftPressed))
        {
            int anchorIndex = _selectionAnchorIndex >= 0
                ? _selectionAnchorIndex
                : _viewModel.SelectedIndex;
            var modDecision = EvaluateSearchRowModifierPress(
                isCtrlPressed,
                isShiftPressed,
                _multiSelectedItems.Contains(item),
                ReferenceEquals(_viewModel.SelectedItem, item),
                anchorIndex >= 0);

            if (modDecision.DeferToggleOffToRelease)
            {
                // Keep the clicked item in _multiSelectedItems while dragging;
                // only toggle it off on PointerReleased when no drag started.
                _pendingCtrlToggleOffOnRelease = item;
                SelectResultItem(item, row);
                _selectionAnchorIndex = _viewModel.CurrentResults.IndexOf(item);
                modifierHandledSelection = true;
                e.Handled = true;
            }
            else if (isCtrlPressed)
            {
                SelectResultItem(item, row);
                _selectionAnchorIndex = _viewModel.CurrentResults.IndexOf(item);
                ToggleMultiSelectionItem(item);
                modifierHandledSelection = true;
                e.Handled = true;
            }
            else if (modDecision.PreserveExistingSelection)
            {
                if (!_multiSelectedItems.Contains(item))
                {
                    ToggleMultiSelectionItem(item);
                }

                SelectResultItem(item, row);
                modifierHandledSelection = true;
                e.Handled = true;
            }
            else if (modDecision.RangeSelect && anchorIndex >= 0)
            {
                _selectionAnchorIndex = anchorIndex;
                RangeSelectItems(anchorIndex, item);
                modifierHandledSelection = true;
                e.Handled = true;
            }
        }

        // Details-view rows are interactive across their complete width. Marquee
        // selection starts only from actual empty result-surface space, never from
        // a padding or inter-column gap inside a row.
        if (SearchResultSelectionPolicy.ShouldStartRubberBand(
                isLeft,
                isOverResultRow: row is not null || item is not null,
                isShiftPressed))
        {
            DisarmDragOutCandidate();
            StartRubberBand(e);
            e.Handled = true;
            return;
        }

        bool pointerIsOnDragHandle =
            item is not null &&
            row is not null &&
            item.Kind is SearchResultKind.File or SearchResultKind.Folder &&
            !string.IsNullOrWhiteSpace(item.DetailPath);
        bool preserveSelectionForDrag =
            item is not null &&
            SearchResultSelectionPolicy.ShouldPreserveSelectionForDrag(
                _multiSelectedItems.Contains(item),
                _multiSelectedItems.Count,
                pointerIsOnDragHandle);

        if (item is not null && isLeft && !modifierHandledSelection)
        {
            if (!preserveSelectionForDrag)
            {
                ClearMultiSelection();
            }
            SelectResultItem(item, row);
            _selectionAnchorIndex = _viewModel.CurrentResults.IndexOf(item);
        }

        if (!isLeft && !isRight)
        {
            DisarmDragOutCandidate();
            return;
        }

        if (item is not null && row is not null &&
            point.PointerDeviceType is PointerDeviceType.Mouse or PointerDeviceType.Touchpad &&
            SearchResultSelectionPolicy.CanArmSingleClick(SingleClickEnabled,
                isLeft && !point.Properties.IsRightButtonPressed && !point.Properties.IsMiddleButtonPressed,
                modifierHandledSelection || IsModifiedClick(), preserveSelectionForDrag) && CanActivateResult(item))
        {
            _resultClick = new(e.Pointer.PointerId, row, item, point.Position);
        }

        // Allow dragging file/folder results from anywhere on the row
        // (excluding inline quick-action buttons), only from a physical-button
        // pointer: touch/pen contact reports IsLeftButtonPressed too but has
        // never carried this mouse drag pipeline's semantics (the grid's manual
        // drag filters them the same way). Capturing the panel pointer is part
        // of arming — without it a release outside the panel never reaches us
        // and the stale candidate would arm a phantom drag on the next hover move.
        // Right-button drag-out exists only on the elevated pointer pipeline;
        // the WinUI platform drag used for normal runs is primary-button only.
        PointerPoint pressedPoint = e.GetCurrentPoint(ResultsPanel);
        if (item is not null && row is not null && pointerIsOnDragHandle &&
            (!isRight || IsCurrentProcessElevatedForDrag()) &&
            pressedPoint.PointerDeviceType is
                PointerDeviceType.Mouse or PointerDeviceType.Touchpad &&
            ResultsPanel.CapturePointer(e.Pointer))
        {
            _dragOutCandidate = new SearchDragOutCandidate(
                e.Pointer.PointerId,
                item,
                row,
                pressedPoint.Position,
                _resultInputRevision,
                IsRightButtonDrag: isRight);
        }
        else
        {
            DisarmDragOutCandidate();
        }
    }

    private void DisarmDragOutCandidate(PointerRoutedEventArgs? pointerArgs = null)
    {
        if (_dragOutCandidate is not { } candidate)
        {
            return;
        }

        _dragOutCandidate = null;
        if (pointerArgs is not null &&
            new Rect(0, 0, candidate.Row.ActualWidth, candidate.Row.ActualHeight)
                .Contains(pointerArgs.GetCurrentPoint(candidate.Row).Position))
        {
            candidate.Row.ClearPressedState();
        }
        else
        {
            candidate.Row.ClearTransientPointerStates();
        }

        // Releasing our own capture re-enters ResultsPanel_PointerCaptureLost,
        // which finds no candidate and stays a no-op.
        ResultsPanel.ReleasePointerCaptures();
    }

    private void ResultsPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resultClick is { } click)
        {
            var pointer = e.GetCurrentPoint(ResultsPanel);
            if (click.PointerId != e.Pointer.PointerId || !pointer.Properties.IsLeftButtonPressed ||
                !SearchResultSelectionPolicy.IsClickDistance(
                    pointer.Position.X - click.Start.X, pointer.Position.Y - click.Start.Y))
                _resultClick = null;
        }

        // Update rubber-band selection if active.
        if (_isRubberBanding)
        {
            _rubberBandPointerInViewport = e.GetCurrentPoint(ResultsPanel).Position;
            UpdateRubberBand(e.GetCurrentPoint(ResultsSurface).Position);
            e.Handled = true;
            return;
        }

        if (_dragOutCandidate is not { } candidate)
        {
            return;
        }

        PointerPoint current = e.GetCurrentPoint(ResultsPanel);
        var decision = SearchResultSelectionPolicy.EvaluateDragOutMove(
            candidateArmed: true,
            samePointer: e.Pointer.PointerId == candidate.PointerId,
            leftButtonPressed: candidate.IsRightButtonDrag
                ? current.Properties.IsRightButtonPressed
                : current.Properties.IsLeftButtonPressed,
            distanceUnits: Math.Sqrt(
                Math.Pow(current.Position.X - candidate.StartPoint.X, 2) +
                Math.Pow(current.Position.Y - candidate.StartPoint.Y, 2)));
        if (decision == SearchResultSelectionPolicy.DragOutMoveDecision.Disarm ||
            !IsCurrentDragSource(candidate))
        {
            DisarmDragOutCandidate();
            return;
        }
        if (decision != SearchResultSelectionPolicy.DragOutMoveDecision.Start ||
            string.IsNullOrWhiteSpace(candidate.Item.DetailPath))
        {
            return;
        }

        // The gesture is consumed: the panel pointer capture hands control to
        // the platform drag loop, and the in-flight flag blocks re-arming
        // until the session completes.
        _dragOutCandidate = null;
        ResultsPanel.ReleasePointerCaptures();
        _dragOutInProgress = true;

        StartDragOut(candidate, e);
    }

    internal static (bool DeferToggleOffToRelease, bool RangeSelect, bool PreserveExistingSelection) EvaluateSearchRowModifierPress(
        bool ctrlDown,
        bool shiftDown,
        bool itemAlreadyMultiSelected,
        bool itemIsPrimarySelected,
        bool hasValidAnchor)
    {
        if (ctrlDown)
        {
            return (DeferToggleOffToRelease: itemAlreadyMultiSelected, RangeSelect: false, PreserveExistingSelection: false);
        }

        if (shiftDown)
        {
            if (itemAlreadyMultiSelected || itemIsPrimarySelected)
            {
                return (DeferToggleOffToRelease: false, RangeSelect: false, PreserveExistingSelection: true);
            }

            if (hasValidAnchor)
            {
                return (DeferToggleOffToRelease: false, RangeSelect: true, PreserveExistingSelection: false);
            }
        }

        return (false, false, false);
    }

    private void ResultsPanel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // Finalize rubber-band selection.
        if (_isRubberBanding)
        {
            EndRubberBand();
            e.Handled = true;
            return;
        }

        // Confirm the release before releasing our own drag capture, which
        // also raises PointerCaptureLost. Opening is always the final step.
        var clicked = FinishResultClick(e);
        if (_pendingCtrlToggleOffOnRelease is { } pendingToggleOff && !_dragOutInProgress)
        {
            _pendingCtrlToggleOffOnRelease = null;
            ToggleMultiSelectionItem(pendingToggleOff);
        }
        else
        {
            _pendingCtrlToggleOffOnRelease = null;
        }

        DisarmDragOutCandidate(e);
        if (clicked is not null) OpenClickedResult(clicked);
    }

    private void ResultsPanel_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (SingleClickEnabled)
        {
            e.Handled = true;
            return;
        }

        var item = ResolveResultItem(e.OriginalSource as DependencyObject);
        if (item is null || !CanActivateResult(item))
        {
            return;
        }

        SelectResultItem(item, FindItemRow(e.OriginalSource as DependencyObject));
        if (_viewModel.ExecuteItem(item))
        {
            e.Handled = true;
        }
    }

    private void SelectResultItem(SearchResultItem item, SearchResultRowControl? row = null)
    {
        int index = _viewModel.CurrentResults.IndexOf(item);
        if (index >= 0)
        {
            _viewModel.SelectedIndex = index;
        }

        _viewModel.SelectedItem = item;
        row ??= FindRowByDataContext(ResultsRepeater, item);
        if (row is not null)
        {
            row.IsTabStop = true;
            row.Focus(FocusState.Pointer);
        }
    }

    private void OnCurrentResultsCollectionChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel.IsBatchUpdatingResults)
        {
            return;
        }

        if (IsPopupVisible && !_isWindowClosed)
        {
            UpdatePopupDynamicBounds();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SearchPopupViewModel.SelectedItem):
                _fileRequests.Invalidate();
                UpdateSelectionHighlight();
                UpdateSelectionActions();
                break;

            case nameof(SearchPopupViewModel.ActiveScopeBadgeText):
                UpdateScopePrefixBadge(SearchTextBox.Text);
                break;

            case nameof(SearchPopupViewModel.ResultPins):
            case nameof(SearchPopupViewModel.EffectiveHighlightQuery):
                RefreshPreparedResultRows();
                break;

            case nameof(SearchPopupViewModel.ShouldShowCategoryBar):
                if (!_viewModel.IsBatchUpdatingResults)
                {
                    UpdatePanelVisibility();
                }
                break;

            case nameof(SearchPopupViewModel.IsSearching):
            case nameof(SearchPopupViewModel.HasResults):
            case nameof(SearchPopupViewModel.HasCurrentResults):
                if (e.PropertyName == nameof(SearchPopupViewModel.HasResults) &&
                    _viewModel.HasResults)
                {
                    if (_viewModel.IsApplyingBackgroundResultRefresh)
                    {
                        ResultsPanel.Opacity = 1;
                    }
                }

                if (!_viewModel.IsBatchUpdatingResults)
                {
                    UpdatePanelVisibility();
                }
                break;

            case nameof(SearchPopupViewModel.SelectedTab):
                ResultsPanel.ChangeView(null, 0, null, disableAnimation: true);
                _measuredResultRowHeight = null;
                SyncTabSelection();
                RefreshPreparedResultRows();
                if (!_viewModel.IsBatchUpdatingResults)
                {
                    UpdatePanelVisibility();
                }
                UpdateSelectionHighlight();
                QueueTabSelectionRefreshAndFocus();
                break;

            case nameof(SearchPopupViewModel.ResultFilter):
                UpdatePanelVisibility();
                break;

            case nameof(SearchPopupViewModel.SortColumn):
            case nameof(SearchPopupViewModel.SortAscending):
                UpdateSortHeaders();
                break;

            case nameof(SearchPopupViewModel.HasRecommendedEntries):
            case nameof(SearchPopupViewModel.HasHiddenRecommendations):
            case nameof(SearchPopupViewModel.HiddenRecommendationCount):
                UpdateRecommendationHeaderState();
                UpdatePanelVisibility();
                break;

            case nameof(SearchPopupViewModel.IsEverythingPromptVisible):
            case nameof(SearchPopupViewModel.EverythingPromptText):
            case nameof(SearchPopupViewModel.EverythingPromptActionText):
            case nameof(SearchPopupViewModel.IsEverythingPromptWarning):
                UpdateEverythingPromptBanner();
                break;

            case nameof(SearchPopupViewModel.StatusText):
                // Result counts and timing remain diagnostic data, not persistent UI.
                break;
        }
    }

    private void QueueTabSelectionRefreshAndFocus()
    {
        int generation = ++_tabFocusRestoreGeneration;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (generation != _tabFocusRestoreGeneration || !IsPopupVisible)
            {
                return;
            }

            UpdateSelectionHighlight();

            // Rebuilding the tabs while editing scope can also change SelectedTab.
            // Only a selection in the active search window should take input focus.
            if (!IsCategoryWindowOpen && _isPopupInputActive)
                SearchTextBox.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>
    /// Highlights the row for the keyboard-selected result and brings it into view.
    /// </summary>
    private void UpdateSelectionHighlight()
    {
        ++_selectedRowHighlightGeneration;
        if (_selectedRow is not null)
        {
            _selectedRow.IsSelected = false;
            _selectedRow.IsTabStop = false;
            _selectedRow = null;
        }

        if (_viewModel.SelectedItem is not { } selected)
        {
            ScheduleSelectedItemDetailsRefresh();
            return;
        }

        if (FindRowByDataContext(ResultsRepeater, selected) is { } row)
        {
            SetSelectedRow(row);
            EnsureSelectedRowVisible(row);
        }
        else if (_viewModel.SelectedIndex >= 0)
        {
            // Element not realized (off-screen). Scroll the ScrollViewer
            // so the ItemsRepeater realizes it, then keep retrying the
            // highlight — realization completes asynchronously.
            ScrollToSelectedIndex();
            ScheduleSelectedRowHighlight();
        }

        ScheduleSelectedItemDetailsRefresh();
    }

    private void EnsureSelectedRowVisible(SearchResultRowControl row)
    {
        // Use the row's real viewport-relative position: arithmetic from a
        // cached row height drifts once heights vary or virtualization
        // realizes past the viewport, which made navigation skip rows.
        Windows.Foundation.Rect bounds = row.TransformToVisual(ResultsPanel)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, row.ActualWidth, row.ActualHeight));
        double viewportHeight = ResultsPanel.ViewportHeight;

        if (bounds.Y >= 0 && (bounds.Y + bounds.Height) <= viewportHeight)
        {
            // Fully visible: keyboard moves must not scroll the list.
            return;
        }

        double scrollTarget = bounds.Y < 0
            ? Math.Max(0, ResultsPanel.VerticalOffset + bounds.Y)
            : ResultsPanel.VerticalOffset + bounds.Y + bounds.Height - viewportHeight;
        ResultsPanel.ChangeView(null, scrollTarget, null, disableAnimation: true);
    }

    private void SetSelectedRow(SearchResultRowControl row)
    {
        _selectedRow = row;
        row.IsSelected = true;
        row.IsTabStop = true;
        _measuredResultRowHeight = row.ActualHeight > 0
            ? row.ActualHeight + row.Margin.Top + row.Margin.Bottom
            : _measuredResultRowHeight;
    }

    private void ScheduleSelectedRowHighlight()
    {
        int generation = ++_selectedRowHighlightGeneration;
        DispatcherQueue.TryEnqueue(async () =>
        {
            // Virtualization realizes the selected row a few frames after the
            // scroll lands; retry until it appears or the selection moves on.
            for (int attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(24);
                if (generation != _selectedRowHighlightGeneration ||
                    _viewModel.SelectedItem is not { } selected)
                {
                    return;
                }

                if (FindRowByDataContext(ResultsRepeater, selected) is { } row)
                {
                    if (_selectedRow is null)
                    {
                        SetSelectedRow(row);
                    }

                    EnsureSelectedRowVisible(row);

                    return;
                }
            }
        });
    }

    /// <summary>
    /// Scrolls the results ScrollViewer to bring the selected index into view.
    /// Used when the ItemsRepeater has not realized the element yet.
    /// </summary>
    private void ScrollToSelectedIndex()
    {
        int index = _viewModel.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        double rowHeight = GetMeasuredResultRowHeight();
        double targetTop = index * rowHeight;
        double targetBottom = targetTop + rowHeight;
        double viewTop = ResultsPanel.VerticalOffset;
        double viewBottom = viewTop + ResultsPanel.ViewportHeight;

        if (targetTop >= viewTop && targetBottom <= viewBottom)
        {
            // Already inside the viewport: scrolling would make the list jump.
            // Realization is handled by the highlight retry.
            return;
        }

        // Selection moves one row at a time, so align the row's edge with the
        // matching viewport edge — exactly one row of travel per keypress.
        double scrollTarget = targetTop < viewTop
            ? Math.Max(0, targetTop)
            : targetBottom - ResultsPanel.ViewportHeight;

        ResultsPanel.ChangeView(null, scrollTarget, null, disableAnimation: true);
    }

    private SearchResultMetrics ResultMetrics =>
        SearchResultMetrics.For(_settingsService.Settings.Search.SearchResultDensity);

    private double GetMeasuredResultRowHeight()
    {
        if (_measuredResultRowHeight is { } cached && cached > 0)
        {
            return cached;
        }

        if (ResultsRepeater.ItemsSource is System.Collections.ICollection coll)
        {
            for (int i = 0; i < Math.Min(coll.Count, 5); i++)
            {
                if (ResultsRepeater.TryGetElement(i) is FrameworkElement fe && fe.ActualHeight > 0)
                {
                    double measured = fe.ActualHeight + fe.Margin.Top + fe.Margin.Bottom;
                    _measuredResultRowHeight = measured;
                    return measured;
                }
            }
        }

        return ResultMetrics.Stride;
    }

    /// <summary>
    /// Freshly populated results are realized one layout pass after the collection
    /// changes, so a selection made before that finds no row. Re-apply the highlight
    /// and the lazy icon visuals as each row element is prepared.
    /// </summary>
    private void OnResultsElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not SearchResultRowControl row)
        {
            return;
        }

        // ElementPrepared can run before the DataTemplate root receives its inherited
        // DataContext. Resolve the item from the repeater index so the one-time compiled
        // bindings never get refreshed against a transient null value. The DataContext
        // fallback keeps this safe if the source changes while an element is recycled.
        SearchResultItem? preparedItem = args.Index >= 0 &&
                                         args.Index < _viewModel.CurrentResults.Count
            ? _viewModel.CurrentResults[args.Index]
            : row.DataContext as SearchResultItem;

        row.DataContext = preparedItem;
        row.PrepareItem(preparedItem);
        row.ApplyDensity(ResultMetrics);
        RefreshRecentUse(row);
        row.ConfigureRowPresentation(_viewModel.EffectiveHighlightQuery);

        // Lazy shell icon: show the real icon once resolved, otherwise the glyph block.
        // Recycled rows can be re-bound to the same item instance (no DataContextChanged),
        // so this must run on every prepare.
        row.RefreshIconVisuals();
        row.SetFileColumnsVisible(AreFileColumnsVisible());
        if (row.Item is { NeedsMetadata: true } item && Services.FileMetaService.CanEnrich(item))
        {
            _ = EnrichPreparedResultRowAsync(row, item);
        }

        bool isSelectedRow = _viewModel.SelectedItem is { } selected &&
                             ReferenceEquals(row.Item, selected);
        if (isSelectedRow && !ReferenceEquals(row, _selectedRow))
        {
            if (_selectedRow is not null)
            {
                _selectedRow.IsSelected = false;
            }

            _selectedRow = row;
            row.IsSelected = true;
            row.IsTabStop = true;
        }
        else if (!isSelectedRow && row.IsSelected)
        {
            // A recycled element may still carry stale selection visuals.
            row.IsSelected = false;
            row.IsTabStop = false;
        }

        // Sync multi-selection state on recycled elements.
        row.IsMultiSelected = row.Item is { } rowItem && _multiSelectedItems.Contains(rowItem);
    }

    private void OnResultsElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not SearchResultRowControl row)
        {
            return;
        }

        if (ReferenceEquals(_selectedRow, row))
        {
            _selectedRow = null;
        }

        if (ReferenceEquals(_resultClick?.Row, row)) _resultClick = null;
        if (_dragOutCandidate is { } dragCandidate &&
            ReferenceEquals(dragCandidate.Row, row))
        {
            DisarmDragOutCandidate();
        }

        row.IsSelected = false;
        row.IsMultiSelected = false;
        row.IsTabStop = false;
        row.PrepareItem(null);
        row.RefreshIconVisuals();
        row.DataContext = null;
    }

    // Reuse the current query and selection. Off-screen rows validate their
    // own revision on preparation, without starting a new index or stats scan.
    internal async Task RefreshShellArtworkAsync()
    {
        if (_isWindowClosed || !IsPopupVisible) return;
        if (!_viewModel.IsQueryActive)
        {
            await _viewModel.RefreshRecommendationArtworkAsync();
            return;
        }

        var pending = new List<Task>();
        int count = VisualTreeHelper.GetChildrenCount(ResultsRepeater);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(ResultsRepeater, i) is SearchResultRowControl row &&
                row.Item is { NeedsIcon: true } item && FileMetaService.CanEnrich(item))
                pending.Add(RefreshAsync(row, item));
        }
        await Task.WhenAll(pending);
        if (!_isWindowClosed && IsPopupVisible && pending.Count > 0) ScheduleSelectedItemDetailsRefresh();

        async Task RefreshAsync(SearchResultRowControl row, SearchResultItem item)
        {
            await _viewModel.EnsureResultIconAsync(item);
            if (IsPopupVisible) RefreshPreparedResultRow(row, item);
        }
    }

    private async Task EnrichPreparedResultRowAsync(
        SearchResultRowControl row,
        SearchResultItem item)
    {
        var icon = _viewModel.EnsureResultIconAsync(item);
        var stats = _viewModel.EnsureResultStatsAsync(item);
        if (!icon.IsCompleted || !stats.IsCompleted)
        {
            await Task.WhenAny(icon, stats);
            if ((!icon.IsCompleted || !stats.IsCompleted) && DispatcherQueue.HasThreadAccess &&
                !_isWindowClosed && ReferenceEquals(row.Item, item))
            {
                row.RefreshIconVisuals();
            }
        }

        await Task.WhenAll(icon, stats);
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => RefreshPreparedResultRow(row, item));
            return;
        }

        RefreshPreparedResultRow(row, item);
    }

    private void RefreshPreparedResultRow(
        SearchResultRowControl row,
        SearchResultItem item)
    {
        if (_isWindowClosed || !ReferenceEquals(row.Item, item)) return;
        row.RefreshIconVisuals();
    }

    private void ResultsPanel_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        _resultClick = null;
        DisarmDragOutCandidate();

        if (_suppressNextSearchRightTap)
        {
            _suppressNextSearchRightTap = false;
            e.Handled = true;
            return;
        }

        if (!_viewModel.CanUseResults) return;
        var item = ResolveResultItem(e.OriginalSource as DependencyObject);
        if (item is null)
        {
            // Right-click on empty area with multi-selection: show batch context menu.
            if (_multiSelectedItems.Count > 0)
            {
                ShowBatchResultFlyout(ResultsPanel, e.GetPosition(ResultsPanel));
            }
            return;
        }

        if (!CanActivateResult(item)) return;
        // If the right-clicked item is already in multi-selection, show batch menu.
        if (_multiSelectedItems.Contains(item))
        {
            var batchAnchor = FindItemRow(e.OriginalSource as DependencyObject)
                              as UIElement ?? ResultsPanel;
            ShowBatchResultFlyout(batchAnchor, e.GetPosition(batchAnchor));
            e.Handled = true;
            return;
        }

        ClearMultiSelection();
        var row = FindItemRow(e.OriginalSource as DependencyObject);
        SelectResultItem(item, row);
        _selectionAnchorIndex = _viewModel.CurrentResults.IndexOf(item);
        var anchor = (UIElement?)row ?? ResultsPanel;
        ShowResultFlyout([item], anchor, e.GetPosition(anchor));
        e.Handled = true;
    }

    // ── Rubber-band multi-selection ──

    private void ClearAllResultRowTransientStates()
    {
        int childCount = VisualTreeHelper.GetChildrenCount(ResultsRepeater);
        for (int i = 0; i < childCount; i++)
        {
            if (VisualTreeHelper.GetChild(ResultsRepeater, i) is SearchResultRowControl row)
            {
                row.ClearTransientPointerStates();
            }
        }
    }

    private void StartRubberBand(PointerRoutedEventArgs e)
    {
        ClearAllResultRowTransientStates();
        _isRubberBanding = true;
        bool isAdditive = Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Control);
        _rubberBandBaseSelection.Clear();
        if (isAdditive)
        {
            _rubberBandBaseSelection.UnionWith(_multiSelectedItems);
        }
        else
        {
            _multiSelectedItems.Clear();
            _selectionAnchorIndex = -1;
            SyncMultiSelectionVisuals();
            UpdateSelectionActions();
        }

        var position = e.GetCurrentPoint(ResultsSurface).Position;
        _rubberBandStart = position;
        _rubberBandCurrent = position;
        _rubberBandPointerInViewport = e.GetCurrentPoint(ResultsPanel).Position;
        RubberBandRect.Visibility = Visibility.Visible;
        UpdateRubberBandRect(position, position);
        ResultsPanel.CapturePointer(e.Pointer);
        EnsureRubberBandAutoScrollTimer();
        _rubberBandAutoScrollTimer!.Start();
    }

    private void UpdateRubberBand(Point position)
    {
        _rubberBandCurrent = position;
        UpdateRubberBandRect(_rubberBandStart, position);
        SelectItemsIntersectingRubberBand(_rubberBandStart, position);
    }

    private void EndRubberBand()
    {
        _isRubberBanding = false;
        _rubberBandAutoScrollTimer?.Stop();
        _rubberBandBaseSelection.Clear();
        RubberBandRect.Visibility = Visibility.Collapsed;
        ResultsPanel.ReleasePointerCaptures();
    }

    private void ResultsPanel_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _resultClick = null;
        // Losing the panel capture ends the armed drag gesture: whatever took
        // the pointer owns it now, and a later move must not start a drag.
        DisarmDragOutCandidate();

        if (!_isRubberBanding)
        {
            return;
        }

        _isRubberBanding = false;
        _rubberBandAutoScrollTimer?.Stop();
        _rubberBandBaseSelection.Clear();
        RubberBandRect.Visibility = Visibility.Collapsed;
    }

    private void EnsureRubberBandAutoScrollTimer()
    {
        if (_rubberBandAutoScrollTimer is not null)
        {
            return;
        }

        _rubberBandAutoScrollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(32)
        };
        _rubberBandAutoScrollTimer.Tick += OnRubberBandAutoScrollTick;
    }

    private void OnRubberBandAutoScrollTick(object? sender, object e)
    {
        if (!_isRubberBanding)
        {
            _rubberBandAutoScrollTimer?.Stop();
            return;
        }

        double delta = SearchResultSelectionPolicy.GetAutoScrollDelta(
            _rubberBandPointerInViewport.Y,
            ResultsPanel.ViewportHeight);
        if (Math.Abs(delta) < 0.1)
        {
            return;
        }

        double previousOffset = ResultsPanel.VerticalOffset;
        double targetOffset = Math.Clamp(
            previousOffset + delta,
            0,
            ResultsPanel.ScrollableHeight);
        if (Math.Abs(targetOffset - previousOffset) < 0.1)
        {
            return;
        }

        ResultsPanel.ChangeView(
            null,
            targetOffset,
            null,
            disableAnimation: true);
        _rubberBandCurrent = new Point(
            _rubberBandCurrent.X,
            _rubberBandCurrent.Y + targetOffset - previousOffset);
        UpdateRubberBand(_rubberBandCurrent);
    }

    private void ResultsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsMorphSpringRunning)
        {
            return;
        }

        SyncResultsSurfaceMinHeight(e.NewSize.Height);
    }

    private void SyncResultsSurfaceMinHeight(double? viewportHeight = null)
    {
        // Keep the transparent selection surface at least as tall as the viewport,
        // so blank space below a short result list can also start a selection box.
        double height = viewportHeight ?? ResultsPanel.ActualHeight;
        double minHeight = Math.Max(
            0,
            height - ResultsPanel.Padding.Top - ResultsPanel.Padding.Bottom);
        if (Math.Abs(ResultsSurface.MinHeight - minHeight) > 0.1)
        {
            ResultsSurface.MinHeight = minHeight;
        }
    }

    private void ResultsPanel_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) _resultClick = null;
        // The keyboard-selected row may finish realizing a frame after the
        // scroll lands; re-check the highlight whenever the view settles.
        if (_selectedRow is null && _viewModel.SelectedItem is not null)
        {
            ScheduleSelectedRowHighlight();
        }

        if (_isRubberBanding || !_viewModel.HasMoreResults || _viewModel.IsLoadingMore)
        {
            return;
        }

        double remaining = ResultsPanel.ScrollableHeight - ResultsPanel.VerticalOffset;
        double threshold = Math.Max(320, ResultsPanel.ViewportHeight * 0.75);
        if (remaining <= threshold)
        {
            _ = _viewModel.LoadMoreResultsAsync();
        }
    }

    private void UpdateRubberBandRect(Point start, Point end)
    {
        double x = Math.Min(start.X, end.X);
        double y = Math.Min(start.Y, end.Y);
        double w = Math.Abs(end.X - start.X);
        double h = Math.Abs(end.Y - start.Y);
        RubberBandRect.Width = w;
        RubberBandRect.Height = h;
        // Pointer, rows, and rectangle all use ResultsSurface coordinates. This
        // stays correct across scrolling and avoids hard-coded padding offsets.
        RubberBandRect.RenderTransform = new TranslateTransform { X = x, Y = y };
    }

    private static bool Intersects(Rect a, Rect b) =>
        SearchRecommendationLayoutEngine.Intersects(a, b);

    private void SelectItemsIntersectingRubberBand(Point start, Point end)
    {
        var rubberRect = new Rect(
            Math.Min(start.X, end.X),
            Math.Min(start.Y, end.Y),
            Math.Abs(end.X - start.X),
            Math.Abs(end.Y - start.Y));

        // If the rubber band is too small, don't select anything yet.
        if (rubberRect.Width < 3 && rubberRect.Height < 3)
        {
            return;
        }

        _suppressMultiSelectSync = true;
        _multiSelectedItems.Clear();
        _multiSelectedItems.UnionWith(_rubberBandBaseSelection);

        if (_viewModel.CurrentResults is { } results)
        {
            for (int i = 0; i < results.Count; i++)
            {
                if (ResultsRepeater.TryGetElement(i) is not FrameworkElement fe)
                {
                    continue;
                }

                var elementRect = new Rect(
                    fe.TransformToVisual(ResultsSurface).TransformPoint(new Point(0, 0)),
                    new Size(fe.ActualWidth, fe.ActualHeight));

                if (Intersects(rubberRect, elementRect))
                {
                    _multiSelectedItems.Add(results[i]);
                }
            }
        }

        _suppressMultiSelectSync = false;
        SyncMultiSelectionVisuals();
        UpdateSelectionActions();
    }

    // ── Multi-selection helpers ──

    private void ToggleMultiSelectionItem(SearchResultItem item)
    {
        if (!_multiSelectedItems.Add(item))
        {
            _multiSelectedItems.Remove(item);
        }
        SyncMultiSelectionVisuals();
        UpdateSelectionActions();
    }

    private void RangeSelectItems(int fromIndex, SearchResultItem toItem)
    {
        int toIndex = _viewModel.CurrentResults.IndexOf(toItem);
        var range = SearchResultSelectionPolicy.GetRange(
            fromIndex,
            toIndex,
            _viewModel.CurrentResults.Count);
        if (range.Start < 0)
        {
            return;
        }

        _multiSelectedItems.Clear();
        for (int i = range.Start; i <= range.End; i++)
        {
            _multiSelectedItems.Add(_viewModel.CurrentResults[i]);
        }

        SelectResultItem(toItem);
        SyncMultiSelectionVisuals();
        UpdateSelectionActions();
    }

    private void ClearMultiSelection()
    {
        _selectionAnchorIndex = -1;
        if (_multiSelectedItems.Count == 0)
        {
            return;
        }
        _multiSelectedItems.Clear();
        SyncMultiSelectionVisuals();
        UpdateSelectionActions();
    }

    private void SyncMultiSelectionVisuals()
    {
        if (_suppressMultiSelectSync)
        {
            return;
        }

        if (_viewModel.CurrentResults is { } results)
        {
            for (int i = 0; i < results.Count; i++)
            {
                if (ResultsRepeater.TryGetElement(i) is SearchResultRowControl row)
                {
                    row.IsMultiSelected = _multiSelectedItems.Contains(results[i]);
                }
            }
        }
    }

    // ── Batch operations ──

    private void ShowBatchResultFlyout(UIElement anchor, Point point)
    {
        var selection = _viewModel.CurrentResults.Where(_multiSelectedItems.Contains).ToArray();
        if (selection.Length > 0 && selection.Length == _multiSelectedItems.Count)
        {
            ShowResultFlyout(selection, anchor, point);
        }
    }

    private MenuFlyout BuildMixedSelectionMenu(SearchResultItem[] selection)
    {
        var flyout = new MenuFlyout();
        var openAll = new MenuFlyoutItem
        {
            Text = _localizationService.Format("Search.Batch.OpenAll", selection.Length),
            Icon = new FontIcon { Glyph = "\uE8E5" }
        };
        long revision = _resultInputRevision;
        openAll.Click += async (_, _) =>
        {
            if (revision == _resultInputRevision) await OpenSelectedItemsWithGuardAsync(selection);
        };
        flyout.Items.Add(openAll);
        return flyout;
    }

    private void ApplyWin10SafeSearchGlyphs()
    {
        string hideGlyph = WindowsCompatibilityService.IsWindows11OrLater ? "\uED1A" : "\uE890";
        if (BatchHideSelectedIcon is not null)
        {
            BatchHideSelectedIcon.Glyph = hideGlyph;
        }

        if (HiddenAppsEntryIcon is not null)
        {
            HiddenAppsEntryIcon.Glyph = hideGlyph;
        }
    }

    private async Task OpenSelectedItemsWithGuardAsync(IReadOnlyList<SearchResultItem> items)
    {
        if (!_viewModel.CanUseSelection(items)) return;
        long revision = _resultInputRevision;
        // Guard the frozen selection for both file-only and mixed result menus.
        const int OpenAllConfirmationThreshold = 15;
        if (items.Count > OpenAllConfirmationThreshold)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(RootGrid),
                Title = _localizationService.Format("Search.Batch.OpenAll.ConfirmTitle", items.Count),
                Content = _localizationService.Format("Search.Batch.OpenAll.ConfirmBody", items.Count),
                PrimaryButtonText = _localizationService.T("Common.Open"),
                CloseButtonText = _localizationService.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        if (revision != _resultInputRevision || !_viewModel.CanUseSelection(items)) return;
        _viewModel.ExecuteBatch(items);
        ClearMultiSelection();
    }

    private Task CopySelectedItemsAsync(DataPackageOperation operation) =>
        !_viewModel.CanUseSelection(_multiSelectedItems) ? Task.CompletedTask : CopyResultFilesAsync(_multiSelectedItems
            .Where(i => i.Kind is SearchResultKind.File or SearchResultKind.Folder && !string.IsNullOrWhiteSpace(i.DetailPath))
            .Select(i => i.DetailPath!).ToArray(), operation);

    private async Task CopyResultFilesAsync(string[] paths, DataPackageOperation operation)
    {
        if (paths.Length == 0)
        {
            return;
        }

        try
        {
            bool cut = operation == DataPackageOperation.Move &&
                !Platform.DriveMediaInterop.IsProtectedDragOutSource(paths) &&
                !Services.DragDrop.StoreVirtualizedPathPolicy.IsCopyOnlyVirtualizedSource(paths);
            var request = Platform.ClipboardAccess.BeginWrite();
            if (!await ShellClipboardHelper.TrySetFileDropListAsync(paths, cut, request))
            {
                var data = new DataPackage
                {
                    RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy
                };
                await SetDragPayloadAsync(data, paths);
                if (!await Platform.ClipboardAccess.TryWriteAsync(data, request: request))
                {
                    ShowTransientStatus(_localizationService.T("Widget.Error.ClipboardWrite"));
                    return;
                }
            }

            Services.DeskBoxClipboardWriteScope.MarkWrite(paths: paths);
            ShowTransientStatus(_localizationService.T(
                cut
                    ? "Search.Action.CutReady"
                    : "Search.Action.CopyReady"));
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Batch clipboard failed: {ex.Message}");
            ShowTransientStatus(_localizationService.T("Search.Action.FileOperationFailed"));
        }
    }

    private async Task DeleteSelectedItemsAsync()
    {
        if (!_viewModel.CanUseSelection(_multiSelectedItems)) return;
        var items = _multiSelectedItems
            .Where(i => i.Kind is SearchResultKind.File or SearchResultKind.Folder && !string.IsNullOrWhiteSpace(i.DetailPath))
            .ToList();
        if (items.Count == 0)
        {
            return;
        }

        await DeleteFileSystemItemsCoreAsync(
            items.Select(i => i.DetailPath!),
            clearMultiSelectionOnSuccess: true);
    }

    /// <summary>
    /// Deletes search-result entries through the Shell with an owner window,
    /// so the native confirmation (recycle or permanent, per the user's own
    /// Explorer settings) replaces the retired self-drawn dialog: that dialog
    /// promised a Recycle Bin while the underlying flags silently degraded to
    /// a permanent delete on volumes without one.
    /// </summary>
    private async Task DeleteFileSystemItemsCoreAsync(
        IEnumerable<string> paths,
        bool clearMultiSelectionOnSuccess)
    {
        var fileService = CurrentApp?.FileService;
        if (fileService is null || _hwnd == IntPtr.Zero)
        {
            ShowTransientStatus(_localizationService.T("Search.Action.FileOperationFailed"));
            return;
        }

        long revision = _resultInputRevision;
        try
        {
            IReadOnlySet<string> deletedPaths = await fileService.DeleteEntriesWithShellAsync(
                paths,
                recycle: true,
                _hwnd);
            if (!IsCurrentResultInput(revision)) return;
            if (deletedPaths.Count > 0)
            {
                ShowTransientStatus(_localizationService.T("Search.Action.Deleted"));
                if (clearMultiSelectionOnSuccess)
                {
                    ClearMultiSelection();
                }
            }

            await RefreshResultsAfterFileOperationAsync(revision);
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Delete failed: {ex.Message}");
            if (IsCurrentResultInput(revision)) ShowResultMenuFailure();
        }
    }

    private async void CopySelectedButton_Click(object sender, RoutedEventArgs e)
    {
        await CopySelectedItemsAsync(DataPackageOperation.Copy);
    }

    private async void CutSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        await CopySelectedItemsAsync(DataPackageOperation.Move);
    }

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        await DeleteSelectedItemsAsync();
    }

    private readonly SearchFileRequestGate _fileRequests = new();

    private async void ShowResultFlyout(SearchResultItem[] items, UIElement anchor, Point point)
    {
        if (!_viewModel.CanUseSelection(items)) return;
        int generation = _fileRequests.Begin();
        bool multi = _multiSelectedItems.Count > 0;
        bool shift = Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Shift);
        Win32Helper.GetCursorPos(out var cursor);
        bool IsCurrent() =>
            IsFileRequestCurrent(generation, items, multi) && anchor.XamlRoot is not null &&
            (anchor is not SearchResultRowControl row || items.Any(item => ReferenceEquals(item, row.Item)));

        try
        {
            var files = await SearchFileMenuSelection.CreateAsync(items);
            if (!IsCurrent()) return;
            if (files is null && SearchFileMenuSelection.CanSelect(items))
            {
                ShowResultMenuFailure();
                return;
            }
            bool canElevate = false;
            if (files is not null)
            {
                if (files.UseSystemMenu(_settingsService.Settings.FileWidget, shift))
                {
                    await ShowResultSystemMenuAsync(items[0], cursor);
                    return;
                }

                if (items.Length == 1)
                    canElevate = await SearchFileMenuSelection.CanElevateAsync(items[0]);
                if (!IsCurrent()) return;
            }
            ShowPreparedResultFlyout(items, files, anchor, point, cursor, canElevate);
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Result menu failed: {ex.Message}");
            if (_fileRequests.IsCurrent(generation)) ShowResultMenuFailure();
        }
    }

    private void ShowPreparedResultFlyout(SearchResultItem[] items, SearchFileMenuSelection? files,
        UIElement anchor, Point point, Win32Helper.POINT cursor, bool canElevate)
    {
        MenuFlyout flyout;
        if (files is not null)
        {
            var settings = _settingsService.Settings.FileWidget;
            var actions = CreateResultFileMenuActions(files, FileMenuPreferences.Read(settings), cursor, canElevate);
            flyout = files.Files.Length == 1
                ? FileItemMenuBuilder.CreateItemFlyout(files.Files[0], actions)
                : FileItemMenuBuilder.CreateMultiSelectionFlyout(actions);
        }
        else
        {
            flyout = items.Length == 1 ? BuildResultContextMenu(items[0]) : BuildMixedSelectionMenu(items);
        }
        if (flyout.Items.Count == 0)
        {
            return;
        }

        _restoreResultFocusAfterFlyout = true;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeResultMenu, flyout)) _activeResultMenu = null;
            ClearAllResultRowTransientStates();
            if (_restoreResultFocusAfterFlyout && items.Length == 1 && IsPopupVisible)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsPopupVisible && _isPopupInputActive && !HasOpenModalOrContextPopup() &&
                        ReferenceEquals(_viewModel.SelectedItem, items[0]))
                        FocusSelectedResult();
                });
            }

            _restoreResultFocusAfterFlyout = false;
        };
        _activeResultMenu = flyout;
        flyout.ShowAt(anchor, point);
    }

    /// <summary>
    /// Builds a context menu of secondary actions for a search result row.
    /// </summary>
    private MenuFlyout BuildResultContextMenu(SearchResultItem item)
    {
        var flyout = new MenuFlyout();
        long revision = _resultInputRevision;
        bool IsCurrent() => revision == _resultInputRevision && CanActivateResult(item);

        bool isCopyAction = item.Kind == SearchResultKind.Clipboard ||
                            (item.Kind == SearchResultKind.Action &&
                             item.ActionId?.StartsWith("copy-calc:", StringComparison.Ordinal) == true);
        ImageSource? nativeSvg = Controls.SearchResultRowControl.ResolveNativeWidgetSvgIcon(item);
        var openItem = new MenuFlyoutItem
        {
            Text = isCopyAction ? _localizationService.T("Common.Copy") : ResolvePrimaryActionVerb(item),
            Icon = nativeSvg is not null
                ? new ImageIcon { Source = nativeSvg }
                : new FontIcon { Glyph = isCopyAction ? "\uE8C8" : "\uE8E5" }
        };
        openItem.Click += (_, _) =>
        {
            if (IsCurrent() && _viewModel.ExecuteItem(item))
            {
                AutoHidePopup();
            }
        };
        flyout.Items.Add(openItem);
        if (CreatePinCommand(item) is { } pin) flyout.Items.Add(BuildPinRow(pin));

        if (IsQuickTodoCreateAction(item, out string ctxTodoText))
        {
            var openAfterSaveTodoItem = new MenuFlyoutItem
            {
                Text = _localizationService.T("Search.QuickCreate.CmdSaveAndOpenTodo"),
                Icon = new ImageIcon { Source = Controls.SearchResultRowControl.GetTodoSvgIcon() }
            };
            openAfterSaveTodoItem.Click += (_, _) =>
            {
                if (!IsCurrent()) return;
                _viewModel.InvokeAction($"quick-todo-open:{ctxTodoText}");
                AutoHidePopup();
            };
            flyout.Items.Add(openAfterSaveTodoItem);
            return flyout;
        }

        if (IsQuickNoteCreateAction(item, out string ctxNoteText))
        {
            var openAfterSaveNoteItem = new MenuFlyoutItem
            {
                Text = _localizationService.T("Search.QuickCreate.CmdSaveAndOpenNote"),
                Icon = new ImageIcon { Source = Controls.SearchResultRowControl.GetQuickCaptureSvgIcon() }
            };
            openAfterSaveNoteItem.Click += (_, _) =>
            {
                if (!IsCurrent()) return;
                _viewModel.InvokeAction($"quick-note-open:{ctxNoteText}");
                AutoHidePopup();
            };
            flyout.Items.Add(openAfterSaveNoteItem);
            return flyout;
        }

        return flyout;
    }

    private IEnumerable<CommandPaletteActionEntry> CaptureCommands(SearchResultItem item)
    {
        if (CanAttachItem(item))
            yield return new("attach-todo", _localizationService.T("Search.Menu.AttachToTodo"), "\uE723",
                null, "todo task attach 待办", () => AttachItemToTodoAsync(item),
                Controls.SearchResultRowControl.GetTodoSvgIcon());
        if (CanSaveItem(item))
            yield return new("save-note", _localizationService.T("Search.Menu.SaveToNote"), "\uE70B",
                null, "note capture save 随记 笔记", () => SaveItemToNoteAsync(item),
                Controls.SearchResultRowControl.GetQuickCaptureSvgIcon());
    }

    private CommandPaletteActionEntry? CreatePinCommand(SearchResultItem item)
    {
        if (!_viewModel.IsQueryActive || !SearchResultPins.CanPin(item)) return null;
        long revision = _resultInputRevision;
        bool pinned = _viewModel.ResultPins.IsPinned(item);
        string label = _localizationService.T(pinned ? "Search.Result.Unpin" : "Search.Result.Pin");
        return new("pin-result", label, pinned ? "\uE77A" : "\uE718", null, "pin unpin", async () =>
        {
            if (revision != _resultInputRevision || !_viewModel.CanChangePin(item)) return;
            if (!await _viewModel.ResultPins.SetAsync(item, !pinned) && IsPopupVisible && !_isWindowClosed)
                ShowTransientStatus(_localizationService.T("Search.Result.PinFailed"));
        });
    }

    private static MenuFlyoutItem BuildPinRow(CommandPaletteActionEntry action)
    {
        var row = new MenuFlyoutItem { Text = action.Title, Icon = new FontIcon { Glyph = action.Glyph } };
        row.Click += async (_, _) => await action.ExecuteAsync();
        return row;
    }

    private IReadOnlyList<MenuFlyoutItemBase> GetResultFileCommands(SearchResultItem item)
    {
        long revision = _resultInputRevision;
        var rows = new List<MenuFlyoutItemBase>(3);
        if (CreatePinCommand(item) is { } pin) rows.Add(BuildPinRow(pin));
        foreach (var command in CaptureCommands(item))
        {
            var row = new MenuFlyoutItem { Text = command.Title, Icon = new ImageIcon { Source = command.CustomIcon } };
            row.Click += async (_, _) =>
            {
                if (revision == _resultInputRevision && CanActivateResult(item)) await command.ExecuteAsync();
            };
            rows.Add(row);
        }
        return rows;
    }

    private Task CopyFileSystemItemAsync(SearchResultItem item, DataPackageOperation operation) =>
        string.IsNullOrWhiteSpace(item.DetailPath)
            ? Task.CompletedTask
            : CopyResultFilesAsync([item.DetailPath], operation);

    private async Task RenameFileSystemItemAsync(SearchResultItem item, bool alreadyChecked = false)
    {
        string path = item.DetailPath ?? string.Empty;
        long revision = _resultInputRevision;
        if ((!alreadyChecked && !await SearchFileMenuSelection.CheckAsync([item])) ||
            revision != _resultInputRevision || !CanActivateResult(item))
        {
            return;
        }

        string initialName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        bool isDirectory = item.Kind == SearchResultKind.Folder;
        var nameBox = new TextBox
        {
            Text = initialName,
            MinWidth = 320
        };
        DeskBox.Helpers.ImeCompositionGuard.AttachAncestors(nameBox);

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(RootGrid),
            Title = _localizationService.T("Search.Rename.Title"),
            Content = nameBox,
            PrimaryButtonText = _localizationService.T("Common.Rename"),
            CloseButtonText = _localizationService.T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Opened += (_, _) =>
        {
            DeskBox.Helpers.InlineEditorFocus.FocusWhenLoaded(
                nameBox,
                tb =>
                {
                    int stemLength = !isDirectory && Path.GetFileNameWithoutExtension(tb.Text) is { Length: > 0 } stem
                        ? stem.Length
                        : tb.Text.Length;
                    tb.Select(0, stemLength);
                },
                DispatcherQueue,
                "SearchRenameDialog");
        };
        dialog.Closing += (_, args) =>
        {
            if (DeskBox.Helpers.ImeCompositionGuard.IsComposingOrWithinGrace())
            {
                args.Cancel = true;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            revision != _resultInputRevision || !CanActivateResult(item)) return;

        string newName = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName) ||
            newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowTransientStatus(_localizationService.T("Search.Action.InvalidName"));
            return;
        }

        string? parent = Path.GetDirectoryName(path.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(parent))
        {
            return;
        }

        string targetPath = Path.Combine(parent, newName);
        if (string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                if (isDirectory) Directory.Move(path, targetPath);
                else File.Move(path, targetPath);
            });
            if (!IsCurrentResultInput(revision)) return;
            ShowTransientStatus(_localizationService.T("Search.Action.Renamed"));
            await RefreshResultsAfterFileOperationAsync(revision);
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Rename failed: {ex.Message}");
            if (IsCurrentResultInput(revision)) ShowResultMenuFailure();
        }
    }

    private async Task DeleteFileSystemItemAsync(SearchResultItem item)
    {
        string path = item.DetailPath ?? string.Empty;
        long revision = _resultInputRevision;
        if (!await SearchFileMenuSelection.CheckAsync([item]) ||
            revision != _resultInputRevision || !CanActivateResult(item))
        {
            return;
        }

        await DeleteFileSystemItemsCoreAsync(
            [path],
            clearMultiSelectionOnSuccess: false);
    }

    private void ShowFileSystemItemProperties(SearchResultItem item)
    {
        if (string.IsNullOrWhiteSpace(item.DetailPath))
        {
            return;
        }

        string detailPath = item.DetailPath;
        long revision = _resultInputRevision;
        UiDispatch.PostAfterCallback(async () =>
        {
            try
            {
                if (revision != _resultInputRevision || !_viewModel.CanUseItem(item)) return;
                IntPtr ownerHwnd = IsPopupVisible && !_isWindowClosed ? _hwnd : IntPtr.Zero;
                if (!await Services.ShellLaunchService.ShowFilePropertiesAsync(ownerHwnd, detailPath))
                {
                    App.Log($"[SearchPopup] Properties failed for '{detailPath}'.");
                }
            }
            catch (Exception ex)
            {
                App.Log($"[SearchPopup] Properties failed: {ex.Message}");
            }
        });
    }

    private async Task RefreshResultsAfterFileOperationAsync(long revision)
    {
        await Task.Delay(120);
        if (IsCurrentResultInput(revision)) await _viewModel.RefreshSearchAsync();
    }

    private bool CanAttachItem(SearchResultItem item) =>
        FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo) &&
        item.Kind == SearchResultKind.File &&
        !string.IsNullOrWhiteSpace(item.DetailPath);

    private bool CanSaveItem(SearchResultItem item) =>
        FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.QuickCapture) &&
        item.Kind == SearchResultKind.File &&
        !string.IsNullOrWhiteSpace(item.DetailPath);

    private void TryPreviewSelectedItem()
    {
        var item = _viewModel.SelectedItem;
        if (item is not null && _viewModel.CanUseItem(item))
        {
            _ = PreviewItemAsync(item);
        }
    }

    private async Task PreviewItemAsync(SearchResultItem item)
    {
        if (string.IsNullOrWhiteSpace(item.DetailPath))
        {
            return;
        }

        bool shown = await _spacePreviewService.TryToggleAsync(item.DetailPath);
        if (!shown)
        {
            App.Log($"[SearchPopup] Space preview unavailable for '{item.DetailPath}'.");
        }
    }

    private async Task AttachItemToTodoAsync(SearchResultItem item)
    {
        var app = CurrentApp;
        var actionService = app?.SearchActionService;
        if (actionService is null)
        {
            return;
        }

        var result = await actionService.AttachFileToTodoWithResultAsync(item.DetailPath);
        ShowTransientStatus(_localizationService.T(
            result.Succeeded ? "Search.Action.AttachedToTodo" : "Search.Action.AttachFailed"));
        if (result.Succeeded && app is not null)
        {
            app.TryShowSearchQuickCreateHudForTodo(
                result.FileName,
                result.WidgetId,
                result.ItemId);
        }
    }

    private async Task SaveItemToNoteAsync(SearchResultItem item)
    {
        var app = CurrentApp;
        var actionService = app?.SearchActionService;
        if (actionService is null)
        {
            return;
        }

        var result = await actionService.SaveFileToNoteWithResultAsync(item.DetailPath);
        ShowTransientStatus(_localizationService.T(
            result.Succeeded ? "Search.Action.SavedToNote" : "Search.Action.SaveFailed"));
        if (result.Succeeded && app is not null)
        {
            app.TryShowSearchQuickCreateHudForNote(
                result.FileName,
                result.ItemId);
        }
    }

    private void CopyPathToClipboard(SearchResultItem item)
    {
        if (string.IsNullOrWhiteSpace(item.DetailPath))
        {
            return;
        }

        CopyResultPathsToClipboard([item.DetailPath]);
    }

    private void CopyResultPathsToClipboard(string[] paths)
    {
        try
        {
            var dataPackage = new DataPackage();
            string text = string.Join(Environment.NewLine, paths);
            dataPackage.SetText(text);
            if (!Platform.ClipboardAccess.TryWrite(dataPackage, flush: false))
            {
                ShowTransientStatus(_localizationService.T("Widget.Error.ClipboardWrite"));
                return;
            }
            Services.DeskBoxClipboardWriteScope.MarkText(text);
            ShowTransientStatus(_localizationService.T("Search.Action.PathCopied"));
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Failed to copy path: {ex.Message}");
        }
    }

    // File-system clipboard and status helpers.

    /// <summary>
    /// Shows a transient status message in the footer, auto-hiding after a delay.
    /// </summary>
    private void ShowTransientStatus(string message)
    {
        SearchFeedbackPresenter.Show(new WidgetFeedbackRequest(
            message,
            WidgetFeedbackSeverity.Info,
            "search-status"));
    }

    private void AnimateResultsFirstExpand()
    {
        if (!AreSystemAnimationsEnabled() ||
            ResultsPanel.Visibility != Visibility.Visible)
        {
            ResultsPanel.Opacity = 1;
            ResultsTranslateTransform.Y = 0;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(135),
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, ResultsPanel);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var slideAnim = new DoubleAnimation
        {
            From = -5.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(145),
            EasingFunction = ease
        };
        Storyboard.SetTarget(slideAnim, ResultsTranslateTransform);
        Storyboard.SetTargetProperty(slideAnim, "Y");

        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);
        storyboard.Begin();
    }

    /// <summary>
    /// Populates the drag payload with the result's file or folder, falling back to
    /// the raw path as text when the item cannot be resolved.
    /// </summary>
    private static async Task SetDragPayloadAsync(DataPackage data, IReadOnlyList<string> paths)
    {
        var items = new List<IStorageItem>();
        var fallbackText = new StringBuilder();
        foreach (var path in paths)
        {
            string resolved = Services.DragDrop.StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(path);
            string targetPath = !string.IsNullOrWhiteSpace(resolved) ? resolved : path;
            try
            {
                if (Directory.Exists(targetPath))
                {
                    items.Add(await StorageFolder.GetFolderFromPathAsync(targetPath));
                }
                else if (File.Exists(targetPath))
                {
                    items.Add(await StorageFile.GetFileFromPathAsync(targetPath));
                }
                else
                {
                    fallbackText.AppendLine(targetPath);
                }
            }
            catch
            {
                fallbackText.AppendLine(targetPath);
            }
        }

        if (items.Count > 0)
        {
            data.SetStorageItems(items);
        }
        if (fallbackText.Length > 0 && items.Count == 0)
        {
            data.SetText(fallbackText.ToString().TrimEnd());
        }
    }

    private static SearchResultRowControl? FindItemRow(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is SearchResultRowControl row)
            {
                return row;
            }

            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }

        return null;
    }

    private static SearchResultItem? ResolveResultItem(DependencyObject? element)
    {
        // ItemsRepeater can prepare a row before its inherited DataContext settles.
        // The typed Item bridge is the authoritative projection in that window and
        // remains correct when a row is recycled. DataContext is retained only for
        // non-row surfaces such as recommendation buttons.
        return FindItemRow(element)?.Item ?? FindDataContext<SearchResultItem>(element);
    }

    private static SearchResultRowControl? FindRowByDataContext(DependencyObject root, object data)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is SearchResultRowControl row &&
                (ReferenceEquals(row.Item, data) || ReferenceEquals(row.DataContext, data)))
            {
                return row;
            }

            if (FindRowByDataContext(child, data) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindDataContext<T>(DependencyObject? element) where T : class =>
        SearchRecommendationLayoutEngine.FindDataContext<T>(element);

    private void OnViewModelActionRequested(object? sender, string actionId)
    {
        AutoHidePopup();
        ActionRequested?.Invoke(this, actionId);
    }

    private bool _lastAppliedFileColumnsVisible;

    private bool AreFileColumnsVisible()
    {
        bool showSortHeader = ResultsPanel.Visibility == Visibility.Visible &&
                              _viewModel.SelectedTab?.SupportsFileSort == true &&
                              ShowSearchSortHeader;
        bool detailsVisible = DetailsPaneCard.Visibility == Visibility.Visible;
        return SearchPopupSurfacePolicy.ShouldShowFullFileColumns(
            showSortHeader,
            detailsVisible,
            GetCurrentPopupLogicalWidth());
    }

    private void SyncSortHeaderAndRowColumns(bool forceRefreshRows = false)
    {
        bool fullColumns = AreFileColumnsVisible();
        if (SortHeaderRow is not null)
        {
            SortHeaderTypeCol.Width = fullColumns ? new GridLength(72) : GridLength.Auto;
            SortHeaderSizeCol.Width = fullColumns ? new GridLength(84) : GridLength.Auto;
            SortHeaderDateCol.Width = fullColumns ? new GridLength(106) : GridLength.Auto;
        }

        if (forceRefreshRows || _lastAppliedFileColumnsVisible != fullColumns)
        {
            _lastAppliedFileColumnsVisible = fullColumns;
            RefreshPreparedResultRows();
        }
    }

    private void RefreshPreparedResultRows()
    {
        RefreshPreparedResultRows(ResultsRepeater);
    }

    private void RefreshPreparedResultRows(DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index);
            if (child is SearchResultRowControl row)
            {
                RefreshRecentUse(row);
                row.SetFileColumnsVisible(AreFileColumnsVisible());
                row.ApplyDensity(ResultMetrics);
                row.ApplyQueryHighlight(_viewModel.EffectiveHighlightQuery);
            }

            RefreshPreparedResultRows(child);
        }
    }

    private void UpdateSelectionActions()
    {
        RefreshResultActions();
        bool hasMulti = _multiSelectedItems.Count > 0;
        bool showBatchBar = hasMulti &&
                            ResultsPanel.Visibility == Visibility.Visible &&
                            StatusBar.Visibility != Visibility.Visible;
        SelectionActionBar.Visibility = showBatchBar ? Visibility.Visible : Visibility.Collapsed;

        bool showEmptyOrNoResults = EmptyTabHintPanel.Visibility == Visibility.Visible ||
                                    NoResultsPanel.Visibility == Visibility.Visible;
        bool showSingleResultCmdBar = IsQuickCreating ||
            (!showBatchBar && StatusBar.Visibility != Visibility.Visible &&
             ((ResultsPanel.Visibility == Visibility.Visible && _viewModel.SelectedItem is not null) ||
              showEmptyOrNoResults));
        CmdPalResultFooterGrid.Visibility = showSingleResultCmdBar
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecommendationFooterRightPanel.Visibility = showSingleResultCmdBar
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (showSingleResultCmdBar)
        {
            UpdateCommandBarForSelectedItem();
        }

        bool showFooter = RecommendedAppsGrid.IsAppsPanelVisible ||
                          showBatchBar ||
                          StatusBar.Visibility == Visibility.Visible ||
                          showSingleResultCmdBar;
        Visibility targetFooterVisibility = showFooter ? Visibility.Visible : Visibility.Collapsed;
        bool footerChanged = FooterBar.Visibility != targetFooterVisibility;
        FooterBar.Visibility = targetFooterVisibility;

        if (showBatchBar)
        {
            CopySelectedButton.Visibility = Visibility.Visible;
            CutSelectedButton.Visibility = Visibility.Visible;
            DeleteSelectedButton.Visibility = Visibility.Visible;
            CopySelectedLabel.Text = _localizationService.T("Common.Copy");
            CutSelectedLabel.Text = _localizationService.T("Common.Cut");
            DeleteSelectedLabel.Text = _localizationService.T("Search.Delete.Action");
        }

        if (footerChanged && IsPopupVisible && !_isWindowClosed)
        {
            UpdatePopupDynamicBounds();
        }
    }

    // ── Sort headers ────────────────────────────────────────────────────────

    private void SortNameHeader_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleSort(ResultSortColumn.Name);
    }

    private void SortTypeHeader_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleSort(ResultSortColumn.Type);
    }

    private void SortSizeHeader_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleSort(ResultSortColumn.Size);
    }

    private void SortDateHeader_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleSort(ResultSortColumn.Date);
    }

    private void UpdateSortHeaders()
    {
        var column = _viewModel.SortColumn;
        bool ascending = _viewModel.SortAscending;
        SetSortIndicator(SortNameDirection, SortNameLabel, column == ResultSortColumn.Name, ascending);
        SetSortIndicator(SortTypeDirection, SortTypeLabel, column == ResultSortColumn.Type, ascending);
        SetSortIndicator(SortSizeDirection, SortSizeLabel, column == ResultSortColumn.Size, ascending);
        SetSortIndicator(SortDateDirection, SortDateLabel, column == ResultSortColumn.Date, ascending);
    }

    private static void SetSortIndicator(
        FontIcon icon,
        TextBlock label,
        bool active,
        bool ascending)
    {
        icon.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        icon.Glyph = ascending ? "\uE74A" : "\uE74B";
        label.FontWeight = active
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;
        label.Foreground = NeutralInteractionBrush.ResolveThemedResource(
            active
                ? "TextFillColorPrimaryBrush"
                : "TextFillColorTertiaryBrush",
            label);
    }
}
