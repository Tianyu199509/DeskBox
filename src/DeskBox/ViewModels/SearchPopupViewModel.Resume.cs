using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class SearchPopupViewModel
{
    private SearchPosition? _pendingRestore;
    private bool _tabFromResume;
    private bool _completedAction;

    internal SearchSessionMemory Session => _historyService.Session;
    internal bool HasApplicationChoices => _historyService.HasApplicationChoices;
    internal void ClearApplicationChoices() => _historyService.ClearApplicationChoices();
    internal SearchResultPins ResultPins => _historyService.ResultPins;
    internal bool CanChangePin(SearchResultItem item) =>
        !_isDisposed && IsQueryActive && _appliedQuery == Query && !QuickCreateKind.HasValue &&
        CurrentResults.Contains(item) && SearchResultPins.CanPin(item);

    private void OnResultPinsChanged() => DispatchHistoryChange(() =>
    {
        if (IsQueryActive && _appliedQuery == Query && !IsBatchUpdatingResults)
        {
            RebuildCurrentResults(preserveSelection: true);
            OnPropertyChanged(nameof(ResultPins));
        }
    });

    private void OnRecentResultsForgotten() => DispatchHistoryChange(() =>
    {
        if (!HasRecommendationCache && _recommendationCts is null) return;
        // Drop only history-sourced rows before an async reload can be cancelled
        // by closing the popup. Installed catalog hits and hidden choices survive.
        var recent = _historyService.RecentResults;
        if (_recentContentItems.RemoveAll(row => row.RecentOrigin is { } origin && !recent.Contains(origin)) > 0)
            RebuildEmptyStateItems();
        _ = LoadRecommendationsAsync();
    });

    private void DispatchHistoryChange(Action refresh)
    {
        if (_uiContext is not null && _uiContext != SynchronizationContext.Current)
            _uiContext.Post(_ => { if (!_isDisposed) refresh(); }, null);
        else if (!_isDisposed)
            refresh();
    }

    internal void RememberDraft(string body, int caret)
    {
        if (QuickCreateKind is not { } kind || _completedAction) return;
        if (string.IsNullOrWhiteSpace(body) || !CanBeginQuickCreate(kind))
            Session.DiscardDraft(kind);
        else
        {
            UpdateSchedule(body);
            Session.RememberDraft(kind, body, caret, kind == WidgetKind.Todo ? ScheduleDraft : null, QuickCreatePrefix);
        }
    }

    internal bool ResumeDraft(SearchDraft draft)
    {
        if (draft != Session.Draft || !CanBeginQuickCreate(draft.Kind)) return false;
        QuickCreateKind = draft.Kind;
        QuickCreatePrefix = draft.Prefix;
        _completedAction = false;
        ScheduleDraft = _settingsService.Settings.Todo.TodoRecognizeTime
            ? draft.Schedule?.Snapshot() ?? new() : new();
        UpdateSchedule(draft.Body);
        ClearSearch();
        return true;
    }

    internal void RememberOnHide(string effectiveQuery, string body, int caret, double offset, bool showDetails, bool showHeader)
    {
        if (_completedAction) return;
        if (QuickCreateKind.HasValue)
        {
            RememberDraft(body, caret);
            return;
        }
        if (string.IsNullOrWhiteSpace(effectiveQuery)) return;

        var parsed = SearchQuerySyntaxParser.Parse(effectiveQuery);
        if (parsed.HasScopeFilter) Session.RememberCategory(parsed.Scope);
        if (SelectedItem?.Kind == SearchResultKind.Clipboard ||
            SelectedTab?.Id == SearchSettingsSlice.CategoryClipboard ||
            !SearchSessionMemory.CanRememberQuery(effectiveQuery)) return;

        bool current = _appliedQuery == effectiveQuery;
        bool calculation = current && SelectedItem?.CalculationValue is not null;
        if (!calculation && current && !CurrentResults.Any(item =>
                item.Kind is SearchResultKind.File or SearchResultKind.Folder)) return;
        if (!current && parsed.Scope == SearchInlineScope.None) return;

        var selected = current && SelectedItem?.Kind is SearchResultKind.File or SearchResultKind.Folder
            ? SelectedItem : null;
        string? identity = selected is null || SearchSessionMemory.IsPrivate(selected.DetailPath)
            ? null : SearchResultRanker.GetIdentityKey(selected);
        Session.RememberPosition(new SearchPosition(effectiveQuery, SelectedTab?.Id ?? SearchSettingsSlice.CategoryAll,
            SortColumn, SortAscending, ResultFilter, identity, selected is null ? -1 : SelectedIndex,
            current ? _nextFileResultOffset : 0, current ? offset : 0,
            showDetails, showHeader, calculation));
    }

    internal Task ResumeSearchAsync(SearchPosition position)
    {
        if (_isDisposed || !string.IsNullOrEmpty(Query) || position != Session.Position)
            return Task.CompletedTask;
        _pendingRestore = position;
        Query = position.Query;
        return _userQueryTask;
    }

    private void RestoreResultSelection(SearchPosition position)
    {
        var tab = ResolveQueryTab(position.TabId);
        if (tab is null) return;
        SelectedTab = tab;
        _tabFromResume = tab.Id != SearchSettingsSlice.CategoryAll;
        ResultFilter = position.Filter;
        SortColumn = position.Sort;
        SortAscending = position.Ascending;
        if (position.SelectedIdentity is null) return;

        // Re-query the live providers. Never turn an old index into an Enter target
        // if the original file disappeared or the matching set changed.
        SelectedItem = CurrentResults.FirstOrDefault(result =>
            string.Equals(SearchResultRanker.GetIdentityKey(result), position.SelectedIdentity,
                StringComparison.OrdinalIgnoreCase));
        SelectedIndex = SelectedItem is null ? -1 : CurrentResults.IndexOf(SelectedItem);
    }

    internal void RememberTab(string? id)
    {
        if (!IsQueryActive || IsBatchUpdatingResults) return;
        Session.RememberCategory(id switch
        {
            SearchSettingsSlice.CategoryApp => SearchInlineScope.Apps,
            SearchSettingsSlice.CategoryFile => SearchInlineScope.Files,
            SearchSettingsSlice.CategoryFolder => SearchInlineScope.Folders,
            SearchSettingsSlice.CategoryImage => SearchInlineScope.Images,
            SearchSettingsSlice.CategoryDocument => SearchInlineScope.Documents,
            SearchSettingsSlice.CategoryVideo => SearchInlineScope.Videos,
            SearchSettingsSlice.CategoryMusic => SearchInlineScope.Music,
            SearchSettingsSlice.CategoryArchive => SearchInlineScope.Archives,
            _ => SearchInlineScope.None
        });
    }
}
