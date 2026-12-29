using DeskBox.Controls;
using DeskBox.Features.Search;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Views;

public sealed partial class SearchPopupWindow
{
    private enum ResumeTarget { None, Draft, Search, Category }

    private readonly DispatcherQueue _sessionDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly SearchResumeBubble _resumeBubble = new();
    private Storyboard? _resumeFade;
    private bool _lockingSession;
    private int _resumeGeneration;
    private MenuFlyout? _resumeMenu;
    private bool? _restoredDetails;
    private bool? _restoredSortHeader;
    private bool ShowSearchDetails => _restoredDetails ?? _settingsService.Settings.Search.SearchShowDetailsPane;
    private bool ShowSearchSortHeader => _restoredSortHeader ?? _settingsService.Settings.Search.SearchShowSortHeader;

    private void AttachResumeBubble()
    {
        _viewModel.Session.Changed += OnSearchSessionChanged;
        if (_appWindow is not null) _appWindow.Changed += ResumeWindowBoundsChanged;
        RootGrid.SizeChanged += ResumeRootSizeChanged;
        SearchTextBox.TextCompositionStarted += SearchTextBox_CompositionStarted;
        SearchTextBox.TextCompositionEnded += SearchTextBox_CompositionEnded;
    }

    private void DetachResumeBubble()
    {
        _viewModel.Session.Changed -= OnSearchSessionChanged;
        if (_appWindow is not null) _appWindow.Changed -= ResumeWindowBoundsChanged;
        RootGrid.SizeChanged -= ResumeRootSizeChanged;
        SearchTextBox.TextCompositionStarted -= SearchTextBox_CompositionStarted;
        SearchTextBox.TextCompositionEnded -= SearchTextBox_CompositionEnded;
        _searchComposition.Reset();
        DismissResumeBubble();
    }

    private readonly SearchInputComposition _searchComposition = new();

    private void SearchTextBox_CompositionStarted(TextBox sender, TextCompositionStartedEventArgs e)
    {
        _enterRequest++;
        _searchComposition.Begin(sender.Text, _searchDebounceTimer?.IsEnabled == true);
        _searchDebounceTimer?.Stop();
        DismissResumeBubble(animate: true);
    }

    private void SearchTextBox_CompositionEnded(TextBox sender, TextCompositionEndedEventArgs e) =>
        QueueCommittedSearchInput();

