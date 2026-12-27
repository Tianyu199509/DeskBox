using DeskBox.Contracts;

namespace DeskBox.Services.Lyrics;

internal static class MusicTrackMetadata
{
    private static readonly string[] VideoTags =
    [
        "official video", "official music video", "music video", "official audio", "official lyric video",
        "official lyrics", "lyric video", "lyrics video", "lyrics", "audio", "visualizer", "hd", "4k", "mv", "official mv"
    ];
    private static readonly string[] VersionTags =
    [
        "live", "现场", "現場", "演唱会", "演唱會", "remix", "acoustic", "unplugged", "instrumental",
        "伴奏", "cover", "翻唱", "karaoke", "demo", "radio edit", "extended", "sped up", "slowed", "remaster"
    ];

    internal static LyricsQuery ForLyrics(string sourceId, string title, string artist, string album, TimeSpan duration)
    {
        string? player = MusicPlayerCatalog.KnownName(sourceId);
        bool web = MusicPlayerCatalog.IsBrowser(sourceId) || player is "YouTube Music" or "SoundCloud";
        title = title.Trim();
        artist = artist.Trim();
        album = album.Trim();
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
        {
            artist = artist[..^8].Trim();
            web = true;
        }
        foreach (string suffix in new[] { " - YouTube Music", " - YouTube", " | YouTube Music", " | Spotify", " - Spotify", " - Apple Music", " - SoundCloud", " - Deezer", " - TIDAL", " - Amazon Music", " - Qobuz" })
        {
            if (!title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            title = title[..^suffix.Length].Trim();
            web = true;
            break;
        }

        if (web)
        {
            while (title.EndsWith(')') || title.EndsWith(']'))
            {
                int start = title.LastIndexOf(title.EndsWith(')') ? '(' : '[');
                if (start <= 0 || !VideoTags.Contains(title[(start+1)..^1].Trim(), StringComparer.OrdinalIgnoreCase)) break;
                title = title[..start].Trim();
            }
            if (artist.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase)) artist = artist[..^4].Trim();
            int bullet = artist.IndexOf(" • ", StringComparison.Ordinal);
            if (bullet > 0)
            {
                if (album.Length == 0) album = artist[(bullet+3)..].Trim();
                artist = artist[..bullet].Trim();
            }
        }

        foreach (string separator in new[] { " - ", " – ", " — " })
        {
            int split = title.IndexOf(separator, StringComparison.Ordinal);
            if (split <= 0) continue;
            string left = title[..split].Trim(), right = title[(split + separator.Length)..].Trim();
            if (right.Length == 0 || (IsVersionLabel(right) && !artist.Equals(left, StringComparison.OrdinalIgnoreCase))) break;
            if (artist.Equals(right, StringComparison.OrdinalIgnoreCase)) title = left;
            else if (artist.Length == 0 || artist.Equals(left, StringComparison.OrdinalIgnoreCase) ||
                     (web && (artist.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase) ||
                              artist.Equals("YouTube", StringComparison.OrdinalIgnoreCase) ||
                              LyricTrackMatcher.NormalizeForComparison(left) == LyricTrackMatcher.NormalizeForComparison(artist))))
            {
                artist = left;
                title = right;
            }
            break;
        }
        // Multiple artists are often published as a single string by streaming clients.
        if (player is not null || web)
        {
            int sep = artist.IndexOf(", ", StringComparison.Ordinal);
            if (sep > 0 && !artist.EndsWith(", Jr.", StringComparison.OrdinalIgnoreCase) &&
                !artist.EndsWith(", the", StringComparison.OrdinalIgnoreCase))
                artist = artist.Replace(", ", " / ", StringComparison.Ordinal);
        }
        return new(title, artist, album, duration);
    }

    private static bool IsVersionLabel(string text)
    {
        foreach (string marker in VersionTags)
            if (text.StartsWith(marker, StringComparison.OrdinalIgnoreCase) && (text.Length == marker.Length || !char.IsLetter(text[marker.Length]))) return true;
        return false;
    }

    // Keep meaningful recording qualifiers even if search uses a simplified title.
    internal static string Version(string title)
    {
        int start = title.IndexOfAny(['(', '[', '（', '【']);
        int dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && (start < 0 || dash < start)) start = dash;
        if (start <= 0) return "";
        ReadOnlySpan<char> label = title.AsSpan(start);
        foreach (string tag in VersionTags)
        {
            int pos = label.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (pos < 0) continue;
            if (tag == "live" && ((pos > 0 && char.IsAsciiLetter(label[pos - 1])) ||
                (pos + tag.Length < label.Length && char.IsAsciiLetter(label[pos + tag.Length])))) continue;
            return tag switch
            {
                "现场" or "現場" or "演唱会" or "演唱會" => "live",
                "伴奏" => "instrumental",
                "翻唱" => "cover",
                _ => tag
            };
        }
        return "";
    }

    internal static bool ConflictingDurations(TimeSpan actual, double candidate) =>
        actual.TotalSeconds > 5 && candidate > 5 && Math.Abs(actual.TotalSeconds - candidate) > 8;
}
