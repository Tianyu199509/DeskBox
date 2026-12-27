using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services.Lyrics;

internal static class MusicLyricsDiscovery
{
    // One bounded set of known locations. Non-local, offline and inaccessible
    // directories are never considered deleted. No recursive drive scans.
    internal static IReadOnlyList<string> MissingAutomaticFolders(LyricsLocations locations)
    {
        var missing = new List<string>();
        foreach (string path in LocalLyricsFolderList.Split(locations.Automatic))
        {
            if (!IsLocalDirectoryPath(path)) continue;
            try
            {
                _ = File.GetAttributes(path);
            }
            catch (IOException ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                string? root = Path.GetPathRoot(path);
                if (root is not null && Directory.Exists(root)) missing.Add(path);
            }
            catch (Exception) { }
        }
        return missing;
    }

    internal static bool IsLocalDirectoryPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith('\\') || path.StartsWith('/') ||
            path.AsSpan().ContainsAny(';', '；')) return false;
        try
        {
            string? root = Path.GetPathRoot(path);
            return root is not null && root.Length < path.Length && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception) { return false; }
    }

    internal static async Task<bool> RefreshAsync(SettingsService settings,
        Func<IReadOnlyList<DetectedPlayerLyricsCache>> detector, Func<bool> stillCurrent)
    {
        var original = settings.Settings.Music.Locations();
        try
        {
            var next = await Task.Run(() => original.Reconcile(detector(), MissingAutomaticFolders(original)));
            if (next == original || !stillCurrent() || App.IsShuttingDown) return false;
            bool changed = false;
            settings.MutateGraphUnderLock(() =>
            {
                var music = settings.Settings.Music;
                if (music.Locations() != original || !FeatureWidgetSettings.IsEnabled(settings.Settings, WidgetKind.Music))
                    return;
                music.ApplyLocations(next);
                changed = true;
            });
            if (changed) settings.SaveDebounced();
            return changed;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[MusicWidget] Optional lyric discovery skipped: {ex.GetType().Name}");
            return false;
        }
    }
}
