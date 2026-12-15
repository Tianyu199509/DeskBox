using System.Diagnostics;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Coordinates Everything filename results with DeskBox content (QuickCapture, Todo,
/// Clipboard history), Start Menu / File Widget applications (with Pinyin/initials matching),
/// Settings deep-links, and inline calculator / quick-create commands.
/// DeskBox owns no filename index, scanner, filesystem watcher, or persisted catalog.
/// </summary>
public sealed class SearchEngineService : IDisposable
{
    public const int InitialFileResultPageSize = 400;
    public const int FileResultPageSize = 200;
    internal const int MaxIndexedBodyCharacters = 2048;
    private const int DeskBoxContentRefreshIntervalMilliseconds = 1000;
    private const string SettingsPrefix = "Settings.";

    private static readonly object s_activeInstancesLock = new();
    private static readonly List<WeakReference<SearchEngineService>> s_activeInstances = [];

    private readonly SettingsService _settingsService;
    private readonly LocalizationService _localizationService;
    private readonly EverythingSearchService _everythingSearchService;
    private readonly QuickCaptureService _quickCaptureService;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ClipboardHistoryItem>>>? _clipboardItemsProvider;
    private readonly Func<string, double>? _frecencyBoostProvider;
    private readonly Func<ClipboardHistoryItem, string?>? _clipboardPreviewImageResolver;
    private readonly Func<CancellationToken, Task>? _clipboardProgressiveOcrTrigger;
    private readonly string? _customWidgetsRootDataDirectory;
    private readonly object _deskBoxContentRefreshLock = new();
    private readonly object _settingsCatalogLock = new();
    private readonly object _fileWidgetShortcutCacheLock = new();
    private readonly CancellationTokenSource _deskBoxContentLifetimeCts = new();
    private DeskBoxSearchDocument[] _deskBoxContentSnapshot = [];
    private SettingsCatalogItem[]? _cachedSettingsCatalog;
    private string? _cachedSettingsCatalogCulture;
    private (string FullPath, string WidgetName, Helpers.AppRecommendationIdentity.Keys Keys)[]? _cachedFileWidgetShortcuts;
    private long _fileWidgetShortcutCacheTickMs = long.MinValue;
    private Task? _deskBoxContentRefreshTask;
    private long _deskBoxContentLastRefreshMs = long.MinValue;
    private int _deskBoxContentInitialized;
    private int _deskBoxContentDirty = 1;
    private int _deskBoxContentCacheGeneration;
    private bool _isDisposed;

    public SearchEngineService(
        SettingsService settingsService,
        LocalizationService localizationService,
        EverythingSearchService everythingSearchService,
        QuickCaptureService quickCaptureService,
        Func<CancellationToken, Task<IReadOnlyList<ClipboardHistoryItem>>>? clipboardItemsProvider = null,
        Func<string, double>? frecencyBoostProvider = null,
        Func<ClipboardHistoryItem, string?>? clipboardPreviewImageResolver = null,
        string? customWidgetsRootDataDirectory = null,
        Func<CancellationToken, Task>? clipboardProgressiveOcrTrigger = null)
    {
        _settingsService = settingsService;
        _localizationService = localizationService;
        _everythingSearchService = everythingSearchService;
        _quickCaptureService = quickCaptureService;
        _clipboardItemsProvider = clipboardItemsProvider;
        _frecencyBoostProvider = frecencyBoostProvider;
        _clipboardPreviewImageResolver = clipboardPreviewImageResolver;
        _clipboardProgressiveOcrTrigger = clipboardProgressiveOcrTrigger;
        _customWidgetsRootDataDirectory = customWidgetsRootDataDirectory;
        _quickCaptureService.Changed += OnQuickCaptureChanged;
        _localizationService.LanguageChanged += OnLanguageChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        TodoWidgetStore.StoreChanged += OnTodoStoreChanged;
        CustomWidgetDataStore.StoreChanged += OnCustomWidgetStoreChanged;
        RegisterActiveInstance(this);
    }

    public EverythingSearchService EverythingProvider => _everythingSearchService;

    public event Action? ResultsChanged;

    internal static void NotifyClipboardOcrUpdated()
    {
        SearchEngineService[] snapshot;
        lock (s_activeInstancesLock)
        {
            var alive = new List<SearchEngineService>(s_activeInstances.Count);
            for (int i = s_activeInstances.Count - 1; i >= 0; i--)
            {
                if (s_activeInstances[i].TryGetTarget(out SearchEngineService? instance) && !instance._isDisposed)
                {
                    alive.Add(instance);
                }
                else
                {
                    s_activeInstances.RemoveAt(i);
                }
            }

            snapshot = alive.ToArray();
        }

        foreach (SearchEngineService service in snapshot)
        {
            service.ResultsChanged?.Invoke();
        }
    }

    private void OnQuickCaptureChanged() => Interlocked.Exchange(ref _deskBoxContentDirty, 1);

    private void OnSettingsChanged()
    {
        InvalidateFileWidgetShortcutCache();
        Interlocked.Exchange(ref _deskBoxContentDirty, 1);
    }

    private void OnTodoStoreChanged(string storePath, string widgetId) =>
        Interlocked.Exchange(ref _deskBoxContentDirty, 1);

    private void OnCustomWidgetStoreChanged(string storePath, string widgetId) =>
        Interlocked.Exchange(ref _deskBoxContentDirty, 1);

    private void OnLanguageChanged()
    {
        lock (_settingsCatalogLock)
        {
            _cachedSettingsCatalog = null;
            _cachedSettingsCatalogCulture = null;
        }
        Interlocked.Exchange(ref _deskBoxContentDirty, 1);
    }

    public void InvalidateDeskBoxContentSnapshot()
    {
        if (!_isDisposed)
        {
            Interlocked.Exchange(ref _deskBoxContentDirty, 1);
        }
    }

    public void SetDeskBoxContentSearchEnabled(bool enabled)
    {
        if (_isDisposed)
        {
            return;
        }

        if (enabled)
        {
            Interlocked.Exchange(ref _deskBoxContentDirty, 1);
            return;
        }

        ReleaseColdHiddenCaches();
    }

    public void ReleaseColdHiddenCaches()
    {
        if (_isDisposed)
        {
            return;
        }

        Interlocked.Increment(ref _deskBoxContentCacheGeneration);
        Volatile.Write(ref _deskBoxContentSnapshot, []);
        Volatile.Write(ref _deskBoxContentInitialized, 0);
        Volatile.Write(ref _deskBoxContentDirty, 1);
        Interlocked.Exchange(ref _deskBoxContentLastRefreshMs, long.MinValue);
        lock (_settingsCatalogLock)
        {
            _cachedSettingsCatalog = null;
            _cachedSettingsCatalogCulture = null;
        }

        InvalidateFileWidgetShortcutCache();
    }

    private void InvalidateFileWidgetShortcutCache()
    {
        lock (_fileWidgetShortcutCacheLock)
        {
            _cachedFileWidgetShortcuts = null;
            _fileWidgetShortcutCacheTickMs = long.MinValue;
        }
    }

    internal static void ReleaseActiveColdHiddenCaches()
    {
        List<SearchEngineService>? targets = null;
        lock (s_activeInstancesLock)
        {
            for (int i = s_activeInstances.Count - 1; i >= 0; i--)
            {
                if (s_activeInstances[i].TryGetTarget(out SearchEngineService? instance) &&
                    !instance._isDisposed)
                {
                    (targets ??= []).Add(instance);
                }
                else
                {
                    s_activeInstances.RemoveAt(i);
                }
            }
        }

        if (targets is null)
        {
            return;
        }

        foreach (SearchEngineService instance in targets)
        {
            instance.ReleaseColdHiddenCaches();
        }
    }

    private static void RegisterActiveInstance(SearchEngineService instance)
    {
        lock (s_activeInstancesLock)
        {
            for (int i = s_activeInstances.Count - 1; i >= 0; i--)
            {
                if (!s_activeInstances[i].TryGetTarget(out SearchEngineService? existing) ||
                    existing._isDisposed)
                {
                    s_activeInstances.RemoveAt(i);
                }
            }

            s_activeInstances.Add(new WeakReference<SearchEngineService>(instance));
        }
    }

    private static void UnregisterActiveInstance(SearchEngineService instance)
    {
        lock (s_activeInstancesLock)
        {
            for (int i = s_activeInstances.Count - 1; i >= 0; i--)
            {
                if (!s_activeInstances[i].TryGetTarget(out SearchEngineService? existing) ||
                    ReferenceEquals(existing, instance) ||
                    existing._isDisposed)
                {
                    s_activeInstances.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Performs a unified search across all enabled layers.
    /// </summary>
    public async Task<SearchResponse> SearchAsync(string query, CancellationToken cancellationToken = default)
        => await SearchPageAsync(
            query,
            0,
            InitialFileResultPageSize,
            cancellationToken).ConfigureAwait(false);

    public async Task<SearchResponse> SearchPageAsync(
        string query,
        int fileResultOffset,
        int fileResultPageSize,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        int normalizedOffset = Math.Max(0, fileResultOffset);
        int normalizedPageSize = Math.Max(1, fileResultPageSize);
        ParsedSearchQuery parsed = SearchQuerySyntaxParser.Parse(query);
        string effectiveQuery = parsed.EffectiveQuery;

        var searchSlice = _settingsService.Settings.Search;
        SearchCategoryGate categoryGate = BuildCategoryGate(_settingsService.Settings);
        bool queryEverything = SearchQuerySyntaxParser.NeedsFileProvider(parsed.Scope) &&
                               !string.IsNullOrWhiteSpace(effectiveQuery) &&
                               (parsed.HasScopeFilter || categoryGate.AnyFileOrFolderEnabled);
        Task<MeasuredProviderResult<SearchFileQueryPage>> fileTask = queryEverything
            ? MeasureProviderAsync(
                "everything",
                () => _everythingSearchService.SearchPageAsync(
                    effectiveQuery,
                    normalizedOffset,
                    normalizedPageSize,
                    cancellationToken))
            : Task.FromResult(new MeasuredProviderResult<SearchFileQueryPage>(
                SearchFileQueryPage.Empty,
                0,
                null,
                "everything"));

        bool includeDeskBox = normalizedOffset == 0 &&
                              SearchQuerySyntaxParser.NeedsDeskBoxContentProvider(parsed.Scope) &&
                              (parsed.HasScopeFilter || categoryGate.AnyDeskBoxOrClipboardEnabled);
        Task<MeasuredProviderResult<IReadOnlyList<SearchResultItem>>> deskBoxTask = includeDeskBox
            ? MeasureProviderAsync(
                "deskbox-content",
                () => SearchDeskBoxAndClipboardAsync(parsed, cancellationToken))
            : Task.FromResult(new MeasuredProviderResult<IReadOnlyList<SearchResultItem>>(
                [],
                0,
                null));

        Task<MeasuredProviderResult<IReadOnlyList<SearchResultItem>>> localAppsTask =
            normalizedOffset == 0 &&
            parsed.Scope is SearchInlineScope.None or SearchInlineScope.Apps &&
            (parsed.HasScopeFilter || categoryGate.App)
                ? MeasureProviderAsync(
                    "local-apps",
                    () => Task.Run(() => SearchLocalApps(parsed, cancellationToken), cancellationToken))
                : Task.FromResult(new MeasuredProviderResult<IReadOnlyList<SearchResultItem>>(
                    [],
                    0,
                    null,
                    "local-apps"));

        IReadOnlyList<SearchResultItem> actions = normalizedOffset == 0
            ? SearchActionsAndSettings(parsed)
            : [];

        await Task.WhenAll(fileTask, deskBoxTask, localAppsTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        MeasuredProviderResult<SearchFileQueryPage> measuredFile = await fileTask.ConfigureAwait(false);
        MeasuredProviderResult<IReadOnlyList<SearchResultItem>> measuredDeskBox =
            await deskBoxTask.ConfigureAwait(false);
        MeasuredProviderResult<IReadOnlyList<SearchResultItem>> measuredLocalApps =
            await localAppsTask.ConfigureAwait(false);

        if (measuredFile.Failure is not null)
        {
            LogProviderFailure(measuredFile.Provider, measuredFile.Failure);
        }
        if (measuredDeskBox.Failure is not null)
        {
            LogProviderFailure(measuredDeskBox.Provider, measuredDeskBox.Failure);
        }
        if (measuredLocalApps.Failure is not null)
        {
            LogProviderFailure(measuredLocalApps.Provider, measuredLocalApps.Failure);
        }

        SearchFileQueryPage filePage = measuredFile.Failure is null
            ? measuredFile.Value
            : SearchFileQueryPage.Empty;
        IReadOnlyList<SearchResultItem> deskBoxResults = measuredDeskBox.Failure is null
            ? measuredDeskBox.Value
            : [];
        IReadOnlyList<SearchResultItem> localAppResults = measuredLocalApps.Failure is null
            ? measuredLocalApps.Value
            : [];

        stopwatch.Stop();
        SearchResponse response = BuildSearchResponse(
            query,
            parsed,
            filePage,
            localAppResults,
            deskBoxResults,
            actions,
            stopwatch.Elapsed);
        App.Log(
            $"[Search] Query completed chars={query.Trim().Length} " +
            $"everythingMs={measuredFile.ElapsedMilliseconds} " +
            $"deskboxMs={measuredDeskBox.ElapsedMilliseconds} " +
            $"totalMs={stopwatch.ElapsedMilliseconds} " +
            $"fileOffset={normalizedOffset}->{response.NextFileResultOffset} " +
            $"files={response.MaterializedFileResultCount}/{response.TotalFileResultCount} " +
            $"visible={response.RankedItems.Count}");
        return response;
    }

    private SearchResponse BuildSearchResponse(
        string query,
        ParsedSearchQuery parsed,
        SearchFileQueryPage filePage,
        IReadOnlyList<SearchResultItem> localAppResults,
        IReadOnlyList<SearchResultItem> deskBoxResults,
        IReadOnlyList<SearchResultItem> actions,
        TimeSpan elapsed)
    {
        IEnumerable<SearchResultItem> combined = filePage.Items
            .Concat(localAppResults)
            .Concat(deskBoxResults)
            .Concat(actions);

        if (parsed.HasScopeFilter)
        {
            combined = combined.Where(item => SearchQuerySyntaxParser.MatchesScope(item, parsed.Scope));
        }
        else
        {
            SearchCategoryGate categoryGate = BuildCategoryGate(_settingsService.Settings);
            combined = combined.Where(item => IsItemAllowedByCategoryGate(item, in categoryGate));
        }

        string rankQuery = !string.IsNullOrWhiteSpace(parsed.EffectiveQuery)
            ? parsed.EffectiveQuery
            : query.Trim();

        IReadOnlyList<SearchResultItem> rankedItems = SearchResultRanker.MergeAndRank(
            combined,
            rankQuery,
            int.MaxValue,
            _frecencyBoostProvider);

        bool hasHighPriorityTopHit = rankedItems.Any(item => item.RelevanceScore >= 10000);
        int localMatchCount = rankedItems.Count;

        if (parsed.Scope == SearchInlineScope.None &&
            string.IsNullOrEmpty(parsed.QuickTodoText) &&
            string.IsNullOrEmpty(parsed.QuickNoteText) &&
            !parsed.IsQuickTodoIntent &&
            !parsed.IsQuickNoteIntent &&
            !string.IsNullOrWhiteSpace(parsed.EffectiveQuery) &&
            !SearchQuerySyntaxParser.LooksLikeFileSystemPath(parsed.EffectiveQuery) &&
            !hasHighPriorityTopHit)
        {
            rankedItems = AppendInlineQuickCreateItems(rankedItems, parsed.EffectiveQuery, localMatchCount);
        }

        if (_settingsService.Settings.Search.SearchIncludeWebFallback &&
            parsed.Scope == SearchInlineScope.None &&
            SearchWebAndUrlEvaluator.ShouldOfferFallbackWebSearch(parsed.EffectiveQuery) &&
            localMatchCount <= 6 &&
            !hasHighPriorityTopHit)
        {
            SearchResultItem fallbackWebItem = CreateFallbackWebSearchItem(parsed.EffectiveQuery);
            var expanded = new List<SearchResultItem>(rankedItems.Count + 1);
            expanded.AddRange(rankedItems);
            expanded.Add(fallbackWebItem);
            rankedItems = expanded;
        }

        IReadOnlyList<SearchResultGroup> groups = BuildGroups(rankedItems);
        int materializedFileResults = rankedItems.Count(item =>
            item.Kind is SearchResultKind.File or SearchResultKind.Folder);
        int nonFileResults = rankedItems.Count - materializedFileResults;
        int effectiveTotalFiles = parsed.HasScopeFilter &&
                                  parsed.Scope is not (SearchInlineScope.None or SearchInlineScope.Files)
            ? materializedFileResults
            : Math.Max(materializedFileResults, filePage.TotalMatchedCount);

        return new SearchResponse
        {
            Query = query,
            RankedItems = rankedItems,
            Groups = groups,
            TotalResultCount = (int)Math.Min(
                int.MaxValue,
                (long)effectiveTotalFiles + nonFileResults),
            MaterializedFileResultCount = materializedFileResults,
            TotalFileResultCount = effectiveTotalFiles,
            NextFileResultOffset = filePage.NextOffset,
            HasMoreResults = SearchQuerySyntaxParser.NeedsFileProvider(parsed.Scope) &&
                             filePage.NextOffset < filePage.TotalMatchedCount,
            Elapsed = elapsed,
            IsComplete = true,
            FileProviderState = _everythingSearchService.CurrentSnapshot.State
        };
    }

    private static async Task<MeasuredProviderResult<T>> MeasureProviderAsync<T>(
        string provider,
        Func<Task<T>> operation)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            T value = await operation().ConfigureAwait(false);
            stopwatch.Stop();
            return new MeasuredProviderResult<T>(
                value,
                stopwatch.ElapsedMilliseconds,
                null,
                provider);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new MeasuredProviderResult<T>(
                default!,
                stopwatch.ElapsedMilliseconds,
                ex,
                provider);
        }
    }

    private static void LogProviderFailure(string provider, Exception ex)
    {
        App.Log($"[Search] Provider '{provider}' failed; returning partial results: {ex}");
    }

    private readonly record struct MeasuredProviderResult<T>(
        T Value,
        long ElapsedMilliseconds,
        Exception? Failure,
        string Provider = "deskbox-content");

    private readonly record struct SearchCategoryGate(
        bool File,
        bool Folder,
        bool Image,
        bool Document,
        bool Video,
        bool Music,
        bool Archive,
        bool App,
        bool Settings,
        bool Todo,
        bool Note,
        bool Clipboard,
        bool Widget,
        bool Command)
    {
        public bool AnyFileOrFolderEnabled =>
            File || Folder || Image || Document || Video || Music || Archive || App;

        public bool AnyDeskBoxOrClipboardEnabled =>
            Todo || Note || Widget || Clipboard;
    }

    private static SearchCategoryGate BuildCategoryGate(AppSettings appSettings)
    {
        SearchSettingsSlice search = appSettings.Search;
        IReadOnlyList<SearchCategoryEntry> entries =
            SearchSettingsSlice.ParseCategoryLayout(search.SearchCategoryLayout);

        bool file = true;
        bool folder = true;
        bool image = true;
        bool document = true;
        bool video = true;
        bool music = true;
        bool archive = true;
        bool app = true;
        bool settings = true;
        bool todo = true;
        bool note = true;
        bool clipboard = true;
        bool widget = true;
        bool command = true;

        foreach (SearchCategoryEntry entry in entries)
        {
            switch (entry.Id)
            {
                case SearchSettingsSlice.CategoryFile: file = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryFolder: folder = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryImage: image = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryDocument: document = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryVideo: video = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryMusic: music = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryArchive: archive = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryApp: app = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategorySettings: settings = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryTodo: todo = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryNote: note = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryClipboard: clipboard = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryWidget: widget = entry.SearchEnabled; break;
                case SearchSettingsSlice.CategoryCommand: command = entry.SearchEnabled; break;
            }
        }

        return new SearchCategoryGate(
            File: file,
            Folder: folder,
            Image: image,
            Document: document,
            Video: video,
            Music: music,
            Archive: archive,
            App: app,
            Settings: settings,
            Todo: todo && search.SearchIncludeDeskBoxContent && SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryTodo),
            Note: note && search.SearchIncludeDeskBoxContent && SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryNote),
            Clipboard: clipboard && search.SearchIncludeClipboard && SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, SearchSettingsSlice.CategoryClipboard),
            Widget: widget && search.SearchIncludeDeskBoxContent,
            Command: command);
    }

    private static bool IsItemAllowedByCategoryGate(SearchResultItem item, in SearchCategoryGate gate)
    {
        switch (item.Kind)
        {
            case SearchResultKind.Folder:
                return gate.Folder;

            case SearchResultKind.File:
                return FileCategoryHelper.Categorize(item.Title) switch
                {
                    FileCategory.App => gate.App,
                    FileCategory.Image => gate.Image,
                    FileCategory.Document => gate.Document,
                    FileCategory.Video => gate.Video,
                    FileCategory.Music => gate.Music,
                    FileCategory.Archive => gate.Archive,
                    _ => gate.File
                };

            case SearchResultKind.Todo:
                return gate.Todo;

            case SearchResultKind.QuickCapture:
                return gate.Note;

            case SearchResultKind.Clipboard:
                return gate.Clipboard;

            case SearchResultKind.CustomWidget:
                return gate.Widget;

            case SearchResultKind.Action:
                if (SearchSettingsSlice.IsSettingsActionItem(item))
                {
                    return gate.Settings;
                }

                string actionId = item.ActionId ?? string.Empty;
                if (actionId.StartsWith("copy-calc:", StringComparison.Ordinal) ||
                    actionId.StartsWith(SearchWebAndUrlEvaluator.OpenUrlActionPrefix, StringComparison.Ordinal) ||
                    actionId.StartsWith(SearchWebAndUrlEvaluator.WebSearchActionPrefix, StringComparison.Ordinal) ||
                    actionId.StartsWith("quick-todo", StringComparison.Ordinal) ||
                    actionId.StartsWith("quick-note", StringComparison.Ordinal))
                {
                    return true;
                }

                return gate.Command;

            default:
                return true;
        }
    }

    /// <summary>
    /// Gets recommendations for the empty-state view.
    /// </summary>
    public async Task<IReadOnlyList<SearchRecommendationItem>> GetRecommendationsAsync(
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(
            () => BuildApplicationRecommendations(cancellationToken),
            cancellationToken);
    }

    private const long StartMenuShortcutCacheTtlMilliseconds = 180_000;
    private const long FileWidgetShortcutCacheTtlMilliseconds = 30_000;
    private static readonly object s_startMenuShortcutCacheLock = new();
    private static long s_startMenuShortcutCacheTickMs = long.MinValue;
    private static (string FullPath, Helpers.AppRecommendationIdentity.Keys Keys)[] s_startMenuShortcutCache = [];

    private (string FullPath, string WidgetName, Helpers.AppRecommendationIdentity.Keys Keys)[] GetOrScanFileWidgetShortcuts(
        CancellationToken cancellationToken)
    {
        long nowTick = Environment.TickCount64;
        lock (_fileWidgetShortcutCacheLock)
        {
            if (_cachedFileWidgetShortcuts is { } cached &&
                nowTick - _fileWidgetShortcutCacheTickMs < FileWidgetShortcutCacheTtlMilliseconds)
            {
                return cached;
            }
        }

        var scanned = new List<(string FullPath, string WidgetName, Helpers.AppRecommendationIdentity.Keys Keys)>();
        var deduplicator = new Helpers.AppRecommendationDeduplicator();

        void TryCollectShortcut(string path, string widgetName)
        {
            if (cancellationToken.IsCancellationRequested ||
                !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path))
            {
                return;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch
            {
                return;
            }

            string fileName = Path.GetFileName(fullPath);
            if (!deduplicator.TryAcceptWithKeys(
                    fullPath,
                    fileName,
                    precomputedKeys: null,
                    out Helpers.AppRecommendationIdentity.Keys keys,
                    out _))
            {
                return;
            }

            scanned.Add((fullPath, widgetName, keys));
        }

        foreach (var widget in _settingsService.Settings.WidgetLayout.Widgets
                     .Where(widget => widget.WidgetKind == WidgetKind.File && !widget.IsDisabled))
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var item in widget.Items.OrderBy(item => item.SortOrder))
            {
                TryCollectShortcut(item.Path, widget.Name);
            }

            if (!string.IsNullOrWhiteSpace(widget.MappedFolderPath))
            {
                foreach (string shortcut in EnumerateShortcutFilesSafely(
                             widget.MappedFolderPath, recursive: false, cancellationToken))
                {
                    TryCollectShortcut(shortcut, widget.Name);
                }
            }
        }

        var snapshot = scanned.ToArray();
        if (!cancellationToken.IsCancellationRequested)
        {
            lock (_fileWidgetShortcutCacheLock)
            {
                _cachedFileWidgetShortcuts = snapshot;
                _fileWidgetShortcutCacheTickMs = Environment.TickCount64;
            }
        }

        return snapshot;
    }

    private IReadOnlyList<SearchResultItem> SearchLocalApps(
        ParsedSearchQuery parsed,
        CancellationToken cancellationToken)
    {
        bool listAllInAppScope = parsed.Scope == SearchInlineScope.Apps &&
                                 string.IsNullOrWhiteSpace(parsed.EffectiveQuery);
        if (!listAllInAppScope && string.IsNullOrWhiteSpace(parsed.EffectiveQuery))
        {
            return [];
        }

        IReadOnlyList<SearchRecommendationItem> candidates = BuildApplicationRecommendations(cancellationToken);
        var results = new List<SearchResultItem>();
        int rankOrdinal = 0;

        foreach (SearchRecommendationItem candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidate.DetailPath))
            {
                continue;
            }

            string appName = Path.GetFileNameWithoutExtension(candidate.Title);
            double relevance;
            if (listAllInAppScope)
            {
                relevance = Math.Max(30, 88 - rankOrdinal);
                rankOrdinal++;
            }
            else
            {
                int matchScore = SettingsSearchMatcher.GetScore(
                    parsed.EffectiveQuery,
                    appName,
                    candidate.Subtitle ?? string.Empty,
                    candidate.Title);
                if (matchScore == SettingsSearchMatcher.NoMatch)
                {
                    continue;
                }

                relevance = SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(matchScore) + 4;
            }

            results.Add(new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = candidate.Title,
                Subtitle = candidate.Subtitle ?? Path.GetDirectoryName(candidate.DetailPath),
                DetailPath = candidate.DetailPath,
                RelevanceScore = relevance
            });
        }

        return results;
    }

    private IReadOnlyList<SearchRecommendationItem> BuildApplicationRecommendations(
        CancellationToken cancellationToken)
    {
        var recommendations = new List<SearchRecommendationItem>();
        var deduplicator = new Helpers.AppRecommendationDeduplicator();

        void AddShortcut(
            string path,
            string subtitle,
            Helpers.AppRecommendationIdentity.Keys? precomputedKeys = null,
            bool skipExistsCheck = false)
        {
            if (cancellationToken.IsCancellationRequested ||
                !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!skipExistsCheck && !File.Exists(path))
            {
                return;
            }

            string fullPath;
            if (skipExistsCheck)
            {
                fullPath = path;
            }
            else
            {
                try
                {
                    fullPath = Path.GetFullPath(path);
                }
                catch
                {
                    return;
                }
            }

            string fileName = Path.GetFileName(fullPath);
            if (!deduplicator.TryAcceptWithKeys(
                    fullPath,
                    fileName,
                    precomputedKeys,
                    out Helpers.AppRecommendationIdentity.Keys resolvedKeys,
                    out _))
            {
                return;
            }

            recommendations.Add(new SearchRecommendationItem
            {
                Kind = SearchResultKind.File,
                Title = fileName,
                Subtitle = subtitle,
                DetailPath = fullPath,
                ResolvedIdentityKeys = resolvedKeys
            });
        }

        // The user's widgets are an explicit curation signal, so every shortcut shown
        // by an enabled file widget comes before generic Start menu applications.
        foreach (var entry in GetOrScanFileWidgetShortcuts(cancellationToken))
        {
            AddShortcut(
                entry.FullPath,
                entry.WidgetName,
                precomputedKeys: entry.Keys,
                skipExistsCheck: true);
        }

        string startMenuLabel = _localizationService.T("Search.Recommend.StartMenu");
        const int MaxStartMenuApps = 40;
        int startMenuCount = 0;
        foreach (var entry in GetOrScanStartMenuShortcuts(cancellationToken))
        {
            int before = recommendations.Count;
            AddShortcut(
                entry.FullPath,
                startMenuLabel,
                precomputedKeys: entry.Keys,
                skipExistsCheck: true);
            if (recommendations.Count > before && ++startMenuCount >= MaxStartMenuApps)
            {
                return recommendations;
            }
        }

        return recommendations;
    }

    private static (string FullPath, Helpers.AppRecommendationIdentity.Keys Keys)[] GetOrScanStartMenuShortcuts(
        CancellationToken cancellationToken)
    {
        long nowTick = Environment.TickCount64;
        lock (s_startMenuShortcutCacheLock)
        {
            if (s_startMenuShortcutCache.Length > 0 &&
                nowTick - s_startMenuShortcutCacheTickMs < StartMenuShortcutCacheTtlMilliseconds)
            {
                return s_startMenuShortcutCache;
            }
        }

        string[] startMenuRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        ];

        var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduplicator = new Helpers.AppRecommendationDeduplicator();
        var scanned = new List<(string FullPath, Helpers.AppRecommendationIdentity.Keys Keys)>(64);
        const int MaxCachedStartMenuCandidates = 72;

        foreach (string root in startMenuRoots
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (string shortcut in EnumerateShortcutFilesSafely(
                         root,
                         recursive: true,
                         cancellationToken,
                         visitedDirectories)
                     .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return scanned.ToArray();
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(shortcut);
                }
                catch
                {
                    continue;
                }

                string fileName = Path.GetFileName(fullPath);
                if (!deduplicator.TryAcceptWithKeys(
                        fullPath,
                        fileName,
                        precomputedKeys: null,
                        out Helpers.AppRecommendationIdentity.Keys keys,
                        out _))
                {
                    continue;
                }

                scanned.Add((fullPath, keys));
                if (scanned.Count >= MaxCachedStartMenuCandidates)
                {
                    break;
                }
            }

            if (scanned.Count >= MaxCachedStartMenuCandidates)
            {
                break;
            }
        }

        var snapshot = scanned.ToArray();
        if (!cancellationToken.IsCancellationRequested && snapshot.Length > 0)
        {
            lock (s_startMenuShortcutCacheLock)
            {
                s_startMenuShortcutCache = snapshot;
                s_startMenuShortcutCacheTickMs = Environment.TickCount64;
            }
        }

        return snapshot;
    }

    private static IEnumerable<string> EnumerateShortcutFilesSafely(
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

    private async Task<IReadOnlyList<SearchResultItem>> SearchDeskBoxAndClipboardAsync(
        ParsedSearchQuery parsed,
        CancellationToken cancellationToken)
    {
        var combined = new List<SearchResultItem>();

        var searchSlice = _settingsService.Settings.Search;
        if ((searchSlice.SearchIncludeDeskBoxContent || parsed.HasScopeFilter) &&
            parsed.Scope is SearchInlineScope.None or SearchInlineScope.Todos or SearchInlineScope.Notes or SearchInlineScope.Widgets)
        {
            bool initialized = Volatile.Read(ref _deskBoxContentInitialized) != 0;
            if (!initialized || Volatile.Read(ref _deskBoxContentDirty) != 0)
            {
                await EnsureDeskBoxContentSnapshotAsync(
                        forceRefresh: true,
                        cancellationToken,
                        ignoreMasterToggle: parsed.HasScopeFilter)
                    .ConfigureAwait(false);
            }

            DeskBoxSearchDocument[] snapshot = Volatile.Read(ref _deskBoxContentSnapshot);
            IReadOnlyList<SearchResultItem> docHits = await Task.Run(
                    () => SearchDeskBoxContentSnapshot(snapshot, parsed, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            combined.AddRange(docHits);
        }

        if (_clipboardItemsProvider is not null &&
            (parsed.Scope == SearchInlineScope.Clipboard ||
             (parsed.Scope == SearchInlineScope.None && searchSlice.SearchIncludeClipboard)))
        {
            IReadOnlyList<ClipboardHistoryItem> clipItems =
                await _clipboardItemsProvider(cancellationToken).ConfigureAwait(false);
            if (clipItems.Count > 0)
            {
                if ((parsed.Scope == SearchInlineScope.Clipboard ||
                     (parsed.Scope == SearchInlineScope.None &&
                      searchSlice.SearchIncludeClipboard &&
                      parsed.EffectiveQuery.Trim().Length >= 2)) &&
                    !string.IsNullOrWhiteSpace(parsed.EffectiveQuery) &&
                    ClipboardOcrService.IsSupported &&
                    _clipboardProgressiveOcrTrigger is not null &&
                    clipItems.Any(static item =>
                        !item.IsSensitive &&
                        !item.OcrAttempted &&
                        string.IsNullOrWhiteSpace(item.OcrText) &&
                        (item.Kind == ClipboardItemKind.Image || ClipboardClassifier.IsSinglePreviewableImageFile(item))))
                {
                    _ = _clipboardProgressiveOcrTrigger(cancellationToken);
                }

                combined.AddRange(SearchClipboardItems(clipItems, parsed, cancellationToken));
            }
        }

        return combined;
    }

    private IReadOnlyList<SearchResultItem> SearchClipboardItems(
        IReadOnlyList<ClipboardHistoryItem> clipItems,
        ParsedSearchQuery parsed,
        CancellationToken cancellationToken)
    {
        string effectiveQuery = parsed.EffectiveQuery;
        bool browseMode = parsed.Scope == SearchInlineScope.Clipboard &&
                          string.IsNullOrWhiteSpace(effectiveQuery);
        if (!browseMode && string.IsNullOrWhiteSpace(effectiveQuery))
        {
            return [];
        }

        string clipboardLabel = _localizationService.T("Search.Type.Clipboard");
        string imageTypeLabel = _localizationService.T("Search.Type.Image");
        var results = new List<SearchResultItem>();
        const int MaxClipboardHits = 24;

        foreach (ClipboardHistoryItem clip in clipItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string cleanAppName = ClipboardClassifier.NormalizeFriendlyAppDisplayName(clip.SourceAppName);
            string subtitle = !string.IsNullOrWhiteSpace(cleanAppName)
                ? $"{clipboardLabel} · {cleanAppName}"
                : clipboardLabel;
            if (!string.IsNullOrWhiteSpace(clip.Note))
            {
                subtitle = $"{subtitle} · {clip.Note}";
            }

            string displayTitle;
            string glyph;
            double score;

            if (browseMode)
            {
                (displayTitle, glyph) = FormatClipboardDisplayTitleAndGlyph(
                    clip,
                    imageTypeLabel,
                    checkSecretHeuristics: true);
                if (string.IsNullOrWhiteSpace(displayTitle))
                {
                    continue;
                }

                score = (clip.IsPinned ? 88 : 72) - Math.Min(30, results.Count);
            }
            else if (clip.IsSensitive)
            {
                (displayTitle, glyph) = FormatClipboardDisplayTitleAndGlyph(
                    clip,
                    imageTypeLabel,
                    checkSecretHeuristics: false);
                if (string.IsNullOrWhiteSpace(displayTitle))
                {
                    continue;
                }

                int matchScore = SettingsSearchMatcher.GetScore(
                    effectiveQuery,
                    displayTitle,
                    subtitle,
                    clip.Note ?? string.Empty);
                if (matchScore == SettingsSearchMatcher.NoMatch)
                {
                    continue;
                }

                score = SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(matchScore);
                if (clip.IsPinned)
                {
                    score += 6;
                }
            }
            else
            {
                (string prelimTitle, string prelimGlyph) = FormatClipboardDisplayTitleAndGlyph(
                    clip,
                    imageTypeLabel,
                    checkSecretHeuristics: false);
                if (string.IsNullOrWhiteSpace(prelimTitle))
                {
                    continue;
                }

                string keywords = string.IsNullOrEmpty(clip.UrlTitle)
                    ? (clip.Summary ?? string.Empty)
                    : string.IsNullOrEmpty(clip.Summary)
                        ? clip.UrlTitle
                        : string.Concat(clip.Summary, " ", clip.UrlTitle);

                int matchScore = SettingsSearchMatcher.GetScore(
                    effectiveQuery,
                    prelimTitle,
                    subtitle,
                    keywords);
                bool bodyMatched = matchScore == SettingsSearchMatcher.NoMatch &&
                                   ClipboardSearchableBodyContains(clip, effectiveQuery);

                if (matchScore == SettingsSearchMatcher.NoMatch &&
                    !bodyMatched &&
                    effectiveQuery.AsSpan().IndexOfAny('•', '*') < 0)
                {
                    continue;
                }

                if (clip.Kind is ClipboardItemKind.Image or ClipboardItemKind.Files)
                {
                    displayTitle = prelimTitle;
                    glyph = prelimGlyph;
                }
                else
                {
                    (displayTitle, glyph) = FormatClipboardDisplayTitleAndGlyph(
                        clip,
                        imageTypeLabel,
                        checkSecretHeuristics: true);
                    if (string.IsNullOrWhiteSpace(displayTitle))
                    {
                        continue;
                    }

                    if (!string.Equals(displayTitle, prelimTitle, StringComparison.Ordinal))
                    {
                        matchScore = SettingsSearchMatcher.GetScore(
                            effectiveQuery,
                            displayTitle,
                            subtitle,
                            keywords);
                        bodyMatched = matchScore == SettingsSearchMatcher.NoMatch &&
                                      ClipboardSearchableBodyContains(clip, effectiveQuery);
                    }
                }

                if (matchScore != SettingsSearchMatcher.NoMatch)
                {
                    score = SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(matchScore);
                }
                else if (bodyMatched)
                {
                    score = 44;
                }
                else
                {
                    continue;
                }

                if (clip.IsPinned)
                {
                    score += 6;
                }
            }

            (string? clipPreviewText, string? clipPreviewImage, int? clipChars, int? clipLines, string? clipDetailPath) =
                BuildClipboardPreviewMetadata(clip);

            results.Add(new SearchResultItem
            {
                Kind = SearchResultKind.Clipboard,
                Title = displayTitle,
                Subtitle = subtitle,
                DetailPath = clipDetailPath,
                ClipboardItemId = clip.Id,
                ActionId = $"clipboard-copy:{clip.Id}",
                Glyph = glyph,
                ModifiedAt = new DateTimeOffset(clip.LastUsedAtUtc, TimeSpan.Zero),
                RelevanceScore = Math.Max(1, score),
                PreviewText = clipPreviewText,
                PreviewImagePath = clipPreviewImage,
                PreviewSourceApp = cleanAppName,
                PreviewCharCount = clipChars,
                PreviewLineCount = clipLines
            });

            if (results.Count >= MaxClipboardHits)
            {
                break;
            }
        }

        return results;
    }

    private static bool ClipboardSearchableBodyContains(ClipboardHistoryItem clip, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        string foldedQuery = SettingsSearchMatcher.FoldTurkishI(query);
        ReadOnlySpan<char> querySpan = foldedQuery.AsSpan();
        ReadOnlySpan<char> primary = SettingsSearchMatcher.FoldTurkishI(clip.TextContent ?? clip.Summary ?? string.Empty).AsSpan();
        if (!primary.IsEmpty && primary.Contains(querySpan, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> urlTitle = SettingsSearchMatcher.FoldTurkishI(clip.UrlTitle ?? string.Empty).AsSpan();
        if (!urlTitle.IsEmpty && urlTitle.Contains(querySpan, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> note = SettingsSearchMatcher.FoldTurkishI(clip.Note ?? string.Empty).AsSpan();
        if (!note.IsEmpty && note.Contains(querySpan, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> ocrText = !clip.IsSensitive && !string.IsNullOrEmpty(clip.OcrText)
            ? SettingsSearchMatcher.FoldTurkishI(clip.OcrText).AsSpan()
            : ReadOnlySpan<char>.Empty;
        if (!ocrText.IsEmpty && ocrText.Contains(querySpan, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (querySpan.IndexOf(' ') < 0)
        {
            return false;
        }

        // Preserve cross-field space-separated matching without concatenating large TextContent onto LOH.
        int windowLen = Math.Max(1, querySpan.Length - 1);
        ReadOnlySpan<char> primaryTail = primary.Length > windowLen ? primary[^windowLen..] : primary;
        ReadOnlySpan<char> ocrTail = ocrText.Length > windowLen ? ocrText[^windowLen..] : ocrText;
        int joinLen = primaryTail.Length + 1 + urlTitle.Length + 1 + note.Length + (ocrTail.IsEmpty ? 0 : 1 + ocrTail.Length);
        if (joinLen <= 512)
        {
            Span<char> joinBuf = stackalloc char[joinLen];
            int pos = 0;
            primaryTail.CopyTo(joinBuf[pos..]);
            pos += primaryTail.Length;
            joinBuf[pos++] = ' ';
            urlTitle.CopyTo(joinBuf[pos..]);
            pos += urlTitle.Length;
            joinBuf[pos++] = ' ';
            note.CopyTo(joinBuf[pos..]);
            pos += note.Length;
            if (!ocrTail.IsEmpty)
            {
                joinBuf[pos++] = ' ';
                ocrTail.CopyTo(joinBuf[pos..]);
            }
            return joinBuf.Contains(querySpan, StringComparison.OrdinalIgnoreCase);
        }

        int totalLen = joinLen;
        char[] rented = System.Buffers.ArrayPool<char>.Shared.Rent(totalLen);
        try
        {
            Span<char> joinSpan = rented.AsSpan(0, totalLen);
            int pos = 0;
            primaryTail.CopyTo(joinSpan[pos..]);
            pos += primaryTail.Length;
            joinSpan[pos++] = ' ';
            urlTitle.CopyTo(joinSpan[pos..]);
            pos += urlTitle.Length;
            joinSpan[pos++] = ' ';
            note.CopyTo(joinSpan[pos..]);
            pos += note.Length;
            if (!ocrTail.IsEmpty)
            {
                joinSpan[pos++] = ' ';
                ocrTail.CopyTo(joinSpan[pos..]);
            }
            return joinSpan.Contains(querySpan, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static (string Title, string Glyph) FormatClipboardDisplayTitleAndGlyph(
        ClipboardHistoryItem clip,
        string imageTypeLabel,
        bool checkSecretHeuristics = true)
    {
        switch (clip.Kind)
        {
            case ClipboardItemKind.Image:
            {
                string dims = clip.ImageWidth > 0 && clip.ImageHeight > 0
                    ? $" ({clip.ImageWidth}×{clip.ImageHeight})"
                    : string.Empty;
                return ($"{imageTypeLabel}{dims}", "\uE8B9");
            }

            case ClipboardItemKind.Files:
            {
                if (clip.FilePaths.Count == 0)
                {
                    return (TruncateText(clip.Summary, 80), "\uE8E5");
                }

                string firstName = Path.GetFileName(clip.FilePaths[0].TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(firstName))
                {
                    firstName = clip.FilePaths[0];
                }

                string suffix = clip.FilePaths.Count > 1 ? $" (+{clip.FilePaths.Count - 1})" : string.Empty;
                return ($"{firstName}{suffix}", "\uE8E5");
            }

            default:
            {
                string raw = !string.IsNullOrWhiteSpace(clip.Summary)
                    ? clip.Summary
                    : (clip.TextContent ?? string.Empty);
                bool mustMask = clip.IsSensitive;
                if (!mustMask && checkSecretHeuristics && raw.Length > 0)
                {
                    string probe = raw.Length > 8192 ? raw[..8192] : raw;
                    mustMask = ClipboardClassifier.IsHighConfidenceSecret(probe);
                }

                string safeText = mustMask
                    ? ClipboardClassifier.MaskSecretForDisplay(raw.Length > 8192 ? raw[..8192] : raw)
                    : raw;
                string glyph = clip.SubKind switch
                {
                    ClipboardTextSubKind.Url => "\uE71B",
                    ClipboardTextSubKind.Color => "\uE790",
                    ClipboardTextSubKind.Path => "\uE8B7",
                    ClipboardTextSubKind.Code => "\uE943",
                    _ => "\uE77F"
                };
                string preferredTitle = !mustMask && clip.SubKind == ClipboardTextSubKind.Url && !string.IsNullOrWhiteSpace(clip.UrlTitle)
                    ? clip.UrlTitle
                    : safeText;
                return (TruncateText(preferredTitle, 80), glyph);
            }
        }
    }

    private (string? PreviewText, string? PreviewImagePath, int? CharCount, int? LineCount, string? DetailPath)
        BuildClipboardPreviewMetadata(ClipboardHistoryItem clip)
    {
        switch (clip.Kind)
        {
            case ClipboardItemKind.Image:
            {
                string? dims = clip.ImageWidth > 0 && clip.ImageHeight > 0
                    ? $"{clip.ImageWidth} × {clip.ImageHeight} px"
                    : null;
                string? thumbPath = clip.IsSensitive ? null : _clipboardPreviewImageResolver?.Invoke(clip);
                return (dims, thumbPath, null, null, thumbPath);
            }

            case ClipboardItemKind.Files:
            {
                string? joined = clip.FilePaths.Count > 0
                    ? string.Join(Environment.NewLine, clip.FilePaths.Take(10))
                    : clip.Summary;
                return (joined, null, null, clip.FilePaths.Count > 0 ? clip.FilePaths.Count : null, clip.FilePaths.FirstOrDefault());
            }

            default:
            {
                string body = !string.IsNullOrWhiteSpace(clip.TextContent)
                    ? clip.TextContent
                    : (clip.Summary ?? string.Empty);
                bool mustMask = clip.IsSensitive ||
                                (body.Length > 0 && ClipboardClassifier.IsHighConfidenceSecret(body.Length > 8192 ? body[..8192] : body));
                string safePreview = mustMask
                    ? ClipboardClassifier.MaskSecretForDisplay(body.Length > 8192 ? body[..8192] : body)
                    : (body.Length > 1200 ? string.Concat(body.AsSpan(0, 1200), "…") : body);
                int? chars = clip.CharCount > 0 ? clip.CharCount : (body.Length > 0 ? body.Length : null);
                int? lines = clip.LineCount > 0 ? clip.LineCount : (body.Length > 0 ? CountTextLines(body) : null);
                string? target = !mustMask && (clip.SubKind is ClipboardTextSubKind.Url or ClipboardTextSubKind.Path)
                    ? clip.Summary
                    : null;
                return (safePreview, null, chars, lines, target);
            }
        }
    }

    private static int CountTextLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private IReadOnlyList<SearchResultItem> AppendInlineQuickCreateItems(
        IReadOnlyList<SearchResultItem> rankedItems,
        string effectiveQuery,
        int localMatchCount)
    {
        var searchSettings = _settingsService.Settings.Search;
        string displayMode = (searchSettings.SearchQuickCreateDisplayMode ?? "always").Trim().ToLowerInvariant();
        if (displayMode == "prefix" || (displayMode == "fallback" && localMatchCount > 0))
        {
            return rankedItems;
        }

        bool canTodo = CanOfferTodoQuickCreate(isExplicitPrefix: false);
        bool canNote = CanOfferNoteQuickCreate(isExplicitPrefix: false);
        if (!canTodo && !canNote)
        {
            return rankedItems;
        }

        string trimmedText = effectiveQuery.Trim();
        if (trimmedText.Length == 0)
        {
            return rankedItems;
        }

        bool noteFirst = string.Equals(
            searchSettings.SearchQuickCreateDefaultTarget,
            "note",
            StringComparison.OrdinalIgnoreCase);

        var expanded = new List<SearchResultItem>(rankedItems.Count + 2);
        expanded.AddRange(rankedItems);

        if (noteFirst)
        {
            if (canNote)
            {
                expanded.Add(CreateQuickNoteActionItem(trimmedText, relevanceScore: 0.45, isFallback: false));
            }
            if (canTodo)
            {
                expanded.Add(CreateQuickTodoActionItem(trimmedText, relevanceScore: 0.40, isFallback: false));
            }
        }
        else
        {
            if (canTodo)
            {
                expanded.Add(CreateQuickTodoActionItem(trimmedText, relevanceScore: 0.45, isFallback: false));
            }
            if (canNote)
            {
                expanded.Add(CreateQuickNoteActionItem(trimmedText, relevanceScore: 0.40, isFallback: false));
            }
        }

        return expanded;
    }

    private bool CanOfferTodoQuickCreate(bool isExplicitPrefix)
    {
        AppSettings settings = _settingsService.Settings;
        if (!settings.Search.SearchQuickCreateTodoEnabled)
        {
            return false;
        }

        if (FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Todo))
        {
            return true;
        }

        return isExplicitPrefix &&
               !settings.FeatureWidgetEnabledStates.ContainsKey(nameof(WidgetKind.Todo));
    }

    private bool CanOfferNoteQuickCreate(bool isExplicitPrefix)
    {
        AppSettings settings = _settingsService.Settings;
        if (!settings.Search.SearchQuickCreateNoteEnabled)
        {
            return false;
        }

        if (FeatureWidgetSettings.IsEnabled(settings, WidgetKind.QuickCapture))
        {
            return true;
        }

        return isExplicitPrefix &&
               !settings.FeatureWidgetEnabledStates.ContainsKey(nameof(WidgetKind.QuickCapture));
    }

    private SearchResultItem CreateQuickTodoActionItem(
        string todoText,
        double relevanceScore,
        bool isFallback)
    {
        string displayTodo = TruncateText(todoText, 80);
        string template = _localizationService.T("Search.QuickTodo.Format");
        string title = string.IsNullOrWhiteSpace(template) ||
                       string.Equals(template, "Search.QuickTodo.Format", StringComparison.Ordinal)
            ? $"Add to-do: {displayTodo}"
            : string.Format(template, displayTodo);

        string typeLabel = _localizationService.T("Search.Type.Todo");
        string hint = _localizationService.T("Search.QuickCreate.TodoSubtitleHint");
        string subtitle = !string.IsNullOrWhiteSpace(hint) &&
                          !string.Equals(hint, "Search.QuickCreate.TodoSubtitleHint", StringComparison.Ordinal)
            ? $"{typeLabel} · {hint}"
            : typeLabel;

        return new SearchResultItem
        {
            Kind = SearchResultKind.Action,
            Title = title,
            Subtitle = subtitle,
            ActionId = $"quick-todo:{todoText}",
            Glyph = "\uE9D5",
            RelevanceScore = relevanceScore,
            IsFallback = isFallback,
            PreviewText = todoText,
            PreviewCharCount = todoText.Length,
            PreviewLineCount = CountTextLines(todoText)
        };
    }

    private SearchResultItem CreateQuickNoteActionItem(
        string noteText,
        double relevanceScore,
        bool isFallback)
    {
        string displayNote = TruncateText(noteText, 80);
        string template = _localizationService.T("QuickCapture.SearchQuickSaveFormat");
        string title = string.IsNullOrWhiteSpace(template) ||
                       string.Equals(template, "QuickCapture.SearchQuickSaveFormat", StringComparison.Ordinal)
            ? $"Save to Quick Capture: {displayNote}"
            : string.Format(template, displayNote);

        string typeLabel = _localizationService.T("QuickCapture.Name");
        string hint = _localizationService.T("Search.QuickCreate.NoteSubtitleHint");
        string subtitle = !string.IsNullOrWhiteSpace(hint) &&
                          !string.Equals(hint, "Search.QuickCreate.NoteSubtitleHint", StringComparison.Ordinal)
            ? $"{typeLabel} · {hint}"
            : typeLabel;

        return new SearchResultItem
        {
            Kind = SearchResultKind.Action,
            Title = title,
            Subtitle = subtitle,
            ActionId = $"quick-note:{noteText}",
            Glyph = "\uE70F",
            RelevanceScore = relevanceScore,
            IsFallback = isFallback,
            PreviewText = noteText,
            PreviewCharCount = noteText.Length,
            PreviewLineCount = CountTextLines(noteText)
        };
    }

    private SearchResultItem CreateFallbackWebSearchItem(string query)
    {
        string trimmed = query.Trim();
        string displayQuery = TruncateText(trimmed, 60);
        var searchSettings = _settingsService.Settings.Search;
        string fallbackUri = SearchWebAndUrlEvaluator.BuildFallbackWebSearchUri(
            trimmed,
            searchSettings.SearchDefaultWebEngine,
            searchSettings.SearchCustomWebUrl);
        string engineName = SearchWebAndUrlEvaluator.ResolveEngineDisplayName(
            searchSettings.SearchDefaultWebEngine,
            searchSettings.SearchCustomWebUrl);
        string format = _localizationService.T("Search.Web.FallbackFormat");
        string title = string.IsNullOrWhiteSpace(format) ||
                       string.Equals(format, "Search.Web.FallbackFormat", StringComparison.Ordinal)
            ? $"Search the web for \"{displayQuery}\""
            : string.Format(format, displayQuery);
        string engineSubtitleFormat = _localizationService.T("Search.Web.EngineSubtitleFormat");
        string subtitle = !string.IsNullOrWhiteSpace(engineSubtitleFormat) &&
                          !string.Equals(engineSubtitleFormat, "Search.Web.EngineSubtitleFormat", StringComparison.Ordinal)
            ? string.Format(engineSubtitleFormat, engineName)
            : _localizationService.T("Search.Web.FallbackSubtitle");
        if (string.IsNullOrWhiteSpace(subtitle) ||
            string.Equals(subtitle, "Search.Web.FallbackSubtitle", StringComparison.Ordinal))
        {
            subtitle = $"Search the web with {engineName}";
        }

        return new SearchResultItem
        {
            Kind = SearchResultKind.Action,
            Title = title,
            Subtitle = subtitle,
            DetailPath = fallbackUri,
            ActionId = $"{SearchWebAndUrlEvaluator.WebSearchActionPrefix}{fallbackUri}",
            Glyph = "\uE774",
            RelevanceScore = 0.25,
            IsFallback = true
        };
    }

    private Task EnsureDeskBoxContentSnapshotAsync(
        bool forceRefresh,
        CancellationToken cancellationToken,
        bool ignoreMasterToggle = false)
    {
        if (_isDisposed ||
            (!ignoreMasterToggle && !_settingsService.Settings.Search.SearchIncludeDeskBoxContent))
        {
            return Task.CompletedTask;
        }

        Task refreshTask;
        lock (_deskBoxContentRefreshLock)
        {
            if (_deskBoxContentRefreshTask is { IsCompleted: false } activeRefresh)
            {
                refreshTask = activeRefresh;
            }
            else
            {
                long elapsed = Environment.TickCount64 -
                               Interlocked.Read(ref _deskBoxContentLastRefreshMs);
                if (!forceRefresh &&
                    Volatile.Read(ref _deskBoxContentInitialized) != 0 &&
                    elapsed < DeskBoxContentRefreshIntervalMilliseconds)
                {
                    return Task.CompletedTask;
                }

                refreshTask = Task.Run(
                    () => RefreshDeskBoxContentSnapshotAsync(
                        _deskBoxContentLifetimeCts.Token,
                        ignoreMasterToggle),
                    _deskBoxContentLifetimeCts.Token);
                _deskBoxContentRefreshTask = refreshTask;
            }
        }

        return cancellationToken.CanBeCanceled
            ? refreshTask.WaitAsync(cancellationToken)
            : refreshTask;
    }

    private async Task RefreshDeskBoxContentSnapshotAsync(
        CancellationToken cancellationToken,
        bool ignoreMasterToggle = false)
    {
        int generation = Volatile.Read(ref _deskBoxContentCacheGeneration);
        try
        {
            DeskBoxSearchDocument[] next = await BuildDeskBoxContentSnapshotAsync(
                    cancellationToken)
                .ConfigureAwait(false);
            if (_isDisposed ||
                cancellationToken.IsCancellationRequested ||
                (!ignoreMasterToggle && !_settingsService.Settings.Search.SearchIncludeDeskBoxContent) ||
                Volatile.Read(ref _deskBoxContentCacheGeneration) != generation)
            {
                return;
            }

            DeskBoxSearchDocument[] previous = Volatile.Read(ref _deskBoxContentSnapshot);
            bool wasInitialized = Volatile.Read(ref _deskBoxContentInitialized) != 0;
            bool changed = !previous.SequenceEqual(next);
            Volatile.Write(ref _deskBoxContentSnapshot, next);
            Volatile.Write(ref _deskBoxContentInitialized, 1);
            Volatile.Write(ref _deskBoxContentDirty, 0);
            Interlocked.Exchange(
                ref _deskBoxContentLastRefreshMs,
                Environment.TickCount64);

            if (wasInitialized && changed)
            {
                ResultsChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal feature shutdown.
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(
                ref _deskBoxContentLastRefreshMs,
                Environment.TickCount64);
            App.Log($"[Search] DeskBox content snapshot refresh failed: {ex.Message}");
        }
        finally
        {
            lock (_deskBoxContentRefreshLock)
            {
                _deskBoxContentRefreshTask = null;
            }
        }
    }

    private async Task<DeskBoxSearchDocument[]> BuildDeskBoxContentSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var documents = new List<DeskBoxSearchDocument>();
        IReadOnlyList<QuickCaptureSearchProjection> quickCaptureProjections =
            SearchSettingsSlice.IsCategoryFeatureEnabled(_settingsService.Settings, SearchSettingsSlice.CategoryNote)
                ? await _quickCaptureService
                    .GetSearchIndexProjectionsAsync(MaxIndexedBodyCharacters, cancellationToken)
                    .ConfigureAwait(false)
                : [];
        string noteTypeLabel = _localizationService.T("Search.Type.Note");
        string todoTypeLabel = _localizationService.T("Search.Type.Todo");
        foreach (QuickCaptureSearchProjection item in quickCaptureProjections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string displayTitle = !string.IsNullOrWhiteSpace(item.Title)
                ? item.Title
                : TruncateText(item.Text, 60);
            string bodyPreview = TruncateText(item.Text, 48);
            string noteSubtitle = !string.IsNullOrWhiteSpace(item.Title) &&
                                  !string.IsNullOrWhiteSpace(bodyPreview) &&
                                  !string.Equals(bodyPreview, displayTitle, StringComparison.Ordinal)
                ? $"{noteTypeLabel} · {bodyPreview}"
                : !string.IsNullOrWhiteSpace(item.Url)
                    ? $"{noteTypeLabel} · {TruncateText(item.Url, 48)}"
                    : noteTypeLabel;
            documents.Add(new DeskBoxSearchDocument(
                SearchResultKind.QuickCapture,
                displayTitle,
                TruncateIndexedBody(item.Text),
                item.Url,
                noteSubtitle,
                TodoWidgetId: null,
                TodoItemId: null,
                TodoIsCompleted: false,
                QuickCaptureItemId: item.Id,
                CustomWidgetId: null,
                CustomWidgetItemId: null,
                Glyph: "\uE70F",
                IsPinned: item.IsPinned,
                item.UpdatedAt));
        }

        string todoWidgetsRoot = CustomWidgetHostSnapshotService.ResolveWidgetsRootForSettings(_settingsService);
        List<WidgetConfig> todoWidgets = FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo)
            ? _settingsService.Settings.WidgetLayout.Widgets
                .Where(widget => widget.WidgetKind == WidgetKind.Todo &&
                                 !widget.IsDisabled &&
                                 !_settingsService.Settings.WidgetLayout.DeletedWidgetIds.Contains(widget.Id))
                .ToList()
            : [];
        if (todoWidgets.Count == 0 &&
            CustomWidgetHostSnapshotService.HasHeadlessDefaultTodoStore(todoWidgetsRoot))
        {
            todoWidgets.Add(new WidgetConfig
            {
                Id = CustomWidgetHostSnapshotService.FallbackTodoWidgetId,
                Name = todoTypeLabel,
                WidgetKind = WidgetKind.Todo
            });
        }

        Task<(WidgetConfig Widget, TodoWidgetData? Data)>[] todoLoads = todoWidgets
            .Select(async widget =>
            {
                try
                {
                    TodoWidgetData data = await new TodoWidgetStore(todoWidgetsRoot, widget.Id)
                        .LoadReadOnlySnapshotAsync()
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return (Widget: widget, Data: (TodoWidgetData?)data);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Log(
                        $"[Search] Todo snapshot skipped widget={widget.Id}: {ex.Message}");
                    return (Widget: widget, Data: (TodoWidgetData?)null);
                }
            })
            .ToArray();

        foreach ((WidgetConfig widget, TodoWidgetData? data) in
                 await Task.WhenAll(todoLoads).ConfigureAwait(false))
        {
            if (data is null)
            {
                continue;
            }

            DateTime today = DateTime.Today;
            foreach (TodoItem item in data.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.IsDeleted || TodoRecurrenceService.IsDeferredOccurrence(item, today))
                {
                    continue;
                }

                string noteSnippet = TruncateText(item.Notes ?? string.Empty, 44);
                string todoSubtitle = item.DueDate.HasValue
                    ? $"{todoTypeLabel} · {_localizationService.T("Search.Todo.Due")}: {item.DueDate.Value:yyyy-MM-dd}"
                    : !string.IsNullOrWhiteSpace(noteSnippet)
                        ? $"{todoTypeLabel} · {noteSnippet}"
                        : !string.IsNullOrWhiteSpace(widget.Name) &&
                          !string.Equals(widget.Name, todoTypeLabel, StringComparison.OrdinalIgnoreCase)
                            ? $"{todoTypeLabel} · {widget.Name}"
                            : todoTypeLabel;
                documents.Add(new DeskBoxSearchDocument(
                    SearchResultKind.Todo,
                    item.Text,
                    TruncateIndexedBody(item.Notes),
                    AuxiliaryText: null,
                    todoSubtitle,
                    TodoWidgetId: widget.Id,
                    TodoItemId: item.Id,
                    TodoIsCompleted: item.IsCompleted,
                    QuickCaptureItemId: null,
                    CustomWidgetId: null,
                    CustomWidgetItemId: null,
                    Glyph: "\uE9D5",
                    IsPinned: false,
                    item.UpdatedAt));
            }
        }

        await AppendCustomWidgetSearchDocumentsAsync(documents, cancellationToken).ConfigureAwait(false);

        return documents.ToArray();
    }

    private static readonly string[] s_customRecordPrimaryFields =
    [
        "title", "name", "label", "text", "summary", "content", "fileName", "url"
    ];

    private static readonly string[] s_customRecordSecondaryFields =
    [
        "notes", "description", "summary", "body", "content", "subtitle", "path", "filePath", "url"
    ];

    private async Task AppendCustomWidgetSearchDocumentsAsync(
        List<DeskBoxSearchDocument> documents,
        CancellationToken cancellationToken)
    {
        List<WidgetConfig> customWidgets = _settingsService.Settings.WidgetLayout.Widgets
            .Where(widget => widget.WidgetKind == WidgetKind.Custom && !widget.IsDisabled)
            .ToList();
        if (customWidgets.Count == 0)
        {
            return;
        }

        string customTypeLabel = _localizationService.T("CustomWidget.Title");
        string activeCulture = _localizationService.CurrentCultureName;
        const int MaxIndexedRecordsPerCustomWidget = 100;

        Task<(WidgetConfig Widget, CustomWidgetManifest? Manifest, CustomWidgetStorePayload? Payload, DateTimeOffset ModifiedAt)>[] loads =
            customWidgets.Select(async widget =>
            {
                try
                {
                    var store = new CustomWidgetDataStore(
                        widget.Id,
                        rootDataDirectory: _customWidgetsRootDataDirectory,
                        createDirectory: false);
                    (CustomWidgetManifest? manifest, CustomWidgetStorePayload payload, DateTimeOffset modifiedAt) =
                        await store.LoadReadOnlySearchSnapshotAsync(activeCulture)
                            .WaitAsync(cancellationToken)
                            .ConfigureAwait(false);
                    return (widget, manifest, (CustomWidgetStorePayload?)payload, modifiedAt);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Log($"[Search] CustomWidget snapshot skipped widget={widget.Id}: {ex.Message}");
                    return (widget, (CustomWidgetManifest?)null, (CustomWidgetStorePayload?)null, DateTimeOffset.UtcNow);
                }
            }).ToArray();

        foreach ((WidgetConfig widget, CustomWidgetManifest? manifest, CustomWidgetStorePayload? payload, DateTimeOffset modifiedAt) in
                 await Task.WhenAll(loads).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (manifest is null && payload is null && string.IsNullOrWhiteSpace(widget.Name))
            {
                continue;
            }

            IReadOnlyDictionary<string, string> i18n = manifest?.ResolveI18nDictionary(activeCulture)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var evalCtx = new CustomWidgetEvaluationContext
            {
                I18n = i18n,
                Settings = payload?.Settings ?? new Dictionary<string, string>(StringComparer.Ordinal),
                State = payload?.State ?? new Dictionary<string, string>(StringComparer.Ordinal),
                CultureName = activeCulture
            };

            string resolvedManifestName = manifest is not null
                ? CustomWidgetExpressionEvaluator.Interpolate(manifest.Name, evalCtx).Trim()
                : string.Empty;
            string widgetDisplayName = !string.IsNullOrWhiteSpace(widget.Name)
                ? widget.Name.Trim()
                : (!string.IsNullOrWhiteSpace(resolvedManifestName) ? resolvedManifestName : customTypeLabel);
            string description = manifest is not null
                ? CustomWidgetExpressionEvaluator.Interpolate(manifest.Description, evalCtx).Trim()
                : string.Empty;
            string glyph = ResolveCustomWidgetSearchGlyph(manifest?.Icon);
            string widgetSubtitle = !string.IsNullOrWhiteSpace(description)
                ? $"{customTypeLabel} · {TruncateText(description, 48)}"
                : customTypeLabel;
            string tagsText = manifest?.Tags is { Count: > 0 } tags
                ? string.Join(" ", tags)
                : string.Empty;
            string widgetBody = string.Join(
                " ",
                new[] { resolvedManifestName, description, tagsText, manifest?.Id }
                    .Where(static s => !string.IsNullOrWhiteSpace(s)));

            documents.Add(new DeskBoxSearchDocument(
                SearchResultKind.CustomWidget,
                widgetDisplayName,
                TruncateIndexedBody(widgetBody),
                AuxiliaryText: manifest?.Id,
                widgetSubtitle,
                TodoWidgetId: null,
                TodoItemId: null,
                TodoIsCompleted: false,
                QuickCaptureItemId: null,
                CustomWidgetId: widget.Id,
                CustomWidgetItemId: null,
                Glyph: glyph,
                IsPinned: false,
                modifiedAt));

            if (payload?.Collections is not { Count: > 0 })
            {
                continue;
            }

            int emittedForWidget = 0;
            foreach ((string _, List<CustomWidgetRecord> records) in payload.Collections)
            {
                if (records is null || records.Count == 0)
                {
                    continue;
                }

                foreach (CustomWidgetRecord record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (record is null || record.IsDeleted || record.Fields is not { Count: > 0 })
                    {
                        continue;
                    }

                    string? primary = TryExtractFirstNonEmptyField(record.Fields, s_customRecordPrimaryFields);
                    if (string.IsNullOrWhiteSpace(primary))
                    {
                        continue;
                    }

                    string cleanPrimary = primary.Trim();
                    string? secondary = TryExtractSecondaryBody(record.Fields, cleanPrimary);
                    record.Fields.TryGetValue("url", out string? urlVal);
                    if (string.IsNullOrWhiteSpace(urlVal))
                    {
                        record.Fields.TryGetValue("path", out urlVal);
                    }

                    string itemSubtitle = !string.IsNullOrWhiteSpace(secondary) &&
                                          !string.Equals(secondary, cleanPrimary, StringComparison.Ordinal)
                        ? $"{customTypeLabel} · {widgetDisplayName} · {TruncateText(secondary, 36)}"
                        : $"{customTypeLabel} · {widgetDisplayName}";

                    documents.Add(new DeskBoxSearchDocument(
                        SearchResultKind.CustomWidget,
                        TruncateText(cleanPrimary, 96),
                        TruncateIndexedBody(secondary ?? cleanPrimary),
                        AuxiliaryText: string.IsNullOrWhiteSpace(urlVal) ? null : urlVal.Trim(),
                        itemSubtitle,
                        TodoWidgetId: null,
                        TodoItemId: null,
                        TodoIsCompleted: false,
                        QuickCaptureItemId: null,
                        CustomWidgetId: widget.Id,
                        CustomWidgetItemId: record.Id,
                        Glyph: glyph,
                        IsPinned: false,
                        record.UpdatedAtUtc));

                    if (++emittedForWidget >= MaxIndexedRecordsPerCustomWidget)
                    {
                        break;
                    }
                }

                if (emittedForWidget >= MaxIndexedRecordsPerCustomWidget)
                {
                    break;
                }
            }
        }
    }

    private static string ResolveCustomWidgetSearchGlyph(string? rawIcon)
    {
        if (string.IsNullOrWhiteSpace(rawIcon))
        {
            return "\uE71D";
        }

        string trimmed = rawIcon.Trim();
        return trimmed.Length == 1 && trimmed[0] >= '\uE000' && trimmed[0] <= '\uF8FF'
            ? trimmed
            : "\uE71D";
    }

    private static string? TryExtractFirstNonEmptyField(
        IReadOnlyDictionary<string, string> fields,
        ReadOnlySpan<string> candidateKeys)
    {
        foreach (string key in candidateKeys)
        {
            if (fields.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
        }

        foreach ((string key, string val) in fields)
        {
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }

            foreach (string candidate in candidateKeys)
            {
                if (string.Equals(key, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static string? TryExtractSecondaryBody(
        IReadOnlyDictionary<string, string> fields,
        string primaryValue)
    {
        List<string>? parts = null;
        foreach (string key in s_customRecordSecondaryFields)
        {
            if (fields.TryGetValue(key, out string? val) &&
                !string.IsNullOrWhiteSpace(val) &&
                !string.Equals(val.Trim(), primaryValue, StringComparison.Ordinal))
            {
                parts ??= [];
                string trimmed = val.Trim();
                if (!parts.Contains(trimmed, StringComparer.Ordinal))
                {
                    parts.Add(trimmed);
                }
            }
        }

        return parts is { Count: > 0 } ? string.Join(" · ", parts) : null;
    }

    private static IReadOnlyList<SearchResultItem> SearchDeskBoxContentSnapshot(
        IReadOnlyList<DeskBoxSearchDocument> snapshot,
        ParsedSearchQuery parsed,
        CancellationToken cancellationToken)
    {
        string query = parsed.EffectiveQuery;
        bool browseTodos = parsed.Scope == SearchInlineScope.Todos && string.IsNullOrWhiteSpace(query);
        bool browseNotes = parsed.Scope == SearchInlineScope.Notes && string.IsNullOrWhiteSpace(query);
        bool browseWidgets = parsed.Scope == SearchInlineScope.Widgets && string.IsNullOrWhiteSpace(query);
        bool browseAny = browseTodos || browseNotes || browseWidgets;
        if (!browseAny && string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string[] queryTerms = browseAny
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var results = new List<SearchResultItem>();
        foreach (DeskBoxSearchDocument document in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (parsed.Scope == SearchInlineScope.Todos && document.Kind != SearchResultKind.Todo)
            {
                continue;
            }
            if (parsed.Scope == SearchInlineScope.Notes && document.Kind != SearchResultKind.QuickCapture)
            {
                continue;
            }
            if (parsed.Scope == SearchInlineScope.Widgets && document.Kind != SearchResultKind.CustomWidget)
            {
                continue;
            }

            double score;
            if (browseAny)
            {
                score = 72;
            }
            else
            {
                string foldedQuery = SettingsSearchMatcher.FoldTurkishI(query);
                bool titleMatches = SettingsSearchMatcher.FoldTurkishI(document.Title).Contains(foldedQuery, StringComparison.OrdinalIgnoreCase);
                bool bodyMatches = document.BodyText is not null && SettingsSearchMatcher.FoldTurkishI(document.BodyText).Contains(foldedQuery, StringComparison.OrdinalIgnoreCase);
                bool auxiliaryMatches = document.AuxiliaryText is not null && SettingsSearchMatcher.FoldTurkishI(document.AuxiliaryText).Contains(foldedQuery, StringComparison.OrdinalIgnoreCase);

                score = 1;
                if (titleMatches)
                {
                    score = Math.Max(score, ComputeTextRelevance(document.Title, query));
                }
                if (bodyMatches)
                {
                    score = Math.Max(score, ComputeTextRelevance(document.BodyText!, query) - 5);
                }
                if (auxiliaryMatches)
                {
                    score = Math.Max(score, ComputeTextRelevance(document.AuxiliaryText!, query) - 10);
                }

                // Skip Pinyin/synonym fallback when literal title match already achieves >= 85 relevance
                // (since non-exact Pinyin/synonym relevance never exceeds 84).
                int pinyinOrSynonymScore = SettingsSearchMatcher.NoMatch;
                if (score < 85)
                {
                    pinyinOrSynonymScore = SettingsSearchMatcher.GetScore(
                        queryTerms.AsSpan(),
                        document.Title,
                        document.Subtitle,
                        document.BodyText ?? document.AuxiliaryText ?? string.Empty);
                }

                if (!titleMatches && !bodyMatches && !auxiliaryMatches &&
                    pinyinOrSynonymScore == SettingsSearchMatcher.NoMatch)
                {
                    continue;
                }

                if (pinyinOrSynonymScore != SettingsSearchMatcher.NoMatch)
                {
                    score = Math.Max(
                        score,
                        SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(pinyinOrSynonymScore));
                }
            }

            score += document.Kind == SearchResultKind.Todo
                ? document.TodoIsCompleted ? -20 : 10
                : document.IsPinned ? 5 : 0;
            string? docBody = !string.IsNullOrWhiteSpace(document.BodyText)
                ? document.BodyText
                : null;
            results.Add(new SearchResultItem
            {
                Kind = document.Kind,
                Title = document.Title,
                Subtitle = document.Subtitle,
                DetailPath = document.AuxiliaryText,
                TodoWidgetId = document.TodoWidgetId,
                TodoItemId = document.TodoItemId,
                TodoIsCompleted = document.TodoIsCompleted,
                QuickCaptureItemId = document.QuickCaptureItemId,
                CustomWidgetId = document.CustomWidgetId,
                CustomWidgetItemId = document.CustomWidgetItemId,
                Glyph = !string.IsNullOrWhiteSpace(document.Glyph)
                    ? document.Glyph
                    : (document.Kind == SearchResultKind.Todo ? "\uE9D5" : "\uE70F"),
                ModifiedAt = document.ModifiedAt,
                RelevanceScore = Math.Max(1, score),
                PreviewText = docBody ?? document.AuxiliaryText,
                PreviewCharCount = docBody?.Length,
                PreviewLineCount = docBody is not null ? CountTextLines(docBody) : null
            });
        }

        return results;
    }

    internal static bool TryParseQuickNoteCommand(string? query, out string noteText) =>
        SearchQuerySyntaxParser.TryParseQuickNoteCommand(query, out noteText);

    internal static bool TryParseQuickTodoCommand(string? query, out string todoText) =>
        SearchQuerySyntaxParser.TryParseQuickTodoCommand(query, out todoText);

    private IReadOnlyList<SearchResultItem> SearchActionsAndSettings(ParsedSearchQuery parsed)
    {
        var results = new List<SearchResultItem>();
        string effectiveQuery = parsed.EffectiveQuery;

        // 1. Inline Calculator (top-hit card when user types e.g. "=128*3.5" or "(1920-660)/2").
        if (parsed.Scope == SearchInlineScope.None &&
            _settingsService.Settings.Search.SearchIncludeCalculator &&
            SearchCalculatorEvaluator.TryEvaluate(parsed.RawQuery, out SearchCalculationResult calc))
        {
            string copyHint = _localizationService.T("Search.Calculator.CopyHint");
            if (string.Equals(copyHint, "Search.Calculator.CopyHint", StringComparison.Ordinal))
            {
                copyHint = "Press Enter to copy result";
            }

            results.Add(new SearchResultItem
            {
                Kind = SearchResultKind.Action,
                Title = $"= {calc.FormattedValue}",
                Subtitle = $"{calc.NormalizedExpression} · {copyHint}",
                ActionId = $"copy-calc:{calc.FormattedValue}",
                Glyph = "\uE8EF",
                RelevanceScore = 12000,
                PreviewText = $"{calc.NormalizedExpression}\n= {calc.FormattedValue}"
            });
        }

        // 1b. Explicit Web Search ("? keyword", "g: keyword", "bd: keyword", "gh: keyword") and Direct URL ("github.com", "https://...").
        if (parsed.Scope == SearchInlineScope.None)
        {
            var searchSettings = _settingsService.Settings.Search;
            if (SearchWebAndUrlEvaluator.TryEvaluateExplicitWebSearch(
                    parsed.RawQuery,
                    out ExplicitWebSearchMatch webMatch,
                    searchSettings.SearchDefaultWebEngine,
                    searchSettings.SearchCustomWebUrl))
            {
                string displayQuery = TruncateText(webMatch.Query, 60);
                string format = _localizationService.T("Search.Web.FallbackFormat");
                string title = string.IsNullOrWhiteSpace(format) ||
                               string.Equals(format, "Search.Web.FallbackFormat", StringComparison.Ordinal)
                    ? $"Search the web for \"{displayQuery}\""
                    : string.Format(format, displayQuery);
                string engineFormat = _localizationService.T("Search.Web.EngineSubtitleFormat");
                string subtitle = string.IsNullOrWhiteSpace(engineFormat) ||
                                  string.Equals(engineFormat, "Search.Web.EngineSubtitleFormat", StringComparison.Ordinal)
                    ? $"Search the web with {webMatch.EngineName}"
                    : string.Format(engineFormat, webMatch.EngineName);

                results.Add(new SearchResultItem
                {
                    Kind = SearchResultKind.Action,
                    Title = title,
                    Subtitle = subtitle,
                    DetailPath = webMatch.TargetUri,
                    ActionId = $"{SearchWebAndUrlEvaluator.WebSearchActionPrefix}{webMatch.TargetUri}",
                    Glyph = "\uE774",
                    RelevanceScore = 11200
                });
            }
            else if (SearchWebAndUrlEvaluator.TryEvaluateDirectUrl(parsed.RawQuery, out DirectUrlMatch urlMatch))
            {
                string displayUrl = TruncateText(urlMatch.DisplayText, 64);
                string openFormat = _localizationService.T("Search.Url.OpenFormat");
                string title = string.IsNullOrWhiteSpace(openFormat) ||
                               string.Equals(openFormat, "Search.Url.OpenFormat", StringComparison.Ordinal)
                    ? $"Open URL {displayUrl}"
                    : string.Format(openFormat, displayUrl);
                string subtitle = _localizationService.T("Search.Url.Subtitle");
                if (string.IsNullOrWhiteSpace(subtitle) ||
                    string.Equals(subtitle, "Search.Url.Subtitle", StringComparison.Ordinal))
                {
                    subtitle = urlMatch.NormalizedUri;
                }

                results.Add(new SearchResultItem
                {
                    Kind = SearchResultKind.Action,
                    Title = title,
                    Subtitle = subtitle,
                    DetailPath = urlMatch.NormalizedUri,
                    ActionId = $"{SearchWebAndUrlEvaluator.OpenUrlActionPrefix}{urlMatch.NormalizedUri}",
                    Glyph = "\uE774",
                    RelevanceScore = 11500
                });
            }
        }

        // 2. Quick-create Todo ("+Buy milk" / "todo Buy milk" / "待办 买牛奶").
        if (!string.IsNullOrWhiteSpace(parsed.QuickTodoText) &&
            parsed.Scope is SearchInlineScope.None or SearchInlineScope.Todos or SearchInlineScope.Commands &&
            CanOfferTodoQuickCreate(isExplicitPrefix: true))
        {
            results.Add(CreateQuickTodoActionItem(parsed.QuickTodoText, relevanceScore: 10500, isFallback: false));
        }

        // 3. Quick-create Note (";Idea" / "note Idea" / "随记 想法").
        if (!string.IsNullOrWhiteSpace(parsed.QuickNoteText) &&
            parsed.Scope is SearchInlineScope.None or SearchInlineScope.Notes or SearchInlineScope.Commands &&
            CanOfferNoteQuickCreate(isExplicitPrefix: true))
        {
            results.Add(CreateQuickNoteActionItem(parsed.QuickNoteText, relevanceScore: 10000, isFallback: false));
        }

        // 4. Built-in DeskBox actions (matched by literal, synonym, or Pinyin).
        bool allowTodoActions = CanOfferTodoQuickCreate(isExplicitPrefix: true);
        bool allowNoteActions = CanOfferNoteQuickCreate(isExplicitPrefix: true);
        var actions = new List<(string Id, string NameKey, string Glyph)>(6);
        if (allowTodoActions)
        {
            actions.Add(("new-todo", "Search.Action.NewTodo", "\uE9D5"));
        }
        if (allowNoteActions)
        {
            actions.Add(("new-note", "Search.Action.NewNote", "\uE70F"));
            actions.Add(("quick-jot", "QuickCapture.QuickJotTitle", "\uE70F"));
        }
        actions.Add(("open-settings", "Search.Action.OpenSettings", "\uE713"));
        actions.Add(("toggle-widgets", "Search.Action.ToggleWidgets", "\uE8A5"));
        actions.Add(("toggle-theme", "Search.Action.ToggleTheme", "\uE793"));

        bool listAllCommands = parsed.Scope == SearchInlineScope.Commands &&
                               string.IsNullOrWhiteSpace(effectiveQuery);
        foreach (var (id, nameKey, glyph) in actions)
        {
            string name = _localizationService.T(nameKey);
            if (listAllCommands)
            {
                results.Add(new SearchResultItem
                {
                    Kind = SearchResultKind.Action,
                    Title = name,
                    ActionId = id,
                    Glyph = glyph,
                    RelevanceScore = 85
                });
                continue;
            }

            if (string.IsNullOrWhiteSpace(effectiveQuery))
            {
                continue;
            }

            int matchScore = SettingsSearchMatcher.GetScore(effectiveQuery, name, string.Empty, id);
            bool nameMatches = SettingsSearchMatcher.FoldTurkishI(name).Contains(
                SettingsSearchMatcher.FoldTurkishI(effectiveQuery),
                StringComparison.OrdinalIgnoreCase);
            if (nameMatches ||
                matchScore != SettingsSearchMatcher.NoMatch)
            {
                double baseScore = nameMatches
                    ? ComputeTextRelevance(name, effectiveQuery) + 8
                    : SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(matchScore) + 4;
                results.Add(new SearchResultItem
                {
                    Kind = SearchResultKind.Action,
                    Title = name,
                    ActionId = id,
                    Glyph = glyph,
                    RelevanceScore = baseScore
                });
            }
        }

        // 5. DeskBox Settings deep-link search ("透明度", "tmd", "mica", "set: ...").
        if (parsed.Scope is SearchInlineScope.None or SearchInlineScope.Settings or SearchInlineScope.Commands)
        {
            bool listDefaultSettings = parsed.Scope == SearchInlineScope.Settings &&
                                       string.IsNullOrWhiteSpace(effectiveQuery);
            bool hasCjkChar = false;
            for (int i = 0; i < effectiveQuery.Length; i++)
            {
                if (effectiveQuery[i] > 127)
                {
                    hasCjkChar = true;
                    break;
                }
            }

            bool allowSettingsMatch = listDefaultSettings ||
                                      (!string.IsNullOrWhiteSpace(effectiveQuery) &&
                                       (parsed.Scope != SearchInlineScope.None || effectiveQuery.Length >= 2 || hasCjkChar));
            if (allowSettingsMatch)
            {
                SettingsCatalogItem[] catalog = GetOrBuildSettingsCatalog();
                if (listDefaultSettings)
                {
                    int rank = 0;
                    foreach (SettingsCatalogItem entry in catalog.Take(20))
                    {
                        results.Add(new SearchResultItem
                        {
                            Kind = SearchResultKind.Action,
                            Title = entry.Title,
                            Subtitle = entry.Breadcrumb,
                            PreviewText = string.IsNullOrWhiteSpace(entry.Description) ? null : entry.Description,
                            ActionId = $"open-settings:{entry.SectionTag}@{entry.HeaderKey}",
                            Glyph = "\uE713",
                            RelevanceScore = 80 - rank++
                        });
                    }
                }
                else
                {
                    int limit = parsed.Scope == SearchInlineScope.Settings ? 24 : 20;
                    var matchedSettings = catalog
                        .Select(entry => (
                            Entry: entry,
                            Score: SettingsSearchMatcher.GetSettingScore(
                                effectiveQuery,
                                entry.HeaderKey,
                                entry.Title,
                                entry.Breadcrumb,
                                entry.Description)))
                        .Where(x => x.Score != SettingsSearchMatcher.NoMatch)
                        .OrderBy(x => x.Score)
                        .ThenBy(x => x.Entry.Title.Length)
                        .Take(limit);

                    foreach (var (entry, matchScore) in matchedSettings)
                    {
                        double relevance = Math.Max(
                            24,
                            SettingsSearchMatcher.ConvertMatchScoreToSearchRelevance(matchScore) - 4);
                        results.Add(new SearchResultItem
                        {
                            Kind = SearchResultKind.Action,
                            Title = entry.Title,
                            Subtitle = entry.Breadcrumb,
                            PreviewText = string.IsNullOrWhiteSpace(entry.Description) ? null : entry.Description,
                            ActionId = $"open-settings:{entry.SectionTag}@{entry.HeaderKey}",
                            Glyph = "\uE713",
                            RelevanceScore = relevance
                        });
                    }
                }
            }
        }

        return results;
    }

    private SettingsCatalogItem[] GetOrBuildSettingsCatalog()
    {
        string culture = _localizationService.CurrentCultureName;
        lock (_settingsCatalogLock)
        {
            if (_cachedSettingsCatalog is not null &&
                string.Equals(_cachedSettingsCatalogCulture, culture, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedSettingsCatalog;
            }
        }

        Dictionary<string, string> strings = _localizationService.LoadUnfilteredLocaleStringsForCurrentCulture();
        bool isStoreBuild = AppDistributionService.Current.IsMicrosoftStore;
        var built = new List<SettingsCatalogItem>(SettingsSearchCatalog.Entries.Count);

        string Lookup(string? key) =>
            !string.IsNullOrWhiteSpace(key) && strings.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
                ? val
                : string.Empty;

        string settingsRootLabel = _localizationService.T("Search.Action.OpenSettings");
        foreach (SettingsSearchCatalogEntry entry in SettingsSearchCatalog.Entries)
        {
            if (SettingsSearchChannelPolicy.IsHiddenForChannel(entry.HeaderKey, isStoreBuild))
            {
                continue;
            }

            string title = Lookup(entry.HeaderKey);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            string sectionTitleKey = ResolveSectionTitleKey(entry.SectionTag);
            string sectionTitle = Lookup(sectionTitleKey);
            string breadcrumb = !string.IsNullOrWhiteSpace(sectionTitle)
                ? $"{settingsRootLabel} · {sectionTitle}"
                : settingsRootLabel;
            string description = Lookup(entry.DescriptionKey);

            built.Add(new SettingsCatalogItem(
                entry.SectionTag,
                entry.HeaderKey,
                title,
                breadcrumb,
                description));
        }

        SettingsCatalogItem[] array = built.ToArray();
        lock (_settingsCatalogLock)
        {
            _cachedSettingsCatalog = array;
            _cachedSettingsCatalogCulture = culture;
        }

        return array;
    }

    private static string ResolveSectionTitleKey(string sectionTag) => sectionTag switch
    {
        "General" or "PerformanceSettings" => SettingsPrefix + "Section.General",
        "Appearance" or "AppearanceMaterialSettings" or "AppearanceDensitySettings" or "AppearanceWindowSettings" or "AppearanceAnimationSettings" =>
            SettingsPrefix + "Section.Appearance",
        "Interaction" or "InteractionWindowSettings" or "CapsuleMode" or "CapsuleOverridesSettings" =>
            SettingsPrefix + "Section.Interaction",
        "WidgetGroups" => SettingsPrefix + "Section.WidgetGroups",
        "Displays" => SettingsPrefix + "Displays.Title",
        "AppearanceDetail" or "DesktopOrganizationSettings" or "FileStorageSettings" or "FileMenuSettings" or "FileDisplaySettings" or "ManagedStorage" =>
            SettingsPrefix + "Appearance.DetailTitle",
        "FileStackSettings" => SettingsPrefix + "FileStacks.PageTitle",
        "FeatureWidgets" => SettingsPrefix + "Section.FeatureWidgets",
        "QuickCaptureSettings" => SettingsPrefix + "QuickCapture.Title",
        "TodoSettings" => SettingsPrefix + "Todo.Title",
        "MusicSettings" => SettingsPrefix + "Music.Title",
        "WeatherSettings" => SettingsPrefix + "Weather.Title",
        "GlanceSettings" => "Glance.Settings.Title",
        "ClipboardSettings" => "Clipboard.Settings.Title",
        "CustomWidgetSettings" => "CustomWidget.Settings.Title",
        "SearchSettings" => SettingsPrefix + "Search.Title",
        "AiSettings" => SettingsPrefix + "Nav.AiSettings",
        "Maintenance" or "BackupRestoreSettings" or "CloudBackupSettings" or "ResetSettings" =>
            SettingsPrefix + "Section.Maintenance",
        "About" or "DataHealthSettings" or "CompatibilityDiagnosticsSettings" =>
            SettingsPrefix + "Nav.About",
        _ => SettingsPrefix + "Section.General"
    };

    private IReadOnlyList<SearchResultGroup> BuildGroups(
        IReadOnlyList<SearchResultItem> rankedResults)
    {
        var groups = new List<SearchResultGroup>();

        var groupOrder = new[]
        {
            (SearchResultKind.Action, _localizationService.T("Search.Group.Actions")),
            (SearchResultKind.Todo, _localizationService.T("Search.Group.Todos")),
            (SearchResultKind.QuickCapture, _localizationService.T("Search.Group.Notes")),
            (SearchResultKind.CustomWidget, _localizationService.T("CustomWidget.Title")),
            (SearchResultKind.Clipboard, _localizationService.T("Search.Type.Clipboard")),
            (SearchResultKind.File, _localizationService.T("Search.Group.Files")),
            (SearchResultKind.Folder, _localizationService.T("Search.Group.Folders"))
        };

        foreach (var (kind, displayName) in groupOrder)
        {
            var items = rankedResults
                .Where(r => r.Kind == kind)
                .ToList();

            if (items.Count > 0)
            {
                groups.Add(new SearchResultGroup
                {
                    Kind = kind,
                    DisplayName = displayName,
                    Items = items,
                    TotalCount = items.Count
                });
            }
        }

        return groups;
    }

    private static double ComputeTextRelevance(string text, string query)
    {
        string foldedText = SettingsSearchMatcher.FoldTurkishI(text);
        string foldedQuery = SettingsSearchMatcher.FoldTurkishI(query);
        if (foldedText.Equals(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (foldedText.StartsWith(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 80;
        }

        if (foldedText.Contains(foldedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 50;
        }

        return 30;
    }

    internal static string? TruncateIndexedBody(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= MaxIndexedBodyCharacters)
        {
            return text;
        }

        int length = MaxIndexedBodyCharacters;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    private static string TruncateText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        if (span.IndexOfAny("\r\n\f\u0085\u2028\u2029") < 0)
        {
            if (span.Length <= maxLength)
            {
                return span.Length == text.Length ? text : span.ToString();
            }

            return string.Concat(span[..maxLength], "...");
        }

        if (maxLength is > 0 and <= 256)
        {
            Span<char> buf = stackalloc char[maxLength + 3];
            int written = 0;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c == '\r')
                {
                    if (i + 1 < span.Length && span[i + 1] == '\n')
                    {
                        i++;
                    }

                    c = ' ';
                }
                else if (c is '\n' or '\f' or '\u0085' or '\u2028' or '\u2029')
                {
                    c = ' ';
                }

                if (written == maxLength)
                {
                    buf[written] = '.';
                    buf[written + 1] = '.';
                    buf[written + 2] = '.';
                    return new string(buf[..(maxLength + 3)]);
                }

                buf[written++] = c;
            }

            return new string(buf[..written]);
        }

        string singleLine = text.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= maxLength
            ? singleLine
            : singleLine[..maxLength] + "...";
    }

    private sealed record SettingsCatalogItem(
        string SectionTag,
        string HeaderKey,
        string Title,
        string Breadcrumb,
        string Description);

    private sealed record DeskBoxSearchDocument(
        SearchResultKind Kind,
        string Title,
        string? BodyText,
        string? AuxiliaryText,
        string Subtitle,
        string? TodoWidgetId,
        string? TodoItemId,
        bool TodoIsCompleted,
        string? QuickCaptureItemId,
        string? CustomWidgetId,
        string? CustomWidgetItemId,
        string? Glyph,
        bool IsPinned,
        DateTimeOffset ModifiedAt);

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        UnregisterActiveInstance(this);
        Interlocked.Increment(ref _deskBoxContentCacheGeneration);
        _quickCaptureService.Changed -= OnQuickCaptureChanged;
        _localizationService.LanguageChanged -= OnLanguageChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        TodoWidgetStore.StoreChanged -= OnTodoStoreChanged;
        CustomWidgetDataStore.StoreChanged -= OnCustomWidgetStoreChanged;
        _deskBoxContentLifetimeCts.Cancel();
        _deskBoxContentLifetimeCts.Dispose();
        Volatile.Write(ref _deskBoxContentSnapshot, []);
        Volatile.Write(ref _deskBoxContentInitialized, 0);
        lock (_settingsCatalogLock)
        {
            _cachedSettingsCatalog = null;
            _cachedSettingsCatalogCulture = null;
        }
        _everythingSearchService.Dispose();
    }
}
