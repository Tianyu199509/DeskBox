using DeskBox.Contracts;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Features.Weather;

internal static class WeatherWidgetContextMenuBuilder
{
    private static readonly (string Value, string Label)[] Layouts =
    [
        (WeatherOptionKinds.LayoutAutomatic, "Weather.Layout.Auto"),
        ("Mini", "Weather.Layout.Mini"),
        ("Compact", "Weather.Layout.Compact"),
        ("Wide", "Weather.Layout.Wide"),
        ("Expanded", "Weather.Layout.Expanded")
    ];

    internal static void Append(
        MenuFlyout menu,
        string preferredLayout,
        Action<string> selectLayout,
        bool autoLocation,
        bool allowIpLocation,
        Action relocate,
        Action<bool> setIpConsent,
        IFeatureWidgetsSettings preferences,
        Func<string, string> localize,
        IEnumerable<(string Id, string Name, bool Selected)>? places = null,
        Action<string>? selectPlace = null)
    {
        if (places is not null && selectPlace is not null)
        {
            var locations = new MenuFlyoutSubItem
            {
                Text = localize("Weather.Places.Switch"), Icon = new FontIcon { Glyph = "\uE707" }
            };
            foreach (var (id, label, selected) in places)
            {
                var choice = new RadioMenuFlyoutItem
                {
                    Text = label, GroupName = "WeatherPlace", IsChecked = selected
                };
                choice.Click += (_, _) => selectPlace(id);
                locations.Items.Add(choice);
            }
            menu.Items.Add(locations);
        }
        var layout = new MenuFlyoutSubItem
        {
            Text = localize("Weather.Layout.Title"),
            Icon = new FontIcon { Glyph = "\uE8A1" }
        };
        foreach (var (value, label) in Layouts)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = localize(label),
                GroupName = "WeatherLayout",
                IsChecked = preferredLayout == value
            };
            item.Click += (_, _) => selectLayout(value);
            layout.Items.Add(item);
        }
        menu.Items.Add(layout);

        var style = new MenuFlyoutSubItem
        {
            Text = localize("Settings.Weather.Skin.Title"),
            Icon = new FontIcon { Glyph = "\uE790" }
        };
        foreach (var (label, isChecked, select) in GetSkinOptions(preferences))
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = localize(label),
                GroupName = "WeatherSkin",
                IsChecked = isChecked
            };
            item.Click += (_, _) => select();
            style.Items.Add(item);
        }
        menu.Items.Add(style);
        if (autoLocation)
        {
            var locate = new MenuFlyoutItem
            {
                Text = localize("Weather.Location.Relocate"),
                Icon = new FontIcon { Glyph = "\uE81D" }
            };
            locate.Click += (_, _) => relocate();
            menu.Items.Add(locate);
            var consent = new ToggleMenuFlyoutItem
            {
                Text = localize("Weather.Location.Consent"),
                IsChecked = allowIpLocation
            };
            ToolTipService.SetToolTip(consent, localize("Weather.Location.Disclosure"));
            consent.Click += (_, _) => setIpConsent(consent.IsChecked);
            menu.Items.Add(consent);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
    }

    // Skin is shared across widgets. Read a fresh snapshot each time the menu opens.
    internal static (string Label, bool IsChecked, Action Select)[] GetSkinOptions(IFeatureWidgetsSettings preferences)
    {
        string current = preferences.ReadWeatherPresentation().Skin;
        return
        [
            ("Weather.Skin.Standard", current == WeatherOptionKinds.SkinStandard,
                () => preferences.SetWeatherSkin(WeatherOptionKinds.SkinStandard)),
            ("Weather.Skin.Rich", current == WeatherOptionKinds.SkinRich,
                () => preferences.SetWeatherSkin(WeatherOptionKinds.SkinRich))
        ];
    }
}
