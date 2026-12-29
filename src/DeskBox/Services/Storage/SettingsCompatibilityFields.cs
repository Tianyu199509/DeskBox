using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

// Only the fields lost when a 1.6.5 writer serializes AppSettings, plus two
// values needed to recognize edits to the shared desktop and lyric settings.
// In particular, omitted clipboard permissions must stay off.
internal sealed record SettingsCompatibilityFields
{
    public required bool SearchPopupAutoHide { get; init; }
    public required bool DesktopAutoOrganizationMasterEnabled { get; init; }
    public required bool DesktopAutoOrganizePersonal { get; init; }
    public required bool DesktopAutoOrganizePublicShortcuts { get; init; }
    public required DateTimeOffset? DesktopPublicShortcutsBaselineUtc { get; init; }
    public required DateTimeOffset? DesktopAutoOrganizationBaselineUtc { get; init; }
    public required string MusicSpectrumIntensity { get; init; }
    public required string MusicSourceMode { get; init; }
    public required string MusicPinnedSourceAppId { get; init; }
    public required string MusicLocalLyricsFolder { get; init; }
    public required string MusicAutoLyricsFolders { get; init; }
    public required string MusicIgnoredLyricsFolders { get; init; }

    // Old writers leave a disabled switch's baseline alone, but an explicit
    // on/off cycle clears it. Reserve a representation of the latest possible
    // instant that cannot be produced by the UtcNow setting controls. JSON
    // preserves its offset, distinguishing an actual MaxValue in UTC.
    private static readonly DateTimeOffset PublicOnlyBaseline =
        DateTimeOffset.MaxValue.ToOffset(TimeSpan.FromMinutes(-1));

    private static bool IsPublicOnly(bool master, bool personal, bool shared) =>
        master && !personal && shared;

    internal static DateTimeOffset? LegacyBaseline(AppSettings value)
    {
        var desktop = value.DesktopOrganization;
        return desktop.DesktopAutoOrganizationBaselineUtc is null &&
            IsPublicOnly(desktop.DesktopAutoOrganizationEnabled, desktop.DesktopAutoOrganizePersonal,
                desktop.DesktopAutoOrganizePublicShortcuts) ? PublicOnlyBaseline : null;
    }

    internal static void RestoreProjectedBaseline(AppSettings value)
    {
        var desktop = value.DesktopOrganization;
        if (desktop.DesktopAutoOrganizationBaselineUtc?.EqualsExact(PublicOnlyBaseline) == true &&
            IsPublicOnly(desktop.DesktopAutoOrganizationEnabled, desktop.DesktopAutoOrganizePersonal,
                desktop.DesktopAutoOrganizePublicShortcuts))
            desktop.DesktopAutoOrganizationBaselineUtc = null;
    }

    internal static SettingsCompatibilityFields Capture(AppSettings current)
    {
        var desktop = current.DesktopOrganization;
        var music = current.Music;
        return new()
        {
            SearchPopupAutoHide = current.Search.SearchPopupAutoHide,
            DesktopAutoOrganizationMasterEnabled = desktop.DesktopAutoOrganizationEnabled,
            DesktopAutoOrganizePersonal = desktop.DesktopAutoOrganizePersonal,
            DesktopAutoOrganizePublicShortcuts = desktop.DesktopAutoOrganizePublicShortcuts,
            DesktopPublicShortcutsBaselineUtc = desktop.DesktopPublicShortcutsBaselineUtc,
            DesktopAutoOrganizationBaselineUtc = desktop.DesktopAutoOrganizationBaselineUtc,
            MusicSpectrumIntensity = music.MusicSpectrumIntensity,
            MusicSourceMode = music.MusicSourceMode,
            MusicPinnedSourceAppId = music.MusicPinnedSourceAppId,
            MusicLocalLyricsFolder = music.MusicLocalLyricsFolder,
            MusicAutoLyricsFolders = music.MusicAutoLyricsFolders,
            MusicIgnoredLyricsFolders = music.MusicIgnoredLyricsFolders
        };
    }

    // The caller has verified a complete legacy rewrite of this profile.
    internal void MergeInto(AppSettings legacy) => MergeInto(legacy, DateTimeOffset.UtcNow);

