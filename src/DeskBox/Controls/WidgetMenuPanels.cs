using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

internal static class WidgetMenuPanels
{
    internal static void ApplyTouchTargets(IEnumerable<MenuFlyoutItemBase> items)
    {
        foreach (var item in items)
        {
            if (item is MenuFlyoutSeparator) continue;
            item.MinHeight = 40;
            if (item is MenuFlyoutSubItem sub) ApplyTouchTargets(sub.Items);
        }
    }

    internal static MenuFlyoutItem Link(string text, string glyph, Action invoke)
    {
        var row = new MenuFlyoutItem
        {
            Text = text.TrimEnd('…', '.', ' ') + "…",
            Icon = new FontIcon { Glyph = glyph }
        };
        row.Click += (_, _) => invoke();
        return row;
    }

    internal static MenuFlyout Detach(MenuFlyoutSubItem source)
    {
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        var items = source.Items.ToArray();
        source.Items.Clear();
        foreach (var row in items) menu.Items.Add(row);
        return menu;
    }

    internal static Flyout Choices(IEnumerable<MenuFlyoutSubItem> groups)
    {
        var panel = new StackPanel { Spacing = 6, MinWidth = 216, MaxWidth = 320 };
        foreach (var group in groups) AddChoice(panel, group);
        return Host(panel);
    }

    internal static Flyout Host(StackPanel panel) => new()
    {
        ShouldConstrainToRootBounds = false,
        Content = new ScrollViewer
        {
            Content = panel, MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        }
    };

    internal static Button AddButton(StackPanel panel, string label)
    {
        var button = new Button
        {
            Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 36
        };
        AutomationProperties.SetName(button, label);
        panel.Children.Add(button);
        return button;
    }

    internal static void AddChoice(StackPanel panel, MenuFlyoutSubItem group)
    {
        var menu = Detach(group);
        var button = AddButton(panel, group.Text);
        button.Flyout = menu;
        button.IsEnabled = group.IsEnabled && menu.Items.Count > 0;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var caption = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var chevron = new FontIcon { Glyph = "\uE70D", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        row.Children.Add(caption);
        row.Children.Add(chevron);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Content = row;
        void Update()
        {
            string? value = menu.Items.OfType<ToggleMenuFlyoutItem>().FirstOrDefault(x => x.IsChecked)?.Text;
            caption.Text = group.Text + (value is null ? "" : "    " + value);
            AutomationProperties.SetName(button, caption.Text);
        }
        Update();
        menu.Closed += (_, _) => Update();
    }
}
