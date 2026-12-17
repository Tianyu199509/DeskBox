using DeskBox.Models;

namespace DeskBox.Services;

internal static class FileIconProfileMigration
{
    internal static bool Normalize(AppSettings settings)
    {
        // Builds predating the split stored Desktop* in the global label.
        // Preserve the actual values, including any edits made before upgrading.
        var fileProfile = settings.FileWidget.FileIconProfile;
        if (fileProfile is null && Contracts.LayoutDensityKinds.IsDesktop(settings.WidgetShell.LayoutDensity))
            fileProfile = new Contracts.FileIconProfile(settings.WidgetShell.IconSize, settings.WidgetShell.TextSize,
                settings.WidgetShell.LayoutDensityScale, settings.WidgetShell.HorizontalSpacingScale, settings.WidgetShell.VerticalSpacingScale,
                settings.FileWidget.FileNameWidthScale, settings.FileWidget.FileNameLineCount);
        if (fileProfile?.Normalized() is { } profile && profile != settings.FileWidget.FileIconProfile)
        {
            settings.FileWidget.FileIconProfile = profile;
            return true;
        }
        return false;
    }
}
