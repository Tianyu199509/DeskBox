using DeskBox.Controls;
using DeskBox.Models;

namespace DeskBox.Services;

internal static class WidgetChromeMenuBuilder
{
    public static void Create(WidgetQuickSettings panel, WidgetConfig config,
        WidgetContentDescriptor descriptor, LocalizationService localization,
        WidgetManager? manager, Action<WidgetChromeMode> applyMode)
    {
        bool grouped = manager?.IsWidgetGrouped(config.Id) == true;
        if (grouped && manager!.GetWidgetGroupChromeMode(config.Id) == WidgetChromeMode.Hidden)
        {
            return;
        }

        var options = SupportedModes(grouped, descriptor.CanHideChrome, descriptor.CanUseOverlayChrome)
            .Select(mode => (mode, localization.T(GetTextKey(mode)))).ToArray();
        panel.AddChoice(localization.T(grouped ? "Settings.WidgetGroups.GroupChrome.Title" : "QuickSettings.Chrome"),
            options,
            () => grouped ? manager!.GetWidgetGroupChromeMode(config.Id) ?? WidgetChromeMode.Standard :
                WidgetChromeModeNames.GetOverrideMode(config),
            mode =>
            {
                applyMode(mode);
                return Task.CompletedTask;
            });
    }

    internal static IEnumerable<WidgetChromeMode> SupportedModes(bool grouped, bool canHide, bool canOverlay)
    {
        foreach (var mode in new[] { WidgetChromeMode.System, WidgetChromeMode.Standard,
                     WidgetChromeMode.Compact, WidgetChromeMode.Overlay, WidgetChromeMode.Hidden })
        {
            if (grouped ? WidgetGroupChromePolicy.IsSupportedGroupMode(mode) :
                (canHide || mode != WidgetChromeMode.Hidden) && (canOverlay || mode != WidgetChromeMode.Overlay))
                yield return mode;
        }
    }

    private static string GetTextKey(WidgetChromeMode mode)
    {
        return mode switch
        {
            WidgetChromeMode.System => "Widget.ChromeMode.System",
            WidgetChromeMode.Compact => "Widget.ChromeMode.Compact",
            WidgetChromeMode.Overlay => "Widget.ChromeMode.Overlay",
            WidgetChromeMode.Hidden => "Widget.ChromeMode.Hidden",
            _ => "Widget.ChromeMode.Standard"
        };
    }
}
