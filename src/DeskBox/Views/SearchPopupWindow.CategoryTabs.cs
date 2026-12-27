using System;
using System.Collections.Generic;
using System.Linq;
using DeskBox.Controls.Search;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views;

public sealed partial class SearchPopupWindow
{
    private const string CategoryPanelKey = "search-categories";
    private WidgetEditorPopoverWindow? _categoryWindow;
    private SearchCategoryPanel? _categoryPanel;
    private bool IsCategoryWindowOpen => _categoryWindow is { IsShown: true };
    private bool _manageTabsRebuildQueued;

    private bool IsAnyPopupFlyoutOpen =>
        (TodoScheduleHost is not null && Controls.Todo.TodoSchedulePresenter.IsEditing(TodoScheduleHost)) ||
        _commandPalette.IsOpen || IsCategoryWindowOpen || _resultViewMenu is not null || _resumeMenu is not null || _resultShellMenuOpen;

    private void ScheduleRebuildManageTabsFlyoutList()
    {
        if (_manageTabsRebuildQueued || !IsCategoryWindowOpen || _isWindowClosed)
        {
            return;
        }

        if (DispatcherQueue is { } dispatcher)
        {
            _manageTabsRebuildQueued = true;
            if (!dispatcher.TryEnqueue(() =>
                {
                    _manageTabsRebuildQueued = false;
                    if (IsCategoryWindowOpen && !_isWindowClosed)
                    {
                        RebuildManageTabsFlyoutList();
                    }
                }))
            {
                _manageTabsRebuildQueued = false;
            }

            return;
        }

        RebuildManageTabsFlyoutList();
    }

    private void ApplyLocalizedCategoryTabsStrings()
    {
        ToolTipService.SetToolTip(ManageTabsButton, _localizationService.T("Search.Tab.Manage"));
        if (IsCategoryWindowOpen)
        {
            RebuildManageTabsFlyoutList();
        }
    }

    private void TabsScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(TabsScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0 || TabsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        double targetOffset = Math.Clamp(
            TabsScrollViewer.HorizontalOffset - (delta * 0.65),
            0,
            TabsScrollViewer.ScrollableWidth);
        _ = TabsScrollViewer.ChangeView(targetOffset, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private void ScrollSelectedTabIntoView()
    {
        if (TabsList.SelectedItem is { } selected)
        {
            TabsList.ScrollIntoView(selected);
        }
    }

    private string _renderedManageTabsSignature = string.Empty;

    private void ManageTabsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPopupVisible || _isWindowClosed ||
            WidgetEditorPopoverWindow.TryConsumeToggleOrCloseExisting(_hwnd, CategoryPanelKey, ManageTabsButton))
            return;

        try
        {
            var panel = new SearchCategoryPanel();
            var window = new WidgetEditorPopoverWindow(_hwnd, _localizationService.T("Search.Tab.ManageTitle"))
            {
                UseOpaqueSurface = true
            };
            _categoryWindow = window;
            _categoryPanel = panel;
            window.PopoverClosed += CategoryWindow_Closed;
            panel.Reset.Click += ManageTabsResetButton_Click;
            panel.Settings.Click += ManageTabsOpenSettingsButton_Click;
            panel.Dismiss.Click += DismissCategoryPanel_Click;
            panel.Editor.OrderChanged += ManageTabsListView_DragItemsCompleted;
            _renderedManageTabsSignature = string.Empty;
            RebuildManageTabsFlyoutList();

            // Anchor to the owner, not the filter button's bottom edge. The side
            // popover follows the window and flips to the other edge when needed.
            double width = 430;
            panel.MaxHeight = 720;
            if (Win32Helper.GetWindowRect(_hwnd, out var bounds) &&
                Win32Helper.TryGetMonitorWorkArea((bounds.Left + bounds.Right) / 2,
                    (bounds.Top + bounds.Bottom) / 2, out _, out var area))
            {
                double scale = Math.Max(.5, RootGrid.XamlRoot?.RasterizationScale ?? 1);
                double space = Math.Max(area.Right - bounds.Right, bounds.Left - area.Left) / scale;
                width = Math.Clamp(space - 20, 392, 430);
                panel.MaxHeight = Math.Clamp((area.Bottom - area.Top) / scale - 60, 180, 720);
            }

            window.ShowAnchored(RootGrid, panel, WidgetPopoverPlacement.Side,
                minWidthDip: width, maxWidthDip: width, initialFocusTarget: panel.Dismiss,
                triggerElement: ManageTabsButton,
                logicalKey: CategoryPanelKey, logScope: "SearchCategories");
        }
        catch (Exception ex)
        {
            App.Log($"[Search] Could not open categories: {ex.Message}");
            _categoryWindow?.ClosePopover(restoreOwnerForeground: false);
        }
    }

    private void DismissCategoryPanel_Click(object sender, RoutedEventArgs e) =>
        _categoryWindow?.ClosePopover(restoreOwnerForeground: true);

