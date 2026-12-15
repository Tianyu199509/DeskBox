using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>One launchable item. Only read .lnk metadata when a match or recommendation needs deduplication.</summary>
internal sealed class SearchApplication(string title, string? path, string? appUserModelId, string? widgetName = null)
{
    private readonly Lazy<AppRecommendationIdentity.Keys> _keys =
        new(() => AppRecommendationIdentity.ResolveKeys(path, title, appUserModelId));

    internal string Title => title;
    internal string? Path => path;
    internal string? AppUserModelId => appUserModelId;
    internal string? WidgetName => widgetName;
    internal string Name { get; } = appUserModelId is null ? System.IO.Path.GetFileNameWithoutExtension(title) : title;
    internal SearchResultKind Kind => appUserModelId is null ? SearchResultKind.File : SearchResultKind.PackagedApp;
    internal AppRecommendationIdentity.Keys Keys => _keys.Value;

    internal static bool IsUninstaller(string name) =>
        name.Contains("卸载", StringComparison.Ordinal) ||
        name.Contains("卸載", StringComparison.Ordinal) ||
        name.Contains("uninstall", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Shares one complete, short-lived Start menu snapshot across the popup and concurrent queries.
/// Cancelling a keystroke stops that caller's wait without publishing a partial snapshot.
/// </summary>
internal sealed class SearchApplicationCatalog(
    string[]? userRoots,
    string[]? commonRoots,
    Func<IReadOnlyList<(string Name, string Id)>> enumeratePackagedApps)
{
    private readonly BoundedStaOperationRunner _appsFolderRunner =
        new(1, 0, TimeSpan.FromSeconds(1), "DeskBox Search AppsFolder");

    internal static SearchApplicationCatalog Default { get; } =
        new(null, null, AppsFolderInterop.EnumeratePackagedApps);

    private const long RefreshIntervalMs = 180_000;

    private readonly object _gate = new();
    private Task<SearchApplication[]>? _snapshot;
    private long _lastScan;

    internal Task<SearchApplication[]> GetAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_snapshot is null || _snapshot.IsFaulted || _snapshot.IsCanceled ||
                (_snapshot.IsCompleted && Environment.TickCount64 - _lastScan >= RefreshIntervalMs))
            {
                _lastScan = Environment.TickCount64;
                _snapshot = Task.Run(ScanAsync);
            }

            return _snapshot.WaitAsync(token);
        }
    }

    private async Task<SearchApplication[]> ScanAsync()
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SearchApplication[] ScanRoots(string[] roots) => roots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .SelectMany(root => EnumerateShortcutFilesSafely(root, true, CancellationToken.None, visited))
            .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
            .Select(path => new SearchApplication(Path.GetFileName(path), path, null))
            .ToArray();

        Task<SearchApplication[]> packaged = ScanPackagedAppsAsync();
        SearchApplication[][] sources =
        [
            ScanRoots(userRoots ??
            [
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            ]),
            ScanRoots(commonRoots ??
            [
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ]),
            await packaged.ConfigureAwait(false)
        ];

        // Interleave before the empty-state limit so a large user menu cannot crowd out
        // either the all-users menu or packaged apps. Typed queries use every entry.
        var apps = new SearchApplication[sources.Sum(source => source.Length)];
        int count = 0;
        int longest = sources.Max(source => source.Length);
        for (int index = 0; index < longest; index++)
        {
            foreach (SearchApplication[] source in sources)
            {
                if (index < source.Length)
                {
                    apps[count++] = source[index];
                }
            }
        }

        return apps;
    }

    private async Task<SearchApplication[]> ScanPackagedAppsAsync()
    {
        try
        {
            var result = await _appsFolderRunner.RunAsync(enumeratePackagedApps, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return (result.Value ?? [])
                .Where(app => !string.IsNullOrWhiteSpace(app.Name) && AppsFolderInterop.TryNormalizePackagedApplicationId(app.Id, out _))
                .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(app => new SearchApplication(app.Name, null, app.Id))
                .ToArray();
        }
        catch (Exception ex)
        {
            App.Log($"[Search] AppsFolder unavailable, keeping Start menu shortcuts: {ex.Message}");
            return [];
        }
    }

    internal static IEnumerable<string> EnumerateShortcutFilesSafely(
        string root,
        bool recursive,
        CancellationToken cancellationToken,
        HashSet<string>? sharedVisitedDirectories = null)
    {
        if (!FileService.TryResolveExistingPathForTraversal(
                root,
                out string resolvedRoot))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(resolvedRoot);
        var visited = sharedVisitedDirectories ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (pending.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            string current = pending.Pop();
            if (!FileService.TryResolveExistingPathForTraversal(
                    current,
                    out string resolvedCurrent) ||
                !visited.Add(resolvedCurrent))
            {
                continue;
            }

            current = resolvedCurrent;
            string[] files;
            try
            {
                files = Directory.GetFiles(current, "*.lnk", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (string file in files)
            {
                yield return file;
            }

            if (!recursive)
            {
                continue;
            }

            try
            {
                foreach (string directory in Directory.GetDirectories(current))
                {
                    pending.Push(directory);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Keep results already found in accessible Start menu folders.
            }
        }
    }
}
