using System.Reflection;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Tests;

/// <summary>
/// The external folder-sync partial used to read the widget list and the default
/// widget size through the AppSettings facade passthroughs (a red
/// SettingsSliceOwnershipContractTests baseline). It now reads the owning slices
/// directly; this pins the zero-facade state and the fact that the slices back the
/// very state the facade members delegate to, so the rewrite is behavior-neutral.
/// </summary>
public sealed class ExternalFolderSyncSliceAccessTests
{
    // Declared before the regex that consumes it: static field initializers run
    // in textual order.
    private static readonly PropertyInfo[] FacadeProperties =
        typeof(AppSettings).GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p is { CanRead: true, CanWrite: true }
                        && p.Name != nameof(AppSettings.SchemaVersion)
                        && !p.PropertyType.Name.EndsWith("SettingsSlice", StringComparison.Ordinal))
            .ToArray();

    private static readonly Regex FacadePassthroughAccess = new(
        @"(?<![A-Za-z])settings\.(?:" +
        string.Join('|', FacadeProperties.Select(p => p.Name).OrderByDescending(n => n.Length)) +
        @")\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [Fact]
    public void ExternalFolderSync_ReadsWidgetSettingsThroughSlices_NotFacadePassthroughs()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/Storage/WidgetManager.ExternalFolderSync.cs"));

        Assert.Empty(FacadePassthroughAccess.Matches(source));
        Assert.Contains("Settings.WidgetLayout.Widgets", source, StringComparison.Ordinal);
        Assert.Contains("Settings.WidgetShell.DefaultWidgetWidth", source, StringComparison.Ordinal);
        Assert.Contains("Settings.WidgetShell.DefaultWidgetHeight", source, StringComparison.Ordinal);
    }

    [Fact]
    public void FacadeMembers_RouteToTheSliceStateTheRewriteUses()
    {
        var settings = new AppSettings();

        // The facade list IS the WidgetLayout slice list (same instance), so
        // adding or enumerating through either view is one and the same.
        Assert.Same(settings.WidgetLayout.Widgets, settings.Widgets);

        settings.DefaultWidgetWidth = 321;
        settings.DefaultWidgetHeight = 123;
        Assert.Equal(321, settings.WidgetShell.DefaultWidgetWidth);
        Assert.Equal(123, settings.WidgetShell.DefaultWidgetHeight);
    }
}
