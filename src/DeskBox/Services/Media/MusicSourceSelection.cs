using DeskBox.Contracts;

namespace DeskBox.Services.Media;

internal static class MusicSourceSelection
{
    internal static string? Resolve(string mode, string? pinnedApp, string? active,
        IReadOnlyList<MusicSessionOption> sessions)
    {
        if (mode == MusicSourceModes.System) return null;
        MusicSessionOption? prior = null, pinned = null, music = null, system = null;
        foreach (var entry in sessions)
        {
            if (entry.SessionId == active) prior = entry;
            if (entry.IsSystemCurrent) system = entry;
            if (mode == MusicSourceModes.Pinned && !string.IsNullOrEmpty(pinnedApp) &&
                string.Equals(entry.SourceAppUserModelId, pinnedApp, StringComparison.OrdinalIgnoreCase))
            {
                if (entry.SessionId == active) return entry.SessionId;
                if (pinned is null || entry.PlaybackState == MusicPlaybackState.Playing)
                    pinned = entry;
            }
            if (entry.PlaybackState == MusicPlaybackState.Playing &&
                MusicPlayerCatalog.KnownName(entry.SourceAppUserModelId) is not null &&
                (music is null || entry.IsSystemCurrent))
                music = entry;
        }
        // A missing pin never becomes a permanent switch to a different player.
        if (mode == MusicSourceModes.Pinned) return pinned?.SessionId;
        if (prior?.PlaybackState == MusicPlaybackState.Playing &&
            MusicPlayerCatalog.KnownName(prior.SourceAppUserModelId) is not null)
            return prior.SessionId;
        if (music is not null) return music.SessionId;
        if (prior?.PlaybackState == MusicPlaybackState.Playing && system is not null &&
            !MusicPlayerCatalog.IsBrowser(prior.SourceAppUserModelId) &&
            MusicPlayerCatalog.IsBrowser(system.SourceAppUserModelId))
            return prior.SessionId;
        return null;
    }
}
