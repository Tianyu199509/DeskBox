using DeskBox.Controls;
using DeskBox.Models;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

internal static class WidgetForegroundMenuBuilder
{
    public static ComboBox Create(WidgetQuickSettings panel, WidgetConfig config,
        LocalizationService localization, Action<string?> applyMode, Action editColor)
    {
        string T(string key) => localization.T(key);
        return panel.AddChoice<string?>(T("QuickSettings.TextColor"),
        [
            (null, T("Widget.ChromeMode.System")),
            (WidgetForegroundSettings.ModeFollowTheme, T("Settings.WidgetForeground.FollowTheme")),
            (WidgetForegroundSettings.ModeLight, T("Settings.WidgetForeground.Light")),
            (WidgetForegroundSettings.ModeDark, T("Settings.WidgetForeground.Dark")),
            (WidgetForegroundSettings.ModeCustom, T("Settings.WidgetForeground.Custom"))
        ], () => WidgetForegroundSettings.GetModeOverride(config), value =>
        {
            // Choosing Custom starts an edit. Only Save is allowed to commit it.
            if (value == WidgetForegroundSettings.ModeCustom) editColor();
            else applyMode(value);
            return Task.CompletedTask;
        });
    }
}
