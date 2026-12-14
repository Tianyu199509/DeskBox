namespace DeskBox.Services;

// An explicit list keeps essentials, warnings, recovery, and support visible
// even when new settings are added to the same section.
internal static class SettingsDetailPolicy
{
    public static bool IsAdvanced(string headerKey) => headerKey is
        "Settings.Performance.Title" or "Settings.Nav.AiSettings" or
        "Settings.AutoStart.Mode.Title" or "Settings.AutoStart.Health" or
        "Settings.TrayIcon.Title" or "Settings.WidgetTitleIcon.Title" or
        "Settings.MaterialIntensity.Title" or "Settings.Density.Scale.Title" or
        "Settings.Animation.Direction.Title" or "Settings.Animation.Easing.Title" or
        "Settings.Animation.Stagger.Title" or
        "Settings.ClickRaiseScope.Title" or "Settings.ShowDesktopBehavior.Title" or
        "Settings.ShellContextMenu.Title" or "Settings.Section.WidgetGroups" or
        "Settings.Displays.Title" or "Settings.Interaction.Hover.Title" or
        "Settings.ManagedPath.QuickAccess.Title" or "Settings.ManagedPath.SyncMappedShortcuts.Title" or
        "DesktopOrganization.ShortcutAutoUpdate.Title" or
        "Settings.FileWidget.OpenAndMenu.Title" or "Settings.FileDisplay.Group.Details" or
        "Settings.HorizontalSpacing.Title" or "Settings.VerticalSpacing.Title" or
        "Settings.FileNameWidth.Title" or "Settings.HideShortcutArrow.Title" or
        "Settings.Search.Everything.AdvancedSyntax.Title" or "Settings.Search.IconAnimation.Title" or
        "Settings.Search.ResultsView.Title" or "Settings.Search.QuickCreate.Title" or
        "Settings.Search.Recommendations.Title" or "Settings.StorageOverview.GroupHeader" or
        "Settings.Todo.TabStyle.Title" or "Settings.QuickCapture.TabStyle.Title" or
        "Settings.QuickCapture.WideLayout.Title" or "Settings.Feature.TextSize.GroupTitle" or
        "Settings.Music.CoverHoverMotion.Title" or "Settings.Weather.DataSource.Title" or
        "Settings.Glance.Group.Advanced";
}
