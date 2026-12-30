using System.Text.Json;
using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SettingsCompatibilityFieldsTests
{
    private static readonly DateTimeOffset Before = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Resumed = Before.AddDays(7);

    private static readonly string[] NewKeys =
    [
        "searchPopupAutoHide",
        "searchOpenOnSingleClick",
        "searchPopupFollowPointer",
        "searchResultDensity",
        "searchSolidFollowOpacity",
        "widgetBackgroundImageTransparency",
        "desktopAutoOrganizationMasterEnabled", "desktopAutoOrganizePersonal",
        "desktopAutoOrganizePublicShortcuts", "desktopPublicShortcutsBaselineUtc",
        "musicSpectrumIntensity", "musicSourceMode", "musicPinnedSourceAppId",
        "musicAutoLyricsFolders", "musicIgnoredLyricsFolders"
    ];

    // Reproduce the 1.6.5 projection, including the effective personal switch
    // emitted by AppSettings. The live reader normally sees only this result.
    private static AppSettings LegacyRewrite(AppSettings source)
    {
        var type = SettingsJsonContext.Default.AppSettings;
        var json = JsonSerializer.SerializeToNode(source, type)!.AsObject();
        foreach (var key in NewKeys)
            Assert.True(json.Remove(key), key);
        json["schemaVersion"] = 22;
        if (SettingsCompatibilityFields.LegacyBaseline(source) is { } baseline)
            json["desktopAutoOrganizationBaselineUtc"] = baseline;
        return JsonSerializer.Deserialize(json.ToJsonString(), type)!;
    }

    [Theory]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    public void MigratedSettings_RoundTripNewFieldsAndKeepOldWriterEdits(int version)
    {
        var source = new AppSettings
        {
            SchemaVersion = version,
            SearchPopupAutoHide = false,
            SearchOpenOnSingleClick = true,
            SearchPopupFollowPointer = true,
            SearchResultDensity = "large",
            SearchSolidFollowOpacity = true,
            WidgetBackgroundImageTransparency = 65,
            DesktopAutoOrganizationEnabled = true,
            DesktopAutoOrganizePersonal = false,
            DesktopAutoOrganizePublicShortcuts = true,
            DesktopPublicShortcutsBaselineUtc = Before,
            MusicSpectrumIntensity = "Soft",
            MusicSourceMode = MusicSourceModes.Pinned,
            MusicPinnedSourceAppId = "chosen-player",
            MusicLocalLyricsFolder = @"C:\Cache;D:\Mine",
            MusicAutoLyricsFolders = @"C:\Cache",
            MusicIgnoredLyricsFolders = @"C:\Hidden"
        };
        var pipeline = new SettingsMigrationPipeline();
        var (current, _) = pipeline.RunMigrationsOnCopy(source);
        var type = SettingsJsonContext.Default.SettingsCompatibilityFields;
        var encoded = JsonSerializer.Serialize(SettingsCompatibilityFields.Capture(current), type);
        var snapshot = JsonSerializer.Deserialize(encoded, type)!;

        var old = LegacyRewrite(current);
        Assert.False(old.DesktopAutoOrganizationEnabled);
        old.Theme = "Dark";
        old.SearchShowResumeBubble = false;
        old.MusicSpectrumStyle = MusicSpectrumStyles.Off;
        old.MusicSpectrumLiveAudioCapture = false;
        old.MusicShowLyrics = false;
        snapshot.MergeInto(old, Resumed);
        Assert.Equal(22, old.SchemaVersion);

        var (reopened, _) = pipeline.RunMigrationsOnCopy(old);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, reopened.SchemaVersion);
        Assert.Equal("Dark", reopened.Theme);
        Assert.False(reopened.SearchShowResumeBubble);
        Assert.False(reopened.SearchPopupAutoHide);
        Assert.True(reopened.SearchOpenOnSingleClick);
        Assert.True(reopened.SearchPopupFollowPointer);
        Assert.Equal("large", reopened.SearchResultDensity);
        Assert.True(reopened.SearchSolidFollowOpacity);
        Assert.Equal(65d, reopened.WidgetBackgroundImageTransparency);
        Assert.True(reopened.DesktopAutoOrganizationEnabled);
        Assert.False(reopened.DesktopAutoOrganizePersonal);
        Assert.True(reopened.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(Resumed, reopened.DesktopPublicShortcutsBaselineUtc);
        Assert.Equal(MusicSpectrumStyles.Off, reopened.MusicSpectrumStyle);
        Assert.False(reopened.MusicSpectrumLiveAudioCapture);
        Assert.False(reopened.MusicShowLyrics);
        Assert.Equal("Soft", reopened.MusicSpectrumIntensity);
        Assert.Equal(MusicSourceModes.Pinned, reopened.MusicSourceMode);
        Assert.Equal("chosen-player", reopened.MusicPinnedSourceAppId);
        Assert.Equal(source.Music.Locations(), reopened.Music.Locations());
    }

    [Fact]
    public void Snapshot_ContainsOnlyNewFieldsAndTwoComparisons_NeverRestoresClipboardConsent()
    {
        var source = new AppSettings
        {
            ClipboardStandaloneRecordingAllowed = true,
            ClipboardIncludeInAutomaticBackup = true,
            ClipboardRecordingEnabled = true
        };
        var snapshot = SettingsCompatibilityFields.Capture(source);
        var type = SettingsJsonContext.Default.SettingsCompatibilityFields;
        var json = JsonSerializer.SerializeToNode(snapshot, type)!.AsObject();
        Assert.Equal(NewKeys.Append("desktopAutoOrganizationBaselineUtc").Append("musicLocalLyricsFolder").Order(),
            json.Select(pair => pair.Key).Order());
        var old = LegacyRewrite(new AppSettings());
        snapshot.MergeInto(old);
        Assert.False(old.ClipboardStandaloneRecordingAllowed);
        Assert.False(old.ClipboardIncludeInAutomaticBackup);
        Assert.False(old.ClipboardRecordingEnabled);

        // A partial snapshot cannot supply a reliable consent comparison.
        json.Remove("desktopAutoOrganizationBaselineUtc");
        Assert.Throws<JsonException>(() => json.Deserialize(type));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public void UnchangedPersonalConsent_RestoresScopesAndAdvancesOnlyActivePublicCutoff(
        bool master, bool personal, bool shared)
    {
        var source = new AppSettings
        {
            DesktopAutoOrganizationEnabled = master,
            DesktopAutoOrganizePersonal = personal,
            DesktopAutoOrganizePublicShortcuts = shared,
            DesktopAutoOrganizationBaselineUtc = master ? Before : null,
            DesktopPublicShortcutsBaselineUtc = master && shared ? Before.AddHours(1) : null
        };
        var old = LegacyRewrite(source);
        Assert.Equal(master && personal, old.DesktopAutoOrganizationEnabled);
        old.DesktopShortcutAutoUpdateBaselineUtc = Before.AddDays(1);
        SettingsCompatibilityFields.Capture(source).MergeInto(old, Resumed);
        Assert.Equal(master, old.DesktopAutoOrganizationEnabled);
        Assert.Equal(personal, old.DesktopAutoOrganizePersonal);
        Assert.Equal(shared, old.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(source.DesktopAutoOrganizationBaselineUtc, old.DesktopAutoOrganizationBaselineUtc);
        DateTimeOffset? publicCutoff = master && shared ? Resumed : null;
        Assert.Equal(publicCutoff, old.DesktopPublicShortcutsBaselineUtc);
        Assert.Equal(Before.AddDays(1), old.DesktopShortcutAutoUpdateBaselineUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void PublicCutoff_NeverPredatesResumptionOrMovesBackwards(int? daysAfterResumption)
    {
        var source = new AppSettings
        {
            DesktopAutoOrganizationEnabled = true,
            DesktopAutoOrganizePersonal = false,
            DesktopAutoOrganizePublicShortcuts = true,
            DesktopPublicShortcutsBaselineUtc = daysAfterResumption.HasValue
                ? Resumed.AddDays(daysAfterResumption.Value) : null
        };
        var old = LegacyRewrite(source);
        SettingsCompatibilityFields.Capture(source).MergeInto(old, Resumed);
        Assert.Equal(source.DesktopPublicShortcutsBaselineUtc ?? Resumed, old.DesktopPublicShortcutsBaselineUtc);
        Assert.Null(old.DesktopAutoOrganizationBaselineUtc);
    }

    private static AppSettings PublicOnly() => new()
    {
        DesktopAutoOrganizationEnabled = true,
        DesktopAutoOrganizePersonal = false,
        DesktopAutoOrganizePublicShortcuts = true,
        DesktopPublicShortcutsBaselineUtc = Before
    };

    [Fact]
    public void PublicOnly_ProjectsAnInactiveCutoff_AndDistinguishesAnExplicitOnOffCycle()
    {
        var source = PublicOnly();
        var snapshot = SettingsCompatibilityFields.Capture(source);
        var marker = Assert.IsType<DateTimeOffset>(SettingsCompatibilityFields.LegacyBaseline(source));
        Assert.Equal(DateTimeOffset.MaxValue, marker);
        Assert.False(DateTimeOffset.MaxValue.EqualsExact(marker));
        Assert.Null(source.DesktopAutoOrganizationBaselineUtc);

        var projected = PublicOnly();
        projected.DesktopAutoOrganizationBaselineUtc = marker;
        SettingsCompatibilityFields.RestoreProjectedBaseline(projected);
        Assert.Equal(snapshot, SettingsCompatibilityFields.Capture(projected));

        var old = LegacyRewrite(source);
        Assert.False(old.DesktopAutoOrganizationEnabled);
        Assert.True(old.DesktopAutoOrganizationBaselineUtc?.EqualsExact(marker));
        old.DesktopAutoOrganizationEnabled = true;
        old.DesktopAutoOrganizationBaselineUtc = Before.AddHours(1);
        old.DesktopAutoOrganizationEnabled = false;
        old.DesktopAutoOrganizationBaselineUtc = null;
        snapshot.MergeInto(old, Resumed);
        Assert.False(old.DesktopAutoOrganizationEnabled);
        Assert.False(old.DesktopAutoOrganizePublicShortcuts);
        Assert.Null(old.DesktopPublicShortcutsBaselineUtc);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    public void OtherDesktopScopes_DoNotEmitOrConsumeTheProjection(bool master, bool personal, bool shared)
    {
        var source = new AppSettings
        {
            DesktopAutoOrganizationEnabled = master,
            DesktopAutoOrganizePersonal = personal,
            DesktopAutoOrganizePublicShortcuts = shared
        };
        Assert.Null(SettingsCompatibilityFields.LegacyBaseline(source));
        var marker = SettingsCompatibilityFields.LegacyBaseline(PublicOnly());
        source.DesktopAutoOrganizationBaselineUtc = marker;
        SettingsCompatibilityFields.RestoreProjectedBaseline(source);
        Assert.Equal(marker, source.DesktopAutoOrganizationBaselineUtc);
    }

    [Fact]
    public void PublicOnly_RealCutoffsSurviveButCannotStandInForTheProjection()
    {
        foreach (var actual in new[] { Before, Before.ToOffset(TimeSpan.FromHours(8)), DateTimeOffset.MaxValue })
        {
            var source = PublicOnly();
            source.DesktopAutoOrganizationBaselineUtc = actual;
            Assert.Null(SettingsCompatibilityFields.LegacyBaseline(source));
            SettingsCompatibilityFields.RestoreProjectedBaseline(source);
            Assert.True(source.DesktopAutoOrganizationBaselineUtc?.EqualsExact(actual));

            var old = LegacyRewrite(source);
            SettingsCompatibilityFields.Capture(PublicOnly()).MergeInto(old, Resumed);
            Assert.False(old.DesktopAutoOrganizationEnabled);
            Assert.False(old.DesktopAutoOrganizePublicShortcuts);
            Assert.True(old.DesktopAutoOrganizationBaselineUtc?.EqualsExact(actual));
        }
    }

    [Fact]
    public void PublicOnly_RequiresARealPersonalEnableTimeWhenOldSwitchIsOn()
    {
        var source = PublicOnly();
        var snapshot = SettingsCompatibilityFields.Capture(source);
        var inconsistent = LegacyRewrite(source);
        inconsistent.DesktopAutoOrganizationEnabled = true;
        snapshot.MergeInto(inconsistent, Resumed);
        Assert.False(inconsistent.DesktopAutoOrganizationEnabled);
        Assert.False(inconsistent.DesktopAutoOrganizePublicShortcuts);

        var enabled = LegacyRewrite(source);
        enabled.DesktopAutoOrganizationEnabled = true;
        enabled.DesktopAutoOrganizationBaselineUtc = Before.AddHours(1);
        snapshot.MergeInto(enabled, Resumed);
        Assert.True(enabled.DesktopAutoOrganizationEnabled);
        Assert.True(enabled.DesktopAutoOrganizePersonal);
        Assert.False(enabled.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(Before.AddHours(1), enabled.DesktopAutoOrganizationBaselineUtc);
    }

    [Theory]
    [InlineData(true, true, false, null)]  // explicit off
    [InlineData(true, true, false, 0)]     // old app disabled a deleted rule
    [InlineData(true, false, true, 1)]     // public-only became personal in the old app
    [InlineData(false, true, true, 1)]     // previously dormant public preference
    [InlineData(true, true, true, 1)]       // off then on
    [InlineData(true, false, false, null)] // on then off
    public void ChangedLegacySwitchOrCutoff_KeepsPersonalDecisionWithoutGrantingPublicConsent(
        bool master, bool personal, bool enabled, int? days)
    {
        var source = new AppSettings
        {
            DesktopAutoOrganizationEnabled = master,
            DesktopAutoOrganizePersonal = personal,
            DesktopAutoOrganizePublicShortcuts = true,
            DesktopPublicShortcutsBaselineUtc = Before,
            DesktopAutoOrganizationBaselineUtc = Before
        };
        var old = LegacyRewrite(source);
        DateTimeOffset? cutoff = days.HasValue ? Before.AddDays(days.Value) : null;
        old.DesktopAutoOrganizationEnabled = enabled;
        old.DesktopAutoOrganizationBaselineUtc = cutoff;
        SettingsCompatibilityFields.Capture(source).MergeInto(old, Resumed);
        Assert.Equal(enabled, old.DesktopAutoOrganizationEnabled);
        Assert.Equal(cutoff, old.DesktopAutoOrganizationBaselineUtc);
        Assert.True(old.DesktopAutoOrganizePersonal);
        Assert.False(old.DesktopAutoOrganizePublicShortcuts);
        Assert.Null(old.DesktopPublicShortcutsBaselineUtc);
    }

    [Theory]
    [InlineData(@"c:\kept\；C:\Added;C:\Readded", @"C:\Kept", @"C:\Ignored;C:\Removed;C:\Mine")]
    [InlineData("", "", @"C:\Ignored;C:\Readded;C:\Kept;C:\Removed;C:\Mine")]
    public void EditedLyricsList_KeepsExplicitSelectionsAndPreventsRediscovery(
        string edited, string automatic, string ignored)
    {
        var source = new AppSettings
        {
            MusicLocalLyricsFolder = @"C:\Kept;C:\Removed;C:\Mine",
            MusicAutoLyricsFolders = @"C:\Kept;C:\Removed",
            MusicIgnoredLyricsFolders = @"C:\Ignored;C:\Readded"
        };
        var old = LegacyRewrite(source);
        old.MusicLocalLyricsFolder = edited;
        SettingsCompatibilityFields.Capture(source).MergeInto(old);
        var locations = old.Music.Locations();
        Assert.Equal(new LyricsLocations(edited, automatic, ignored), locations);
        Assert.Equal(locations, locations.Reconcile(
            [new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.LocalPlayer, @"C:\Removed")]));
    }
}
