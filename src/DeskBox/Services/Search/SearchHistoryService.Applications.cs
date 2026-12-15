using System.Security.Cryptography;
using System.Text;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class SearchHistoryService
{
    private const int MaxApplicationChoices = 128;
    private long _choiceGeneration;
    internal SearchSessionMemory Session { get; } = new();

    // Retain the query fingerprint, not another plaintext list of what the user typed.
    private sealed record ApplicationChoice(string Keyword, string Identity, double Weight, long UpdatedTicks);

    internal readonly record struct PendingChoice(string Keyword, string Identity, long Generation);

    private static string? KeywordFor(string? query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 96 || !SearchSessionMemory.CanRememberQuery(query))
            return null;
        var parsed = SearchQuerySyntaxParser.Parse(query);
        string text = parsed.EffectiveQuery.Trim();
        if (parsed.Scope is not (SearchInlineScope.None or SearchInlineScope.Apps) ||
            text.Length is 0 or > 64 || !text.Any(char.IsLetter) ||
            !text.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '+'))
            return null;

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToUpperInvariant())));
    }

    internal PendingChoice? PrepareApplicationChoice(string? query, SearchResultItem item)
    {
        if (!item.IsApplication || string.IsNullOrWhiteSpace(item.LaunchTarget) ||
            (item.Kind != SearchResultKind.PackagedApp && !Helpers.ShortcutHelper.IsShortcutPath(item.DetailPath)) ||
            SearchApplication.IsUninstaller(item.Title) || SearchSessionMemory.IsPrivate(item.LaunchTarget) ||
            Session.MatchesDraft(query) || KeywordFor(query) is not { } keyword) return null;

        lock (_gate) return new(keyword, SearchResultRanker.GetIdentityKey(item), _choiceGeneration);
    }

    private static double WeightAt(ApplicationChoice choice, long nowTicks) =>
        choice.Weight * Math.Pow(0.5, Math.Max(0d, (double)nowTicks - choice.UpdatedTicks) / TimeSpan.FromDays(30).Ticks);

    internal void ConfirmApplicationChoice(PendingChoice choice, DateTimeOffset? now = null)
    {
        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        lock (_gate)
        {
            // Clearing history while Shell was still opening must win.
            if (_choiceGeneration != choice.Generation) return;
            var list = _data.ApplicationChoices;
            double weight = 1;
            int index = list.FindIndex(c => c.Keyword == choice.Keyword &&
                string.Equals(c.Identity, choice.Identity, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                weight += WeightAt(list[index], ticks);
                list.RemoveAt(index);
            }

            list.Insert(0, new ApplicationChoice(choice.Keyword, choice.Identity, Math.Min(weight, 8), ticks));
            if (list.Count > MaxApplicationChoices) list.RemoveRange(MaxApplicationChoices, list.Count - MaxApplicationChoices);
        }
        Save();
    }

    internal string? PreferredApplication(string? query, DateTimeOffset? now = null)
    {
        if (!HasApplicationChoices || KeywordFor(query) is not { } keyword) return null;
        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        lock (_gate)
        {
            // Two recent launches are enough. A single accidental choice is not.
            double best = 1.5;
            string? preferred = null;
            foreach (var entry in _data.ApplicationChoices)
            {
                if (entry.Keyword != keyword) continue;
                double weight = WeightAt(entry, ticks);
                if (weight <= best) continue;
                best = weight;
                preferred = entry.Identity;
            }
            return preferred;
        }
    }

    internal bool HasApplicationChoices { get { lock (_gate) return _data.ApplicationChoices.Count != 0; } }

    internal void ClearApplicationChoices()
    {
        lock (_gate)
        {
            _choiceGeneration++;
            _data.ApplicationChoices.Clear();
        }
        Save();
    }
}
