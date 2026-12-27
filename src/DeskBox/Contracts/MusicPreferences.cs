namespace DeskBox.Contracts;

public static class MusicSourceModes
{
    public const string Smart = "Smart";
    public const string System = "System";
    public const string Pinned = "Pinned";
}

/// <summary>The flat list stays compatible with older local lyric readers. Only
/// paths with explicit automatic provenance can be removed by discovery.</summary>
public readonly record struct LyricsLocations(string All, string Automatic, string Ignored)
{
    private static bool Same(string a, string b) => Path.TrimEndingDirectorySeparator(a.AsSpan())
        .Equals(Path.TrimEndingDirectorySeparator(b.AsSpan()), StringComparison.OrdinalIgnoreCase);

    private static string Without(string paths, string folder) =>
        string.Join(';', LocalLyricsFolderList.Split(paths).Where(p => !Same(p, folder)));

    private static bool Contains(string paths, string folder) =>
        LocalLyricsFolderList.Split(paths).Any(p => Same(p, folder));

    public bool IsAutomatic(string path) => Contains(Automatic, path);

    public LyricsLocations AddManual(string path) =>
        new(LocalLyricsFolderList.Append(All, path), Without(Automatic, path), Without(Ignored, path));

    public LyricsLocations Remove(string path) =>
        new(Without(All, path), Without(Automatic, path), LocalLyricsFolderList.Append(Ignored, path));

    public LyricsLocations Reconcile(IReadOnlyList<DetectedPlayerLyricsCache> found,
        IReadOnlyList<string>? missing = null, bool explicitRescan = false)
    {
        string all = All;
        string automatic = Automatic;
        string ignored = Ignored;
        if (missing is not null)
        {
            foreach (string folder in missing)
            {
                if (!IsAutomatic(folder)) continue;
                all = Without(all, folder);
                automatic = Without(automatic, folder);
            }
        }
        foreach (var cache in found)
        {
            string path = cache.FolderPath;
            if (string.IsNullOrWhiteSpace(path) || path.AsSpan().ContainsAny(';', '；') || Contains(all, path))
                continue;
            if (Contains(ignored, path))
            {
                if (!explicitRescan) continue;
                ignored = Without(ignored, path);
            }

            all = LocalLyricsFolderList.Append(all, path);
            automatic = LocalLyricsFolderList.Append(automatic, path);
        }
        return new(all, automatic, ignored);
    }
}
