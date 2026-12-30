using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;

namespace DeskBox.ViewModels;

/// <summary>
/// ViewModel for the search popup window.
/// Owns a flat result pool, a dynamic tab bar (extension-semantic tabs while a query
/// is active, Kind/recent-content tabs in the empty state) and per-tab sorting.
/// </summary>
public sealed partial class SearchPopupViewModel : ObservableObject, IDisposable
{
    private readonly Services.SearchEngineService _searchEngine;
    private readonly Services.SettingsService _settingsService;
    private readonly Services.LocalizationService _localizationService;
    private readonly Services.SearchHistoryService _historyService;
    private readonly Services.FileMetaService _fileMetaService;
    private readonly Services.SearchRecommendationLayoutService _recommendationLayoutService;
    private readonly SynchronizationContext? _uiContext;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _resultRefreshCts;
    private CancellationTokenSource? _recommendationCts;
    private long _recommendationGeneration;
    private readonly object _metadataTaskGate = new();
    private readonly Dictionary<(SearchResultItem Item, bool Stats, CancellationToken Token, int ArtworkRevision), Task> _metadataTasks = [];
    private long _searchGeneration;
    private bool _isDisposed;
    private int _nextFileResultOffset;
    private int _loadMoreRunning;
    private int _everythingProbeRunning;
    private string _lastAppliedDefaultSortSetting = "relevance";
    private bool _lastObservedShowSortHeader;
    private const int MaxEnrichedSearchResults = 40;
    private static readonly TimeSpan ProviderRefreshDebounceDelay = TimeSpan.FromSeconds(1);

    private enum SearchRefreshKind
    {
        UserQuery,
        ProviderUpdate,
        LoadMore
    }

    /// <summary>Flat results for the active query, in engine relevance order.</summary>
    private List<SearchResultItem> _allResults = [];
    private Task _userQueryTask = Task.CompletedTask;
    private string? _appliedQuery;

    /// <summary>Empty-state pool: launchable application recommendations.</summary>
    private readonly List<SearchResultItem> _emptyStateItems = [];

    /// <summary>Recommended applications cached between empty-state rebuilds.</summary>
    private readonly List<SearchResultItem> _recentContentItems = [];

    /// <summary>
    /// Wall-clock time of the last successful recommendation load. Used to skip
    /// the 1-second skeleton reload when the popup re-opens within a short window
    /// — the user sees the icons immediately.
    /// </summary>
    private DateTime _lastRecommendationLoadUtc = DateTime.MinValue;

    /// <summary>Cache TTL: if the last load is within this window, reuse the cached data.</summary>
    private static readonly TimeSpan RecommendationCacheTtl = TimeSpan.FromSeconds(60);

    public SearchPopupViewModel(
        Services.SearchEngineService searchEngine,
        Services.SettingsService settingsService,
        Services.LocalizationService localizationService,
        Services.SearchHistoryService historyService,
        Services.FileMetaService fileMetaService,
        Services.SearchRecommendationLayoutService? recommendationLayoutService = null)
    {
        _searchEngine = searchEngine;
        _settingsService = settingsService;
        _localizationService = localizationService;
        _historyService = historyService;
        _historyService.ResultPins.Changed += OnResultPinsChanged;
        _historyService.RecentResultsForgotten += OnRecentResultsForgotten;
        _searchEngine.History = historyService;
        _fileMetaService = fileMetaService;
        _recommendationLayoutService = recommendationLayoutService
            ?? new Services.SearchRecommendationLayoutService();
        _uiContext = SynchronizationContext.Current;
        _searchEngine.ResultsChanged += OnResultsChanged;
        _searchEngine.EverythingProvider.ConnectionChanged += OnEverythingConnectionChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;

        UpdateEverythingPromptState();
        ApplyDefaultSortFromSettings();

        // Callback to close popup when item is opened.
        HidePopupCallback = () => { };
    }

    public Action? HidePopupCallback;

    /// <summary>
    /// True when the Everything-backed file-name search is not connected
    /// (not installed, not enabled, or not running). Drives the empty-state
    /// hint so an all-empty result list is explained instead of silent.
    /// </summary>
    public bool IsFileSearchProviderUnavailable =>
        _searchEngine.EverythingProvider.CurrentSnapshot.State is
            not EverythingConnectionState.Connected;

