using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private static readonly FileGrouping[] FilterModes =
        [FileGrouping.Type, FileGrouping.DateModified, FileGrouping.Size, FileGrouping.Name, FileGrouping.Tags];

    private static string ModeLabel(FileGrouping mode) => mode switch
    {
        FileGrouping.None => "ExplorerMenu.None",
        FileGrouping.Tags => "Tags.Title",
        _ => "Widget.Sort." + mode
    };

    private bool CanFilter => !_isDisposed && IsLoaded && !HasActiveOutboundDrag &&
        !_isImportBusy && !_isFolderNavigationOperationActive && !HasBlockingInlineEditorOpen();

    private bool FilterContextCurrent(string? path, FileGrouping mode) =>
        CanFilter && ViewModel.GroupBy == mode &&
        FolderNavigationPathPolicy.ArePathsEqual(path, ViewModel.CurrentFolderPath);

    private void ChangeFilterMode(FileGrouping mode, bool descending = false)
    {
        if (!CanFilter) return;
        ApplyStackProjectionChange(() =>
        {
            ViewModel.SetGrouping(mode, descending);
            if (ViewModel.IsFiltered) ViewModel.SelectFilter(null);
        });
        QueueFilterUpdate();
    }

    private void PickFilter(string? path, FileGrouping mode, string? key)
    {
        if (!FilterContextCurrent(path, mode) || key == ViewModel.ActiveFilter) return;
        ApplyStackProjectionChange(() => ViewModel.SelectFilter(key));
        GetRenderWindowScrollViewer(GetMainItemsView())?.ChangeView(null, 0, null, true);
        QueueFilterUpdate();
    }

    private void FileFilterBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width) QueueFilterUpdate();
    }

    private void FileFilterMore_Click(object sender, RoutedEventArgs e) => OpenFilterMenu(FileFilterMore);

    private string? _lastFilterLayout;
    private void UpdateFileFilterBar()
    {
        UpdateEmptyState();
        var mode = ViewModel.GroupBy;
        if (mode == FileGrouping.None)
        {
            FileFilterBar.Visibility = Visibility.Collapsed;
            FileFilterChoices.Children.Clear();
            _lastFilterLayout = null;
            return;
        }

        FileFilterBar.Visibility = Visibility.Visible;
        if (FileFilterBar.ActualWidth <= 0) return;
        var key = ViewModel.ActiveFilter;
        string? path = ViewModel.CurrentFolderPath;
        var options = ViewModel.Sections;
        var active = options.FirstOrDefault(s => s.Key == key);
        string all = T("FileFilter.All");
        double width = Math.Floor(FileFilterBar.ActualWidth);
        var layout = $"{path}|{mode}|{key}|{width}|{ViewModel.Items.Count}|{all}|" +
            string.Join("|", options.Select(x => $"{x.Key}/{x.Title}/{x.Members.Length}/{x.Color}/{x.Pinned}"));
        if (layout == _lastFilterLayout) return;
        _lastFilterLayout = layout;
        FileFilterChoices.Children.Clear();
        string more = T("ExplorerMenu.GroupBy");
        AutomationProperties.SetName(FileFilterMore, more);
        ToolTipService.SetToolTip(FileFilterMore, more);
        FileFilterMore.Visibility = Visibility.Visible;
        var first = FilterButton(all, ViewModel.Items.Count, key is null, null, () => PickFilter(path, mode, null));
        var chosen = active is null ? null : MakeButton(active);
        double reserved = 36 + MeasureWidth(first) + (chosen is null ? 0 : MeasureWidth(chosen));
        if (width < 258 || reserved > width)
        {
            var dropdown = FilterButton(active?.Title ?? all, active?.Members.Length ?? ViewModel.Items.Count,
                false, active?.Color, null);
            dropdown.MaxWidth = Math.Max(1, width - (active is null ? 2 : 40));
            dropdown.Click += (_, _) => OpenFilterMenu(dropdown);
            FileFilterChoices.Children.Add(dropdown);
            FileFilterMore.Visibility = Visibility.Collapsed;
            if (active is not null)
            {
                var clear = new Button
                {
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
                    Height = 30, MinWidth = 30, Padding = new Thickness(4)
                };
                AutomationProperties.SetName(clear, T("FileFilter.Clear"));
                ToolTipService.SetToolTip(clear, T("FileFilter.Clear"));
                clear.Click += (_, _) => PickFilter(path, mode, null);
                FileFilterChoices.Children.Add(clear);
            }
            return;
        }

        FileFilterChoices.Children.Add(first);
        foreach (var entry in options)
        {
            if (entry.Key == key)
            {
                if (chosen is not null) FileFilterChoices.Children.Add(chosen);
                continue;
            }
            if (reserved + 44 > width || !entry.Pinned) continue;
            var candidate = MakeButton(entry);
            double desired = MeasureWidth(candidate);
            if (reserved + desired > width) continue;
            FileFilterChoices.Children.Add(candidate);
            reserved += desired;
        }

        Button MakeButton(FileSectionData data)
        {
            string filter = data.Key;
            return FilterButton(data.Title, data.Members.Length, filter == key, data.Color,
                () => PickFilter(path, mode, filter));
        }

        static double MeasureWidth(Button b)
        {
            b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(b.DesiredSize.Width) + 2;
        }
    }

    private static readonly uint[] TagColors = [0xF2A549, 0x579FF1, 0x4ABC8B, 0xE37891, 0xAF91F2, 0x8E969F];

    private static SolidColorBrush TagBrush(int color)
    {
        uint rgb = TagColors[color];
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private Button FilterButton(string title, int count, bool active, int? color, Action? select)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Height = 30, MinWidth = 0, Padding = new Thickness(6, 0, 6, 0)
        };
        var row = new Grid { ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (color is { } c)
            row.Children.Add(new Border { Width = 7, Height = 7, Background = TagBrush(c), CornerRadius = new CornerRadius(4) });
        else if (select is null)
            row.Children.Add(new FontIcon { Glyph = "\uE71C", FontSize = 13 });
        var text = new TextBlock { Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var number = new TextBlock { Text = count.ToString(), Opacity = 0.76, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(number, 2);
        row.Children.Add(number);
        if (select is null)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var arrow = new FontIcon { Glyph = "\uE70D", FontSize = 10 };
            Grid.SetColumn(arrow, 3);
            row.Children.Add(arrow);
        }
        else button.Click += (_, _) => select();

        if (active)
        {
            text.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
            var line = new Border { Background = text.Foreground, Height = 2, Width = 16,
                VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1) };
            Grid.SetColumnSpan(line, 3);
            row.Children.Add(line);
        }
        row.Height = 26;
        button.Content = row;
        AutomationProperties.SetName(button, $"{title} ({count})");
        AutomationProperties.SetItemStatus(button, active ? T("FileFilter.Selected") : "");
        ToolTipService.SetToolTip(button, $"{title} ({count})");
        return button;
    }

    private void OpenFilterMenu(FrameworkElement anchor)
    {
        if (!CanFilter) return;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        var host = new WidgetHostContextMenuOpeningEventArgs(menu);
        HostContextMenuOpening?.Invoke(this, host);
        string? path = ViewModel.CurrentFolderPath;
        var mode = ViewModel.GroupBy;
        string group = Guid.NewGuid().ToString("N");
        void Add(string? key, string label, int count)
        {
            var option = new RadioMenuFlyoutItem
            {
                Text = $"{label} ({count})", GroupName = group, IsChecked = key == ViewModel.ActiveFilter
            };
            option.Click += (_, _) => PickFilter(path, mode, key);
            menu.Items.Add(option);
        }
        Add(null, T("FileFilter.All"), ViewModel.Items.Count);
        foreach (var entry in ViewModel.Sections) Add(entry.Key, entry.Title, entry.Members.Length);

        menu.Items.Add(new MenuFlyoutSeparator());
        var choose = new MenuFlyoutSubItem { Text = T("ExplorerMenu.GroupBy"), Icon = new FontIcon { Glyph = "\uE71C" } };
        foreach (var by in FilterModes)
        {
            var item = new RadioMenuFlyoutItem { Text = T(ModeLabel(by)), GroupName = group + "mode", IsChecked = by == mode };
            item.Click += (_, _) => { if (FilterContextCurrent(path, mode)) ChangeFilterMode(by); };
            choose.Items.Add(item);
        }
        menu.Items.Add(choose);
        var selection = GetSelectedItems().ToArray();
        if (host.OpenStackOptions is not null && selection.Length > 0)
            menu.Items.Add(WidgetMenuPanels.Link(T("Tags.Title"), "\uE8EC", () =>
            {
                if (FilterContextCurrent(path, mode) && !TryBlockTransferMutation(selection))
                    host.OpenStackOptions(CreateTagPanel(selection));
            }));
        if (host.OpenStackOptions is not null)
            menu.Items.Add(WidgetMenuPanels.Link(T("FileFilter.Manage"), "\uE8EC", () =>
            {
                if (FilterContextCurrent(path, mode)) host.OpenStackOptions(CreateTagPanel([]));
            }));
        var hide = CreateMenuItem("FileFilter.Hide", "\uE711");
        hide.Click += (_, _) => { if (FilterContextCurrent(path, mode)) ChangeFilterMode(FileGrouping.None); };
        menu.Items.Add(hide);
        menu.ShowAt(anchor);
    }
}
