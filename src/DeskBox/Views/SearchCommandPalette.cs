using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views;

internal sealed record CommandPaletteActionEntry(
    string Id,
    string Title,
    string Glyph,
    string? ShortcutDisplay,
    string Keywords,
    Func<Task> ExecuteAsync,
    ImageSource? CustomIcon = null);

internal sealed class SearchCommandPalette
{
    private int _generation;
    internal bool IsOpen { get; private set; }
    internal List<CommandPaletteActionEntry> Actions { get; } = [];
    internal List<CommandPaletteActionEntry> Filtered { get; } = [];

    internal int Open()
    {
        IsOpen = true;
        return ++_generation;
    }

    internal bool IsCurrent(int generation) => IsOpen && generation == _generation;

    internal void Close()
    {
        IsOpen = false;
        Actions.Clear();
        Filtered.Clear();
    }

    internal CommandPaletteActionEntry? EntryAt(int index) =>
        IsOpen && (uint)index < (uint)Filtered.Count ? Filtered[index] : null;

    internal void MoveSelection(ListView list, int direction)
    {
        if (Filtered.Count == 0) return;
        int current = list.SelectedIndex;
        int next = current < 0 ? (direction > 0 ? 0 : Filtered.Count - 1)
            : (current + direction + Filtered.Count) % Filtered.Count;
        list.SelectedIndex = next;
        list.ScrollIntoView(list.SelectedItem);
    }

    internal void Present(ListView list, FrameworkElement empty, DependencyObject scope, string? rawFilter,
        bool preserveSelection = false)
    {
        string? selectedId = preserveSelection && list.SelectedItem is FrameworkElement { Tag: CommandPaletteActionEntry entryTag }
            ? entryTag.Id : null;
        string filter = (rawFilter ?? string.Empty).Trim();
        Filtered.Clear();

        if (string.IsNullOrEmpty(filter))
        {
            Filtered.AddRange(Actions);
        }
        else
        {
            foreach (var entry in Actions)
            {
                if (entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    entry.Keywords.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    SettingsSearchMatcher.GetScore(filter, entry.Title, entry.Keywords, entry.Id) != SettingsSearchMatcher.NoMatch)
                {
                    Filtered.Add(entry);
                }
            }
        }

        list.Items.Clear();
        foreach (CommandPaletteActionEntry entry in Filtered)
        {
            list.Items.Add(CreateRow(entry, scope));
        }

        bool hasAny = Filtered.Count > 0;
        list.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        if (hasAny)
        {
            int index = selectedId is null ? -1 : Filtered.FindIndex(row => row.Id == selectedId);
            list.SelectedIndex = Math.Max(index, 0);
        }
    }

    private static ListViewItem CreateRow(CommandPaletteActionEntry entry, DependencyObject scope)
    {
        var rowGrid = new Grid
        {
            Tag = entry,
            MinHeight = 32,
            ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (entry.CustomIcon is not null)
        {
            var customImg = new Image
            {
                Source = entry.CustomIcon,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(customImg, 0);
            rowGrid.Children.Add(customImg);
        }
        else
        {
            var icon = new FontIcon
            {
                Glyph = entry.Glyph,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = NeutralInteractionBrush.ResolveThemedResource("TextFillColorSecondaryBrush", scope)
            };
            Grid.SetColumn(icon, 0);
            rowGrid.Children.Add(icon);
        }

        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        Grid.SetColumn(title, 1);
        rowGrid.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(entry.ShortcutDisplay))
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = NeutralInteractionBrush.ResolveThemedResource("ControlFillColorSecondaryBrush", scope),
                BorderBrush = NeutralInteractionBrush.ResolveThemedResource("DividerStrokeColorDefaultBrush", scope),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = entry.ShortcutDisplay,
                    FontSize = 10.5,
                    Foreground = NeutralInteractionBrush.ResolveThemedResource("TextFillColorSecondaryBrush", scope)
                }
            };
            Grid.SetColumn(badge, 2);
            rowGrid.Children.Add(badge);
        }

        return new ListViewItem
        {
            Tag = entry,
            Content = rowGrid,
            MinHeight = 34,
            Padding = new Thickness(10, 2, 10, 2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            AllowFocusOnInteraction = false,
            IsTabStop = false
        };
    }
}
