using DeskBox.Models;

namespace DeskBox.Services.Studio;

internal sealed record StudioRecentWork(
    string Title, string Emoji, string Summary, long UpdatedAtUtcTicks,
    ExistingWidgetCardItem? Widget = null, StudioDraftSnapshot? Draft = null,
    StudioPersistedRevision? Revision = null)
{
    internal static bool IsDescription(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(text);

    internal static IReadOnlyList<StudioRecentWork> Select(
        IReadOnlyList<ExistingWidgetCardItem> items, StudioDraftSnapshot? draft, string query,
        string culture, string draftTitle, string continueLabel)
    {
        var cards = new List<StudioRecentWork>();
        string search = query.Trim();
        bool Matches(string text) => text.Contains(search, StringComparison.CurrentCultureIgnoreCase);

        // The recoverable creation draft is pinned ahead of saved widgets, just as in the recovery banner.
        if (draft is not null)
        {
            var revision = draft.Revisions.Count == 0 ? null :
                draft.Revisions[Math.Clamp(draft.SelectedRevisionIndex, 0, draft.Revisions.Count - 1)];
            CustomWidgetManifest? manifest = null;
            if (revision is { ManifestJson.Length: > 0 })
            {
                manifest = CustomWidgetManifestParser.Parse(revision.ManifestJson).Manifest;
                if (manifest is not null && revision.Locales is not null) manifest = manifest.WithLocales(revision.Locales);
            }
            string? name = manifest?.ResolveLocalizedName(culture);
            string title = string.IsNullOrWhiteSpace(name) ? draftTitle : name;
            string emoji = manifest is not null ? StudioManifestInspector.ResolveFallbackEmojiForManifest(manifest) :
                CustomWidgetTemplates.IsEmojiIcon(draft.SelectedEmoji) ? draft.SelectedEmoji : "📝";
            string summary = new[] { draft.RefineDraftIdea, draft.StartDraftIdea, revision?.ChangeSummary }
                .FirstOrDefault(IsDescription) ?? continueLabel;
            if (Matches(draftTitle) || Matches(title) || Matches(summary) || Matches(draft.StartDraftIdea))
                cards.Add(new(title, emoji, summary, draft.UpdatedAtUtcTicks, Draft: draft, Revision: manifest is null ? null : revision));
        }

        foreach (var item in items.Where(i => i.HistoryUtcTicks > 0 &&
                     (Matches(i.Name) || Matches(i.HistorySummary) || Matches(i.Summary)))
                 .OrderByDescending(i => i.HistoryUtcTicks).Take(20))
        {
            var summary = IsDescription(item.HistorySummary) ? item.HistorySummary :
                IsDescription(item.Summary) ? item.Summary : continueLabel;
            cards.Add(new(item.Name, item.Emoji, summary, item.HistoryUtcTicks, Widget: item));
        }
        return cards;
    }
}