    public IntPtr OwnerWindowHandle { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial bool HasResults { get; set; }

    /// <summary>True while a non-empty query is active; drives the tab strategy.</summary>
    [ObservableProperty]
    public partial bool IsQueryActive { get; set; }

    /// <summary>Whether there are application recommendations to show.</summary>
    [ObservableProperty]
    public partial SearchResultItem? SelectedItem { get; set; }

    [ObservableProperty]
    public partial int SelectedIndex { get; set; } = -1;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SearchTabItem? SelectedTab { get; set; }

    [ObservableProperty]
    public partial ResultSortColumn SortColumn { get; set; } = ResultSortColumn.Relevance;

    [ObservableProperty]
    public partial bool SortAscending { get; set; } = true;

    [ObservableProperty]
    public partial SearchResultFilter ResultFilter { get; set; } = SearchResultFilter.All;

    [ObservableProperty]
    public partial bool HasCurrentResults { get; set; }

    [ObservableProperty]
    public partial bool HasMoreResults { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial int TotalResultCount { get; set; }

    /// <summary>The dynamic tab bar. Rebuilt on every search / empty-state change.</summary>
    public ObservableCollection<SearchTabItem> Tabs { get; } = [];

    /// <summary>Filtered + sorted view of the active pool for <see cref="SelectedTab"/>.</summary>
    public ObservableCollection<SearchResultItem> CurrentResults { get; } = [];

    /// <summary>Zero-input application grid entries (standalone apps + Win11-style folders).</summary>
    public ObservableCollection<RecommendedGridEntry> RecommendedEntries { get; } = [];

    /// <summary>Zero-input application recommendations hidden by the user.</summary>
    public ObservableCollection<SearchResultItem> HiddenRecommendations { get; } = [];

    private bool _hasRecommendedEntries;
    public bool HasRecommendedEntries
    {
        get => _hasRecommendedEntries;
        set => SetProperty(ref _hasRecommendedEntries, value);
    }

    private bool _hasHiddenRecommendations;
    public bool HasHiddenRecommendations
    {
        get => _hasHiddenRecommendations;
        set => SetProperty(ref _hasHiddenRecommendations, value);
    }

    private int _hiddenRecommendationCount;
    public int HiddenRecommendationCount
    {
        get => _hiddenRecommendationCount;
        set => SetProperty(ref _hiddenRecommendationCount, value);
    }

    private bool _isEverythingPromptVisible;
    public bool IsEverythingPromptVisible
    {
        get => _isEverythingPromptVisible;
        set => SetProperty(ref _isEverythingPromptVisible, value);
    }

    private string _everythingPromptText = string.Empty;
    public string EverythingPromptText
    {
        get => _everythingPromptText;
        set => SetProperty(ref _everythingPromptText, value);
    }

    private string _everythingPromptActionText = string.Empty;
    public string EverythingPromptActionText
    {
        get => _everythingPromptActionText;
        set => SetProperty(ref _everythingPromptActionText, value);
    }

    private string _activeScopeBadgeText = string.Empty;
    public string ActiveScopeBadgeText
    {
        get => _activeScopeBadgeText;
        private set => SetProperty(ref _activeScopeBadgeText, value);
    }

    private bool _shouldShowCategoryBar;
    public bool ShouldShowCategoryBar
    {
        get => _shouldShowCategoryBar;
        private set => SetProperty(ref _shouldShowCategoryBar, value);
    }

    public string EffectiveHighlightQuery =>
        Services.SearchQuerySyntaxParser.Parse(Query).EffectiveQuery;

    private bool _isEverythingPromptWarning;
    public bool IsEverythingPromptWarning
    {
        get => _isEverythingPromptWarning;
        set => SetProperty(ref _isEverythingPromptWarning, value);
    }

    public string HotkeyHint => GetHotkeyHint();

    /// <summary>
    /// True only while an index-driven update publishes its final result set. The
    /// view uses this transient state to avoid replaying the user-search entrance
    /// animation when background file-system activity changes a query's results.
    /// </summary>
    public bool IsApplyingBackgroundResultRefresh { get; private set; }

    /// <summary>
    /// True while <see cref="CurrentResults"/> and related tab/result flags are being
    /// reconciled in batch so the view coalesces per-item notifications into one layout pass.
    /// </summary>
    public bool IsBatchUpdatingResults { get; private set; }

    private bool _suppressQueryChangedSearch;

    private IReadOnlyList<SearchResultItem> ActivePool => IsQueryActive ? _allResults : _emptyStateItems;

    partial void OnQueryChanged(string value) => HandleQueryChangedCore(value);

    private void HandleQueryChangedCore(string value)
    {
        ActiveScopeBadgeText = Services.SearchQuerySyntaxParser.Parse(value).ScopeBadgeText ?? string.Empty;
        OnPropertyChanged(nameof(EffectiveHighlightQuery));
        if (_suppressQueryChangedSearch)
        {
            return;
        }

        ResultFilter = SearchResultFilter.All;
        _appliedQuery = null;
        var restore = _pendingRestore;
        _pendingRestore = null;
        _completedAction = false;
        _userQueryTask = SearchAsync(value, SearchRefreshKind.UserQuery, restore);
    }

    // The editor can be ahead of Query during debounce or composition. The
    // results can in turn be one query behind while providers finish. Only the
    // published frame may dispatch a command, regardless of its input device.
    internal Func<string?>? ReadCommandInput { get; set; }
    private string? CommandInput => ReadCommandInput is { } read ? read() : Query;

    private bool MatchesPublishedQuery(string? input) =>
        !_isDisposed && !IsBatchUpdatingResults && !QuickCreateKind.HasValue && IsQueryActive &&
        !string.IsNullOrWhiteSpace(input) && input == Query && input == _appliedQuery;

    internal bool CanActivateDisplayedResult(string? input, SearchResultItem item) =>
        MatchesPublishedQuery(input) && CurrentResults.Contains(item);

    internal bool CanUseResults => MatchesPublishedQuery(CommandInput);
    internal bool CanUseResult(SearchResultItem item) => CanActivateDisplayedResult(CommandInput, item);

    internal bool CanUseSelection(IReadOnlyCollection<SearchResultItem> items)
    {
        if (!CanUseResults || items.Count == 0) return false;
        return items.Count == 1
            ? CurrentResults.Contains(items.First())
            : CurrentResults.ToHashSet().IsSupersetOf(items);
    }

    // Shortcuts such as copy path and properties are shared by recommendations
    // and query rows. A click on a particular surface uses its narrower check.
    internal bool CanUseItem(SearchResultItem item) =>
        IsQueryActive ? CanUseResult(item) : CanUseRecommendation(item);

    internal bool CanUseRecommendation(SearchResultItem item) =>
        !_isDisposed && !IsBatchUpdatingResults && !IsQueryActive && !QuickCreateKind.HasValue &&
        CommandInput is { } input && string.IsNullOrWhiteSpace(input) &&
        string.IsNullOrWhiteSpace(Query) && _recentContentItems.Contains(item);

    // The previous rows stay visible while typing. Enter must await the query
    // in the text box and never execute a row left over from an older query.
    internal async Task<bool> EnsureQueryResultsAsync(string query)
    {
        Query = query;
        // A provider refresh can resume first on the same dispatcher and
        // advance the page generation. Only a new user request (including
        // typing away and back again), a clear or a hide replaces this task.
        var request = _userQueryTask;
        await request;
        return ReferenceEquals(request, _userQueryTask) &&
               SelectedItem is { } item && CanActivateDisplayedResult(query, item);
    }

    partial void OnSelectedTabChanged(SearchTabItem? value)
    {
        _tabFromResume = false;
        UpdateTabSelectionState(value);
        RebuildCurrentResults();
    }

    private void UpdateTabSelectionState(SearchTabItem? selectedTab)
    {
        foreach (SearchTabItem tab in Tabs)
        {
            tab.IsSelected = ReferenceEquals(tab, selectedTab);
        }
    }

    partial void OnSortColumnChanged(ResultSortColumn value)
    {
        RebuildCurrentResults(preserveSelection: true);
    }

    partial void OnSortAscendingChanged(bool value)
    {
        RebuildCurrentResults(preserveSelection: true);
    }

    partial void OnResultFilterChanged(SearchResultFilter value)
    {
        RebuildCurrentResults(preserveSelection: true);
    }

    private void OnResultsChanged()
    {
        void ScheduleRefresh()
        {
            if (_isDisposed || string.IsNullOrWhiteSpace(Query))
            {
                return;
            }

            _resultRefreshCts?.Cancel();
            _resultRefreshCts?.Dispose();
            _resultRefreshCts = new CancellationTokenSource();
            _ = RefreshAfterResultsChangedAsync(Query, _resultRefreshCts.Token);
        }

        if (_uiContext is not null)
        {
            _uiContext.Post(_ => ScheduleRefresh(), null);
        }
        else
        {
            ScheduleRefresh();
        }
    }

    private async Task RefreshAfterResultsChangedAsync(
        string query,
        CancellationToken cancellationToken)
    {
        try
        {
            // File-system watchers can produce bursts for a single user operation.
            // Wait for a quiet interval, then leave an active user search alone; its
            // own result set is newer than this background invalidation request.
            await Task.Delay(ProviderRefreshDebounceDelay, cancellationToken);
            if (!string.IsNullOrWhiteSpace(query) &&
                string.Equals(query, Query, StringComparison.Ordinal) &&
                !IsSearching)
            {
                await RefreshCurrentQueryAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Coalesce bursts from file-system watchers into one refresh.
        }
    }

    /// <summary>
    /// Loads launchable applications for the empty state and rebuilds its result pool.
    /// </summary>
    public async Task LoadRecommendationsAsync()
    {
        _recommendationCts?.Cancel();
        _recommendationCts?.Dispose();
        _recommendationCts = new CancellationTokenSource();
        CancellationToken token = _recommendationCts.Token;
        long generation = Interlocked.Increment(ref _recommendationGeneration);
        // The superseded warmup's finally cannot clear a newer generation.
        _isRecommendationEnrichmentInFlight = false;
        long startedAt = Environment.TickCount64;
        bool hadRecommendationCache = HasRecommendationCache;
        int artworkRevision = _fileMetaService.ArtworkRevision;
        bool CanReplaceRecommendations()
        {
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _recommendationGeneration))
                return false;
            if (artworkRevision == _fileMetaService.ArtworkRevision) return true;

            // A Shell change refreshes the live list in place. A private
            // replacement can contain both old logos and rejected replies.
            // Keep the live list and rebuild once on the next open.
            _lastRecommendationLoadUtc = DateTime.MinValue;
            return false;
        }

        var loadedItems = new List<SearchResultItem>();
        bool recommendationsEnabled =
            _settingsService.Settings.SearchShowRecommendations;

        if (recommendationsEnabled)
        {
            try
            {
                var previousByKey = _recentContentItems
                    .Where(existing => !existing.IconResolved && !existing.NeedsIconFor(artworkRevision))
                    .GroupBy(Services.SearchResultRanker.GetIdentityKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

                var engineItems = await _searchEngine.GetRecommendationsAsync(token);
                // History entries may still need .lnk reads. Only touch the live icons on the UI thread.
                loadedItems = await Task.Run(() => BuildRecommendationItems(
                    engineItems, _historyService.RecentResults, token), token);
                token.ThrowIfCancellationRequested();
                // The old list remains visible until this refresh finishes. Path and
                // AUMID identify a row, not a version of its artwork. Revalidate via
                // the versioned icon cache, preserving only active retry cooldowns.
                if (hadRecommendationCache)
                {
                    if (!CanReplaceRecommendations()) return;
                    _fileMetaService.InvalidatePackageLogos();
                }
                foreach (var item in loadedItems)
                {
                    if (previousByKey.TryGetValue(Services.SearchResultRanker.GetIdentityKey(item), out SearchResultItem? cached))
                    {
                        item.Icon = cached.Icon;
                        item.IconResolved = cached.IconResolved;
                        item.IconRetryAt = cached.IconRetryAt;
                        item.IconArtworkRevision = cached.IconArtworkRevision;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.Log($"[SearchPopup] Failed to load recommendations: {ex.Message}");
            }
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        if (!recommendationsEnabled)
        {
            ReplaceRecommendationItems([]);
            _lastRecommendationLoadUtc = DateTime.MinValue;
            return;
        }

        // On the first application open, publish the inexpensive recommendation
        // identities immediately. Resolving every shell icon can take noticeably
        // longer on a cold Windows shell cache; keeping the list private until that
        // finishes makes the popup look empty even though the apps are already known.
        if (!hadRecommendationCache)
        {
            ReplaceRecommendationItems(loadedItems);
            Services.IconDeliveryDiagnostics.RecordRecommendationList(Environment.TickCount64 - startedAt);
            if (loadedItems.Count > 0)
            {
                _ = CompletePublishedRecommendationEnrichmentAsync(
                    loadedItems,
                    generation,
                    token,
                    startedAt);
            }

            return;
        }

        // Do not replace a useful cache with an empty transient refresh result.
        if (loadedItems.Count == 0)
        {
            return;
        }

        // Shortcut and executable recommendations use their real app icons.
        // Enrich the replacement list off-screen without blocking on file stats.
        await _fileMetaService.EnrichRecommendationIconsAsync(
            loadedItems,
            onProgress: null,
            token: token,
            hideShortcutArrowOverlay: true);

        if (!CanReplaceRecommendations()) return;
        ReplaceRecommendationItems(loadedItems);

        // Mark the cache timestamp so subsequent popup opens can skip the load
        // and display icons immediately.
        _lastRecommendationLoadUtc = DateTime.UtcNow;
    }

    private static List<SearchResultItem> BuildRecommendationItems(
        IEnumerable<SearchRecommendationItem> candidates, IReadOnlyList<SearchRecommendationItem> recent,
        CancellationToken token)
    {
        var result = new List<SearchResultItem>();
        var deduplicator = new Helpers.AppRecommendationDeduplicator();
        foreach (var candidate in candidates.Concat(recent))
        {
            token.ThrowIfCancellationRequested();
            if (!candidate.IsApplication || Services.SearchApplication.IsUninstaller(candidate.Title)) continue;

            var keys = candidate.ResolvedIdentityKeys ?? Helpers.AppRecommendationIdentity.ResolveKeys(
                candidate.DetailPath, candidate.Title, candidate.AppUserModelId);
            if (!deduplicator.TryAccept(candidate.DetailPath, candidate.Title, keys, out string canonicalKey)) continue;

            var item = ToResultItem(candidate, recent.Contains(candidate));
            item.RecommendationKey = canonicalKey;
            result.Add(item);
        }
        return result;
    }

    internal async Task RefreshRecommendationArtworkAsync()
    {
        if (_isDisposed || !HasRecommendationCache) return;
        long generation = Volatile.Read(ref _recommendationGeneration);
        int revision = _fileMetaService.ArtworkRevision;
        var items = BuildPrioritizedRecommendationEnrichmentList(_recentContentItems)
            .Where(item => item.NeedsIconFor(revision)).ToArray();
        if (items.Length == 0) return;
        var token = _recommendationCts is { IsCancellationRequested: false } active
            ? active.Token : CancellationToken.None;
        await _fileMetaService.EnrichRecommendationIconsAsync(items, null, token);
        if (!_isDisposed && !token.IsCancellationRequested &&
            generation == Volatile.Read(ref _recommendationGeneration))
            RecommendationIconsResolved?.Invoke(items);
    }

    private async Task CompletePublishedRecommendationEnrichmentAsync(
        List<SearchResultItem> publishedItems,
        long generation,
        CancellationToken token,
        long? coldStart = null)
    {
        _isRecommendationEnrichmentInFlight = true;
        try
        {
            IReadOnlyList<SearchResultItem> prioritizedItems =
                BuildPrioritizedRecommendationEnrichmentList(publishedItems);

            // A single UI post drains concurrent completions. Only newly available
            // icons are published; an old popup generation cannot repaint the new one.
            var pending = new List<SearchResultItem>();
            void NotifyIconsProgress(SearchResultItem item)
            {
                if (token.IsCancellationRequested || _isDisposed) return;
                lock (pending)
                {
                    pending.Add(item);
                    if (pending.Count != 1) return;
                }

                if (_uiContext is null) DispatchOnUi(null);
                else _uiContext.Post(DispatchOnUi, null);
            }

            void DispatchOnUi(object? _)
            {
                if (_isDisposed || token.IsCancellationRequested ||
                    generation != Volatile.Read(ref _recommendationGeneration)) return;

                SearchResultItem[] changed;
                lock (pending)
                {
                    changed = pending.ToArray();
                    pending.Clear();
                }
                if (coldStart is long start)
                {
                    Services.IconDeliveryDiagnostics.RecordFirstRecommendationIcon(Environment.TickCount64 - start);
                }
                RecommendationIconsResolved?.Invoke(changed);
            }

            await _fileMetaService.EnrichRecommendationIconsAsync(
                prioritizedItems,
                NotifyIconsProgress,
                token,
                hideShortcutArrowOverlay: true);

            if (coldStart.HasValue && !token.IsCancellationRequested &&
                generation == Volatile.Read(ref _recommendationGeneration))
            {
                _lastRecommendationLoadUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _recommendationGeneration))
            {
                _isRecommendationEnrichmentInFlight = false;
            }
        }
    }

    private List<SearchResultItem> BuildPrioritizedRecommendationEnrichmentList(
        List<SearchResultItem> allItems)
    {
        var result = new List<SearchResultItem>(allItems.Count);
        var seen = new HashSet<SearchResultItem>(ReferenceEqualityComparer.Instance);

        // Wave 1 priority: top-level visible app tiles and the 2x2 preview icons of visible folders.
        foreach (RecommendedGridEntry entry in RecommendedEntries)
        {
            if (!entry.IsFolder)
            {
                if (entry.AppItem is { } app && seen.Add(app))
                {
                    result.Add(app);
                }
            }
            else
            {
                int previewCount = Math.Min(4, entry.FolderItems.Count);
                for (int i = 0; i < previewCount; i++)
                {
                    if (seen.Add(entry.FolderItems[i]))
                    {
                        result.Add(entry.FolderItems[i]);
                    }
                }
            }
        }

        // Wave 2 priority: remaining items inside folders.
        foreach (RecommendedGridEntry entry in RecommendedEntries)
        {
            if (!entry.IsFolder)
            {
                continue;
            }

            for (int i = 4; i < entry.FolderItems.Count; i++)
            {
                if (seen.Add(entry.FolderItems[i]))
                {
                    result.Add(entry.FolderItems[i]);
                }
            }
        }

        // Wave 3 priority: hidden items and any remaining items.
        foreach (SearchResultItem item in allItems)
        {
            if (seen.Add(item))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private void ReplaceRecommendationItems(
        IReadOnlyCollection<SearchResultItem> items)
    {
        _recentContentItems.Clear();
        _recentContentItems.AddRange(items);
        RebuildEmptyStateItems();
    }

    /// <summary>
    /// Rebuilds the application recommendation pool and, when no query is active,
    /// the tab bar.
    /// </summary>
    private void RebuildEmptyStateItems()
    {
        var projection = _recommendationLayoutService.BuildProjection(
            _recentContentItems,
            DefaultFolderName);

        _emptyStateItems.Clear();
        _emptyStateItems.AddRange(projection.VisibleFlatItems);

        ReconcileRecommendedEntries(RecommendedEntries, projection.VisibleEntries);
        Services.SearchResultCollectionReconciler.Reconcile(
            HiddenRecommendations,
            projection.HiddenItems);

        HasRecommendedEntries = RecommendedEntries.Count > 0;
        HiddenRecommendationCount = HiddenRecommendations.Count;
        HasHiddenRecommendations = HiddenRecommendationCount > 0;

        if (!IsQueryActive)
        {
            RebuildTabs();
        }

        RecommendationLayoutUpdated?.Invoke();
    }

    private string DefaultFolderName =>
        _localizationService.T("Search.Recommend.DefaultFolderName");

    internal static void ReconcileRecommendedEntries(
        ObservableCollection<RecommendedGridEntry> current,
        IReadOnlyList<RecommendedGridEntry> incoming)
    {
        var existingByKey = new Dictionary<string, RecommendedGridEntry>(
            StringComparer.OrdinalIgnoreCase);
        foreach (RecommendedGridEntry entry in current)
        {
            existingByKey[entry.EntryKey] = entry;
        }

        var seenTargetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var target = new List<RecommendedGridEntry>(incoming.Count);
        foreach (RecommendedGridEntry entry in incoming)
        {
            if (!seenTargetKeys.Add(entry.EntryKey))
            {
                continue;
            }

            if (existingByKey.TryGetValue(entry.EntryKey, out RecommendedGridEntry? existing) &&
                existing.IsFolder == entry.IsFolder &&
                string.Equals(existing.Label, entry.Label, StringComparison.Ordinal) &&
                (!entry.IsFolder
                    ? ReferenceEquals(existing.AppItem, entry.AppItem)
                    : HasSameItemReferences(existing.FolderItems, entry.FolderItems)))
            {
                target.Add(existing);
            }
            else
            {
                target.Add(entry);
            }
        }

        for (int index = 0; index < target.Count; index++)
        {
            RecommendedGridEntry desired = target[index];
            if (index < current.Count && ReferenceEquals(current[index], desired))
            {
                continue;
            }

            int existingIndex = -1;
            for (int searchIndex = index + 1; searchIndex < current.Count; searchIndex++)
            {
                if (ReferenceEquals(current[searchIndex], desired))
                {
                    existingIndex = searchIndex;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                // Avoid ObservableCollection.Move: WinUI 3 ItemsRepeater + UniformGridLayout
                // can desynchronize virtualized container indices on NotifyCollectionChangedAction.Move.
                current.RemoveAt(existingIndex);
                current.Insert(index, desired);
                continue;
            }

            if (index < current.Count &&
                string.Equals(current[index].EntryKey, desired.EntryKey, StringComparison.OrdinalIgnoreCase))
            {
                current[index] = desired;
            }
            else
            {
                current.Insert(index, desired);
            }
        }

        while (current.Count > target.Count)
        {
            current.RemoveAt(current.Count - 1);
        }
    }

    private static bool HasSameItemReferences(
        IReadOnlyList<SearchResultItem> left,
        IReadOnlyList<SearchResultItem> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int index = 0; index < left.Count; index++)
        {
            if (!ReferenceEquals(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }

    private List<string> GetCurrentVisibleAppKeys() =>
        _emptyStateItems
            .Select(Helpers.AppRecommendationIdentity.GetCanonicalKey)
            .ToList();

    private bool _isRecommendationEnrichmentInFlight;

    public void HideRecommendation(SearchResultItem item)
    {
        string appKey = Helpers.AppRecommendationIdentity.GetCanonicalKey(item);
        if (_recommendationLayoutService.HideApp(appKey, GetCurrentVisibleAppKeys()))
        {
            RebuildEmptyStateItems();
        }
    }

    public int HideRecommendations(IEnumerable<SearchResultItem> items)
    {
        var keys = items
            .Select(Helpers.AppRecommendationIdentity.GetCanonicalKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        int hidden = _recommendationLayoutService.HideApps(keys, GetCurrentVisibleAppKeys());
        if (hidden > 0)
        {
            RebuildEmptyStateItems();
        }

        return hidden;
    }

    public void UnhideRecommendation(SearchResultItem item)
    {
        string appKey = Helpers.AppRecommendationIdentity.GetCanonicalKey(item);
        if (_recommendationLayoutService.UnhideApp(appKey))
        {
            RebuildEmptyStateItems();
        }
    }

    public void UnhideAllRecommendations()
    {
        if (_recommendationLayoutService.UnhideAllApps() > 0)
        {
            RebuildEmptyStateItems();
        }
    }

    public bool MoveRecommendationEntry(string sourceEntryKey, int targetIndex)
    {
        bool moved = _recommendationLayoutService.MoveTopLevelEntry(
            sourceEntryKey,
            targetIndex,
            GetCurrentVisibleAppKeys());
        if (moved)
        {
            RebuildEmptyStateItems();
        }

        return moved;
    }

    public bool MoveRecommendationEntries(IReadOnlyList<string> sourceEntryKeys, int targetIndex)
    {
        bool moved = _recommendationLayoutService.MoveTopLevelEntries(
            sourceEntryKeys,
            targetIndex,
            GetCurrentVisibleAppKeys());
        if (moved)
        {
            RebuildEmptyStateItems();
        }

        return moved;
    }

    public string? MergeRecommendationIntoFolder(string draggedAppKey, string targetEntryKey)
    {
        string? folderId = _recommendationLayoutService.MergeIntoFolder(
            draggedAppKey,
            targetEntryKey,
            DefaultFolderName,
            GetCurrentVisibleAppKeys());
        if (folderId is not null)
        {
            RebuildEmptyStateItems();
        }

        return folderId;
    }

    public string? MergeRecommendationsIntoFolder(
        IReadOnlyList<string> draggedAppKeys,
        string targetEntryKey)
    {
        string? folderId = _recommendationLayoutService.MergeAppsIntoFolder(
            draggedAppKeys,
            targetEntryKey,
            DefaultFolderName,
            GetCurrentVisibleAppKeys());
        if (folderId is not null)
        {
            RebuildEmptyStateItems();
        }

        return folderId;
    }

    public string? CreateFolderFromRecommendation(SearchResultItem item)
    {
        string appKey = Helpers.AppRecommendationIdentity.GetCanonicalKey(item);
        string? folderId = _recommendationLayoutService.CreateFolderFromApp(
            appKey,
            DefaultFolderName,
            GetCurrentVisibleAppKeys());
        if (folderId is not null)
        {
            RebuildEmptyStateItems();
        }

        return folderId;
    }

    public bool ReorderFolderRecommendation(string folderId, string draggedAppKey, int targetIndex)
    {
        bool reordered = _recommendationLayoutService.ReorderInsideFolder(
            folderId,
            draggedAppKey,
            targetIndex,
            GetCurrentVisibleAppKeys());
        if (reordered)
        {
            RebuildEmptyStateItems();
        }

        return reordered;
    }

    public bool RemoveRecommendationFromFolder(
        string folderId,
        SearchResultItem item,
        out bool folderStillExists)
    {
        string appKey = Helpers.AppRecommendationIdentity.GetCanonicalKey(item);
        bool removed = _recommendationLayoutService.RemoveFromFolder(
            folderId,
            appKey,
            GetCurrentVisibleAppKeys(),
            out folderStillExists);
        if (removed)
        {
            RebuildEmptyStateItems();
        }

        return removed;
    }

    public bool DissolveRecommendationFolder(string folderId)
    {
        bool dissolved = _recommendationLayoutService.DissolveFolder(
            folderId,
            GetCurrentVisibleAppKeys());
        if (dissolved)
        {
            RebuildEmptyStateItems();
        }

        return dissolved;
    }

    public bool RenameRecommendationFolder(string folderId, string? newName)
    {
        bool renamed = _recommendationLayoutService.RenameFolder(
            folderId,
            newName,
            DefaultFolderName);
        if (renamed)
        {
            RebuildEmptyStateItems();
        }

        return renamed;
    }

    public IReadOnlyList<RecommendationFolderSummary> GetRecommendationFolders() =>
        _recommendationLayoutService.GetFolders(DefaultFolderName);

    public RecommendedGridEntry? FindRecommendedFolder(string? folderId)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            return null;
        }

        return RecommendedEntries.FirstOrDefault(entry =>
            entry.IsFolder &&
            string.Equals(entry.FolderId, folderId, StringComparison.OrdinalIgnoreCase));
    }

    private void OnEverythingConnectionChanged(Contracts.EverythingConnectionSnapshot _)
    {
        PostToUi(UpdateEverythingPromptState);
    }

    private void OnSettingsChanged()
    {
        PostToUi(() =>
        {
            string currentDefaultSort = NormalizeDefaultSortSetting(
                _settingsService.Settings.Search.SearchDefaultSortColumn);
            bool currentShowSortHeader = _settingsService.Settings.Search.SearchShowSortHeader;
            bool sortHeaderTurnedOff = _lastObservedShowSortHeader && !currentShowSortHeader;
            _lastObservedShowSortHeader = currentShowSortHeader;

            if (!string.Equals(currentDefaultSort, _lastAppliedDefaultSortSetting, StringComparison.Ordinal) ||
                sortHeaderTurnedOff)
            {
                ApplyDefaultSortFromSettings();
            }

            UpdateEverythingPromptState();
            RebuildTabs();
            if (IsQueryActive && !string.IsNullOrWhiteSpace(Query))
            {
                _ = RefreshCurrentQueryAsync();
            }
            else if (!IsQueryActive)
            {
                _ = LoadRecommendationsAsync();
            }
            _ = EnsureEverythingConnectionProbedAsync();
        });
    }

    public void EnsureDeskBoxContentSearchSynced(bool enabled)
    {
        _searchEngine.SetDeskBoxContentSearchEnabled(enabled);
    }

    public void RefreshActiveSearchAndTabs(bool rerunSearch)
    {
        RebuildTabs();
        if (rerunSearch && IsQueryActive && !string.IsNullOrWhiteSpace(Query))
        {
            _ = RefreshCurrentQueryAsync();
        }
        else
        {
            RebuildCurrentResults(preserveSelection: true);
        }
    }

    private void PostToUi(Action action)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ =>
            {
                if (!_isDisposed)
                {
                    action();
                }
            }, null);
        }
        else
        {
            action();
        }
    }

    public async Task EnsureEverythingConnectionProbedAsync()
    {
        if (_isDisposed || Interlocked.Exchange(ref _everythingProbeRunning, 1) != 0)
        {
            return;
        }

        try
        {
            await _searchEngine.EverythingProvider.RefreshConnectionAsync(
                allowIpcProbe: _settingsService.Settings.Search.SearchEverythingEnabled);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Everything connection probe failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _everythingProbeRunning, 0);
        }
    }

    public void UpdateEverythingPromptState()
    {
        if (_isDisposed)
        {
            return;
        }

        Contracts.EverythingConnectionSnapshot snapshot = _searchEngine.EverythingProvider.CurrentSnapshot;
        EverythingConnectionState state = snapshot.State;
        if (state == EverythingConnectionState.Connected)
        {
            _recommendationLayoutService.ResetEverythingPromptDismissal();
            IsEverythingPromptVisible = false;
            return;
        }

        if (state == EverythingConnectionState.Unknown)
        {
            IsEverythingPromptVisible = false;
            return;
        }

        if (state == EverythingConnectionState.Checking)
        {
            // Preserve the current banner state while a background probe is in flight
            // so reopening the popup never blinks an already-visible prompt off and on.
            return;
        }

        bool everythingEnabled = _settingsService.Settings.Search.SearchEverythingEnabled;
        if (_recommendationLayoutService.IsEverythingPromptDismissed(everythingEnabled))
        {
            IsEverythingPromptVisible = false;
            return;
        }

        bool isLertaro = IsLertaroEffectiveProvider(snapshot);
        (string textKey, string actionKey, bool isWarning) = state switch
        {
            EverythingConnectionState.NotInstalled => (
                isLertaro ? "Search.EverythingBanner.NotInstalledLertaro" : "Search.EverythingBanner.NotInstalled",
                "Search.EverythingBanner.ConnectAction",
                false),
            EverythingConnectionState.NotConfirmed => (
                isLertaro ? "Search.EverythingBanner.NotConfirmedLertaro" : "Search.EverythingBanner.NotConfirmed",
                "Search.EverythingBanner.ConnectAction",
                false),
            EverythingConnectionState.NotRunning => (
                isLertaro ? "Search.EverythingBanner.NotRunningLertaro" : "Search.EverythingBanner.NotRunning",
                "Search.EverythingBanner.ConfigureAction",
                true),
            EverythingConnectionState.LoadingDatabase => (
                "Search.EverythingBanner.LoadingDatabase",
                "Search.EverythingBanner.ConfigureAction",
                false),
            _ => (
                isLertaro ? "Search.EverythingBanner.UnavailableLertaro" : "Search.EverythingBanner.Unavailable",
                "Search.EverythingBanner.ConfigureAction",
                true)
        };

        EverythingPromptText = _localizationService.T(textKey);
        EverythingPromptActionText = _localizationService.T(actionKey);
        IsEverythingPromptWarning = isWarning;
        IsEverythingPromptVisible = true;
        OnPropertyChanged(nameof(IsFileSearchProviderUnavailable));
    }

    public void DismissEverythingPrompt()
    {
        _recommendationLayoutService.DismissEverythingPrompt(
            _settingsService.Settings.Search.SearchEverythingEnabled);
        IsEverythingPromptVisible = false;
    }

    private static SearchResultItem ToResultItem(SearchRecommendationItem rec, bool fromHistory) => new()
    {
        RecentOrigin = fromHistory ? rec : null,
        Kind = rec.Kind,
        Title = rec.Title,
        Subtitle = rec.Subtitle,
        DetailPath = rec.DetailPath,
        AppUserModelId = rec.AppUserModelId,
        Glyph = rec.Glyph,
        ActionId = rec.ActionId,
        TodoWidgetId = rec.TodoWidgetId,
        TodoItemId = rec.TodoItemId,
        QuickCaptureItemId = rec.QuickCaptureItemId,
        CustomWidgetId = rec.CustomWidgetId,
        CustomWidgetItemId = rec.CustomWidgetItemId,
        HistoryQuery = rec.HistoryQuery
    };

    /// <summary>
    /// Performs search with debouncing, then rebuilds the tab bar from the flat
    /// result pool and kicks off lazy metadata enrichment.
    /// </summary>
    // Settings, file operations and explicit reloads can all land between
    // a keystroke and its first page. They must not cancel Enter's request.
    private async Task RefreshCurrentQueryAsync(SearchRefreshKind kind = SearchRefreshKind.ProviderUpdate)
    {
        var query = Query;
        if (IsSearching && _appliedQuery != query)
        {
            long pending = Volatile.Read(ref _searchGeneration);
            await _userQueryTask;
            if (_isDisposed || pending != Volatile.Read(ref _searchGeneration) || Query != query) return;
        }
        await SearchAsync(query, kind);
    }

    private async Task SearchAsync(string query, SearchRefreshKind refreshKind,
        Services.SearchPosition? restore = null)
    {
        CancelCurrentSearch();
        long generation = Interlocked.Increment(ref _searchGeneration);

        if (string.IsNullOrWhiteSpace(query))
        {
            bool previousBatch = IsBatchUpdatingResults;
            IsBatchUpdatingResults = true;
            try
            {
                _allResults = [];
                _nextFileResultOffset = 0;
                IsQueryActive = false;
                HasResults = false;
                HasMoreResults = false;
                TotalResultCount = 0;
                IsSearching = false;
                StatusText = string.Empty;
                // Refresh history — the previous query may have just been recorded.
                RebuildEmptyStateItems();
            }
            finally
            {
                IsBatchUpdatingResults = previousBatch;
            }

            if (!previousBatch)
            {
                OnPropertyChanged(nameof(HasResults));
            }

            return;
        }

        var searchCts = new CancellationTokenSource();
        _searchCts = searchCts;
        CancellationToken token = searchCts.Token;
        if (refreshKind == SearchRefreshKind.UserQuery)
        {
            _nextFileResultOffset = 0;
        }

        // Keep visible results and selection alive while an active query transitions
        // to the next typed character so the split Details sidebar and result list
        // reconcile atomically in a single frame instead of collapsing to empty mid-keystroke.
        bool preserveVisibleResults = IsQueryActive && HasResults;
        if (!preserveVisibleResults)
        {
            _allResults = [];
        }
        IsQueryActive = true;
        if (!preserveVisibleResults)
        {
            HasResults = false;
        }
        IsSearching = refreshKind != SearchRefreshKind.LoadMore;
        if (IsSearching)
        {
            StatusText = _localizationService.T("Search.Status.Searching");
        }
        if (!preserveVisibleResults)
        {
            RebuildTabs();
        }

        try
        {
            int fileResultOffset = refreshKind == SearchRefreshKind.LoadMore
                ? _nextFileResultOffset
                : 0;
            int fileResultPageSize = refreshKind switch
            {
                SearchRefreshKind.ProviderUpdate => Math.Max(
                    Services.SearchEngineService.InitialFileResultPageSize,
                    _nextFileResultOffset),
                SearchRefreshKind.LoadMore => Services.SearchEngineService.FileResultPageSize,
                _ => Math.Max(Services.SearchEngineService.InitialFileResultPageSize, restore?.LoadedFiles ?? 0)
            };
            SearchResponse response = await _searchEngine.SearchPageAsync(
                query,
                fileResultOffset,
                fileResultPageSize,
                token);
            if (token.IsCancellationRequested ||
                generation != Volatile.Read(ref _searchGeneration))
            {
                return;
            }

            // Incomplete background results did not publish a frame.
            if (refreshKind == SearchRefreshKind.ProviderUpdate && !response.IsComplete) return;
            ApplySearchResponse(response, token, refreshKind);
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _searchGeneration)) return;
            _appliedQuery = query;
            if (restore is not null) RestoreResultSelection(restore);
        }
        catch (OperationCanceledException)
        {
            // Search was cancelled by new query
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Search error: {ex.Message}");
            StatusText = _localizationService.T("Search.Status.Error");
        }
        finally
        {
            if (generation == Volatile.Read(ref _searchGeneration))
            {
                IsSearching = false;
            }
        }
    }

    public async Task LoadMoreResultsAsync()
    {
        if (_isDisposed ||
            !HasMoreResults || IsSearching || !CanUseResults ||
            Interlocked.Exchange(ref _loadMoreRunning, 1) != 0)
        {
            return;
        }

        IsLoadingMore = true;
        try
        {
            await SearchAsync(Query, SearchRefreshKind.LoadMore);
        }
        finally
        {
            IsLoadingMore = false;
            Volatile.Write(ref _loadMoreRunning, 0);
        }
    }

    private void ApplySearchResponse(
        SearchResponse response,
        CancellationToken token,
        SearchRefreshKind refreshKind)
    {
        List<SearchResultItem> incoming = response.RankedItems.Count > 0
            ? response.RankedItems.ToList()
            : response.Groups.SelectMany(g => g.Items).ToList();

        // Stamp each result with localized type, size, and modified-date labels once (cheap, zero I/O).
        foreach (SearchResultItem item in incoming)
        {
            item.TypeDisplay = GetTypeDisplay(item);
            if (item.FileSize is { } bytes && string.IsNullOrEmpty(item.SizeDisplay))
            {
                item.SizeDisplay = Services.FileMetaService.FormatSize(bytes);
            }

            if ((item.ModifiedAt ?? item.CreatedAt) is { } timestamp && string.IsNullOrEmpty(item.DateDisplay))
            {
                item.DateDisplay = Services.FileMetaService.FormatDate(timestamp.LocalDateTime);
            }
        }

        if (refreshKind == SearchRefreshKind.LoadMore)
        {
            incoming = MergeLoadedPage(_allResults, incoming);
        }

        bool backgroundResultUnchanged = refreshKind == SearchRefreshKind.ProviderUpdate && _appliedQuery == Query &&
            Services.SearchResultCollectionReconciler.HasSameIdentitySequence(
                _allResults,
                incoming);

        if (backgroundResultUnchanged)
        {
            // No visual update means no row recycling, selection reset, or entrance
            // animation while unrelated files are being written elsewhere. Paging
            // metadata may still change as the resident index grows.
            HasMoreResults = response.HasMoreResults;
            TotalResultCount = response.TotalResultCount;
            _nextFileResultOffset = response.NextFileResultOffset;
            return;
        }

        // Reuse identities across user results, loaded pages, and background
        // refreshes. This keeps logical selection and resolved shell metadata stable.
        _allResults = Services.SearchResultCollectionReconciler.ReuseExistingInstances(
            _allResults,
            incoming);

        IsQueryActive = true;
        IsApplyingBackgroundResultRefresh = refreshKind != SearchRefreshKind.UserQuery;
        IsBatchUpdatingResults = true;
        try
        {
            HasResults = _allResults.Count > 0;
            HasMoreResults = response.HasMoreResults;
            TotalResultCount = response.TotalResultCount;
            _nextFileResultOffset = response.NextFileResultOffset;
            StatusText = GetSearchStatusText(response);
            RebuildTabs(newQueryResults: refreshKind == SearchRefreshKind.UserQuery && _appliedQuery is null);
            RebuildCurrentResults(preserveSelection: refreshKind != SearchRefreshKind.UserQuery);
        }
        finally
        {
            IsBatchUpdatingResults = false;
            OnPropertyChanged(nameof(HasCurrentResults));
            IsApplyingBackgroundResultRefresh = false;
        }

        if (response.IsComplete)
        {
            _ = EnrichResultsAsync(
                _allResults.Take(MaxEnrichedSearchResults).ToList(),
                token);
        }
    }

    private static List<SearchResultItem> MergeLoadedPage(
        IReadOnlyList<SearchResultItem> current,
        IReadOnlyList<SearchResultItem> page)
    {
        var byIdentity = new Dictionary<string, SearchResultItem>(
            StringComparer.OrdinalIgnoreCase);
        foreach (SearchResultItem item in current)
        {
            byIdentity[Services.SearchResultRanker.GetIdentityKey(item)] = item;
        }

        foreach (SearchResultItem item in page)
        {
            string identity = Services.SearchResultRanker.GetIdentityKey(item);
            if (!byIdentity.ContainsKey(identity))
            {
                byIdentity[identity] = item;
            }
        }

        return byIdentity.Values
            .OrderByDescending(item => item.RelevanceScore)
            .ThenByDescending(item => item.ModifiedAt)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private bool IsLertaroEffectiveProvider(Contracts.EverythingConnectionSnapshot snapshot)
    {
        string configured = SearchSettingsSlice.NormalizeFileIndexProvider(
            _settingsService.Settings.Search.SearchFileIndexProvider);
        if (string.Equals(configured, SearchSettingsSlice.FileIndexProviderLertaro, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(configured, SearchSettingsSlice.FileIndexProviderEverything, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(
            snapshot.ActiveProvider,
            SearchSettingsSlice.FileIndexProviderLertaro,
            StringComparison.OrdinalIgnoreCase);
    }

    private string GetSearchStatusText(SearchResponse response)
    {
        Contracts.EverythingConnectionSnapshot snapshot = _searchEngine.EverythingProvider.CurrentSnapshot;
        bool isLertaro = IsLertaroEffectiveProvider(snapshot);
        string? providerStatusKey = response.FileProviderState switch
        {
            EverythingConnectionState.NotConfirmed =>
                isLertaro
                    ? "Settings.Search.Everything.Status.NotConfirmedLertaro"
                    : "Settings.Search.Everything.Status.NotConfirmed",
            EverythingConnectionState.NotInstalled =>
                isLertaro
                    ? "Settings.Search.Everything.Status.NotInstalledLertaro"
                    : "Settings.Search.Everything.Status.NotInstalled",
            EverythingConnectionState.NotRunning =>
                isLertaro
                    ? "Settings.Search.Everything.Status.NotRunningLertaro"
                    : "Settings.Search.Everything.Status.NotRunning",
            EverythingConnectionState.PermissionMismatch =>
                "Settings.Search.Everything.Status.PermissionMismatch",
            EverythingConnectionState.IpcUnavailable => snapshot.DiagnosticCode switch
            {
                "ipc-owned-by-everything" => "Settings.Search.Everything.Status.IpcOwnedByEverything",
                "ipc-owned-by-lertaro" => "Settings.Search.Everything.Status.IpcOwnedByLertaro",
                _ => isLertaro
                    ? "Settings.Search.Everything.Status.IpcUnavailableLertaro"
                    : "Settings.Search.Everything.Status.IpcUnavailable"
            },
            EverythingConnectionState.SdkUnavailable =>
                "Settings.Search.Everything.Status.SdkUnavailable",
            EverythingConnectionState.Error =>
                "Search.Status.Error",
            _ => null
        };
        if (providerStatusKey is not null)
        {
            return _localizationService.T(providerStatusKey);
        }

        return string.Format(
            _localizationService.T(response.IsComplete
                ? "Search.Status.Results"
                : "Search.Status.PartialResults"),
            response.TotalResultCount,
            response.Elapsed.TotalMilliseconds);
    }

    internal void CancelPendingSearch()
    {
        Interlocked.Increment(ref _searchGeneration);
        CancelCurrentSearch();
    }

    private void CancelCurrentSearch()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _searchCts, null);
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        finally
        {
            previous.Dispose();
        }
    }

    /// <summary>
    /// Fills in icons/sizes/dates for a result batch in the background, then
    /// re-renders the current tab (preserving the selection) so the new
    /// metadata becomes visible.
    /// </summary>
    private async Task EnrichResultsAsync(
        List<SearchResultItem> items,
        CancellationToken token,
        bool hideShortcutArrowOverlay = false)
    {
        _ = hideShortcutArrowOverlay;
        try
        {
            bool sortDependsOnStats = SortColumn is ResultSortColumn.Size or ResultSortColumn.Date;
            if (!sortDependsOnStats)
            {
                await Task.Delay(220, token);
            }

            if (sortDependsOnStats)
            {
                var pending = items
                    .Where(item => !item.StatsResolved)
                    .Select(EnsureResultStatsAsync)
                    .ToList();
                if (pending.Count > 0)
                {
                    await Task.WhenAll(pending);
                }
            }
            else
            {
                foreach (SearchResultItem item in items)
                {
                    if (token.IsCancellationRequested || _isDisposed)
                    {
                        return;
                    }

                    if (item.NeedsMetadata)
                    {
                        await EnsureResultMetadataAsync(item);
                    }
                }
            }

            if (token.IsCancellationRequested || _isDisposed)
            {
                return;
            }

            if (sortDependsOnStats)
            {
                RebuildCurrentResults(preserveSelection: true);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query — ignore.
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Metadata enrichment error: {ex.Message}");
        }
    }

    public Task EnsureResultMetadataAsync(SearchResultItem item) =>
        Task.WhenAll(EnsureResultIconAsync(item), EnsureResultStatsAsync(item));

    internal Task EnsureResultIconAsync(SearchResultItem item) => EnsureResultPartAsync(item, stats: false);
    internal Task EnsureResultStatsAsync(SearchResultItem item) => EnsureResultPartAsync(item, stats: true);

    // A reused result may still have a cancelled task from the previous query.
    // Share work with the details pane and prefetch only within the same query.
    private Task EnsureResultPartAsync(SearchResultItem item, bool stats)
    {
        if (_isDisposed || (stats ? item.StatsResolved : !item.NeedsIcon) ||
            !Services.FileMetaService.CanEnrich(item)) return Task.CompletedTask;

        CancellationToken token = _searchCts?.Token ?? CancellationToken.None;
        var key = (item, stats, token, stats ? 0 : Helpers.IconHelper.ShellArtworkRevision);
        lock (_metadataTaskGate)
        {
            if (_metadataTasks.TryGetValue(key, out var existing)) return existing;

            Task task = EnrichVisibleResultAsync(item, stats, token);
            if (task.IsCompleted) return task;
            _metadataTasks[key] = task;
            _ = task.ContinueWith(
                _ =>
                {
                    lock (_metadataTaskGate)
                    {
                        if (_metadataTasks.TryGetValue(key, out var current) && ReferenceEquals(current, task))
                            _metadataTasks.Remove(key);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }
    }

    private async Task EnrichVisibleResultAsync(SearchResultItem item, bool stats, CancellationToken token)
    {
        try
        {
            if (!stats)
            {
                await _fileMetaService.EnrichIconAsync(item, token);
                return;
            }

            await _fileMetaService.EnrichStatsAsync(item, token);
            if (!token.IsCancellationRequested && string.IsNullOrEmpty(item.TypeDisplay))
            {
                item.TypeDisplay = GetTypeDisplay(item);
            }
        }
        catch (OperationCanceledException)
        {
            // The row belonged to a superseded query.
        }
        catch (ObjectDisposedException)
        {
            // The popup closed while the row metadata was being resolved.
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Visible metadata enrichment error: {ex.Message}");
        }
    }

    private readonly record struct TabSpec(
        string Id,
        string NameKey,
        string Glyph,
        Func<SearchResultItem, bool> Predicate,
        bool SupportsFileSort);

    private bool IsCategoryAvailableForTab(in SearchCategoryEntry entry)
    {
        if (!entry.SearchEnabled || !entry.TabShown)
        {
            return false;
        }

        AppSettings appSettings = _settingsService.Settings;
        SearchSettingsSlice search = appSettings.Search;
        if (entry.Id is SearchSettingsSlice.CategoryTodo or SearchSettingsSlice.CategoryNote or SearchSettingsSlice.CategoryWidget &&
            !search.SearchIncludeDeskBoxContent)
        {
            return false;
        }

        if (entry.Id == SearchSettingsSlice.CategoryClipboard && !search.SearchIncludeClipboard)
        {
            return false;
        }

        if (!SearchSettingsSlice.IsCategoryFeatureEnabled(appSettings, entry.Id))
        {
            return false;
        }

        return true;
    }

    private SearchTabItem? ResolveQueryTab(string requestedId)
    {
        // The engine already applied the inline scope. A second category can hide every hit.
        if (IsQueryActive && Services.SearchQuerySyntaxParser.Parse(Query).HasScopeFilter)
            requestedId = SearchSettingsSlice.CategoryAll;
        return Tabs.FirstOrDefault(tab => tab.Id == requestedId);
    }

    /// <summary>
    /// Rebuilds top-level category pills according to <see cref="SearchSettingsSlice.SearchCategoryBarMode"/>
    /// and the user's ordered <see cref="SearchSettingsSlice.SearchCategoryLayout"/>:
    /// - Enabled category tabs stay visible in their configured order while results are shown.
    /// - "hidden": hides the category bar completely and keeps the unified "all" pool active.
    /// </summary>
    private void RebuildTabs(bool newQueryResults = false)
    {
        string? previousTabId = SelectedTab?.Id;
        string categoryMode = NormalizeCategoryBarMode(
            _settingsService.Settings.Search.SearchCategoryBarMode);
        string preferredTabId = IsQueryActive && previousTabId is null or "home"
            ? NormalizeDefaultTab(_settingsService.Settings.Search.SearchDefaultTab)
            : previousTabId ?? string.Empty;

        List<TabSpec> desiredSpecs = [];
        if (IsQueryActive)
        {
            desiredSpecs.Add(new TabSpec(
                SearchSettingsSlice.CategoryAll,
                "Search.Tab.All",
                "\uE71D",
                static _ => true,
                SupportsFileSort: true));

            if (categoryMode != "hidden")
            {
                IReadOnlyList<SearchCategoryEntry> categoryEntries = SearchSettingsSlice.ParseCategoryLayout(
                    _settingsService.Settings.Search.SearchCategoryLayout);
                foreach (SearchCategoryEntry entry in categoryEntries)
                {
                    if (!IsCategoryAvailableForTab(in entry))
                    {
                        continue;
                    }

                    string tabId = entry.Id;
                    desiredSpecs.Add(new TabSpec(
                        tabId,
                        SearchSettingsSlice.GetCategoryNameKey(tabId),
                        SearchSettingsSlice.GetCategoryGlyph(tabId),
                        item => SearchSettingsSlice.MatchesCategory(item, tabId),
                        SearchSettingsSlice.SupportsCategoryFileSort(tabId)));
                }
            }
        }
        else
        {
            desiredSpecs.Add(new TabSpec("home", "Search.Tab.App", "\uE7AC", static _ => true, SupportsFileSort: false));
        }

        // If the structure matches, update counts in-place (no flicker).
        bool structureMatches = Tabs.Count == desiredSpecs.Count &&
            Tabs.Select((t, i) => t.Id == desiredSpecs[i].Id).All(x => x);

        if (structureMatches && Tabs.Count > 0)
        {
            foreach (var tab in Tabs)
            {
                tab.Count = ActivePool.Count(tab.Predicate);
            }
        }
        else
        {
            Tabs.Clear();
            foreach (TabSpec spec in desiredSpecs)
            {
                AddTab(spec.Id, spec.NameKey, spec.Glyph, spec.Predicate, spec.SupportsFileSort);
            }
        }

        var selected = ResolveQueryTab(preferredTabId) ?? Tabs.FirstOrDefault();
        // An inherited category may narrow a new query only while it still has matches.
        // Keep explicit selections and background refreshes stable.
        if (newQueryResults && _tabFromResume && selected is { Count: 0 } && ActivePool.Count > 0)
            selected = Tabs[0];
        SelectedTab = selected;
        UpdateTabSelectionState(SelectedTab);
        UpdateShouldShowCategoryBar(categoryMode);
        if (SelectedTab is null)
        {
            Services.SearchResultCollectionReconciler.Reconcile(CurrentResults, []);
            HasCurrentResults = false;
            SelectedIndex = -1;
            SelectedItem = null;
        }
    }

    private void UpdateShouldShowCategoryBar(string categoryMode)
    {
        if (!IsQueryActive || categoryMode == "hidden")
        {
            ShouldShowCategoryBar = false;
            return;
        }

        if (categoryMode == "always")
        {
            ShouldShowCategoryBar = true;
            return;
        }

        ShouldShowCategoryBar = ActivePool.Count > 0;
    }

    private static string NormalizeCategoryBarMode(string? value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? "auto";
        return normalized is "auto" or "always" or "hidden" ? normalized : "auto";
    }

    private static string NormalizeDefaultSortSetting(string? value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? "relevance";
        return normalized is "date" or "name" or "size" ? normalized : "relevance";
    }

    public void ApplyDefaultSortFromSettings()
    {
        string raw = NormalizeDefaultSortSetting(
            _settingsService.Settings.Search.SearchDefaultSortColumn);
        _lastAppliedDefaultSortSetting = raw;
        _lastObservedShowSortHeader = _settingsService.Settings.Search.SearchShowSortHeader;
        (ResultSortColumn column, bool ascending) = raw switch
        {
            "date" => (ResultSortColumn.Date, false),
            "name" => (ResultSortColumn.Name, true),
            "size" => (ResultSortColumn.Size, false),
            _ => (ResultSortColumn.Relevance, true)
        };
        SortColumn = column;
        SortAscending = ascending;
    }

    /// <summary>Public entry point for language-change refresh.</summary>
    public void RebuildTabsPublic()
    {
        RebuildEmptyStateItems();
        RebuildTabs();
        UpdateEverythingPromptState();
    }

    /// <summary>Cycles the selected tab forward (or backward when <paramref name="backward"/> is true).</summary>
    public void CycleTab(bool backward)
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        int idx = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        idx = backward
            ? (idx - 1 + Tabs.Count) % Tabs.Count
            : (idx + 1) % Tabs.Count;
        SelectedTab = Tabs[idx];
        RememberTab(SelectedTab.Id);
    }

    /// <summary>Returns a localized type label for a search result.</summary>
    private string GetTypeDisplay(SearchResultItem item) => item.Kind switch
    {
        SearchResultKind.Folder => _localizationService.T("Search.Type.Folder"),
        SearchResultKind.Todo => _localizationService.T("Search.Type.Todo"),
        SearchResultKind.QuickCapture => _localizationService.T("Search.Type.Note"),
        SearchResultKind.CustomWidget => _localizationService.T("CustomWidget.Title"),
        SearchResultKind.Clipboard => _localizationService.T("Search.Type.Clipboard"),
        SearchResultKind.Action => SearchSettingsSlice.IsSettingsActionItem(item)
            ? _localizationService.T("Search.Tab.Settings")
            : _localizationService.T("Search.Type.Action"),
        SearchResultKind.PackagedApp => _localizationService.T("Search.Type.App"),
        SearchResultKind.File => FileCategoryHelper.Categorize(item.Title) switch
        {
            FileCategory.App => _localizationService.T("Search.Type.App"),
            FileCategory.Image => _localizationService.T("Search.Type.Image"),
            FileCategory.Document => _localizationService.T("Search.Type.Document"),
            FileCategory.Video => _localizationService.T("Search.Type.Video"),
            FileCategory.Music => _localizationService.T("Search.Type.Music"),
            FileCategory.Archive => _localizationService.T("Search.Type.Archive"),
            _ => _localizationService.T("Search.Type.File"),
        },
        _ => string.Empty,
    };

    private void AddTab(
        string id,
        string nameKey,
        string glyph,
        Func<SearchResultItem, bool> predicate,
        bool supportsFileSort,
        bool onlyIfNonEmpty = false)
    {
        int count = ActivePool.Count(predicate);
        if (onlyIfNonEmpty && count == 0)
        {
            return;
        }

        Tabs.Add(new SearchTabItem
        {
            Id = id,
            DisplayName = _localizationService.T(nameKey),
            Glyph = glyph,
            Predicate = predicate,
            SupportsFileSort = supportsFileSort,
            Count = count
        });
    }

    /// <summary>
    /// Re-filters and re-sorts <see cref="CurrentResults"/> for the selected tab.
    /// Sorting is scoped to the current tab only.
    /// </summary>
    private void RebuildCurrentResults(bool preserveSelection = false)
    {
        var previous = SelectedItem;
        var tab = SelectedTab;
        IReadOnlyList<SearchResultItem> target = [];
        if (tab is not null)
        {
            target = GetSortedTabItems(tab);
        }

        bool ownsBatch = !IsBatchUpdatingResults;
        if (ownsBatch)
        {
            IsBatchUpdatingResults = true;
        }

        try
        {
            Services.SearchResultCollectionReconciler.Reconcile(CurrentResults, target);

            HasCurrentResults = CurrentResults.Count > 0;

            if (preserveSelection && previous is not null)
            {
                int index = CurrentResults.IndexOf(previous);
                if (index >= 0)
                {
                    SelectedIndex = index;
                    SelectedItem = previous;
                    return;
                }
            }

            SelectedIndex = CurrentResults.Count > 0 ? 0 : -1;
            SelectedItem = SelectedIndex >= 0 ? CurrentResults[SelectedIndex] : null;
        }
        finally
        {
            if (ownsBatch)
            {
                IsBatchUpdatingResults = false;
                OnPropertyChanged(nameof(HasCurrentResults));
            }
        }
    }

    private List<SearchResultItem> GetSortedTabItems(SearchTabItem tab)
    {
        IEnumerable<SearchResultItem> items = ActivePool.Where(tab.Predicate);

        if (tab.Id == "all")
        {
            items = items.Where(MatchesResultFilter);
        }

        // Relevance (engine order) is the default; name/size/date sorting only
        // applies to file-style tabs.
        if (!tab.SupportsFileSort || SortColumn == ResultSortColumn.Relevance)
        {
            var visible = items.ToList();
            if (!IsQueryActive) return visible;
            var ordered = _historyService.OrderResults(visible, Query, _settingsService.Settings.Search.SearchSaveHistory);
            return ReferenceEquals(ordered, visible) ? visible : ordered.ToList();
        }

        return SortColumn switch
        {
            ResultSortColumn.Name => (SortAscending
                    ? items.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                    : items.OrderByDescending(i => i.Title, StringComparer.OrdinalIgnoreCase))
                .ThenByDescending(i => i.RelevanceScore)
                .ToList(),
            ResultSortColumn.Size => (SortAscending
                    ? items.OrderBy(i => i.FileSize.HasValue ? 0 : 1).ThenBy(i => i.FileSize ?? 0L)
                    : items.OrderBy(i => i.FileSize.HasValue ? 0 : 1).ThenByDescending(i => i.FileSize ?? 0L))
                .ThenByDescending(i => i.RelevanceScore)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ResultSortColumn.Date => (SortAscending
                    ? items.OrderBy(i => (i.ModifiedAt ?? i.CreatedAt).HasValue ? 0 : 1)
                           .ThenBy(i => i.ModifiedAt ?? i.CreatedAt ?? DateTimeOffset.MinValue)
                    : items.OrderBy(i => (i.ModifiedAt ?? i.CreatedAt).HasValue ? 0 : 1)
                           .ThenByDescending(i => i.ModifiedAt ?? i.CreatedAt ?? DateTimeOffset.MinValue))
                .ThenByDescending(i => i.RelevanceScore)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ResultSortColumn.Type => (SortAscending
                    ? items.OrderBy(i => string.IsNullOrEmpty(i.TypeDisplay) ? 1 : 0)
                           .ThenBy(i => i.TypeDisplay ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    : items.OrderBy(i => string.IsNullOrEmpty(i.TypeDisplay) ? 1 : 0)
                           .ThenByDescending(i => i.TypeDisplay ?? string.Empty, StringComparer.OrdinalIgnoreCase))
                .ThenByDescending(i => i.RelevanceScore)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            _ => items.ToList()
        };
    }

    private bool MatchesResultFilter(SearchResultItem item) => ResultFilter switch
    {
        SearchResultFilter.FilesAndFolders => item.Kind is SearchResultKind.File or SearchResultKind.Folder,
        SearchResultFilter.Apps => item.IsApplication,
        SearchResultFilter.Images => item.Kind == SearchResultKind.File &&
                                     FileCategoryHelper.Categorize(item.Title) == FileCategory.Image,
        SearchResultFilter.Documents => item.Kind == SearchResultKind.File &&
                                        FileCategoryHelper.Categorize(item.Title) == FileCategory.Document,
        SearchResultFilter.DeskBox => item.Kind is SearchResultKind.Todo or
                                      SearchResultKind.QuickCapture or
                                      SearchResultKind.CustomWidget or
                                      SearchResultKind.Clipboard or
                                      SearchResultKind.Action,
        _ => true
    };

    private static string NormalizeDefaultTab(string? value) =>
        SearchSettingsSlice.NormalizeDefaultTabId(value);

    private static bool GetPrimarySortDirection(ResultSortColumn column) => column switch
    {
        ResultSortColumn.Name => true,
        ResultSortColumn.Size => false,
        ResultSortColumn.Date => false,
        ResultSortColumn.Type => true,
        _ => true
    };

    /// <summary>
    /// Switches the sort column (or cycles primary -> opposite -> default relevance when
    /// re-clicking the same column). Sensible defaults: name/type ascending, size/date descending.
    /// </summary>
    public void ToggleSort(ResultSortColumn column)
    {
        bool primaryAscending = GetPrimarySortDirection(column);
        if (SortColumn == column)
        {
            if (SortAscending == primaryAscending)
            {
                SortAscending = !primaryAscending;
                return;
            }

            if (string.Equals(
                    NormalizeDefaultSortSetting(_settingsService.Settings.Search.SearchDefaultSortColumn),
                    "relevance",
                    StringComparison.Ordinal))
            {
                SortColumn = ResultSortColumn.Relevance;
                SortAscending = true;
                return;
            }

            SortAscending = primaryAscending;
            return;
        }

        SortColumn = column;
        SortAscending = primaryAscending;
    }

    /// <summary>
    /// Moves selection up in the current tab's result list.
    /// </summary>
    public void MoveSelectionUp()
    {
        if (CurrentResults.Count == 0)
        {
            return;
        }

        SelectedIndex = Math.Max(0, SelectedIndex - 1);
        SelectedItem = CurrentResults[SelectedIndex];
    }

    /// <summary>
    /// Moves selection down in the current tab's result list.
    /// </summary>
    public void MoveSelectionDown()
    {
        if (CurrentResults.Count == 0)
        {
            return;
        }

        if (SelectedIndex >= CurrentResults.Count - 1 && HasMoreResults)
        {
            _ = LoadMoreAndAdvanceSelectionAsync(SelectedItem);
            return;
        }

        SelectedIndex = Math.Min(CurrentResults.Count - 1, SelectedIndex + 1);
        SelectedItem = CurrentResults[SelectedIndex];
    }

    private async Task LoadMoreAndAdvanceSelectionAsync(SearchResultItem? anchor)
    {
        int previousCount = CurrentResults.Count;
        await LoadMoreResultsAsync();
        if (anchor is null || !CanUseResult(anchor) || !ReferenceEquals(SelectedItem, anchor) ||
            CurrentResults.Count <= previousCount)
        {
            return;
        }

        int anchorIndex = CurrentResults.IndexOf(anchor);
        if (anchorIndex >= 0 && anchorIndex + 1 < CurrentResults.Count)
        {
            SelectedIndex = anchorIndex + 1;
            SelectedItem = CurrentResults[SelectedIndex];
        }
    }

    /// <summary>
    /// Executes the default action for the selected item.
    /// Returns true if an action was executed.
    /// </summary>
    public bool ExecuteSelectedItem()
    {
        return SelectedItem is { } item && ExecuteItem(item);
    }

    /// <summary>
    /// Executes the default action for a specific item.
    /// </summary>
    public bool ExecuteItem(SearchResultItem item, bool batch = false) =>
        CanUseItem(item) && ExecuteItemCore(item, CaptureExecution(batch));

    // Opening the first item may hide the popup and clear both the editor
    // and results. Every item belongs to the same query and history boundary.
    internal void ExecuteBatch(IReadOnlyList<SearchResultItem> items)
    {
        if (!CanUseSelection(items)) return;
        var execution = CaptureExecution(batch: true);
        foreach (var item in items.ToArray()) ExecuteItemCore(item, execution);
    }

    private readonly record struct ResultExecution(
        string Query, Services.SearchHistoryService.HistoryWrite? History, bool Batch);

    private ResultExecution CaptureExecution(bool batch = false)
    {
        var query = Query;
        bool remember = _settingsService.Settings.SearchSaveHistory &&
            (string.IsNullOrEmpty(query) || Services.SearchSessionMemory.CanRememberQuery(query) && !Session.MatchesDraft(query));
        return new(query, remember ? _historyService.ResultGeneration : null, batch);
    }

    private bool ExecuteItemCore(SearchResultItem item, ResultExecution execution)
    {
        switch (item.Kind)
        {
            case SearchResultKind.PackagedApp:
            case SearchResultKind.File:
                if (item.LaunchTarget is { Length: > 0 } filePath)
                {
                    // Search execution handlers run inside KeyDown / DoubleTapped
                    // / PointerReleased callback frames; dispatch through
                    // FileService.OpenItemAsync after leaving the input frame so
                    // Shell/COM work runs on the bounded STA pool off the UI
                    // thread, and pass IntPtr.Zero because HidePopupCallback
                    // immediately hides the popup window.
                    var generation = execution.History;
                    var choice = generation is not null && !execution.Batch && IsQueryActive
                        ? _historyService.PrepareResultChoice(execution.Query, item, generation) : null;
                    DeskBox.Platform.UiDispatch.PostAfterCallback(() =>
                    {
                        _ = OpenSearchFileItemAsync(filePath, item, generation, choice);
                    });
                    CommitExecution(item, execution, recordResult: false);
                    HidePopupCallback?.Invoke();
                    return true;
                }
                break;

            case SearchResultKind.Folder:
                // Folders share the unified ShellLaunchService / FileService.OpenItemAsync
                // pipeline so third-party default Folder handlers, Explorer routing,
                // and working-directory hygiene match File Grid surfaces.
                if (!string.IsNullOrWhiteSpace(item.DetailPath))
                {
                    string folderPath = item.DetailPath;
                    var generation = execution.History;
                    DeskBox.Platform.UiDispatch.PostAfterCallback(() =>
                    {
                        _ = OpenSearchFileItemAsync(folderPath, item, generation);
                    });
                    CommitExecution(item, execution, recordResult: false);
                    HidePopupCallback?.Invoke();
                    return true;
                }
                break;

            case SearchResultKind.Action:
                CommitExecution(item, execution, recordResult: false);
                // Actions open windows (settings / todo / quick capture) —
                // same callback-isolation rule as the File/Folder branches
                // above; the window work leaves the input frame.
                DeskBox.Platform.UiDispatch.PostAfterCallback(() =>
                {
                    try
                    {
                        ExecuteAction(item.ActionId);
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[SearchPopup] Deferred action failed: {ex.Message}");
                    }
                });
                return true;

            case SearchResultKind.Todo:
                CommitExecution(item, execution);
                ContentRequested?.Invoke(this, item);
                return true;

            case SearchResultKind.Clipboard:
                _completedAction = true;
                if (!string.IsNullOrWhiteSpace(item.ClipboardItemId))
                {
                    // Never persist clipboard queries or items into search-history.json.
                    string clipId = item.ClipboardItemId;
                    DeskBox.Platform.UiDispatch.PostAfterCallback(() =>
                    {
                        try
                        {
                            ExecuteAction($"clipboard-copy:{clipId}");
                        }
                        catch (Exception ex)
                        {
                            App.Log($"[SearchPopup] Deferred clipboard copy failed: {ex.Message}");
                        }
                    });
                    return true;
                }
                break;

            case SearchResultKind.QuickCapture:
                CommitExecution(item, execution);
                ContentRequested?.Invoke(this, item);
                return true;

            case SearchResultKind.CustomWidget:
                if (!string.IsNullOrWhiteSpace(item.CustomWidgetId))
                {
                    CommitExecution(item, execution);
                    ContentRequested?.Invoke(this, item);
                    return true;
                }
                break;
        }

        return false;
    }

    public bool OpenSelectedLocation()
    {
        var item = SelectedItem;
        if (item is null || !CanUseItem(item) || string.IsNullOrWhiteSpace(item.DetailPath) ||
            item.Kind is not (SearchResultKind.File or SearchResultKind.Folder))
        {
            return false;
        }

        try
        {
            string path = item.DetailPath;
            // GetParent is pure path arithmetic. The explorer spawn leaves the
            // input-callback frame (drag-freeze family); direct-open is only
            // for drive roots whose parent cannot be selected in.
            bool openDirectly = item.Kind == SearchResultKind.Folder &&
                string.IsNullOrWhiteSpace(Directory.GetParent(path)?.FullName);
            if (openDirectly)
            {
                DeskBox.Services.ShellLaunchService.FireAndForgetOpenPath(path);
            }
            else
            {
                DeskBox.Services.ShellLaunchService.FireAndForgetRevealInExplorer(path);
            }

            CommitExecution(item, CaptureExecution());
            HidePopupCallback?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Failed to open result location: {ex.Message}");
            return false;
        }
    }

    private void CommitExecution(SearchResultItem item, ResultExecution execution, bool recordResult = true)
    {
        _completedAction = item.IsApplication || item.Kind is not (SearchResultKind.File or SearchResultKind.Folder);
        if (item.CalculationValue is { } value)
        {
            _historyService.Session.AcceptCalculation(execution.Query, value);
            return;
        }
        if (execution.History is { } generation && _settingsService.Settings.SearchSaveHistory)
        {
            _historyService.RecordQuery(execution.Query, generation);
            if (recordResult)
            {
                _historyService.RecordResult(item, generation);
            }
        }
    }

    // Drafts are editor state, not queries. Keep them out of Everything,
    // provider refreshes, result selection and the search history.
    internal WidgetKind? QuickCreateKind { get; private set; }
    internal string? QuickCreatePrefix { get; private set; }

    internal Func<Helpers.TodoSchedule, bool, Task>? SaveScheduledTodo { get; init; }
    internal Helpers.TodoScheduleDraft ScheduleDraft { get; private set; } = new();
    internal bool SuppressNaturalTodo { get; set; }

    internal bool TryBeginQuickCreate(string input, out string body)
    {
        body = input;
        if (QuickCreateKind.HasValue) return false;
        if (Services.SearchQuickCreate.Begin(input, _settingsService.Settings, SuppressNaturalTodo) is not { } entry)
            return false;

        _completedAction = false;
        ScheduleDraft = entry.Schedule;
        QuickCreateKind = entry.Kind;
        QuickCreatePrefix = entry.Prefix;
        body = entry.Body;
        ClearSearch();
        return true;
    }

    internal void EndQuickCreate()
    {
        QuickCreateKind = null;
        QuickCreatePrefix = null;
        ScheduleDraft = new();
        SuppressNaturalTodo = false;
    }

    internal void UpdateSchedule(string? body)
    {
        if (QuickCreateKind == WidgetKind.Todo)
            ScheduleDraft.Update(body, DateTimeOffset.Now, _settingsService.Settings.Todo);
    }

    internal bool CanBeginQuickCreate(WidgetKind kind) => _searchEngine.CanQuickCreate(kind, isExplicitPrefix: true);

    internal bool CanSubmitQuickCreate(string? body)
    {
        UpdateSchedule(body);
        return QuickCreateKind is { } kind && CanBeginQuickCreate(kind) &&
            Services.SearchQuickCreate.CanSave(kind, body, ScheduleDraft);
    }

    internal bool TrySubmitQuickCreate(string body, bool openAfterSave)
    {
        if (!CanSubmitQuickCreate(body)) return false;

        if (QuickCreateKind == WidgetKind.Todo && SaveScheduledTodo is { } save)
        {
            _completedAction = true;
            Session.DiscardDraft(WidgetKind.Todo);
            _ = save(ScheduleDraft.Current, openAfterSave);
            return true;
        }

        // The body is literal, even if it starts with another command.
        InvokeAction(Services.SearchQuickCreate.Command(QuickCreateKind!.Value, body, openAfterSave));
        return true;
    }

    /// <summary>
    /// Invokes a top-level action (used by the horizontal quick-action buttons).
    /// </summary>
    public void InvokeAction(string actionId)
    {
        if (actionId.StartsWith("quick-todo", StringComparison.Ordinal) ||
            actionId.StartsWith("quick-note", StringComparison.Ordinal))
        {
            _completedAction = true;
            // Saving an unrelated result via Ctrl+T/N must not discard a paused draft.
            if (QuickCreateKind.HasValue || Session.MatchesDraft(actionId[(actionId.IndexOf(':') + 1)..]))
                Session.DiscardDraft(QuickCreateKind ?? (actionId.StartsWith("quick-todo", StringComparison.Ordinal)
                    ? WidgetKind.Todo : WidgetKind.QuickCapture));
        }
        ExecuteAction(actionId);
    }

    /// <summary>
    /// Clears the current query and results.
    /// </summary>
    public void ClearSearch()
    {
        Interlocked.Increment(ref _searchGeneration);
        CancelCurrentSearch();
        bool previousBatch = IsBatchUpdatingResults;
        IsBatchUpdatingResults = true;
        try
        {
            _suppressQueryChangedSearch = true;
            try
            {
                Query = string.Empty;
            }
            finally
            {
                _suppressQueryChangedSearch = false;
            }

            ActiveScopeBadgeText = string.Empty;
            _appliedQuery = null;
            _userQueryTask = Task.CompletedTask;
            _allResults = [];
            _nextFileResultOffset = 0;
            IsQueryActive = false;
            IsSearching = false;
            HasResults = false;
            HasMoreResults = false;
            TotalResultCount = 0;
            StatusText = string.Empty;
            ResultFilter = SearchResultFilter.All;
            lock (_metadataTaskGate)
            {
                _metadataTasks.Clear();
            }
            RebuildEmptyStateItems();
        }
        finally
        {
            IsBatchUpdatingResults = previousBatch;
        }

        if (!previousBatch)
        {
            OnPropertyChanged(nameof(HasResults));
        }
    }

    /// <summary>
    /// Cancels transient popup work while retaining the small recommendation/icon
    /// cache. The whole popup is still disposed by the existing idle cleanup policy.
    /// </summary>
    public void OnPopupHidden()
    {
        _completedAction = false;
        _pendingRestore = null;
        EndQuickCreate();
        Interlocked.Increment(ref _searchGeneration);
        CancelCurrentSearch();
        _resultRefreshCts?.Cancel();
        if (!_isRecommendationEnrichmentInFlight)
        {
            _recommendationCts?.Cancel();
        }

        bool previousBatch = IsBatchUpdatingResults;
        IsBatchUpdatingResults = true;
        try
        {
            _suppressQueryChangedSearch = true;
            try
            {
                Query = string.Empty;
            }
            finally
            {
                _suppressQueryChangedSearch = false;
            }

            ActiveScopeBadgeText = string.Empty;
            _appliedQuery = null;
            _userQueryTask = Task.CompletedTask;
            _allResults = [];
            _nextFileResultOffset = 0;
            SelectedItem = null;
            IsQueryActive = false;
            IsSearching = false;
            HasResults = false;
            HasMoreResults = false;
            TotalResultCount = 0;
            StatusText = string.Empty;
            lock (_metadataTaskGate)
            {
                _metadataTasks.Clear();
            }
            RebuildEmptyStateItems();
        }
        finally
        {
            IsBatchUpdatingResults = previousBatch;
        }
    }

    public int ReleaseColdHiddenCaches()
    {
        if (_isDisposed)
        {
            return 0;
        }

        CancelCurrentSearch();
        _resultRefreshCts?.Cancel();
        _recommendationCts?.Cancel();
        _isRecommendationEnrichmentInFlight = false;
        ClearItemIcons(_allResults);
        ClearItemIcons(_emptyStateItems);
        ClearItemIcons(_recentContentItems);
        ClearItemIcons(CurrentResults);
        ClearItemIcons(HiddenRecommendations);
        _allResults = [];
        _emptyStateItems.Clear();
        _recentContentItems.Clear();
        _lastRecommendationLoadUtc = DateTime.MinValue;
        RecommendedEntries.Clear();
        HiddenRecommendations.Clear();
        HasRecommendedEntries = false;
        HasHiddenRecommendations = false;
        HiddenRecommendationCount = 0;
        Services.SearchResultCollectionReconciler.Reconcile(CurrentResults, []);
        Tabs.Clear();
        SelectedTab = null;
        HasCurrentResults = false;
        SelectedIndex = -1;
        SelectedItem = null;
        lock (_metadataTaskGate)
        {
            _metadataTasks.Clear();
        }
        return _fileMetaService.ReleaseHiddenCaches();
    }

    private static void ClearItemIcons(IEnumerable<SearchResultItem> items)
    {
        foreach (var item in items)
        {
            item.Icon = null;
            item.IconResolved = false;
            item.IconRetryAt = 0;
            item.IconArtworkRevision = null;
        }
    }

    public Task RefreshSearchAsync()
    {
        return string.IsNullOrWhiteSpace(Query)
            ? LoadRecommendationsAsync()
            : RefreshCurrentQueryAsync(SearchRefreshKind.UserQuery);
    }

    /// <summary>
    /// Called when the popup becomes visible.
    /// </summary>
    public async Task OnPopupOpenedAsync()
    {
        // The type filter picker is only visible on the All tab; a stale
        // filter from an earlier session would silently empty that tab.
        ResultFilter = SearchResultFilter.All;
        ApplyDefaultSortFromSettings();
        ClearSearch();
        UpdateEverythingPromptState();
        _ = EnsureEverythingConnectionProbedAsync();

        // If the recommendations were loaded recently (within the cache TTL) or an
        // initial progressive icon warmup is already streaming in the background,
        // reuse them so the popup shows icons immediately without restarting.
        if (HasFreshRecommendationCache ||
            (HasRecommendationCache && _isRecommendationEnrichmentInFlight))
        {
            RebuildEmptyStateItems();
            if (!_isRecommendationEnrichmentInFlight && _recentContentItems.Any(item => item.NeedsIcon))
            {
                // A fresh app list can still contain temporary shell failures.
                _recommendationCts?.Dispose();
                _recommendationCts = new CancellationTokenSource();
                _ = CompletePublishedRecommendationEnrichmentAsync(
                    _recentContentItems, Interlocked.Increment(ref _recommendationGeneration), _recommendationCts.Token);
            }
            return;
        }

        if (HasRecommendationCache)
        {
            // Present the last complete set immediately and refresh it atomically.
            _ = LoadRecommendationsAsync();
            return;
        }

        await LoadRecommendationsAsync();
    }

    /// <summary>
    /// True when the recommendation pool was loaded recently enough to reuse
    /// without a network/enrichment pass. The View uses this to decide whether
    /// to show the skeleton screen on popup open.
    /// </summary>
    public bool HasFreshRecommendationCache =>
        _recentContentItems.Count > 0
        && (DateTime.UtcNow - _lastRecommendationLoadUtc) < RecommendationCacheTtl;

    /// <summary>
    /// True when a complete recommendation set is available for immediate display,
    /// even if it is old enough to warrant a background refresh.
    /// </summary>
    public bool HasRecommendationCache => _recentContentItems.Count > 0;

    private void ExecuteAction(string? actionId)
    {
        switch (actionId)
        {
            case "new-todo":
                ActionRequested?.Invoke(this, "new-todo");
                break;
            case "new-note":
                ActionRequested?.Invoke(this, "new-note");
                break;
            case "open-settings":
                ActionRequested?.Invoke(this, "open-settings");
                break;
            case "toggle-widgets":
                ActionRequested?.Invoke(this, "toggle-widgets");
                break;
            case "toggle-theme":
                ActionRequested?.Invoke(this, "toggle-theme");
                break;
            case "open-todo":
                ActionRequested?.Invoke(this, "open-todo");
                break;
            case "open-quickcapture":
                ActionRequested?.Invoke(this, "open-quickcapture");
                break;
            case "quick-jot":
                ActionRequested?.Invoke(this, "quick-jot");
                break;
            default:
                if (!string.IsNullOrWhiteSpace(actionId) &&
                    (actionId.StartsWith("quick-note:", StringComparison.Ordinal) ||
                     actionId.StartsWith("quick-todo:", StringComparison.Ordinal) ||
                     actionId.StartsWith("quick-note-open:", StringComparison.Ordinal) ||
                     actionId.StartsWith("quick-todo-open:", StringComparison.Ordinal) ||
                      actionId.StartsWith("copy-calc:", StringComparison.Ordinal) ||
                      actionId.StartsWith("clipboard-copy:", StringComparison.Ordinal) ||
                      actionId.StartsWith("open-settings:", StringComparison.Ordinal) ||
                      actionId.StartsWith(Services.SearchWebAndUrlEvaluator.OpenUrlActionPrefix, StringComparison.Ordinal) ||
                      actionId.StartsWith(Services.SearchWebAndUrlEvaluator.WebSearchActionPrefix, StringComparison.Ordinal)))
                {
                    ActionRequested?.Invoke(this, actionId);
                }
                break;
        }
    }

    private async Task OpenSearchFileItemAsync(string filePath, SearchResultItem item, Services.SearchHistoryService.HistoryWrite? generation,
        Services.SearchHistoryService.PendingChoice? choice = null)
    {
        try
        {
            DeskBox.Services.FileService.OpenItemResult result =
                await DeskBox.Services.ShellLaunchService.OpenPathAsync(
                    filePath,
                    IntPtr.Zero).ConfigureAwait(false);
            if (result == DeskBox.Services.FileService.OpenItemResult.OpenedOrHandled &&
                generation is not null && _settingsService.Settings.Search.SearchSaveHistory)
            {
                if (choice is { } confirmed) _historyService.ConfirmApplicationChoice(confirmed);
                _historyService.RecordResult(item, generation);
            }
            if (result != DeskBox.Services.FileService.OpenItemResult.OpenedOrHandled &&
                result != DeskBox.Services.FileService.OpenItemResult.ShortcutDeleted)
            {
                App.Log(
                    "[SearchPopup] Deferred open completed with " +
                    $"result={result} path='{filePath}'");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SearchPopup] Deferred open failed: {ex.Message}");
        }
    }

    private string GetHotkeyHint()
    {
        var search = _settingsService.Settings.Search;
        if (!search.SearchHotkeyEnabled)
        {
            return string.Empty;
        }

        GlobalHotkeyActivation activation = Services.GlobalHotkeyService.NormalizeActivation(
            search.SearchHotkeyActivationKind,
            search.SearchHotkeyModifiers,
            search.SearchHotkeyKey);
        return Services.GlobalHotkeyService.FormatActivation(activation, _localizationService)
            .Replace(" + ", "+", StringComparison.Ordinal);
    }

    /// <summary>
    /// Raised when an action requires external handling (e.g., open settings, create todo).
    /// </summary>
    public event EventHandler<string>? ActionRequested;

    /// <summary>Raised when a DeskBox result should open its exact source item.</summary>
    public event EventHandler<SearchResultItem>? ContentRequested;

    /// <summary>
    /// Raised when a recommendation set published before its shell icons
    /// resolved finishes enrichment. Cards realized early keep their one-time
    /// null icon binding, so the view must patch them itself.
    /// </summary>
    public event Action<IReadOnlyList<SearchResultItem>>? RecommendationIconsResolved;

    /// <summary>
    /// Raised whenever the recommendation layout projection (entries, folders, or hidden list) updates.
    /// </summary>
    public event Action? RecommendationLayoutUpdated;

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _historyService.ResultPins.Changed -= OnResultPinsChanged;
        _historyService.RecentResultsForgotten -= OnRecentResultsForgotten;
        _searchEngine.ResultsChanged -= OnResultsChanged;
        _searchEngine.EverythingProvider.ConnectionChanged -= OnEverythingConnectionChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _resultRefreshCts?.Cancel();
        _resultRefreshCts?.Dispose();
        _recommendationCts?.Cancel();
        _recommendationCts?.Dispose();
        CancelCurrentSearch();
        ClearItemIcons(_allResults);
        ClearItemIcons(_emptyStateItems);
        ClearItemIcons(_recentContentItems);
        ClearItemIcons(CurrentResults);
        ClearItemIcons(HiddenRecommendations);
        SelectedItem = null;
        SelectedTab = null;
        _allResults = [];
        _emptyStateItems.Clear();
        _recentContentItems.Clear();
        RecommendedEntries.Clear();
        HiddenRecommendations.Clear();
        CurrentResults.Clear();
        Tabs.Clear();
        lock (_metadataTaskGate)
        {
            _metadataTasks.Clear();
        }
        HidePopupCallback = null;
    }
}
