using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace DeskBox.Controls.Search;

/// <summary>Shared scope, tab and ordering editor for search and its settings page.</summary>
public sealed partial class SearchCategoryEditor : UserControl
{
    private LocalizationService _localization = null!;
    private Func<string> _getLayout = null!;
    private Action<string, bool> _commit = null!;

    public SearchCategoryEditor() => InitializeComponent();

    public event TypedEventHandler<ListViewBase, DragItemsCompletedEventArgs>? OrderChanged;
    internal int Count => Rows.Items.Count;

    internal void Detach()
    {
        // The window may be released by XAML after its owner. Drop callbacks
        // into the owner as soon as the popover is dismissed.
        _getLayout = static () => SearchSettingsSlice.DefaultCategoryLayout;
        _commit = static (_, _) => { };
    }

    private void Rows_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
        OrderChanged?.Invoke(sender, args);

    internal void Render(IReadOnlyList<SearchCategoryEntry> entries, LocalizationService localization,
        bool enabled, bool allowDragReorder, Func<string, bool> isAvailable,
        Func<string> getLayout, Action<string, bool> commit)
    {
        _localization = localization;
        _getLayout = getLayout;
        _commit = commit;
        Rows.AllowDrop = allowDragReorder;
        Rows.CanDragItems = allowDragReorder;
        Rows.CanReorderItems = allowDragReorder;
        Rows.ReorderMode = allowDragReorder
            ? ListViewReorderMode.Enabled
            : ListViewReorderMode.Disabled;

        // Keep the existing controls for checkbox changes. Recreating the list
        // would reset keyboard focus and the scroll position after every click.
        bool refresh = _categoryRows.Count == entries.Count &&
            _categoryLocale == _localization.CurrentCultureName &&
            _categoryDragAllowed == allowDragReorder &&
            Rows.Items.OfType<ListViewItem>()
                .Select(item => item.Tag as string).SequenceEqual(entries.Select(entry => entry.Id));
        if (!refresh)
        {
            Rows.Items.Clear();
            _categoryRows.Clear();
            _categoryLocale = _localization.CurrentCultureName;
            _categoryDragAllowed = allowDragReorder;
        }

        foreach (var entry in entries)
        {
            if (!_categoryRows.TryGetValue(entry.Id, out var row))
            {
                row = CreateCategoryRow(entry.Id, allowDragReorder);
                _categoryRows.Add(entry.Id, row);
                Rows.Items.Add(new ListViewItem
                {
                    Tag = entry.Id,
                    Content = row.Root,
                    IsTabStop = false
                });
            }
            bool available = isAvailable(entry.Id);
            row.Search.IsEnabled = row.Tab.IsEnabled = available && enabled;
            row.Search.IsChecked = available && entry.SearchEnabled;
            row.Tab.IsChecked = available && entry.SearchEnabled && entry.TabShown;
            row.Label.Opacity = row.Icon.Opacity = available ? 1 : 0.55;
            row.Status.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        }
        RefreshMoveButtons(enabled);
        AlignCategoryColumns();
    }

    private sealed record CategoryRow(Grid Root, FontIcon Icon, TextBlock Label, TextBlock Status,
        CheckBox Search, CheckBox Tab, Button Up, Button Down);

    private readonly Dictionary<string, CategoryRow> _categoryRows = new(StringComparer.Ordinal);
    private string? _categoryLocale;
    private bool _categoryDragAllowed;

    private void CategoryColumns_SizeChanged(object sender, SizeChangedEventArgs e) => AlignCategoryColumns();

    private void AlignCategoryColumns()
    {
        if (CategoryColumns is null) return;
        double width = CategoryColumns.ActualWidth;
        bool small = width > 0 && width < 430;
        var searchWidth = new GridLength(small ? 64 : 96);
        var tabWidth = new GridLength(small ? 86 : 116);
        CategoryColumns.ColumnDefinitions[1].Width = searchWidth;
        CategoryColumns.ColumnDefinitions[2].Width = tabWidth;
        foreach (var row in _categoryRows.Values)
        {
            row.Root.ColumnDefinitions[4].Width = searchWidth;
            row.Root.ColumnDefinitions[5].Width = tabWidth;
        }
    }

