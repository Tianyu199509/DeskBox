using System.Text;
using DeskBox.Contracts;

namespace DeskBox.Services.Lyrics;

/// <summary>
/// Targeted, non-recursive detector for default and INI-configured local lyric cache directories
/// of QQ Music, KuGou Music, and NetEase Cloud Music.
/// </summary>
public static class LocalLyricsCacheAutoDetector
{
    private const int MaxConfigFileBytes = 256 * 1024;

    public static IReadOnlyList<DetectedPlayerLyricsCache> DetectInstalledPlayerCaches(
        string? userProfilePath = null,
        string? roamingAppDataPath = null,
        string? localAppDataPath = null,
        IEnumerable<string>? fixedDriveRoots = null)
    {
        string profile = userProfilePath ?? SafeGetSpecialFolder(Environment.SpecialFolder.UserProfile);
        List<string> roamingRoots = BuildAppDataCandidates(
            profile,
            "Roaming",
            roamingAppDataPath ?? SafeGetSpecialFolder(Environment.SpecialFolder.ApplicationData));
        List<string> localRoots = BuildAppDataCandidates(
            profile,
            "Local",
            localAppDataPath ?? SafeGetSpecialFolder(Environment.SpecialFolder.LocalApplicationData));
        List<string> drives = fixedDriveRoots is not null
            ? NormalizeDriveRoots(fixedDriveRoots)
            : EnumerateFixedDriveRoots();

        var results = new List<DetectedPlayerLyricsCache>(4);
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DetectQqMusicCaches(profile, roamingRoots, drives, results, seenFolders);
        DetectKuGouCaches(roamingRoots, drives, results, seenFolders);
        DetectNetEaseCaches(localRoots, results, seenFolders);
        foreach (string root in roamingRoots)
        {
            foreach (string app in new[] { "foobar2000", "foobar2000-v2", "MusicBee", "AIMP" })
            {
                var kind = app switch
                {
                    "MusicBee" => DetectedLyricsPlayerKind.MusicBee,
                    "AIMP" => DetectedLyricsPlayerKind.Aimp,
                    _ => DetectedLyricsPlayerKind.Foobar2000
                };
                TryAddExistingFolder(kind, Path.Combine(root, app, "lyrics"), results, seenFolders);
                if (kind == DetectedLyricsPlayerKind.Foobar2000)
                    TryAddExistingFolder(kind, Path.Combine(root, app, "profile", "lyrics"), results, seenFolders);
            }
        }
        if (!string.IsNullOrWhiteSpace(profile))
            TryAddExistingFolder(DetectedLyricsPlayerKind.LocalPlayer, Path.Combine(profile, "Music", "Lyrics"), results, seenFolders);

        return results;
    }

    private static void DetectQqMusicCaches(
        string profile,
        List<string> roamingRoots,
        List<string> drives,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        foreach (string roaming in roamingRoots)
        {
            string webkitIni = Path.Combine(roaming, "Tencent", "QQMusic", "WebkitCachePath.ini");
            foreach ((string key, string value) in ReadIniKeyValues(webkitIni))
            {
                if (!key.Equals("Path", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                TryAddQqMusicRootCandidates(value, results, seenFolders);
                string? parent = SafeGetParentDirectory(value);
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    TryAddQqMusicRootCandidates(parent, results, seenFolders);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(profile))
        {
            TryAddQqMusicRootCandidates(
                Path.Combine(profile, "Music", "VipSongsDownload"),
                results,
                seenFolders);
        }

        foreach (string drive in drives)
        {
            TryAddQqMusicRootCandidates(Path.Combine(drive, "QQMusicCache"), results, seenFolders);
        }
    }

    private static void TryAddQqMusicRootCandidates(
        string cacheRoot,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        string lyricNew = Path.Combine(cacheRoot, "QQMusicLyricNew");
        if (TryAddExistingFolder(DetectedLyricsPlayerKind.QqMusic, lyricNew, results, seenFolders))
        {
            return;
        }

        string lyricLegacy = Path.Combine(cacheRoot, "QQMusicLyric");
        TryAddExistingFolder(DetectedLyricsPlayerKind.QqMusic, lyricLegacy, results, seenFolders);
    }

    private static void DetectKuGouCaches(
        List<string> roamingRoots,
        List<string> drives,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        string[] kugouConfigFolders = ["KuGou8", "KuGou"];
        foreach (string roaming in roamingRoots)
        {
            foreach (string folderName in kugouConfigFolders)
            {
                string iniPath = Path.Combine(roaming, folderName, "KuGou.ini");
                foreach ((string key, string value) in ReadIniKeyValues(iniPath))
                {
                    if (key.Equals("LyricPath", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAddExistingFolder(DetectedLyricsPlayerKind.KuGouMusic, value, results, seenFolders);
                    }
                    else if (key.Equals("DownloadPath", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAddKuGouRootCandidates(value, results, seenFolders);
                    }
                    else if (key.Equals("TempPath", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAddKuGouRootCandidates(value, results, seenFolders);
                        string? parent = SafeGetParentDirectory(value);
                        if (!string.IsNullOrWhiteSpace(parent))
                        {
                            TryAddKuGouRootCandidates(parent, results, seenFolders);
                        }
                    }
                }
            }
        }

        foreach (string drive in drives)
        {
            TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(drive, "KuGou", "Lyric"),
                results,
                seenFolders);
            TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(drive, "KuGouTemp", "Lyric"),
                results,
                seenFolders);
            TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(drive, "Program Files (x86)", "KuGou", "KGMusic", "Lyrics"),
                results,
                seenFolders);
            TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(drive, "Program Files", "KuGou", "KGMusic", "Lyrics"),
                results,
                seenFolders);
        }
    }

    private static void TryAddKuGouRootCandidates(
        string baseRoot,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        if (!TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(baseRoot, "Lyric"),
                results,
                seenFolders))
        {
            TryAddExistingFolder(
                DetectedLyricsPlayerKind.KuGouMusic,
                Path.Combine(baseRoot, "Lyrics"),
                results,
                seenFolders);
        }
    }

    private static void DetectNetEaseCaches(
        List<string> localRoots,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        foreach (string local in localRoots)
        {
            string cloudMusicRoot = Path.Combine(local, "NetEase", "CloudMusic");
            if (!LocalFileLyricsProvider.HasNetEaseLayout(cloudMusicRoot))
            {
                continue;
            }

            string cacheSubdir = Path.Combine(cloudMusicRoot, "Cache");
            if (!TryAddExistingFolder(
                    DetectedLyricsPlayerKind.NetEaseCloudMusic,
                    cacheSubdir,
                    results,
                    seenFolders))
            {
                TryAddExistingFolder(
                    DetectedLyricsPlayerKind.NetEaseCloudMusic,
                    cloudMusicRoot,
                    results,
                    seenFolders);
            }
        }
    }

    private static bool TryAddExistingFolder(
        DetectedLyricsPlayerKind player,
        string candidatePath,
        List<DetectedPlayerLyricsCache> results,
        HashSet<string> seenFolders)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(candidatePath.Trim().Trim('"'))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!MusicLyricsDiscovery.IsLocalDirectoryPath(fullPath) || !Directory.Exists(fullPath) || !seenFolders.Add(fullPath))
            {
                return false;
            }

