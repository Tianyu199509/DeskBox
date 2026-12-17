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
}
