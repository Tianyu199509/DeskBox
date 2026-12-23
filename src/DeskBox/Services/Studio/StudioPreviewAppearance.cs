using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.Services.Studio;

/// <summary>Resolve the same title bar and outline in Settings and in the Workshop.</summary>
internal static class StudioPreviewAppearance
{
    internal static WidgetChromeMode ResolveChrome(
        SettingsService settingsService,
        CustomWidgetManifest? manifest,
        string? existingWidgetId,
        LocalizationService localization)
    {
        WidgetContentDescriptor descriptor = new WidgetContentFactory(localization).GetDescriptor(WidgetKind.Custom);
        WidgetChromeCategory category = CustomWidgetChromeCategoryClassifier.Classify(manifest);

        if (!string.IsNullOrWhiteSpace(existingWidgetId))
        {
            WidgetGroupConfig? group = WidgetGroupSettings.FindByMember(
                settingsService.Settings,
                existingWidgetId);
            if (group is not null)
            {
                return WidgetGroupChromePolicy.ResolvePresentationMode(group,
                    settingsService.Settings.WidgetLayout.WidgetGroupDefaultNavigationStyle);
            }

            WidgetConfig? existingConfig = settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(
                w => string.Equals(w.Id, existingWidgetId, StringComparison.Ordinal));
            if (existingConfig is not null)
            {
                return new WidgetChromeModeResolver(settingsService).Resolve(
                    existingConfig,
                    descriptor,
                    category);
            }
        }

        return new WidgetChromeModeResolver(settingsService).Resolve(
            new WidgetConfig { WidgetKind = WidgetKind.Custom },
            descriptor,
            category);
    }

    internal static WidgetBorderVisuals ResolveBorder(
        SettingsService settingsService,
        bool isDark,
        Windows.UI.Color accentColor,
        string? existingWidgetId)
    {
        AppSettings settings = settingsService.Settings;
        WidgetConfig? existingConfig = !string.IsNullOrWhiteSpace(existingWidgetId)
            ? settings.WidgetLayout.Widgets.FirstOrDefault(
                w => string.Equals(w.Id, existingWidgetId, StringComparison.Ordinal))
            : null;
        (string style, string colorMode) = existingConfig is not null
            ? WidgetBorderCustomization.ApplyOverride(
                WidgetBorderCustomization.GetModeOverride(existingConfig),
                settings.WidgetShell.WidgetBorderStyle,
                settings.WidgetShell.WidgetBorderColorMode,
                WidgetBackgroundCustomization.HasCustomBackground(existingConfig) ||
                WidgetBackgroundCustomization.IsGlobalImageBackgroundActive(settings))
            : (settings.WidgetShell.WidgetBorderStyle, settings.WidgetShell.WidgetBorderColorMode);
        return WidgetBorderVisualCalculator.Resolve(style, colorMode, isDark, accentColor);
    }
}
