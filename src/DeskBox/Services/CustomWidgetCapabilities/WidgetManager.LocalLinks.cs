using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Views;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal GlobalHotkeyService? CaptureHotkeys { get; set; }
    internal bool HasTodoDestination => _settingsService.Settings.WidgetLayout.Widgets.Any(IsSyncableTodo)
        && FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.Todo);

    internal bool HasNoteDestination => NotesEnabled;

    internal Task<QuickCaptureItem[]> GetLinkableNotesAsync() =>
        _quickCaptureService.GetPersonalNotesSnapshotAsync(CancellationToken.None);

    internal async Task<NoteLinkResult> CreateTaskLinksAsync(
        IReadOnlyList<NoteAction> plan, DateTimeOffset? date, bool copyAttachments)
    {
        if (plan.Count == 0) return new("", [], []);
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(IsSyncableTodo);
        if (!HasTodoDestination || target is null)
        {
            var window = await CreateTodoWidgetAsync(revealPeers: false);
            await window.ContentReadyTask;
            target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(IsSyncableTodo);
        }
        if (target is null) throw new InvalidOperationException("todo.unavailable");

        var written = await WithAvailableListAsync<NoteLinkResult?>(target, async vm =>
        {
            var notes = await _quickCaptureService.GetLinkedNotesAsync(plan.Select(c => c.Source.Id));
            if (plan.Any(c => !notes.TryGetValue(c.Source.Id, out var note) || note.UpdatedAt != c.Source.UpdatedAt))
                throw new InvalidOperationException("note.changed");
            if (vm.IsDisposed || !ListAvailable(target)) return null;
            return await vm.CreateLinkedTasksAsync(plan, false, date, copyAttachments);
        }, null, CancellationToken.None);
        return written ?? throw new InvalidOperationException("todo.unavailable");
    }

    internal async Task<Dictionary<string,int>> GetLocalTaskLinkCountsAsync()
    {
        var config = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(IsSyncableTodo);
        if (config is null || !HasTodoDestination) return new(StringComparer.Ordinal);
        var store = new TodoWidgetStore(config.Id);
        return await Task.Run(async () =>
        {
            var snapshot = await store.LoadReadOnlySnapshotAsync();
            var counts = new Dictionary<string,int>(StringComparer.Ordinal);
            foreach (var task in snapshot.Items)
            {
                if (task.IsDeleted || task.LinkedNoteIds is not { Count: > 0 } links) continue;
                foreach (string id in links)
                    if (!string.IsNullOrWhiteSpace(id)) counts[id] = counts.GetValueOrDefault(id) + 1;
            }
            return counts;
        });
    }

    internal async Task<(string WidgetId, TodoItem[] Items)> RelatedTasksAsync(string noteId)
    {
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(IsSyncableTodo);
        if (target is null || !HasTodoDestination) return ("", []);
        var records = TryGetLiveTodoViewModel(target.Id) is { } vm
            ? vm.SyncItems
            : (await new TodoWidgetStore(target.Id).LoadReadOnlySnapshotAsync()).Items;
        return (target.Id, records.Where(t => !t.IsDeleted && t.LinkedNoteIds?.Contains(noteId) == true)
            .OrderBy(t => t.IsCompleted).ThenBy(t => t.SortOrder).Select(TodoWidgetStore.CloneItem).ToArray());
    }

    internal async Task<QuickCaptureItem?> ApplyReviewedChecksAsync(ChecklistReview review)
    {
        if (review.Conflict || review.Edits.Count == 0 || !HasTodoDestination) return null;
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(IsSyncableTodo);
        if (target is null) return null;
        return await WithAvailableListAsync<QuickCaptureItem?>(target, vm =>
        {
            // Re-read the task states inside the note's write gate. Never
            // write a stale confirmation after a checkbox or link changed.
            bool StillCurrent()
            {
                if (vm.IsDisposed || !ListAvailable(target)) return false;
                var peers = vm.SyncItems.Where(t => !t.IsDeleted && t.LinkedNoteIds?.Contains(review.Source.Id) == true).ToArray();
                var current = ChecklistReview.Prepare(review.Source, peers);
                return !current.Conflict && current.Edits.SequenceEqual(review.Edits);
            }
            return _quickCaptureService.ApplyChecklistReviewAsync(review.Source, review.Apply(), StillCurrent);
        }, null, CancellationToken.None);
    }

    internal async Task<bool> RemoveTaskLinkAsync(string listId, TodoItem expected, string noteId)
    {
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(c => c.Id == listId && IsSyncableTodo(c));
        if (target is null) return false;
        return await WithAvailableListAsync(target, async vm =>
        {
            var current = vm.FindItem(expected.Id);
            return current is not null && current.UpdatedAt == expected.UpdatedAt && !current.IsEditing &&
                await vm.SetNoteReferenceAsync(current.Item, noteId, false, localEditor: true);
        }, false, CancellationToken.None);
    }

    internal async Task<int> UndoTaskLinksAsync(NoteLinkResult batch)
    {
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(c => c.Id == batch.WidgetId && IsSyncableTodo(c));
        return target is null ? 0 : await WithAvailableListAsync(target,
            vm => vm.UndoCreatedLinksAsync(batch.Created), 0, CancellationToken.None);
    }

    internal async Task<string[]> CreateNoteLinksAsync(IReadOnlyList<TodoItem> source, bool forcePin,
        string? widgetId = null, bool asSnapshot = false)
    {
        var target = _settingsService.Settings.WidgetLayout.Widgets.FirstOrDefault(c =>
            IsSyncableTodo(c) && (widgetId is null || c.Id == widgetId));
        if (target is null) return [];
        if (!NotesEnabled)
        {
            var window = await CreateOrShowQuickCaptureWidgetAsync(reveal: true, revealPeers: false);
            await window.ContentReadyTask;
        }
        return await WithAvailableListAsync(target, async vm =>
        {
            var ids = new List<string>();
            foreach (var row in source.Reverse())
            {
                if (row.IsDeleted || vm.FindItem(row.Id)?.Item is not { } live || live.UpdatedAt != row.UpdatedAt) continue;
                if (!asSnapshot && live.LinkedNoteIds is { Count: > 0 } links)
                {
                    var linked = await _quickCaptureService.GetLinkedNotesAsync(links);
                    if (linked.Count > 0)
                    {
                        ids.Add(linked.First().Key);
                        continue;
                    }
                }

                var (title,body,_) = QuickCaptureTagParser.FormatTodoForQuickCapture(row, _localizationService.T("Todo.Reminder.Untitled"));
                if (body.Length > QuickCaptureService.MaxItemBodyCharacters)
                    throw new InvalidOperationException("note.too_long");
                var files = asSnapshot ? row.Attachments.Select(a =>
                    new DroppedFilePath(a.FilePath, a.DisplayName, a.IsManagedCopy)).ToArray() : [];
                var result = await _quickCaptureService.AddComposedItemAsync(title, body, QuickCaptureAppearancePreset.Default,
                    TextContentFormat.Markdown, forcePin, files, copyLinked: true,
                    sourceTask: asSnapshot ? null : $"todo/{target.Id}/{row.Id}");
                if (!result.Saved || result.Item is null) throw new IOException("note.write");
                if (!asSnapshot)
                {
                    // A successful creation and failed link is recoverable: retry looks
                    // up the same source identity under the note store's write lock.
                    if (live.UpdatedAt != row.UpdatedAt || vm.IsDisposed || !ListAvailable(target))
                        throw new InvalidOperationException("note.partial");
                    await vm.SetNoteReferenceAsync(live, result.Item.Id, true, localEditor: true);
                }
                ids.Add(result.Item.Id);
            }
            return ids.ToArray();
        }, Array.Empty<string>(), CancellationToken.None);
    }

    internal async Task<bool> RevealLinkedNoteAsync(string id)
    {
        var notes = await _quickCaptureService.GetLinkedNotesAsync([id]);
        if (!notes.ContainsKey(id)) return false;
        var window = await CreateOrShowQuickCaptureWidgetAsync(reveal: true, revealPeers: false);
        await window.ContentReadyTask;
        await window.RevealItemAsync(id);
        return true;
    }
}
