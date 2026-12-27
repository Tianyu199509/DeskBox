namespace DeskBox.Contracts;

/// <summary>Stable app identities, independent of the numbered media session and UI language.</summary>
public static class MusicPlayerCatalog
{
    private static readonly (string Token, string Name)[] Players =
    [
        ("qqmusic", "QQ音乐"), ("cloudmusic", "网易云音乐"), ("neteasemusic", "网易云音乐"),
        ("kugou", "酷狗音乐"), ("kgmusic", "酷狗音乐"), ("kuwo", "酷我音乐"), ("sodamusic", "汽水音乐"),
        ("spotify", "Spotify"), ("applemusic", "Apple Music"), ("itunes", "iTunes"),
        ("youtube-music", "YouTube Music"), ("youtubemusic", "YouTube Music"), ("ytmdesktop", "YouTube Music"),
        ("youtube music", "YouTube Music"), ("cider", "Cider"), ("amazonmusic", "Amazon Music"),
        ("amazon music", "Amazon Music"), ("deezer", "Deezer"),
        ("tidal", "TIDAL"), ("qobuz", "Qobuz"), ("soundcloud", "SoundCloud"), ("pandora", "Pandora"),
        ("yandexmusic", "Yandex Music"), ("yandex.music", "Yandex Music"), ("jiosaavn", "JioSaavn"),
        ("foobar2000", "foobar2000"), ("musicbee", "MusicBee"), ("aimp", "AIMP"),
        ("winamp", "Winamp"), ("dopamine", "Dopamine"), ("mediamonkey", "MediaMonkey"),
        ("plexamp", "Plexamp"), ("zunemusic", "Windows Media Player"), ("wmplayer", "Windows Media Player"),
        ("vlc", "VLC")
    ];

    public static string? KnownName(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        string key = Path.GetFileName(appId);
        foreach (var (token, name) in Players)
            if (key.Contains(token, StringComparison.OrdinalIgnoreCase)) return name;
        return null;
    }

    public static string DisplayName(string appId) =>
        KnownName(appId) ?? Path.GetFileNameWithoutExtension(appId.Split('!')[0].Split('_')[0]);

    public static bool IsBrowser(string appId) =>
        appId.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("msedge", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("firefox", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("brave", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("opera", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("vivaldi", StringComparison.OrdinalIgnoreCase) ||
        appId.Contains("browser", StringComparison.OrdinalIgnoreCase);
}