            results.Add(new DetectedPlayerLyricsCache(player, fullPath));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<(string Key, string Value)> ReadIniKeyValues(string iniPath)
    {
        var pairs = new List<(string Key, string Value)>();
        try
        {
            var info = new FileInfo(iniPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxConfigFileBytes)
            {
                return pairs;
            }

            using var stream = new FileStream(
                iniPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            int len = (int)Math.Min(stream.Length, MaxConfigFileBytes);
            if (len <= 0)
            {
                return pairs;
            }

            byte[] bytes = new byte[len];
            int offset = 0;
            while (offset < len)
            {
                int read = stream.Read(bytes, offset, len - offset);
                if (read <= 0)
                {
                    break;
                }

                offset += read;
            }

            string text = LocalFileLyricsProvider.DecodeLrcBytes(offset == len ? bytes : bytes[..offset]);
            ReadOnlySpan<char> span = text.AsSpan();
            foreach (Range lineRange in span.Split('\n'))
            {
                ReadOnlySpan<char> line = span[lineRange].Trim('\r').Trim();
                if (line.IsEmpty || line[0] is '[' or ';' or '#')
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0 || eq >= line.Length - 1)
                {
                    continue;
                }

                string key = line[..eq].Trim().ToString();
                string val = line[(eq + 1)..].Trim().Trim('"').Trim().ToString();
                if (key.Length > 0 && val.Length > 0)
                {
                    pairs.Add((key, val));
                }
            }
        }
        catch
        {
        }

        return pairs;
    }

    private static List<string> BuildAppDataCandidates(
        string userProfile,
        string appDataSubfolder,
        string fallbackSpecialFolder)
    {
        var list = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            // Direct UserProfile\AppData\{Local|Roaming} bypasses MSIX LocalAppData VFS redirection.
            string hostPath = Path.Combine(userProfile, "AppData", appDataSubfolder);
            AddUniqueDirectoryIfExists(list, hostPath);
        }

        if (!string.IsNullOrWhiteSpace(fallbackSpecialFolder))
        {
            AddUniqueDirectoryIfExists(list, fallbackSpecialFolder);
        }

        return list;
    }

    private static void AddUniqueDirectoryIfExists(List<string> list, string path)
    {
        try
        {
            string full = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full))
            {
                return;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], full, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            list.Add(full);
        }
        catch
        {
        }
    }

    private static List<string> EnumerateFixedDriveRoots()
    {
        var roots = new List<string>(4);
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    {
                        roots.Add(drive.RootDirectory.FullName);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return roots;
    }

    private static List<string> NormalizeDriveRoots(IEnumerable<string> roots)
    {
        var list = new List<string>(4);
        foreach (string r in roots)
        {
            if (!string.IsNullOrWhiteSpace(r))
            {
                list.Add(r.Trim());
            }
        }

        return list;
    }

    private static string SafeGetSpecialFolder(Environment.SpecialFolder folder)
    {
        try
        {
            return Environment.GetFolderPath(folder);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? SafeGetParentDirectory(string path)
    {
        try
        {
            string normalized = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetDirectoryName(normalized);
        }
        catch
        {
            return null;
        }
    }
}
