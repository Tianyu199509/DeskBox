using System.Collections.ObjectModel;
using System.Globalization;
using DeskBox.Controls.Studio;
using DeskBox.Helpers;
using DeskBox.Services;
using DeskBox.Services.Studio;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views.SettingsSections;

public sealed partial class CustomWidgetSettingsSection
{
    // Reuse the settings page's ScrollViewer. Fixed-height rows avoid jumping anchors
    // when WinUI recycles the first cell of a partially visible UniformGridLayout row.
    private readonly ObservableCollection<object> _rows = [];
    private readonly Dictionary<Border, int> _realized = [];
    private readonly Dictionary<string, SettingsWidgetGalleryCard> _cards = new(StringComparer.Ordinal);
    private Dictionary<string, WidgetGalleryEntry> _index = new(StringComparer.Ordinal);
    private WidgetGalleryEntry[] _visible = [];
    private GalleryFilter _filter;
    private GalleryOrder _order;
    private int _columns = 1;
    private string? _menuCulture;
    private double _savedOffset;
    private long _stateEpoch;
    private bool _layoutQueued;
    private bool _updatingOptions;
    internal ScrollViewer? HostScroller { get; set; }
    internal bool HasGallery => _index.Count != 0 && !IsDetailViewOpen;

    private void InitializeGallery()
    {
        GalleryRows.ElementPrepared += (_, args) =>
        {
            if (args.Element is not Border row) return;
            _realized[row] = args.Index;
            PopulateRow(row, args.Index);
        };
        GalleryRows.ElementClearing += (_, args) =>
        {
            if (args.Element is not Border row) return;
            _realized.Remove(row);
            ReleaseRow(row);
        };
        GalleryRows.ItemsSource = _rows;
        MyWidgetsListPanel.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || _layoutQueued) return;
            _layoutQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _layoutQueued = false;
                if (_isSectionLoaded && IsGalleryVisible && MyWidgetsListPanel.ActualWidth > 0)
                    ReconcileRows(WidgetGalleryEntry.Columns(MyWidgetsListPanel.ActualWidth));
            });
        };
    }

    private bool IsGalleryVisible => Visibility == Visibility.Visible && !IsDetailViewOpen;

    internal void RememberGalleryPosition()
    {
        if (HostScroller is not null && IsGalleryVisible)
            _savedOffset = HostScroller.VerticalOffset;
    }

    internal void RestoreGalleryPosition()
    {
        if (HostScroller is not { } scroller) return;
        scroller.UpdateLayout();
        scroller.ChangeView(null, Math.Min(_savedOffset, scroller.ScrollableHeight), null, disableAnimation: true);
    }

    private async Task UpdateGalleryAsync(IReadOnlyList<GlanceWidgetInstanceInfo> instances, long epoch)
    {
        var culture = Localization.CurrentCultureName;
        var old = new Dictionary<string, WidgetGalleryEntry>(_index, StringComparer.Ordinal);
        var inputs = instances.ToArray();
        var updated = await Task.Run(() =>
        {
            var result = new Dictionary<string, WidgetGalleryEntry>(inputs.Length, StringComparer.Ordinal);
            foreach (var info in inputs)
            {
                old.TryGetValue(info.Id, out var previous);
                result[info.Id] = WidgetGalleryEntry.Read(info, culture, previous);
            }
            return result;
        });
        if (!_isSectionLoaded || !IsGalleryVisible) return;
        if (epoch != _stateEpoch || culture != Localization.CurrentCultureName)
        {
            _refreshAgain = true;
            return;
        }
        foreach (var id in old.Keys)
            if (!updated.ContainsKey(id)) _galleryThumbnails.Forget(id);
        _index = updated;
        if (_menuCulture != culture) SetupGalleryOptions(culture);

        bool empty = _index.Count == 0;
        EmptyMyWidgetsCard.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty || _highlightedWidgetId is { } requested && _index.ContainsKey(requested))
            ClearFilters();
        ApplyGalleryView();
        string? focus = _highlightedWidgetId;
        _highlightedWidgetId = null;
        if (focus is not null)
        {
            int index = Array.FindIndex(_visible, entry => entry.Id == focus);
            if (index >= 0) RevealGalleryItem(index, focus);
        }
    }

    private void RevealGalleryItem(int index, string id)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_isSectionLoaded || !IsGalleryVisible || index >= _visible.Length || _visible[index].Id != id) return;
            var row = GalleryRows.GetOrCreateElement(index / _columns);
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void ApplyGalleryView(bool fromUser = false)
    {
        string term = GalleryQuery.Text ?? "";
        var culture = CultureInfo.GetCultureInfo(Localization.CurrentCultureName);
        _visible = WidgetGalleryEntry.Select(_index.Values, term, _filter, _order, culture);
        GalleryTools.Visibility = _index.Count >= 7 || term.Length > 0 || _filter != GalleryFilter.All ||
            _order != GalleryOrder.Created ? Visibility.Visible : Visibility.Collapsed;
        GalleryNoMatch.Visibility = _index.Count > 0 && _visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        MyWidgetsListPanel.Visibility = _visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (fromUser)
        {
            _savedOffset = 0;
            HostScroller?.ChangeView(null, 0, null, disableAnimation: true);
        }
        double width = MyWidgetsListPanel.ActualWidth > 0 ? MyWidgetsListPanel.ActualWidth : ActualWidth;
        ReconcileRows(width > 0 ? WidgetGalleryEntry.Columns(width) : _columns);
    }

    private void ReconcileRows(int columns)
    {
        _columns = columns;
        int count = StudioGalleryThumbnailCache.ComputeRowCount(_visible.Length, columns);
        while (_rows.Count > count) _rows.RemoveAt(_rows.Count - 1);

        // Reparenting a loaded WinUI element within one layout pass can leave it
        // visibly attached with IsLoaded=false. Reuse sources across moves, keep
        // the controls themselves only when their slot has not changed.
        foreach (var (row, index) in _realized)
        {
            if (row.Child is not Grid grid) continue;
            for (int i = grid.Children.Count - 1; i >= 0; i--)
            {
                var child = (Grid)grid.Children[i];
                int column = Grid.GetColumn(child);
                int pos = index * columns + column;
                if (column >= columns || pos >= _visible.Length || !Equals(child.Tag, _visible[pos].Id))
                {
                    ReleaseCard((string)child.Tag);
                    grid.Children.RemoveAt(i);
                }
            }
        }
        foreach (var (row, index) in _realized)
            PopulateRow(row, index);
        while (_rows.Count < count) _rows.Add(_rows.Count);
    }

    private void PopulateRow(Border row, int index)
    {
        var (start, count) = StudioGalleryThumbnailCache.ResolveRowSlice(_visible.Length, _columns, index);
        if (count == 0) return;
        if (row.Child is not Grid grid)
        {
            grid = new Grid { ColumnSpacing = 12 };
            row.Child = grid;
        }
        while (grid.ColumnDefinitions.Count > _columns)
            grid.ColumnDefinitions.RemoveAt(grid.ColumnDefinitions.Count - 1);
        while (grid.ColumnDefinitions.Count < _columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int col = 0; col < count; col++)
        {
            var entry = _visible[start + col];
            if (!_cards.TryGetValue(entry.Id, out var card))
                _cards.Add(entry.Id, card = CreateWidgetGalleryCard(entry.Id));
            BindGalleryCard(card, entry);
            if (card.Root.Parent is null)
            {
                Grid.SetColumn(card.Root, col);
                grid.Children.Insert(col, card.Root);
            }
        }
    }

    private void ReleaseRow(Border row)
    {
        if (row.Child is not Grid grid) return;
        for (int i = grid.Children.Count - 1; i >= 0; i--)
        {
            var child = (Grid)grid.Children[i];
            grid.Children.RemoveAt(i);
            if (child.Tag is string id) ReleaseCard(id);
        }
    }

    private void ReleaseCard(string id)
    {
        if (_cards.Remove(id, out var card)) card.Thumbnail?.Dispose();
    }

    private void BindGalleryCard(SettingsWidgetGalleryCard card, WidgetGalleryEntry entry)
    {
        card.SetState(entry.Name, entry.IsEnabled, Localization.T("CustomWidget.Studio.Card.ShowOnDesktop"),
            Localization.T("Glance.Instances.More"));
        if (_localization is null || entry.Hash is null)
        {
            card.Thumbnail?.Dispose();
            card.Thumbnail = null;
            card.Picture.Source = null;
            card.ShowUnavailablePreview();
            return;
        }

        var profile = _settingsService is null ? NullStudioHostBridge.DefaultShellVisualSettings :
            StudioShellVisualSettings.From(_settingsService.Settings.WidgetShell);
        string path = StudioGalleryThumbnailCache.ResolveUserWidgetThumbCachePath(entry.Id, entry.Hash, ActualTheme,
            entry.Culture, StudioGalleryThumbnailCache.BuildMaterialFingerprint(profile));
        var target = new SettingsWidgetThumbnail.Target(entry.Id, path, profile,
            _themeService?.GetEffectiveAccentColor() ?? AccentColorHelper.DefaultAccentColor);
        if (card.Thumbnail?.Target == target)
        {
            card.Thumbnail.Refresh();
            return;
        }

        card.Thumbnail?.Dispose();
        card.Thumbnail = new SettingsWidgetThumbnail.Binding(_galleryThumbnails, card, ThumbnailStage, target,
            _localization, _settingsService);
    }

    private SettingsWidgetGalleryCard CreateWidgetGalleryCard(string widgetId)
    {
        var card = new SettingsWidgetGalleryCard((Style)Resources["IconActionButtonStyle"]);
        card.Root.Tag = widgetId;
        card.Open.Click += async (_, _) => await OpenWidgetDetailAsync(widgetId);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (_index.TryGetValue(widgetId, out var item))
                PopulateCardMenu(menu, widgetId, item.Name, gallery: true, item.IsEnabled);
        };
        card.More.Flyout = menu;
        card.Root.ContextFlyout = menu;
        card.Toggle.Toggled += async (_, _) =>
        {
            if (card.Updating || card.Saving || !_index.TryGetValue(widgetId, out var entry)) return;
            bool desired = card.Toggle.IsOn;
            if (entry.IsEnabled == desired) return;
            card.Saving = true;
            card.Toggle.IsEnabled = false;
            try
            {
                if (_widgetActions.IsHostAvailable)
                {
                    await _widgetActions.SetCustomWidgetInstanceEnabledAsync(widgetId, desired);
                    _stateEpoch++;
                    if (_index.TryGetValue(widgetId, out var latest))
                    {
                        _index[widgetId] = latest with { IsEnabled = desired };
                        ApplyGalleryView();
                    }
                }
            }
            catch (Exception ex) { ShowErrorBanner(ex.Message); }
            finally
            {
                card.Saving = false;
                card.Toggle.IsEnabled = true;
                if (_cards.TryGetValue(widgetId, out var active) && _index.TryGetValue(widgetId, out var current))
                    BindGalleryCard(active, current);
            }
        };
        return card;
    }

    private string FilterLabel(GalleryFilter filter) => Localization.T(filter switch
    {
        GalleryFilter.Visible => "CustomWidget.Gallery.OnDesktop",
        GalleryFilter.Hidden => "CustomWidget.Gallery.Hidden",
        _ => "CustomWidget.Workshop.Category.All"
    });

    private string OrderLabel(GalleryOrder order) => Localization.T(order switch
    {
        GalleryOrder.Modified => "CustomWidget.Gallery.Modified",
        GalleryOrder.Name => "Widget.Sort.Name",
        _ => "CustomWidget.Gallery.Created"
    });

    private void SetupGalleryOptions(string culture)
    {
        _menuCulture = culture;
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            void Item(string text, bool selected, string group, Action choose)
            {
                var item = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = selected };
                item.Click += (_, _) =>
                {
                    choose();
                    RefreshGalleryLabels();
                    ApplyGalleryView(fromUser: true);
                };
                menu.Items.Add(item);
            }
            foreach (var filter in Enum.GetValues<GalleryFilter>())
                Item(FilterLabel(filter), filter == _filter, "GalleryVisibility", () => _filter = filter);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = Localization.T("Widget.SortBy"), IsEnabled = false });
            foreach (var order in Enum.GetValues<GalleryOrder>())
                Item(OrderLabel(order), order == _order, "GalleryOrder", () => _order = order);
        };
        GalleryOptions.Flyout = menu;
        RefreshGalleryLabels();
    }

    private void RefreshGalleryLabels()
    {
        string filter = FilterLabel(_filter), order = OrderLabel(_order);
        GalleryFilterLabel.Text = _order == GalleryOrder.Created ? filter : $"{filter} · {order}";
        string label = $"{Localization.T("CustomWidget.Gallery.Options")} · {filter} · {order}";
        ToolTipService.SetToolTip(GalleryOptions, label);
        AutomationProperties.SetName(GalleryOptions, label);
    }

    private void ClearFilters()
    {
        _updatingOptions = true;
        try
        {
            _filter = GalleryFilter.All;
            GalleryQuery.Text = string.Empty;
            if (_index.Count == 0) _order = GalleryOrder.Created;
            RefreshGalleryLabels();
        }
        finally { _updatingOptions = false; }
    }

    private void ClearGalleryFilter_Click(object sender, RoutedEventArgs e)
    {
        ClearFilters();
        ApplyGalleryView(fromUser: true);
        if (GalleryTools.Visibility == Visibility.Visible) GalleryQuery.Focus(FocusState.Programmatic);
    }

    private void GalleryQuery_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_isSectionLoaded || _updatingOptions || !args.CheckCurrent()) return;
        ApplyGalleryView(fromUser: true);
    }
}
