using System.Collections.ObjectModel;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private sealed class Section(FileSectionData data, bool folded, IEnumerable<WidgetItem> children)
        : ObservableCollection<WidgetItem>(children)
    {
        internal string Key => data.Key;
        internal bool Folded => folded;
        internal string Caption => $"{(folded ? "›" : "⌄")}   {data.Title}  ({data.Members.Length})";
    }

    private CollectionViewSource? _groupView;
    private bool _sectionUpdateQueued;
    private double _explorerWidth = -1;
    private bool _tilesPanel;

    private void QueueSectionUpdate()
    {
        if (_sectionUpdateQueued || _isDisposed) return;
        _sectionUpdateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _sectionUpdateQueued = false;
            if (!_isDisposed && IsLoaded) SyncActiveItemsViewSource();
        });
    }

    private void ApplySectionSource(ListViewBase view)
    {
        var rendered = ViewModel.RenderedItems.ToHashSet();
        var groups = new ObservableCollection<Section>();
        foreach (var section in ViewModel.Sections)
        {
            bool folded = ViewModel.SectionFolded(section.Key);
            var children = section.Members.Where(rendered.Contains).ToArray();
            if (folded || children.Length != 0)
                groups.Add(new Section(section, folded, children));
        }

        if (ReferenceEquals(_groupView?.View, view.ItemsSource) &&
            _groupView?.Source is ObservableCollection<Section> prior &&
            prior.Count == groups.Count && prior.Zip(groups).All(pair =>
                pair.First.Caption == pair.Second.Caption && pair.First.SequenceEqual(pair.Second))) return;

        var selected = view.SelectedItems.OfType<WidgetItem>().Select(x => x.Path).ToArray();
        var scroll = GetRenderWindowScrollViewer(view);
        double offset = scroll?.VerticalOffset ?? 0;
        var source = new CollectionViewSource { IsSourceGrouped = true, Source = groups };
        _groupView = source;
        view.ItemsSource = source.View;
        if (selected.Length != 0) RestoreSelection(view, selected);
        if (offset > 0 && scroll is not null)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed && ReferenceEquals(view.ItemsSource, source.View))
                    scroll.ChangeView(null, Math.Min(offset, scroll.ScrollableHeight), null, true);
            });
        }
    }

    private static Section? SectionFor(Button button) =>
        button.DataContext as Section ?? (button.DataContext as ICollectionViewGroup)?.Group as Section;

    private void SectionHeader_ContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Button b && SectionFor(b) is { } section) b.Content = section.Caption;
    }

    private void SectionHeader_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button b && SectionFor(b) is { } section) b.Content = section.Caption;
    }

    private void SectionHeader_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button b && SectionFor(b) is { } section)
        {
            ViewModel.FoldSections(section.Key, !section.Folded);
        }
    }

    private void ExplorerSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!_isDisposed && args.NewSize.Width != _explorerWidth)
            UpdateExplorerHeader();
    }

    private void ExplorerTiles_Loaded(object sender, RoutedEventArgs e) =>
        SetTileMetrics((ItemsWrapGrid)sender);

    private void SetTileMetrics(ItemsWrapGrid grid)
    {
        if (_isDisposed || !_tilesPanel) return;
        double width = Math.Max(1, ActualWidth - Root.Padding.Left - Root.Padding.Right - 8);
        double minimum = Math.Max(190, ViewModel.ListIconSize + ViewModel.ListLabelFontSize * 11);
        grid.ItemWidth = Math.Max(1, Math.Floor(width / Math.Max(1, Math.Floor(width / minimum))));
        grid.ItemHeight = Math.Ceiling(Math.Max(ViewModel.ListIconSize, ViewModel.ListLabelFontSize * 3) +
            ViewModel.ListItemPadding.Top + ViewModel.ListItemPadding.Bottom +
            ViewModel.ListItemMargin.Top + ViewModel.ListItemMargin.Bottom + 6);
    }

    private void UpdateExplorerHeader()
    {
        if (_isDisposed) return;
        bool tiles = ViewModel.DisplayMode == ExplorerView.Tiles;
        if (_tilesPanel != tiles)
        {
            _tilesPanel = tiles;
            ItemsList.ItemsPanel = (ItemsPanelTemplate)Resources[tiles ? "ExplorerTilesPanel" : "ExplorerRowsPanel"];
        }
        if (tiles && ItemsList.ItemsPanelRoot is ItemsWrapGrid grid) SetTileMetrics(grid);
        _explorerWidth = ActualWidth;
        ViewModel.UpdateDetailViewport(Math.Max(0, ActualWidth - Root.Padding.Left - Root.Padding.Right));
        bool details = ViewModel.DisplayMode == ExplorerView.Details;
        ExplorerHeader.Children.Clear();
        ExplorerHeader.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        FileItemsViewport.Margin = new Thickness(0, details ? 32 : 0, 0, 0);
        if (!details) return;
        ExplorerHeader.ColumnSpacing = 0;
        ExplorerHeader.Margin = new Thickness(0, 0, ViewModel.ListItemPadding.Right + 3, 0);
        Add(0, "Widget.Sort.Name", WidgetSortMode.Name, double.NaN);
        Add(1, "Widget.Sort.DateModified", WidgetSortMode.DateModified, ViewModel.DateColumnWidth.Value);
        Add(2, "Widget.Sort.Type", WidgetSortMode.Type, ViewModel.TypeColumnWidth.Value);
        Add(3, "Widget.Sort.Size", WidgetSortMode.Size, ViewModel.SizeColumnWidth.Value);

        void Add(int column, string label, WidgetSortMode mode, double width)
        {
            if (width == 0) return;
            string arrow = ViewModel.EffectiveSortMode != mode ? "" :
                (ViewModel.EffectiveSortDescending ? "  ↓" : "  ↑");
            var button = new Button
            {
                Width = width, MinWidth = 0, Height = 32, Padding = new Thickness(3, 0, 3, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = new TextBlock { Text = T(label) + arrow, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            button.Click += (_, _) => ApplyExplorerSort(mode,
                ViewModel.EffectiveSortMode == mode && !ViewModel.EffectiveSortDescending);
            Grid.SetColumn(button, column);
            ExplorerHeader.Children.Add(button);
        }
    }

    private void ApplyExplorerSort(WidgetSortMode mode, bool descending)
    {
        if (mode == ViewModel.EffectiveSortMode && descending == ViewModel.EffectiveSortDescending &&
            (mode != WidgetSortMode.Manual || ViewModel.GroupBy == FileGrouping.None)) return;
        if (mode != WidgetSortMode.Manual) ViewModel.ClearStackDisplayOrderOverride();
        ViewModel.SetSortMode(mode, descending);
        UpdateExplorerHeader();
    }

    private void ChooseExplorerView(int index)
    {
        if (index is < 0 or > 7 || HasBlockingInlineEditorOpen() || HasActiveOutboundDrag) return;
        string[] selected = GetSelectedItems().Select(item => item.Path).ToArray();
        var mode = index < 4 ? ExplorerView.Icons : (ExplorerView)(index - 3);
        ViewModel.SetExplorerView(mode, index < 4 ? ExplorerGrouping.Presets[index] : null);
        UpdateExplorerHeader();
        SyncActiveItemsViewSource();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            RestoreSelection(GetMainItemsView(), selected);
            UpdateSelectionCommandBar();
        });
    }
}