    // TSF can deliver TextChanged either side of CompositionEnded. Read the live
    // value once on the next UI turn, including a paste or replacement arriving
    // before dispatch. Only the current opening can consume its own callback.
    private void QueueCommittedSearchInput()
    {
        if (!_searchComposition.Holding) return;
        int generation = _searchComposition.Generation;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsPopupVisible || _isWindowClosed || _lockingSession ||
                !_searchComposition.TryFinish(generation, SearchTextBox.Text, out bool changed)) return;
            if (changed) ProcessCommittedSearchText();
            else UpdatePanelVisibility();
        })) _searchComposition.Reset();
    }

    private void UpdateHotkeyHint()
    {
        string hint = _viewModel.HotkeyHint;
        HotkeyHintText.Text = hint;
        bool hasText = !string.IsNullOrEmpty(SearchTextBox.Text);
        bool resume = UpdateResumeHint();
        HotkeyHintBadge.Visibility = !resume && !hasText &&
                                     !HasInputPrefix &&
                                     !string.IsNullOrWhiteSpace(hint)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CaptureSearchSession()
    {
        if (_isWindowClosed || _lockingSession || ImeCompositionGuard.IsActivelyComposing(SearchTextBox)) return;
        _viewModel.RememberOnHide(GetEffectivePopupQuery(), SearchTextBox.Text,
            SearchTextBox.SelectionStart, ResultsPanel.VerticalOffset, ShowSearchDetails, ShowSearchSortHeader);
    }

    internal void HideForSessionLock()
    {
        _lockingSession = true;
        try
        {
            _enterRequest++;
            _resumeGeneration++;
            HidePopup();
            ResumeText.Text = string.Empty;
            AutomationProperties.SetName(ResumeButton, string.Empty);
        }
        finally { _lockingSession = false; }
    }

    private void OnSearchSessionChanged()
    {
        _sessionDispatcher.TryEnqueue(() =>
        {
            if (_isWindowClosed) return;
            if (IsPopupVisible)
            {
                UpdateHotkeyHint();
                RefreshPreparedResultRows();
            }
            else
            {
                ResumeText.Text = string.Empty;
                AutomationProperties.SetName(ResumeButton, string.Empty);
            }
        });
    }

    private void RefreshRecentUse(SearchResultRowControl row)
    {
        row.SetPinIndicator(row.Item is { } result && _viewModel.ResultPins.IsPinned(result)
            ? _localizationService.T("Search.Result.Pinned") : null);
        row.SetUsedRecently(row.Item is { Kind: SearchResultKind.File or SearchResultKind.Folder } item &&
            _viewModel.Session.WasUsed(item.DetailPath) ? _localizationService.T("Search.Resume.Used") : null);
    }

    private ResumeTarget PrimaryResumeTarget()
    {
        var memory = _viewModel.Session;
        if (memory.Draft is { } draft && _viewModel.CanBeginQuickCreate(draft.Kind)) return ResumeTarget.Draft;
        if (memory.Position is { } position &&
            (!position.IsCalculation || _settingsService.Settings.Search.SearchIncludeCalculator)) return ResumeTarget.Search;
        return memory.Category != SearchInlineScope.None ? ResumeTarget.Category : ResumeTarget.None;
    }

    private string ResumeLabel(ResumeTarget target, bool includeQuery = false)
    {
        var memory = _viewModel.Session;
        if (target == ResumeTarget.Draft && memory.Draft is { } draft && _viewModel.CanBeginQuickCreate(draft.Kind))
            return _localizationService.T(draft.Kind == WidgetKind.Todo
                ? "Search.Resume.Todo" : "Search.Resume.Note");
        var scope = memory.Category;
        if (target == ResumeTarget.Category && scope != SearchInlineScope.None)
            return _localizationService.Format("Search.Resume.Category", scope switch
            {
                SearchInlineScope.Files => _localizationService.T("Search.Tab.File"),
                SearchInlineScope.Apps => _localizationService.T("Search.Tab.App"),
                _ => GetScopeContextDisplayName(scope)
            });
        if (target == ResumeTarget.Search && memory.Position is { } position)
        {
            if (position.IsCalculation) return _settingsService.Settings.Search.SearchIncludeCalculator
                ? _localizationService.T("Search.Resume.Calculation") : string.Empty;
            if (!includeQuery || _settingsService.Settings.Search.SearchDesktopPrivacyMask ||
                !_settingsService.Settings.Search.SearchSaveHistory)
                return _localizationService.T("Search.Resume.Search");
            return _localizationService.Format("Search.Resume.Query",
                SearchQuerySyntaxParser.Parse(position.Query).EffectiveQuery);
        }
        return string.Empty;
    }

    private bool CanShowResumeBubble => !_searchComposition.Holding && _resumeBubble.CanShow(
        _settingsService.Settings.Search.SearchShowResumeBubble,
        IsPopupVisible && !_isWindowClosed && !_lockingSession, HasInputPrefix, SearchTextBox.Text);

    private bool UpdateResumeHint()
    {
        if (!CanShowResumeBubble || RootGrid.XamlRoot is null || !SearchTextBox.IsLoaded)
        {
            if (_resumeFade is null) CloseResumeBubble();
            return false;
        }

        string label = ResumeLabel(PrimaryResumeTarget());
        if (label.Length == 0)
        {
            CloseResumeBubble();
            return false;
        }

        ResumeText.Text = label;
        AutomationProperties.SetName(ResumeButton, label);
        ResumePanel.RequestedTheme = RootGrid.ActualTheme;
        ResumePanel.IsHitTestVisible = true;
        PositionResumeBubble();
        ResumePopup.IsOpen = true;
        return true;
    }

    private void ResumeWindowBoundsChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (ResumePopup.IsOpen && (args.DidPositionChange || args.DidSizeChange))
            PositionResumeBubble();
    }

    private void ResumeRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (ResumePopup.IsOpen) PositionResumeBubble();
    }

    private void PositionResumeBubble()
    {
        if (_appWindow is null || _isWindowClosed || RootGrid.XamlRoot is not { } root) return;
        var work = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        ResumePanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var bubble = ResumePanel.DesiredSize;
        double inputX = SearchTextBox.TransformToVisual(RootGrid).TransformPoint(new Point(0, 0)).X;
        var position = SearchResumeBubble.Place(work, _appWindow.Position, root.RasterizationScale,
            inputX, RootGrid.ActualHeight, bubble.Width, bubble.Height);
        ResumePointerUp.Visibility = position.Below ? Visibility.Visible : Visibility.Collapsed;
        ResumePointerDown.Visibility = position.Below ? Visibility.Collapsed : Visibility.Visible;
        ResumePopup.HorizontalOffset = position.X;
        ResumePopup.VerticalOffset = position.Y;
    }

    private void DismissResumeBubble(bool animate = false)
    {
        _resumeBubble.Dismiss();
        if (!animate || !ResumePopup.IsOpen || !AreSystemAnimationsEnabled())
        {
            CloseResumeBubble();
            return;
        }
        if (_resumeFade is not null) return;

        // Immediately relinquish the hit target and Tab. The short fade is
        // visual only, and a new opening cancels the old completion callback.
        ResumePanel.IsHitTestVisible = false;
        var fade = new Storyboard();
        var animation = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(80) };
        Storyboard.SetTarget(animation, ResumePanel);
        Storyboard.SetTargetProperty(animation, "Opacity");
        fade.Children.Add(animation);
        fade.Completed += ResumeFadeCompleted;
        _resumeFade = fade;
        fade.Begin();
    }

    private void ResumeFadeCompleted(object? sender, object args)
    {
        if (ReferenceEquals(_resumeFade, sender)) CloseResumeBubble();
    }

    private void CloseResumeBubble()
    {
        if (_resumeFade is { } fade)
        {
            _resumeFade = null;
            fade.Completed -= ResumeFadeCompleted;
            fade.Stop();
        }
        if (ResumePopup.IsOpen)
        {
            _resumeMenu?.Hide();
            ResumePopup.IsOpen = false;
        }
    }

    private bool TryResumeWithTab()
    {
        if (SearchTextBox.FocusState == FocusState.Unfocused ||
            !CanShowResumeBubble || !ResumePopup.IsOpen ||
            Win32Helper.IsKeyPressed(VirtualKey.Control) || Win32Helper.IsKeyPressed(VirtualKey.Shift) ||
            Win32Helper.IsKeyPressed(VirtualKey.Menu) || RecommendationOverlays.IsAnyOverlayOpen ||
            RecommendedAppsGrid.IsEditMode || RecommendedAppsGrid.SelectedIndex >= 0)
            return false;
        return Resume(PrimaryResumeTarget());
    }

    private void ResumeButton_Click(object sender, RoutedEventArgs e) => Resume(PrimaryResumeTarget());

    private void ResumeOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanShowResumeBubble || !ResumePopup.IsOpen) return;
        _resumeMenu?.Hide();
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach (var target in new[] { ResumeTarget.Draft, ResumeTarget.Search, ResumeTarget.Category })
        {
            string label = ResumeLabel(target, includeQuery: true);
            if (label.Length == 0) continue;
            var row = new MenuFlyoutItem { Text = label, MaxWidth = 360 };
            if (label.Length > 36) ToolTipService.SetToolTip(row, label);
            row.Click += (_, _) => Resume(target);
            menu.Items.Add(row);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = _localizationService.T("Search.Resume.Clear") };
        clear.Click += (_, _) => _viewModel.Session.Clear();
        menu.Items.Add(clear);
        menu.Closed += (_, _) => { if (ReferenceEquals(menu, _resumeMenu)) _resumeMenu = null; };
        _resumeMenu = menu;
        menu.ShowAt(ResumePanel);
    }

    private bool Resume(ResumeTarget target)
    {
        if (!CanShowResumeBubble || !ResumePopup.IsOpen ||
            ImeCompositionGuard.IsActivelyComposing(SearchTextBox) || target == ResumeTarget.None) return false;

        _searchDebounceTimer?.Stop();
        _enterRequest++;
        int generation = ++_resumeGeneration;
        ClearMultiSelection();
        RecommendedAppsGrid.ClearSelection();
        RecommendedAppsGrid.CancelSkeletonDelayAndHide();
        var memory = _viewModel.Session;
        switch (target)
        {
            case ResumeTarget.Draft when memory.Draft is { } draft && _viewModel.ResumeDraft(draft):
                SetInputAfterPrefix(draft.Body);
                SearchTextBox.Focus(FocusState.Programmatic);
                SearchTextBox.SelectionStart = draft.Caret;
                SearchTextBox.SelectionLength = 0;
                break;

            case ResumeTarget.Search when memory.Position is { } position &&
                (!position.IsCalculation || _settingsService.Settings.Search.SearchIncludeCalculator):
                var parsed = SearchQuerySyntaxParser.Parse(position.Query);
                _latchedInlineScope = parsed.Scope;
                _restoredDetails = position.ShowDetails;
                _restoredSortHeader = position.ShowSortHeader;
                SetInputAfterPrefix(parsed.HasScopeFilter ? parsed.EffectiveQuery : position.Query);
                SearchTextBox.Focus(FocusState.Programmatic);
                _ = RestoreSearchPositionAsync(position, generation);
                break;

            case ResumeTarget.Category when memory.Category != SearchInlineScope.None:
                _latchedInlineScope = memory.Category;
                SetInputAfterPrefix(string.Empty);
                SearchTextBox.Focus(FocusState.Programmatic);
                break;
            default:
                UpdateHotkeyHint();
                return false;
        }

        DismissResumeBubble();
        UpdatePanelVisibility();
        return true;
    }

    private async Task RestoreSearchPositionAsync(SearchPosition position, int generation)
    {
        try
        {
            await _viewModel.ResumeSearchAsync(position);
            if (!IsPopupVisible || _isWindowClosed || generation != _resumeGeneration ||
                GetEffectivePopupQuery() != position.Query || _viewModel.Query != position.Query) return;
            UpdatePanelVisibility();
            int index = _viewModel.SelectedIndex;
            // Wait for the repeater extent, never displace a newer keystroke/selection.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_isWindowClosed || !IsPopupVisible || generation != _resumeGeneration ||
                    GetEffectivePopupQuery() != position.Query || _viewModel.SelectedIndex != index ||
                    _viewModel.SelectedTab?.Id != position.TabId) return;

                ResultsPanel.UpdateLayout();
                int delta = position.SelectedIdentity is not null && index >= 0 ? index - position.SelectedIndex : 0;
                double offset = Math.Max(0, position.ScrollOffset + delta * GetMeasuredResultRowHeight());
                ResultsPanel.ChangeView(null, offset, null, disableAnimation: true);
            });
        }
        catch (Exception ex)
        {
            App.Log($"[Search] Restore failed ({ex.GetType().Name}).");
        }
    }
}
