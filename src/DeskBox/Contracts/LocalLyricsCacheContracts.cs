namespace DeskBox.Contracts;

/// <summary>
/// Supported local music players whose default/configured lyric cache directories
/// can be detected on Music widget activation or a manual rescan.
/// </summary>
public enum DetectedLyricsPlayerKind
{
    QqMusic,
    KuGouMusic,
    NetEaseCloudMusic,
    Foobar2000,
    MusicBee,
    Aimp,
    LocalPlayer
}

/// <summary>
/// A detected local lyric cache folder paired with its source music player.
/// </summary>
public readonly record struct DetectedPlayerLyricsCache(
    DetectedLyricsPlayerKind Player,
    string FolderPath);

/// <summary>
/// Pure string utilities for parsing and appending semicolon-delimited local
/// lyric folder lists without coupling Feature view models to <c>DeskBox.Services.*</c>.
/// </summary>
public static class LocalLyricsFolderList
{
    public static IReadOnlyList<string> Split(string? configuredFolders)
    {
        if (string.IsNullOrWhiteSpace(configuredFolders))
        {
            return [];
        }

        var result = new List<string>(4);
        ReadOnlySpan<char> span = configuredFolders.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] is ';' or '；')
            {
                ReadOnlySpan<char> segment = span[start..i].Trim().Trim('"').Trim();
                if (!segment.IsEmpty)
                {
                    AddUniquePath(result, segment.ToString());
                }

                start = i + 1;
            }
        }

        return result;
    }

    public static string Append(string? existingFolders, string? newFolder)
    {
        if (string.IsNullOrWhiteSpace(newFolder))
        {
            return existingFolders?.Trim() ?? string.Empty;
        }

        string trimmedNew = newFolder.AsSpan().Trim().Trim('"').Trim().ToString();
        if (trimmedNew.Length == 0)
        {
            return existingFolders?.Trim() ?? string.Empty;
        }

        IReadOnlyList<string> existing = Split(existingFolders);
        if (existing.Count == 0)
        {
            return trimmedNew;
        }

        var combined = new List<string>(existing.Count + 1);
        for (int i = 0; i < existing.Count; i++)
        {
            AddUniquePath(combined, existing[i]);
        }

        AddUniquePath(combined, trimmedNew);
        return string.Join(';', combined);
    }

    public static string MergeDetected(string? configuredFolders, IReadOnlyList<DetectedPlayerLyricsCache> detected) =>
        new LyricsLocations(configuredFolders ?? "", "", "").Reconcile(detected).All;

    private static void AddUniquePath(List<string> list, string path)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (Path.TrimEndingDirectorySeparator(list[i].AsSpan()).Equals(
                    Path.TrimEndingDirectorySeparator(path.AsSpan()), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        list.Add(path);
    }
}
