using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    internal async Task<NoteLinkResult> CreateLinkedTasksAsync(
        IReadOnlyList<NoteAction> choices, bool inheritFilter, DateTimeOffset? date = null, bool copyAttachments = false)
    {
        var now = CurrentUtcNow;
        var existing = new List<TodoItem>();
        var drafts = new List<TodoItem>();
        var staged = new Dictionary<string,NoteAction>(StringComparer.Ordinal);
        bool insertToday = inheritFilter && SelectedFilter == TodoFilter.Today;
        var preparedSources = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var choice in choices.DistinctBy(c => c.Origin))
        {
            var note = choice.Source;
            if (note.IsDeleted || string.IsNullOrWhiteSpace(note.Id) || string.IsNullOrWhiteSpace(choice.Text)) continue;
            var item = new TodoItem
            {
                Text = choice.Text.Trim(), ExternalSource = "deskbox", ExternalId = choice.Origin,
                LinkedNoteIds = [note.Id], IsCompleted = choice.Completed, CompletedAt = choice.Completed ? now : null,
                IsImportant = inheritFilter && SelectedFilter == TodoFilter.Important,
                DueDate = date is not null || insertToday ? TodoWidgetStore.NormalizeAllDayDueDate(date ?? _clock()) : null,
                HasDueTime = false, ColorMarker = inheritFilter ? MapColorFilterToMarker(SelectedColorFilter) : null,
                Steps = choice.Steps?.Select((s,i) => new TodoStep { Text=s.Text, IsCompleted=s.IsCompleted, SortOrder=i }).ToList() ?? [],
                Notes = choice.Notes, CreatedAt = now, UpdatedAt = now
            };
            var origin = NoteActions.Root(note.Id);
            if (choice.Origin.StartsWith(origin + "/line/", StringComparison.Ordinal) ||
                choice.Origin.StartsWith(origin + "/group/", StringComparison.Ordinal))
            {
                if (!fingerprints.TryGetValue(note.Id, out string? version))
                    fingerprints[note.Id] = version = ChecklistReview.Fingerprint(note);
                item.ChecklistSourceFingerprint = version;
            }
            staged.Add(item.Id,choice);
            drafts.Add(item);
        }
        bool Needed(TodoItem candidate)
        {
            var choice = staged[candidate.Id];
            TodoItem? prior = Items.FirstOrDefault(r => NoteActions.Matches(choice, r.Item))?.Item;
            if (prior is null) return true;
            existing.Add(TodoWidgetStore.CloneItem(prior));
            return false;
        }

        // The second check runs under the persistence gate. A double-click or
        // simultaneous drop cannot reuse a stale preview and create another row.
        drafts.RemoveAll(candidate => !Needed(candidate));
        if (copyAttachments)
        {
            foreach (var target in drafts)
            {
                var src = staged[target.Id].Source;
                if (!preparedSources.Add(src.Id)) continue;
                foreach (var file in src.Attachments ?? [])
                {
                    var imported = await AttachmentStorageService.ImportPathAsync(file.FilePath,
                        Path.Combine(_store.AttachmentDirectory, target.Id), copyToManagedStorage: true);
                    if (imported is null) throw new IOException("todo.attachment_unavailable");
                    target.Attachments.Add(imported);
                }
            }
        }
        var rows = await CommitNewItemsAsync(drafts, _localizationService.T("Todo.Dropped"), Needed);
        return new(WidgetId, rows.Select(row => TodoWidgetStore.CloneItem(row.Item)).ToArray(), existing);
    }

    internal async Task<int> UndoCreatedLinksAsync(IReadOnlyList<TodoItem> created)
    {
        if (created.Count == 0) return 0;
        var baseline = created.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var targets = Items.Where(row => baseline.TryGetValue(row.Id,out var prior) &&
            !row.IsEditing && CanRetract(row.Item,prior)).ToArray();
        if (targets.Length == 0) return 0;
        if (_undoSnapshot?.AddedItemIdsToRetract?.Any(baseline.ContainsKey) == true) DismissUndo();
        await DeleteItemsAsync(targets.Select(row => row.Id).ToArray());
        return targets.Length;
    }
}
