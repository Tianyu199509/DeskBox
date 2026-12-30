using System.Security.Cryptography;
using System.Text;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class SearchHistoryService
{
    private const int MaxApplicationChoices = 128;
    internal SearchSessionMemory Session { get; } = new();

    // Retain the query fingerprint, not another plaintext list of what the user typed.
    private sealed record ApplicationChoice(string Keyword, string Identity, double Weight, long UpdatedTicks)
    {
        internal long Order { get; init; }
    }

    internal readonly record struct PendingChoice(string Keyword, string Identity, HistoryWrite Generation);

    private static string? KeywordFor(string? query, bool files = false)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 96 || !SearchSessionMemory.CanRememberQuery(query))
            return null;
        var parsed = SearchQuerySyntaxParser.Parse(query);
        string text = parsed.EffectiveQuery.Trim();
        if (parsed.IsLiteral || (parsed.Scope != SearchInlineScope.None &&
            parsed.Scope != (files ? SearchInlineScope.Files : SearchInlineScope.Apps)) ||
            text.Length is 0 or > 64 || !text.Any(char.IsLetter) ||
            !text.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '+'))
            return null;

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToUpperInvariant())));
    }

    internal PendingChoice? PrepareApplicationChoice(string? query, SearchResultItem item, HistoryWrite? started = null)
    {
        if (!item.IsApplication || string.IsNullOrWhiteSpace(item.LaunchTarget) ||
            (item.Kind != SearchResultKind.PackagedApp && !Helpers.ShortcutHelper.IsShortcutPath(item.DetailPath)) ||
            SearchApplication.IsUninstaller(item.Title) || SearchSessionMemory.IsPrivate(item.LaunchTarget) ||
            Session.MatchesDraft(query) || KeywordFor(query) is not { } keyword) return null;

        return new(keyword, SearchResultRanker.GetIdentityKey(item), started ?? ResultGeneration);
    }

    // Keep the existing bounded, decaying choice store. Unlike launcher lookup,
    // a document only needs to be compared with hits returned by the active index.
    private static string FileChoiceIdentity(string id) => "doc:" + SearchResultPins.Fingerprint(id);

    internal PendingChoice? PrepareResultChoice(string? query, SearchResultItem item, HistoryWrite? started = null)
    {
        if (item.IsFallback) return null;
        if (item.IsApplication) return PrepareApplicationChoice(query, item, started);
        if (item.Kind != SearchResultKind.File || !SearchResultPins.CanPin(item) ||
            SearchResultRanker.IsNoisyPath(item.DetailPath) ||
            SearchSessionMemory.IsPrivate(item.DetailPath) || SearchSessionMemory.IsPrivate(item.Title) ||
            Session.MatchesDraft(query) || KeywordFor(query, files: true) is not { } keyword) return null;

        string identity = FileChoiceIdentity(SearchResultRanker.GetIdentityKey(item));
        return new(keyword, identity, started ?? ResultGeneration);
    }

    private static double WeightAt(ApplicationChoice choice, long nowTicks) =>
        choice.Weight * Math.Pow(0.5, Math.Max(0d, (double)nowTicks - choice.UpdatedTicks) / TimeSpan.FromDays(30).Ticks);

    internal void ConfirmApplicationChoice(PendingChoice choice, DateTimeOffset? now = null)
    {
        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        lock (_gate)
        {
            long order = ++_confirmationOrder;
            if (!ApplyConfirmation(choice.Generation, d => d.Choice(choice.Keyword, choice.Identity),
                    () => AddChoice(choice, ticks, order))) return;
        }
        Save();
    }

    private void AddChoice(PendingChoice choice, long ticks, long order)
    {
        var list = _data.ApplicationChoices;
        double weight = 1;
        int index = list.FindIndex(c => c.Keyword == choice.Keyword &&
            string.Equals(c.Identity, choice.Identity, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            weight += WeightAt(list[index], ticks);
            list.RemoveAt(index);
        }
        int position = list.FindIndex(c => c.Order < order);
        list.Insert(position < 0 ? list.Count : position,
            new ApplicationChoice(choice.Keyword, choice.Identity, Math.Min(weight, 8), ticks) { Order = order });
        if (list.Count > MaxApplicationChoices)
            list.RemoveRange(MaxApplicationChoices, list.Count - MaxApplicationChoices);
    }

    internal string? PreferredApplication(string? query, DateTimeOffset? now = null) =>
        PreferredChoice(query, files: false, now);

    private string? PreferredChoice(string? query, bool files, DateTimeOffset? now = null)
    {
        if (!HasApplicationChoices || Session.MatchesDraft(query) ||
            KeywordFor(query, files) is not { } keyword) return null;
        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        lock (_gate)
        {
            // Two recent launches are enough. A single accidental choice is not.
            double best = 1.5;
            string? preferred = null;
            foreach (var entry in _data.ApplicationChoices)
            {
                if (entry.Keyword != keyword || entry.Identity.StartsWith("doc:", StringComparison.Ordinal) != files)
                    continue;
                double weight = WeightAt(entry, ticks);
                if (weight <= best) continue;
                best = weight;
                preferred = entry.Identity;
            }
            return preferred;
        }
    }

    // Applied after provider paging and category filtering. A pin or learned hit
    // never manufactures a result, changes its score or overrides manual sorting.
    internal IReadOnlyList<SearchResultItem> OrderResults(
        IReadOnlyList<SearchResultItem> items, string query, bool learn)
    {
        if (items.Count < 2) return items;
        if (learn && PreferredChoice(query, files: true) is { } choice)
        {
            string keyword = SearchQuerySyntaxParser.Parse(query).EffectiveQuery.Trim();
            int afterExact = 0;
            int afterCommands = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                bool exact = item.Title.Equals(keyword, StringComparison.OrdinalIgnoreCase) ||
                    item.AppDisplayName.Equals(keyword, StringComparison.OrdinalIgnoreCase);
                if (item.Kind == SearchResultKind.File && !item.IsApplication && !item.IsFallback &&
                    item.Title.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
                    FileChoiceIdentity(SearchResultRanker.GetIdentityKey(item)) == choice)
                {
                    int target = exact ? afterCommands : Math.Max(afterExact, afterCommands);
                    if (i > target)
                    {
                        var copy = items.ToList();
                        copy.RemoveAt(i);
                        copy.Insert(target, item);
                        items = copy;
                    }
                    break;
                }
                if (exact) afterExact = i + 1;
                if (item.RelevanceScore >= 10000 || item.Kind == SearchResultKind.Action && !item.IsFallback)
                    afterCommands = i + 1;
            }
        }
        if (!ResultPins.HasPins) return items;
        return items.OrderByDescending(item => item.RelevanceScore >= 10000
                ? 2 : ResultPins.IsPinned(item) ? 1 : 0)
            .ToArray();
    }

    internal bool HasApplicationChoices { get { lock (_gate) return _data.ApplicationChoices.Count != 0; } }
}