    private void CategoryWindow_Closed(object? sender, EventArgs args)
    {
        if (sender is not WidgetEditorPopoverWindow window || !ReferenceEquals(_categoryWindow, window)) return;
        window.PopoverClosed -= CategoryWindow_Closed;
        if (_categoryPanel is { } panel)
        {
            panel.Reset.Click -= ManageTabsResetButton_Click;
            panel.Settings.Click -= ManageTabsOpenSettingsButton_Click;
            panel.Dismiss.Click -= DismissCategoryPanel_Click;
            panel.Editor.OrderChanged -= ManageTabsListView_DragItemsCompleted;
            panel.Editor.Detach();
        }
        _categoryPanel = null;
        _categoryWindow = null;
        _renderedManageTabsSignature = string.Empty;
        if (_isWindowClosed || !IsPopupVisible) return;
        // Don't steal focus back from the application the user clicked.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isWindowClosed && IsPopupVisible && !IsCategoryWindowOpen &&
                Win32Helper.GetForegroundWindow() == _hwnd)
                SearchTextBox.Focus(FocusState.Programmatic);
        });
    }

    private void ManageTabsResetButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCategoryLayoutMutation(SearchSettingsSlice.DefaultCategoryLayout, rerunSearch: true);
        ScheduleRebuildManageTabsFlyoutList();
    }

    private void ManageTabsOpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _categoryWindow?.ClosePopover(restoreOwnerForeground: false);
        AutoHidePopup();
        ActionRequested?.Invoke(this, "open-settings");
    }

    private void ManageTabsListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var orderedIds = sender.Items
            .OfType<ListViewItem>()
            .Select(static item => item.Tag as string)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .ToList();
        if (orderedIds.Count == 0)
        {
            return;
        }

        string currentLayout = _settingsService.Settings.Search.SearchCategoryLayout;
        string updatedLayout = SearchSettingsSlice.ReorderCategories(currentLayout, orderedIds);
        ApplyCategoryLayoutMutation(updatedLayout, rerunSearch: false);
        bool allowDragReorder = !DragDropPermissionService.IsCurrentProcessElevatedCached();
        _renderedManageTabsSignature = BuildManageTabsRenderSignature(
            _settingsService.Settings,
            updatedLayout,
            allowDragReorder);
        if (_categoryPanel is { } panel) panel.Reset.IsEnabled = !SearchSettingsSlice.IsDefaultCategoryLayout(updatedLayout);
        RefreshManageTabsMoveButtonsInPlace();
        ScheduleRebuildManageTabsFlyoutList();
    }

    private void RefreshManageTabsMoveButtonsInPlace() => _categoryPanel?.Editor.RefreshMoveButtons(true);

    private void ApplyCategoryLayoutMutation(string updatedLayout, bool rerunSearch)
    {
        string normalized = SearchSettingsSlice.NormalizeCategoryLayout(updatedLayout);
        var search = _settingsService.Settings.Search;
        if (string.Equals(search.SearchCategoryLayout, normalized, StringComparison.Ordinal))
        {
            return;
        }

        bool previousDeskBoxContent = search.SearchIncludeDeskBoxContent;
        IReadOnlyList<SearchCategoryEntry> parsed = SearchSettingsSlice.ParseCategoryLayout(normalized);
        search.SearchCategoryLayout = normalized;
        search.SearchIncludeDeskBoxContent = parsed.Any(static entry =>
            entry.Id is SearchSettingsSlice.CategoryTodo or SearchSettingsSlice.CategoryNote or SearchSettingsSlice.CategoryWidget &&
            entry.SearchEnabled);
        search.SearchIncludeClipboard = parsed.Any(static entry =>
            entry.Id == SearchSettingsSlice.CategoryClipboard && entry.SearchEnabled);
        if (!string.Equals(search.SearchDefaultTab, SearchSettingsSlice.CategoryAll, StringComparison.Ordinal) &&
            !parsed.Any(entry => string.Equals(entry.Id, search.SearchDefaultTab, StringComparison.Ordinal) && entry.TabShown))
        {
            search.SearchDefaultTab = SearchSettingsSlice.CategoryAll;
        }

        if (previousDeskBoxContent != search.SearchIncludeDeskBoxContent)
        {
            _viewModel.EnsureDeskBoxContentSearchSynced(search.SearchIncludeDeskBoxContent);
        }

        _settingsService.SaveDebounced(notifySubscribers: false);
        _viewModel.RefreshActiveSearchAndTabs(rerunSearch);
        UpdatePanelVisibility();
    }

    private void RebuildManageTabsFlyoutList()
    {
        if (_categoryPanel is not { } panel) return;
        AppSettings appSettings = _settingsService.Settings;
        string currentLayout = SearchSettingsSlice.NormalizeCategoryLayout(
            appSettings.Search.SearchCategoryLayout);
        IReadOnlyList<SearchCategoryEntry> entries = SearchSettingsSlice.ParseCategoryLayout(currentLayout);
        panel.Reset.IsEnabled = !SearchSettingsSlice.IsDefaultCategoryLayout(currentLayout);

        bool allowDragReorder = !DragDropPermissionService.IsCurrentProcessElevatedCached();
        string renderSignature = BuildManageTabsRenderSignature(appSettings, currentLayout, allowDragReorder);
        if (string.Equals(_renderedManageTabsSignature, renderSignature, StringComparison.Ordinal) &&
            panel.Editor.Count == entries.Count)
        {
            return;
        }

        panel.Editor.Render(entries, _localizationService, true, allowDragReorder,
            id => SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, id),
            () => _settingsService.Settings.Search.SearchCategoryLayout,
            (layout, rerun) =>
            {
                ApplyCategoryLayoutMutation(layout, rerun);
                ScheduleRebuildManageTabsFlyoutList();
            });
        _renderedManageTabsSignature = renderSignature;
    }

    private string BuildManageTabsRenderSignature(
        AppSettings appSettings,
        string layout,
        bool allowDragReorder)
    {
        string normalized = SearchSettingsSlice.NormalizeCategoryLayout(layout);
        return $"{normalized}|t={(SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryTodo) ? 1 : 0)}|q={(SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryNote) ? 1 : 0)}|c={(SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryClipboard) ? 1 : 0)}|d={(allowDragReorder ? 1 : 0)}|th={(int)RootGrid.ActualTheme}|loc={_localizationService.CurrentCultureName}";
    }
}