    private CategoryRow CreateCategoryRow(string id, bool canDrag)
    {
        string name = _localization.T(SearchSettingsSlice.GetCategoryNameKey(id));
        var grid = new Grid { MinHeight = 44, VerticalAlignment = VerticalAlignment.Center };
        foreach (double width in new[] { canDrag ? 23d : 0d, 28d, -1d, 64d, 96d, 116d })
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width)
            });
        void Add(FrameworkElement element, int column)
        {
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        if (canDrag)
        {
            var grip = new FontIcon { Glyph = "\uE700", FontSize = 12, Opacity = .55,
                HorizontalAlignment = HorizontalAlignment.Left };
            ToolTipService.SetToolTip(grip, _localization.T("CustomWidget.Module.DragHint"));
            Add(grip, 0);
        }
        var icon = new FontIcon
        {
            Glyph = id switch
            {
                SearchSettingsSlice.CategoryFile => "\uE8A5",
                SearchSettingsSlice.CategoryDocument => "\uF000",
                SearchSettingsSlice.CategoryApp => "\uE80A",
                SearchSettingsSlice.CategoryImage => "\uEB9F",
                _ => SearchSettingsSlice.GetCategoryGlyph(id)
            },
            FontSize = 16, HorizontalAlignment = HorizontalAlignment.Left
        };
        Add(icon, 1);
        var label = new TextBlock { Text = name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        var status = new TextBlock { Text = _localization.T("Search.Tab.FeatureDisabled"), FontSize = 12,
            Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis };
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { label, status } };
        ToolTipService.SetToolTip(labels, name);
        Add(labels, 2);

        Button MoveButton(int delta, string glyph, string key)
        {
            var button = new Button
            {
                Style = (Style)Resources["CategoryMoveButtonStyle"],
                Content = new FontIcon { Glyph = glyph, FontSize = 12 }
            };
            string hint = $"{name} · {_localization.T(key)}";
            AutomationProperties.SetName(button, hint);
            ToolTipService.SetToolTip(button, hint);
            button.Click += (_, _) =>
            {
                string latest = _getLayout();
                _commit(SearchSettingsSlice.MoveCategory(latest, id, delta), false);
            };
            return button;
        }
        var up = MoveButton(-1, "\uE70E", "Widget.Stack.MoveUp");
        var down = MoveButton(1, "\uE70D", "Widget.Stack.MoveDown");
        Add(new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { up, down } }, 3);

        CheckBox Option(bool isTab)
        {
            string caption = _localization.T(isTab ? "Search.Tab.TabChip" : "Search.Tab.ScopeChip");
            var box = new CheckBox
            {
                MinWidth = 0, Width = 24, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(box, $"{name} · {caption}");
            ToolTipService.SetToolTip(box, $"{name} · {caption}");
            box.Click += (_, _) =>
            {
                string layout = _getLayout();
                bool on = box.IsChecked == true;
                string updated = isTab
                    ? SearchSettingsSlice.SetCategoryTabShown(layout, id, on)
                    : SearchSettingsSlice.SetCategorySearchEnabled(layout, id, on);
                // Enabling a tab on an excluded category changes the active
                // search scope. A tab-only change does not require a new query.
                bool expandsScope = isTab && on && _categoryRows[id].Search.IsChecked != true;
                _commit(updated, !isTab || expandsScope);
            };
            return box;
        }
        var search = Option(false);
        var tab = Option(true);
        Add(search, 4);
        Add(tab, 5);
        return new(grid, icon, label, status, search, tab, up, down);
    }

    internal void RefreshMoveButtons(bool featureEnabled)
    {
        int count = Rows.Items.Count;
        for (int i = 0; i < count; i++)
        {
            if (Rows.Items[i] is not ListViewItem { Tag: string id } ||
                !_categoryRows.TryGetValue(id, out var row)) continue;
            row.Up.IsEnabled = featureEnabled && i > 0;
            row.Down.IsEnabled = featureEnabled && i < count - 1;
        }
    }
}
