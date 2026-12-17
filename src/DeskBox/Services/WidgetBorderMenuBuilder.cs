using DeskBox.Controls;
using DeskBox.Models;

namespace DeskBox.Services;

internal static class WidgetBorderMenuBuilder
{
    public static void Create(WidgetQuickSettings panel, LocalizationService localization,
        WidgetConfig config, Action<string?> applyMode)
    {
        panel.AddChoice<string?>(localization.T("Widget.Border.Menu"),
        [
            (null, localization.T("Widget.ChromeMode.System")),
            (WidgetBorderCustomization.ModeAccent, localization.T("Widget.Border.Accent")),
            (WidgetBorderCustomization.ModeNeutral, localization.T("Widget.Border.Neutral")),
            (WidgetBorderCustomization.ModeNone, localization.T("Widget.Border.None"))
        ], () => WidgetBorderCustomization.GetModeOverride(config), value =>
        {
            applyMode(value);
            return Task.CompletedTask;
        });
    }
}
