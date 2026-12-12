using DeskBox.Contracts;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Features.Weather;

internal static class WeatherWidgetContextMenuBuilder
{
    private static readonly (string Value, string Label)[] Layouts =
    [
        (WeatherWidgetViewModeSettings.Automatic, "Weather.Layout.Auto"),
        ("Mini", "Weather.Layout.Mini"),
        ("Compact", "Weather.Layout.Compact"),
        ("Wide", "Weather.Layout.Wide"),
        ("Expanded", "Weather.Layout.Expanded")
    ];

    internal static void Append(MenuFlyout menu, WeatherWidgetViewModel model,
        SettingsService settings, LocalizationService strings)
    {
        var layout = new MenuFlyoutSubItem
        {
            Text = strings.T("Weather.Layout.Title"),
            Icon = new FontIcon { Glyph = "\uE8A1" }
        };
        foreach (var (value, label) in Layouts)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = strings.T(label),
                GroupName = "WeatherLayout",
                IsChecked = model.PreferredLayout == value
            };
            item.Click += (_, _) => model.SetPreferredLayout(value);
            layout.Items.Add(item);
        }
        menu.Items.Add(layout);

        var style = new MenuFlyoutSubItem
        {
            Text = strings.T("Settings.Weather.Skin.Title"),
            Icon = new FontIcon { Glyph = "\uE790" }
        };
        foreach (string skin in new[] { WeatherOptionKinds.SkinStandard, WeatherOptionKinds.SkinRich })
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = strings.T(skin == WeatherOptionKinds.SkinRich ? "Weather.Skin.Rich" : "Weather.Skin.Standard"),
                GroupName = "WeatherSkin",
                IsChecked = settings.Settings.WeatherSkin == skin
            };
            item.Click += (_, _) => ApplySkin(settings, skin);
            style.Items.Add(item);
        }
        menu.Items.Add(style);
        menu.Items.Add(new MenuFlyoutSeparator());
    }

    internal static void ApplySkin(SettingsService settings, string value)
    {
        if (settings.Settings.WeatherSkin != value)
        {
            WeatherSettingsPolicy.SetSkin(settings.Settings, value);
            settings.SaveDebounced();
        }
    }
}
