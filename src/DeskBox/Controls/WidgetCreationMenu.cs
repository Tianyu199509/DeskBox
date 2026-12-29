using DeskBox.Services;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

internal enum WidgetCreationChoice { File, MappedFolder, Feature }

/// <summary>Shared by the widget header and the standalone settings host.</summary>
internal static class WidgetCreationMenu
{
    internal static MenuFlyout Create(LocalizationService localization, Action<WidgetCreationChoice> invoke)
    {
        var menu = new MenuFlyout();
        WidgetCreationChoice? selected = null;
        Add(WidgetCreationChoice.File, "Common.NewWidget", new SymbolIcon(Symbol.Add));
        Add(WidgetCreationChoice.MappedFolder, "Common.NewFolderMapping", new SymbolIcon(Symbol.OpenFile));
        Add(WidgetCreationChoice.Feature, "Common.AddFeatureWidget", new FontIcon { Glyph = "\uE710" });

        // Wait for the menu's focus handoff before showing a dialog or granting
        // the main process foreground permission. Dismissing it does nothing.
        menu.Closed += (_, _) =>
        {
            if (selected is not { } choice) return;
            selected = null;
            menu.DispatcherQueue.TryEnqueue(() => invoke(choice));
        };
        return menu;

        void Add(WidgetCreationChoice choice, string key, IconElement icon)
        {
            var item = new MenuFlyoutItem { Text = localization.T(key), Icon = icon };
            item.Click += (_, _) => selected = choice;
            menu.Items.Add(item);
        }
    }
}
