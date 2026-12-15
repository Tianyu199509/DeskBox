using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

internal enum WidgetQueryState { Idle, Searching, Ready, Error }

public sealed partial class SearchWidgetViewModel
{
    internal const int MaxInlineResults = 12;
    private readonly Func<string, CancellationToken, Task<SearchResponse>>? _searchInline;
    private readonly Func<SearchResultItem, Task>? _openResult;
    private readonly Func<IReadOnlyList<SearchResultItem>, CancellationToken, Task>? _loadResultIcons;
    private CancellationTokenSource? _inlineRequest;
    private Task _pendingResults = Task.CompletedTask;
    private string? _inlineQuery;
    private bool _hasResultSpace = true;
    private bool _executingResult;

    internal WidgetQueryState QueryState { get; private set; }
    internal IReadOnlyList<SearchResultItem> InlineResults { get; private set; } = [];
    internal int InlineSelectedIndex { get; private set; } = -1;
    internal bool HasMoreInlineResults { get; private set; }
    internal bool HasInlineQuery => QueryState != WidgetQueryState.Idle;
    internal bool UsesInlineResults => _searchInline is not null && _hasResultSpace &&
        SearchSettingsSlice.NormalizeDesktopHandoffMode(_settings.Settings.Search.SearchDesktopHandoffMode) ==
        SearchSettingsSlice.DesktopHandoffInline;
    internal event Action? InlineResultsChanged;
    internal event Action? InlineIconsChanged;

    internal void SetInlineSurfaceAvailable(bool available)
    {
        if (_hasResultSpace == available || _disposed) return;
        _hasResultSpace = available;
        RefreshInlineQuery();
    }

    private string? GetInlineQuery()
    {
        if (_disposed || !UsesInlineResults || HasCalcResult ||
            ActiveQuickMode is SearchQuickMode.Note or SearchQuickMode.Todo)
            return null;
        string text = QueryText.Trim();
        if (ActiveQuickMode == SearchQuickMode.Command) return "> " + text;
        if (text.Length == 0) return null;
        // Never send a note or task draft to the file index or web provider.
        var parsed = SearchQuerySyntaxParser.Parse(text);
        return parsed.IsQuickNoteIntent || parsed.IsQuickTodoIntent ? null : text;
    }

    private void RefreshInlineQuery(bool force = false)
    {
        string? next = GetInlineQuery();
        if (_inlineQuery == next && (!force || next is null)) return;
        CancelInlineRequest();
        _inlineQuery = next;
        InlineResults = [];
        InlineSelectedIndex = -1;
        HasMoreInlineResults = false;
        QueryState = next is null ? WidgetQueryState.Idle : WidgetQueryState.Searching;
        if (next is not null)
        {
            _inlineRequest = new CancellationTokenSource();
            _pendingResults = FetchInlineResultsAsync(next, _inlineRequest.Token);
        }
        InlineResultsChanged?.Invoke();
    }

    private void CancelInlineRequest()
    {
        var request = _inlineRequest;
        _inlineRequest = null;
        request?.Cancel();
        request?.Dispose();
        _pendingResults = Task.CompletedTask;
    }

    private async Task FetchInlineResultsAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(160, token);
            var response = await _searchInline!(query, token);
            if (token.IsCancellationRequested || _disposed) return;
            InlineResults = response.RankedItems.Take(MaxInlineResults).ToArray();
            HasMoreInlineResults = response.HasMoreResults || response.RankedItems.Count > InlineResults.Count;
            QueryState = WidgetQueryState.Ready;
            // Web fallbacks and quick-create suggestions require an explicit selection.
            if (InlineResults.Count > 0 && !RequiresSelection(InlineResults[0])) InlineSelectedIndex = 0;
            InlineResultsChanged?.Invoke();
            if (_loadResultIcons is not null && InlineResults.Count > 0 && !token.IsCancellationRequested)
                _ = LoadInlineIconsAsync(InlineResults, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _disposed) return;
            App.Log($"[SearchWidget] Inline search failed ({ex.GetType().Name}).");
            QueryState = WidgetQueryState.Error;
            InlineResultsChanged?.Invoke();
        }
    }

    private async Task LoadInlineIconsAsync(IReadOnlyList<SearchResultItem> items, CancellationToken token)
    {
        try
        {
            await _loadResultIcons!(items, token);
            if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(InlineResults, items))
                InlineIconsChanged?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                App.LogVerbose($"[SearchWidget] Icon enrichment failed ({ex.GetType().Name}).");
        }
    }

    private static bool RequiresSelection(SearchResultItem item) =>
        item.IsFallback || item.ActionId?.StartsWith("quick-note:", StringComparison.Ordinal) == true ||
        item.ActionId?.StartsWith("quick-todo:", StringComparison.Ordinal) == true;

    internal void SelectInlineResult(int index)
    {
        if ((uint)index < (uint)InlineResults.Count) InlineSelectedIndex = index;
    }

    internal bool MoveInlineSelection(int delta)
    {
        if (InlineResults.Count == 0) return false;
        InlineSelectedIndex = Math.Clamp(InlineSelectedIndex + delta, 0, InlineResults.Count - 1);
        return true;
    }

    private async Task SubmitInlineAsync()
    {
        if (QueryState == WidgetQueryState.Error)
        {
            RefreshInlineQuery(force: true);
            return;
        }
        var request = _inlineRequest;
        await _pendingResults;
        if (request is null || !ReferenceEquals(request, _inlineRequest) || _disposed) return;
        if ((uint)InlineSelectedIndex < (uint)InlineResults.Count)
            await ActivateInlineResultAsync(InlineResults[InlineSelectedIndex]);
        else if (InlineResults.Count > 0)
        {
            InlineSelectedIndex = 0;
            InlineResultsChanged?.Invoke();
        }
    }

    internal async Task ActivateInlineResultAsync(SearchResultItem item)
    {
        if (_executingResult || _disposed || !UsesInlineResults ||
            QueryState != WidgetQueryState.Ready || !InlineResults.Contains(item)) return;
        if (item.Kind is SearchResultKind.History or SearchResultKind.Favorite)
        {
            RunQuery(item.HistoryQuery ?? item.Title);
            return;
        }

        _executingResult = true;
        try
        {
            string query = _inlineQuery ?? string.Empty;
            var choice = _settings.Settings.Search.SearchSaveHistory && _openResult is not null
                ? _historyService?.PrepareApplicationChoice(query, item) : null;
            if (_openResult is not null)
                await _openResult(item);
            else if (item.ActionId is { } id && _executeSearchAction is not null)
                await _executeSearchAction(id);
            else return;

            if (!_disposed && _settings.Settings.Search.SearchSaveHistory &&
                item.Kind != SearchResultKind.Clipboard && !RequiresSelection(item) &&
                SearchQuerySyntaxParser.Parse(query).Scope != SearchInlineScope.Clipboard)
            {
                if (choice is { } confirmed) _historyService?.ConfirmApplicationChoice(confirmed);
                _historyService?.RecordQuery(query);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SearchWidget] Result activation failed ({ex.GetType().Name}).");
            if (!_disposed)
                FeedbackRequested?.Invoke(this, new WidgetFeedbackRequestedEventArgs(
                    new WidgetFeedbackRequest(_localization.T("Search.Status.Error"), WidgetFeedbackSeverity.Error)));
        }
        finally { _executingResult = false; }
    }
}
