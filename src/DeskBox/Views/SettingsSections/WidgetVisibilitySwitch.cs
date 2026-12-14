using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views.SettingsSections;

internal static class WidgetVisibilitySwitch
{
    internal static ToggleSwitch Create(bool isOn)
    {
        var toggle = new ToggleSwitch
        {
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            OnContent = string.Empty,
            OffContent = string.Empty,
            IsOn = isOn
        };

        // WinUI top-aligns the track grid. Give its 20-DIP track symmetric in-template
        // padding for a 32-DIP hit target. A MinHeight on the outer control leaves all
        // the extra space below the track when the app's default margins are zero.
        toggle.Resources["ToggleSwitchPreContentMargin"] = 6d;
        toggle.Resources["ToggleSwitchPostContentMargin"] = 6d;
        return toggle;
    }

    internal static void SetLabel(ToggleSwitch toggle, string widgetName, string action)
    {
        ToolTipService.SetToolTip(toggle, action);
        AutomationProperties.SetName(toggle, $"{widgetName} - {action}");
    }
}
