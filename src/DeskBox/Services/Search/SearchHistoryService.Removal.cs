using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class SearchHistoryService
{
    internal enum RecentChange { Stale, Saved, WriteFailed }
    internal enum RemovalScope { Query, Result, Queries, Results, Choices, All }

    // Open operations borrow the current cursor before leaving the dispatcher.
    // Each deletion advances it once. Only outstanding callers hold older cursors,
    // so removing an item never requires a permanent list of deleted identities.
    internal sealed class HistoryWrite(long version)
    {
        internal long Version { get; } = version;
        internal Removal? Next { get; set; }

        // All cursor access is under _gate, including the publication of Saved.
        internal bool CancelledBy(Func<Removal, bool> matches)
        {
            for (var deletion = Next; deletion is not null; deletion = deletion.After.Next)
                if (deletion.Saved && matches(deletion)) return true;
            return false;
        }
    }

    internal sealed class Removal(RemovalScope scope, long version, string? target)
    {
        internal HistoryWrite After { get; } = new(version + 1);
        internal bool Saved { get; set; }
        internal bool ClearsSession => scope is RemovalScope.Queries or RemovalScope.All;
        internal long SessionVersion { get; set; }
        internal bool ChangesQueries => ClearsSession || scope == RemovalScope.Query;
        internal bool ChangesResults => scope is RemovalScope.Result or RemovalScope.Results or RemovalScope.All;
        internal bool ClearsFavorites => scope == RemovalScope.All;
        private readonly string? _keyword = scope == RemovalScope.Query
            ? KeywordFor(target) ?? KeywordFor(target, files: true) : null;
        private readonly string? _fileChoice = scope == RemovalScope.Result && !string.IsNullOrEmpty(target)
            ? FileChoiceIdentity(target) : null;

        internal bool Query(string query) => ClearsSession || scope == RemovalScope.Query &&
            string.Equals(target, query, StringComparison.OrdinalIgnoreCase);

        internal bool Result(string identity) => scope is RemovalScope.Results or RemovalScope.All ||
            (scope == RemovalScope.Result && !string.IsNullOrEmpty(target) &&
                string.Equals(target, identity, StringComparison.OrdinalIgnoreCase));

        internal bool Choice(string keyword, string identity) => scope switch
        {
            RemovalScope.Query => _keyword == keyword,
            RemovalScope.Result => Result(identity) || _fileChoice == identity,
            _ => true
        };
    }

    private HistoryWrite _historyWrite = new(0);
    // A reopened file adds to an existing count, and a learned choice adds
    // to a decaying weight. A timestamp on the combined row cannot tell us
    // how much to keep if a pending deletion succeeds. Hold only conflicting
    // confirmations until the outcome is known, without delaying the UI.
    private readonly Dictionary<Removal, List<Func<bool>>> _pendingRemovals = [];
    private long _confirmationOrder;

    // Under _gate. Recheck both saved and outstanding deletions when replaying:
    // another removal may have started while the first was writing to disk.
    private bool ApplyConfirmation(HistoryWrite start, Func<Removal, bool> affected, Action add)
    {
        if (start.CancelledBy(affected)) return false;
        foreach (var (pending, waiting) in _pendingRemovals)
        {
            if (!affected(pending)) continue;
            waiting.Add(() => ApplyConfirmation(start, affected, add));
            return false;
        }

        add();
        return true;
    }

    // Recent uses the legacy list of strings. These versions never go on disk,
    // and pruning the visible history also releases its version information.
    private readonly Dictionary<string, long> _queryWrites = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _favoriteWrites = new(StringComparer.OrdinalIgnoreCase);

    internal HistoryWrite ResultGeneration { get { lock (_gate) return _historyWrite; } }

    internal Task<RecentChange> RemoveRecentResultAsync(SearchRecommendationItem? item) =>
        item is null ? Task.FromResult(RecentChange.Stale) : ForgetAsync(RemovalScope.Result, selected: item);

    internal Task<RecentChange> ClearRecentResultsAsync() => ForgetAsync(RemovalScope.Results);

    internal Task<RecentChange> RemoveRecentQueryAsync(string query) => ForgetAsync(RemovalScope.Query, query);

    internal Task<RecentChange> ClearRecentHistoryAsync() => ForgetAsync(RemovalScope.Queries);

    public bool RemoveRecentQuery(string? query) =>
        Forget(RemovalScope.Query, query) == RecentChange.Saved;

    public void ClearRecentHistory() => Forget(RemovalScope.Queries);

    public void ClearAllHistory() => Forget(RemovalScope.All);

    internal void ClearApplicationChoices() => Forget(RemovalScope.Choices);

    internal Task<RecentChange> ClearApplicationChoicesAsync() => ForgetAsync(RemovalScope.Choices);

    private Removal? BeginRemoval(RemovalScope scope, string? query, SearchRecommendationItem? selected)
    {
        lock (_gate)
        {
            string? target = query?.Trim();
            if (scope == RemovalScope.Result)
            {
                // Do not remove a newer opening of the same file using a stale menu.
                var row = _data.RecentResults.Find(r => ReferenceEquals(r.ToRecommendation(), selected));
                if (row is null) return null;
                target = row.Identity;
            }
            var deletion = new Removal(scope, _historyWrite.Version, target);
            if (scope == RemovalScope.Query &&
                (string.IsNullOrWhiteSpace(target) || (!_data.Recent.Exists(deletion.Query) &&
                    !_data.ApplicationChoices.Exists(c => deletion.Choice(c.Keyword, c.Identity)))))
                return null;
            if (deletion.ClearsSession) deletion.SessionVersion = Session.BeginClear();
            _pendingRemovals.Add(deletion, []);
            _historyWrite.Next = deletion;
            _historyWrite = deletion.After;
            return deletion;
        }
    }

    private RecentChange Forget(RemovalScope scope, string? query = null)
    {
        if (BeginRemoval(scope, query, null) is not { } deletion) return RecentChange.Stale;
        _writeGate.Wait();
        return CommitRemoval(deletion, null);
    }

    private async Task<RecentChange> ForgetAsync(RemovalScope scope, string? query = null,
        SearchRecommendationItem? selected = null)
    {
        if (BeginRemoval(scope, query, selected) is not { } deletion) return RecentChange.Stale;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        return await Task.Run(() => CommitRemoval(deletion, selected)).ConfigureAwait(false);
    }

    private RecentChange CommitRemoval(Removal deletion, SearchRecommendationItem? selected)
    {
        bool replayed = false;
        try
        {
            PersistRemoval(deletion, selected);
            lock (_gate)
            {
                if (_pendingRemovals.Remove(deletion, out var waiting))
                    foreach (var confirm in waiting) replayed |= confirm();
            }
        }
        finally { _writeGate.Release(); }

        // Publish only after the write gate is free. A subscriber may start
        // another history operation synchronously from the notification.
        if (replayed) Save();
        if (deletion.Saved && deletion.ClearsSession) Session.ClearThrough(deletion.SessionVersion);
        if (deletion.Saved && deletion.ChangesQueries) RecentQueriesChanged?.Invoke();
        if (deletion.Saved && deletion.ChangesResults) RecentResultsForgotten?.Invoke();
        if (replayed || deletion.Saved && (deletion.ChangesQueries || deletion.ChangesResults)) HistoryChanged?.Invoke();
        return deletion.Saved ? RecentChange.Saved : RecentChange.WriteFailed;
    }

    // Snapshot under the writer gate, then release the state lock for disk I/O.
    // Queries and favorites are replacements, so a newer version wins outright.
    private void PersistRemoval(Removal deletion, SearchRecommendationItem? selected)
    {
        long cutoff = deletion.After.Version;
        void Remove(PersistedData data)
        {
            data.Recent.RemoveAll(q => _queryWrites.GetValueOrDefault(q) < cutoff && deletion.Query(q));
            data.RecentResults.RemoveAll(r => deletion.Result(r.Identity) ||
                selected is not null && ReferenceEquals(r.ToRecommendation(), selected));
            data.ApplicationChoices.RemoveAll(c => deletion.Choice(c.Keyword, c.Identity));
            if (deletion.ClearsFavorites)
                data.Favorites.RemoveAll(q => _favoriteWrites.GetValueOrDefault(q) < cutoff);
        }

        try
        {
            PersistedData snapshot;
            lock (_gate)
            {
                snapshot = CaptureSnapshot();
                Remove(snapshot);
            }
            PersistHistoryToDisk(snapshot);
            lock (_gate)
            {
                deletion.Saved = true;
                Remove(_data);
                if (deletion.ChangesQueries)
                {
                    foreach (var key in _queryWrites.Keys.Where(k => _queryWrites[k] < cutoff && deletion.Query(k)).ToArray())
                        _queryWrites.Remove(key);
                }
                if (deletion.ClearsFavorites)
                {
                    foreach (var key in _favoriteWrites.Keys.Where(k => _favoriteWrites[k] < cutoff).ToArray())
                        _favoriteWrites.Remove(key);
                }
                if (deletion.ChangesResults) RebuildFrecencySnapshotUnderGate();
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SearchHistory] Removal failed ({ex.GetType().Name}).");
        }
    }
}
