using DeskBox.Controls;
using DeskBox.Services;
using DeskBox.Services.DesktopOrganization;

namespace DeskBox.Helpers;

/// <summary>
/// Coordinates bounded network reachability probes for outbound Shell file drag
/// payloads and suppresses expected Desktop arrival paths so auto-organization
/// does not immediately re-absorb files the user intentionally dropped onto Desktop.
/// </summary>
internal static class DesktopOutboundDropCoordinator
{
    /// <summary>
    /// Fast lexical / drive-type check with zero remote SMB or reparse-point I/O.
    /// Used on UI-thread drag-start paths so an offline UNC or mapped network share
    /// never blocks the XAML STA before the bounded background probe runs.
    /// </summary>
    internal static bool IsFastNetworkCandidatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            FileService.IsNetworkVolumePath(path))
        {
            return true;
        }

        try
        {
            string fullPath = Path.GetFullPath(path);
            return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
                   FileService.IsNetworkVolumePath(fullPath);
        }
        catch
        {
            return false;
        }
    }

    // Called only by bounded background probes. Inspect from the root outwards:
    // never issue an existence query through a junction just to decide whether it is local.
    internal static bool IsConfirmedLocalSource(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (root is null || root.Length != 3 || root[1] != ':' ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)) return false;
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static readonly OutboundSourceAvailabilityProbe s_sourceAvailability =
        new(path => File.Exists(path) || Directory.Exists(path), IsConfirmedLocalSource);

    internal static Task<bool> AreAllSourcesAvailableAsync(
        IReadOnlyList<string> sourcePaths, int timeoutMs = 3000) =>
        s_sourceAvailability.CheckAsync(sourcePaths, timeoutMs);

    internal static bool CanPrepareSynchronously(IReadOnlyList<string> paths)
    {
        var check = AreAllSourcesAvailableAsync(paths, 650);
        // Interactive callers preflight before the synchronous WinRT event. A legacy
        // synchronous caller may wait only on a thread without a UI dispatcher.
        if (!check.IsCompleted && Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is not null) return false;
        return check.GetAwaiter().GetResult();
    }

    private static readonly OutboundSourceAvailabilityProbe s_localMissing = new(path =>
    {
        string? parent = Path.GetDirectoryName(path);
        if (parent is null || !IsConfirmedLocalSource(parent)) return false;
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
    });

    // Explorer can return None after moving a file. Treat only a confirmed absence
    // under a reachable local parent as evidence for hiding the search popup.
    internal static async Task<bool> HasLocalSourceDisappearedAsync(IReadOnlyList<string> paths)
    {
        long deadline = Environment.TickCount64 + 300;
        foreach (string path in paths)
        {
            int remainingMs = (int)(deadline - Environment.TickCount64);
            if (remainingMs <= 0) break;
            if (await s_localMissing.CheckAsync([path], remainingMs).ConfigureAwait(false)) return true;
        }
        return false;
    }

    private static readonly OutboundSourceAvailabilityProbe s_destinationAvailability =
        new(Directory.Exists, path => IsConfirmedLocalSource(path) && Directory.Exists(path));

    internal static Task<bool> IsDestinationDirectoryReachableAsync(string destinationFolder, int timeoutMs) =>
        !string.IsNullOrWhiteSpace(destinationFolder)
            ? s_destinationAvailability.CheckAsync([destinationFolder], timeoutMs)
            : Task.FromResult(false);

    internal static bool IsUserDesktopPath(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        string userDesktop = Environment.GetFolderPath(
            Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(userDesktop))
        {
            return false;
        }

        try
        {
            string normalizedFolder = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(folderPath.Trim()));
            string normalizedDesktop = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(userDesktop.Trim()));
            return string.Equals(
                normalizedFolder,
                normalizedDesktop,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static void SuppressDesktopArrivals(
        SettingsService? settingsService,
        OrganizerService? organizerService,
        IReadOnlyCollection<string> sourcePaths,
        string sourceTag)
    {
        if (organizerService is not null && sourcePaths.Count > 0)
        {
            // User explicitly dragged items onto a chosen desktop location:
            // clear any pre-organization coordinates so a later move or
            // refresh never pulls them back to an older spot.
            organizerService.DesktopIconPositions?.ForgetEntriesInBackground(sourcePaths);
        }

        if (settingsService is null ||
            organizerService is null ||
            sourcePaths.Count == 0)
        {
            return;
        }

        bool generalAutoEnabled = settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationEnabled;
        bool shortcutAutoUpdateEnabled = settingsService.Settings.DesktopOrganization.DesktopShortcutAutoUpdateEnabled;
        if (!generalAutoEnabled && !shortcutAutoUpdateEnabled)
        {
            return;
        }

        try
        {
            TimeSpan organizationDelay = generalAutoEnabled
                ? DesktopAutoOrganizationPolicy.GetDelay(settingsService.Settings)
                : TimeSpan.FromSeconds(DesktopAutoOrganizationPolicy.DefaultDelaySeconds);
            string userDesktop = Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(userDesktop))
            {
                return;
            }

            // Desktop auto-organization monitors only the user's personal Desktop,
            // never CommonDesktopDirectory. Restricting candidates to the personal
            // desktop and the active culture + English copy/shortcut names prevents
            // multi-file drags (16+ items) from overflowing MaxEntries and evicting
            // their own claims.
            var arrivals = new List<(string SourcePath, string DestinationPath)>(
                sourcePaths.Count * 8);
            foreach (string sourcePath in sourcePaths)
            {
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    continue;
                }

                string name = Path.GetFileName(sourcePath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                bool existsAsDirectory = Directory.Exists(sourcePath);
                bool existsAsFile = !existsAsDirectory && File.Exists(sourcePath);
                if (existsAsDirectory || existsAsFile || !name.Contains('.'))
                {
                    foreach (string candidateName in GetDesktopArrivalNameCandidates(name, existsAsDirectory))
                    {
                        arrivals.Add((sourcePath, Path.Combine(userDesktop, candidateName)));
                    }
                }
                else
                {
                    // Same-volume Move can relocate a dotted folder (e.g. "Project.v2")
                    // before DropCompleted runs; when the source is already gone, claim
                    // both file- and directory-style conflict names.
                    var perSourceSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string candidateName in GetDesktopArrivalNameCandidates(name, isDirectory: false)
                        .Concat(GetDesktopArrivalNameCandidates(name, isDirectory: true)))
                    {
                        if (perSourceSeen.Add(candidateName))
                        {
                            arrivals.Add((sourcePath, Path.Combine(userDesktop, candidateName)));
                        }
                    }
                }
            }

            if (!generalAutoEnabled)
            {
                arrivals.RemoveAll(static item =>
                    !DesktopShortcutAutoUpdateService.IsCandidateShortcutExtension(item.DestinationPath));
            }

            if (arrivals.Count == 0)
            {
                return;
            }

            organizerService.AutoOrganizationSuppressions.SuppressDraggedArrivals(
                arrivals,
                organizationDelay);
            App.LogVerbose(
                $"[DragProtocol] stage=DesktopArrivalSuppressed " +
                $"source={sourceTag} names={arrivals.Count}");
        }
        catch (Exception ex)
        {
            App.Log(
                $"[DragProtocol] Desktop arrival suppression failed " +
                $"source={sourceTag}: {ex.Message}");
        }
    }

    internal static IEnumerable<string> GetDesktopArrivalNameCandidates(
        string name,
        bool isDirectory,
        string? uiLanguageName = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfNew(List<string> target, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                target.Add(value);
            }
        }

        var results = new List<string>(10);
        AddIfNew(results, name);

        string activeCulture = !string.IsNullOrWhiteSpace(uiLanguageName)
            ? uiLanguageName
            : System.Globalization.CultureInfo.CurrentUICulture.Name;
        (string? localizedCopySuffix, string? localizedShortcutSuffix) =
            ResolveLocalizedSuffixesForCulture(activeCulture);

        string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        string extension = isDirectory ? string.Empty : Path.GetExtension(name);
        if (string.IsNullOrEmpty(stem))
        {
            stem = name;
            extension = string.Empty;
        }

        AddIfNew(results, $"{stem} (2){extension}");
        AddIfNew(results, $"{stem} (3){extension}");
        AddIfNew(results, $"{stem} - Copy{extension}");
        if (!string.IsNullOrEmpty(localizedCopySuffix))
        {
            AddIfNew(results, $"{stem}{localizedCopySuffix}{extension}");
        }

        // Alt+Drag / Ctrl+Shift+Drag creates a .lnk shortcut on Desktop.
        if (!string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            AddIfNew(results, $"{name}.lnk");
            AddIfNew(results, $"{stem}.lnk");
            AddIfNew(results, $"{stem} - Shortcut.lnk");
            if (!string.IsNullOrEmpty(localizedShortcutSuffix))
            {
                AddIfNew(results, $"{stem}{localizedShortcutSuffix}.lnk");
                AddIfNew(results, $"{name}{localizedShortcutSuffix}.lnk");
            }
        }
        else
        {
            AddIfNew(results, $"{stem} - Shortcut.lnk");
            if (!string.IsNullOrEmpty(localizedShortcutSuffix))
            {
                AddIfNew(results, $"{stem}{localizedShortcutSuffix}.lnk");
            }
        }

        return results;
    }

    private static readonly (string CulturePrefix, string CopySuffix, string? ShortcutSuffix)[] LocalizedCultureSuffixes =
    [
        ("zh-TW", " - 複製", " - 捷徑"),
        ("zh-HK", " - 複製", " - 捷徑"),
        ("zh-Hant", " - 複製", " - 捷徑"),
        ("zh", " - 副本", " - 快捷方式"),
        ("ja", " - コピー", " - ショートカット"),
        ("ko", " - 복사본", " - 바로 가기"),
        ("de", " - Kopie", " - Verknüpfung"),
        ("fr", " - Copie", " - Raccourci"),
        ("es", " - Copia", null),
        ("pt", " - Cópia", null),
        ("ru", " - копия", null),
        ("ar", " - نسخة", null),
        ("hi", " - प्रतिलिपि", null),
        ("bn", " - প্রতিলিপি", null),
        ("tr", " - Kopya", " - Kısayol"),
    ];

    private static (string? CopySuffix, string? ShortcutSuffix) ResolveLocalizedSuffixesForCulture(
        string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return (null, null);
        }

        foreach ((string prefix, string copySuffix, string? shortcutSuffix) in LocalizedCultureSuffixes)
        {
            if (cultureName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return (copySuffix, shortcutSuffix);
            }
        }

        return (null, null);
    }

    internal static IEnumerable<string> GetAllArrivalNameCandidates(string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in GetArrivalNameCandidates(name, isDirectory: false))
        {
            if (seen.Add(candidate))
            {
                yield return candidate;
            }
        }

        if (name.Contains('.'))
        {
            foreach (string dirCandidate in GetArrivalNameCandidates(name, isDirectory: true))
            {
                if (seen.Add(dirCandidate))
                {
                    yield return dirCandidate;
                }
            }
        }
    }

    private static readonly string[] LocalizedCopySuffixes =
    [
        " - Copy",
        " - 副本",
        " - 複製",
        " - コピー",
        " - 복사본",
        " - Kopie",
        " - Copie",
        " — Copie",
        " - Copia",
        " - Cópia",
        " - копия",
        " - نسخة",
        " - प्रतिलिपि",
        " - প্রতিলিপি",
        " - Kopya",
    ];

    internal static IEnumerable<string> GetArrivalNameCandidates(
        string name,
        bool isDirectory = false)
    {
        yield return name;
        if (isDirectory)
        {
            yield return $"{name} (2)";
            yield return $"{name} (3)";
            foreach (string copySuffix in LocalizedCopySuffixes)
            {
                yield return $"{name}{copySuffix}";
            }

            yield break;
        }

        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        if (string.IsNullOrEmpty(stem))
        {
            yield return $"{name} (2)";
            yield return $"{name} (3)";
            foreach (string copySuffix in LocalizedCopySuffixes)
            {
                yield return $"{name}{copySuffix}";
            }

            yield break;
        }

        yield return $"{stem} (2){extension}";
        yield return $"{stem} (3){extension}";
        foreach (string copySuffix in LocalizedCopySuffixes)
        {
            yield return $"{stem}{copySuffix}{extension}";
        }

        if (!string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            yield return $"{name}.lnk";
            yield return $"{stem}.lnk";
            yield return $"{stem} - Shortcut.lnk";
        }
    }
}
