using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Batch 51 schema-equivalent narrowing contract for the AppSettings facade.
/// The public passthroughs and the legacy personal desktop switch form the settings.json contract:
/// every passthrough is an on-disk schema member, so the facade may neither
/// grow (new schema field without a versioned migration) nor shrink (dropping
/// a serialized field from every saved file) as part of ordinary refactoring.
/// Serializing slice members directly was evaluated and rejected: the flat
/// member order interleaves all 13 slices and the legacy
/// <c>widgetCapsuleModeEnabled</c> wire attributes live on the facade, so no
/// byte-equivalent slice-serialization path exists (the disk schema is
/// frozen; <see cref="SettingsSliceContractBaselineTests"/> pins the exact
/// member order and pre-slice defaults).
/// </summary>
public sealed class AppSettingsFacadeNarrowingContractTests
{
    private static readonly PropertyInfo[] Passthroughs = typeof(AppSettings)
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(p => p is { CanRead: true, CanWrite: true }
                    && p.Name != nameof(AppSettings.SchemaVersion)
                    && !p.PropertyType.Name.EndsWith("SettingsSlice", StringComparison.Ordinal))
        .ToArray();

    private static readonly PropertyInfo[] SliceAccessors = typeof(AppSettings)
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(p => p.PropertyType.Name.EndsWith("SettingsSlice", StringComparison.Ordinal))
        .ToArray();

    private static readonly HashSet<string> SerializedMemberNames = SerializeMemberNames();

    [Fact]
    public void EveryPassthrough_IsAFrozenSchemaMember_AndViceVersa()
    {
        var expected = Passthroughs
            .Select(WireName)
            .ToHashSet(StringComparer.Ordinal);
        expected.Add("schemaVersion");
        // Schema 23 keeps the v22 personal switch separate from the global switch.
        Assert.True(expected.Add("desktopAutoOrganizationEnabled"));
        Assert.True(
            SerializedMemberNames.SetEquals(expected),
            "Serialized names must match the version, public settings and legacy personal switch.");
        Assert.Equal(expected.Count, SerializedMemberNames.Count);
        Assert.All(SerializedMemberNames, name =>
            Assert.DoesNotContain(name, SliceAccessors.Select(p => WireName(p))));
    }

    [Fact]
    public void WireLevelAttributes_AreFrozenOnTheFacade()
    {
        // The single legacy wire-attribute pair (rename + null omission for
        // the migration-era widgetCapsuleModeEnabled key) is a root cause of
        // why slice-direct serialization cannot be byte-equivalent. It must
        // stay exactly here, exactly this shape, exactly this count. The
        // schema-v10 background fields share the WhenWritingNull omission so
        // untouched profiles stay byte-stable, but carry no rename.
        PropertyInfo[] renamed = Passthroughs
            .Where(p => p.GetCustomAttribute<JsonPropertyNameAttribute>() is not null)
            .ToArray();
        PropertyInfo[] conditionallyIgnored = Passthroughs
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition
                            == JsonIgnoreCondition.WhenWritingNull)
            .ToArray();

        var legacy = Assert.Single(typeof(AppSettings)
            .GetProperties(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(p => p.GetCustomAttribute<JsonIncludeAttribute>() is not null));
        Assert.Equal(nameof(AppSettings.LegacyPersonalDesktopEnabled), legacy.Name);
        Assert.Equal("desktopAutoOrganizationEnabled", WireName(legacy));
        var master = Assert.Single(renamed.Where(p => p.Name == nameof(AppSettings.DesktopAutoOrganizationEnabled)));
        Assert.Equal("desktopAutoOrganizationMasterEnabled", WireName(master));
        renamed = renamed.Except([master]).ToArray();

        if (AppDistributionService.Current.IsMicrosoftStore)
        {
            var shell = Assert.Single(renamed.Where(p => p.Name == nameof(AppSettings.EnableShellContextMenu)));
            Assert.Equal("storeShellContextMenuEnabled", WireName(shell));
            renamed = renamed.Except([shell]).ToArray();
        }

        Assert.Single(renamed);
        Assert.Equal(8, conditionallyIgnored.Length);
        Assert.Same(renamed[0], conditionallyIgnored.Single(p => p.Name == nameof(AppSettings.LegacyWidgetCapsuleModeEnabled)));
        Assert.Equal(nameof(AppSettings.LegacyWidgetCapsuleModeEnabled), renamed[0].Name);
        Assert.Equal(
            "widgetCapsuleModeEnabled",
            renamed[0].GetCustomAttribute<JsonPropertyNameAttribute>()!.Name);
        Assert.Equal(
            new[]
            {
                nameof(AppSettings.LegacyWidgetCapsuleModeEnabled),
                nameof(AppSettings.FileIconProfile),
                nameof(AppSettings.WidgetBackgroundMode),
                nameof(AppSettings.WidgetMicaSource),
                nameof(AppSettings.WidgetBackgroundUnifiedImage),
                nameof(AppSettings.WidgetBackgroundPanoramaImage),
                nameof(AppSettings.WidgetBackgroundDim),
                nameof(AppSettings.WidgetBackgroundUnifiedFit)
            }.Order(),
            conditionallyIgnored.Select(p => p.Name).Order());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Schema23_PublicDesktopCannotGrantOlderVersionsPersonalConsent(
        bool enabled, bool personal, bool expectedLegacy)
    {
        var settings = new AppSettings
        {
            DesktopAutoOrganizationEnabled = enabled,
            DesktopAutoOrganizePersonal = personal,
            DesktopAutoOrganizePublicShortcuts = true
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
        Assert.Equal(expectedLegacy, doc.RootElement.GetProperty("desktopAutoOrganizationEnabled").GetBoolean());
        Assert.Equal(enabled, doc.RootElement.GetProperty("desktopAutoOrganizationMasterEnabled").GetBoolean());
        Assert.Equal(personal, doc.RootElement.GetProperty("desktopAutoOrganizePersonal").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("desktopAutoOrganizePublicShortcuts").GetBoolean());
    }

    private static HashSet<string> SerializeMemberNames()
    {
        // Exercise both WhenWritingDefault and WhenWritingNull fields in the complete wire contract.
        var settings = new AppSettings
        {
            AutoStartPreference = StartupPreference.Fast,
            ClipboardStandaloneRecordingAllowed = true,
            ClipboardIncludeInAutomaticBackup = true,
            LegacyWidgetCapsuleModeEnabled = true,
            FileIconProfile = DeskBox.Contracts.FileIconProfile.FromPreset(DeskBox.Contracts.LayoutDensityKinds.DesktopLarge),
            WidgetBackgroundMode = "Panorama",
            WidgetMicaSource = "BuiltIn",
            WidgetBackgroundUnifiedImage = "background.png",
            WidgetBackgroundPanoramaImage = "panorama.png",
            WidgetBackgroundDim = 42,
            WidgetBackgroundUnifiedFit = "Contain"
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(
            settings, SettingsJsonContext.Default.AppSettings));
        return doc.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string WireName(PropertyInfo property) =>
        property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
            ?? char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
}