    internal void MergeInto(AppSettings legacy, DateTimeOffset resumedAtUtc)
    {
        legacy.Search.SearchPopupAutoHide = SearchPopupAutoHide;
        MergeDesktop(legacy.DesktopOrganization, resumedAtUtc);

        var music = legacy.Music;
        music.MusicSpectrumIntensity = MusicSpectrumIntensity;
        music.MusicSourceMode = MusicSourceMode;
        music.MusicPinnedSourceAppId = MusicPinnedSourceAppId;
        MergeLyrics(music);
        music.NormalizePlaybackPreferences();
    }

    private void MergeDesktop(DesktopOrganizationSettingsSlice desktop, DateTimeOffset resumedAtUtc)
    {
        // The old switch represents only effective personal consent. A new
        // cutoff or a cleared projection is evidence of an old UI edit even
        // when the final switch value matches the original.
        bool projected = DesktopAutoOrganizationBaselineUtc is null &&
            IsPublicOnly(DesktopAutoOrganizationMasterEnabled, DesktopAutoOrganizePersonal,
                DesktopAutoOrganizePublicShortcuts);
        var expected = projected ? PublicOnlyBaseline : DesktopAutoOrganizationBaselineUtc;
        if (expected is { } cutoff
                ? desktop.DesktopAutoOrganizationBaselineUtc?.EqualsExact(cutoff) != true
                : desktop.DesktopAutoOrganizationBaselineUtc is not null)
            return;
        if (projected)
        {
            desktop.DesktopAutoOrganizationBaselineUtc = null;
            if (desktop.DesktopAutoOrganizationEnabled)
            {
                // A genuine enable always replaces the projection with UtcNow.
                desktop.DesktopAutoOrganizationEnabled = false;
                return;
            }
        }
        if (desktop.DesktopAutoOrganizationEnabled !=
            (DesktopAutoOrganizationMasterEnabled && DesktopAutoOrganizePersonal)) return;

        desktop.DesktopAutoOrganizationEnabled = DesktopAutoOrganizationMasterEnabled;
        desktop.DesktopAutoOrganizePersonal = DesktopAutoOrganizePersonal;
        desktop.DesktopAutoOrganizePublicShortcuts = DesktopAutoOrganizePublicShortcuts;
        // Skip public files created during the gap and never move a later
        // cutoff backwards.
        desktop.DesktopPublicShortcutsBaselineUtc =
            DesktopAutoOrganizationMasterEnabled && DesktopAutoOrganizePublicShortcuts &&
            (DesktopPublicShortcutsBaselineUtc is null || DesktopPublicShortcutsBaselineUtc < resumedAtUtc)
                ? resumedAtUtc : DesktopPublicShortcutsBaselineUtc;
    }

    private void MergeLyrics(MusicSettingsSlice music)
    {
        if (music.MusicLocalLyricsFolder == MusicLocalLyricsFolder)
        {
            music.MusicAutoLyricsFolders = MusicAutoLyricsFolders;
            music.MusicIgnoredLyricsFolders = MusicIgnoredLyricsFolders;
            return;
        }

        // Keep the old writer's list verbatim. New entries have no automatic
        // provenance. Treat removals like LyricsLocations.Remove so discovery
        // cannot silently put them back on the next launch.
        static string Key(string path) => Path.TrimEndingDirectorySeparator(path);
        var comparer = StringComparer.OrdinalIgnoreCase;
        var previous = LocalLyricsFolderList.Split(MusicLocalLyricsFolder);
        var before = previous.Select(Key).ToHashSet(comparer);
        var active = LocalLyricsFolderList.Split(music.MusicLocalLyricsFolder).Select(Key).ToHashSet(comparer);
        music.MusicAutoLyricsFolders = string.Join(';', LocalLyricsFolderList.Split(MusicAutoLyricsFolders)
            .Where(path => before.Contains(Key(path)) && active.Contains(Key(path))));
        music.MusicIgnoredLyricsFolders = string.Join(';', LocalLyricsFolderList.Split(MusicIgnoredLyricsFolders)
            .Concat(previous)
            .Where(path => !active.Contains(Key(path)))
            .DistinctBy(Key, comparer));
    }
}
