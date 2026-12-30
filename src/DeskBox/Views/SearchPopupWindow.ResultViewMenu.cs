using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SearchPopupWindow
{
    private MenuFlyout? _resultViewMenu;

    private void ResultViewMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        _resultViewMenu?.Hide();
        var menu = new MenuFlyout();
        var preferences = _settingsService.Settings.Search;
        string T(string key) => _localizationService.T(key);
        var categories = new MenuFlyoutSubItem { Text = T("Settings.Search.CategoryBar.Title") };
        foreach ((string value, string label) in new[]
        {
            ("auto", "Settings.Search.CategoryBar.Auto"),
            ("always", "Settings.Search.CategoryBar.Always"),
            ("hidden", "Settings.Search.CategoryBar.Hidden")
        })
        {
            var item = new ToggleMenuFlyoutItem { Text = T(label), IsChecked = preferences.SearchCategoryBarMode == value };
            item.Click += (_, _) =>
            {
                _settingsService.Settings.Search.SearchCategoryBarMode = value;
                _settingsService.SaveDebounced(notifySubscribers: false);
                _viewModel.RebuildTabsPublic();
                UpdatePanelVisibility();
            };
            categories.Items.Add(item);
        }
        menu.Items.Add(categories);
        var header = new ToggleMenuFlyoutItem
        {
            Text = T("Settings.Search.ShowSortHeader.Title"),
            IsChecked = ShowSearchSortHeader
        };
        header.Click += (_, _) => ToggleSortHeaderPreference();
        menu.Items.Add(header);

        var sort = new MenuFlyoutSubItem { Text = T("Settings.Search.DefaultSort.Title") };
        foreach ((string value, string label) in new[]
        {
            ("relevance", "Settings.Search.DefaultSort.Relevance"),
            ("name", "Search.Sort.Name"),
            ("date", "Search.Sort.Date"),
            ("size", "Search.Sort.Size")
        })
        {
            var item = new ToggleMenuFlyoutItem { Text = T(label), IsChecked = preferences.SearchDefaultSortColumn == value };
            item.Click += (_, _) =>
            {
                _settingsService.Settings.Search.SearchDefaultSortColumn = value;
                _settingsService.SaveDebounced(notifySubscribers: false);
                _viewModel.ApplyDefaultSortFromSettings();
                UpdateSortHeaders();
            };
            sort.Items.Add(item);
        }
        menu.Items.Add(sort);
        if (_viewModel.HasApplicationChoices)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var forget = new MenuFlyoutItem { Text = T("Search.Resume.ClearChoices") };
            forget.Click += async (_, _) =>
            {
                long revision = _resultInputRevision;
                bool saved = await _viewModel.ClearApplicationChoicesAsync();
                if (_isWindowClosed || !IsPopupVisible) return;
                if (!saved) ShowTransientStatus(T("Content.WriteFailed"));
                else if (revision == _resultInputRevision) await _viewModel.RefreshSearchAsync();
            };
            menu.Items.Add(forget);
        }
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_resultViewMenu, menu)) _resultViewMenu = null;
        };
        _resultViewMenu = menu;
        menu.ShowAt(anchor);
    }
}
