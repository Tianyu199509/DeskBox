using System.Runtime.CompilerServices;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.CustomWidgetCapabilities;
using static DeskBox.Services.DeskBoxAgentBridgeServer;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    private static readonly ConditionalWeakTable<WidgetConfig, PersonalUndo<List<TodoItem>>> DeletedByAssistant = new();
    private PersonalUndo<List<TodoItem>> AssistantUndo => DeletedByAssistant.GetOrCreateValue(_config);

    internal bool PersonalEditPending(string id) =>
        Items.FirstOrDefault(x => x.Id == id) is { } item && (item.IsEditing || item == SelectedDetailItem);

    internal async Task<string> ApplyPersonalTaskAsync(TodoSyncCommand cmd, TodoItem? previous,
        CancellationToken token, Func<bool>? available)
    {
        token.ThrowIfCancellationRequested();
        var live = previous is null ? null : Items.FirstOrDefault(x => x.Id == previous.Id);
        if (live is not null && (live.IsEditing || live == SelectedDetailItem))
            return BuildErrorJson("todo.edit_in_progress");
        if (live is not null && (cmd.Completed == false || cmd.Priority.HasValue) &&
            FindGeneratedOccurrence(live) is { } successor && PersonalEditPending(successor.Id))
            return BuildErrorJson("todo.edit_in_progress");
        if (cmd.Op == "todo.restore")
        {
            if (previous is not { IsDeleted: true }) return BuildErrorJson("todo.not_deleted");
            var deleted = AssistantUndo.Find(previous.Id, previous.UpdatedAt);
            if (deleted is null) return BuildErrorJson("todo.undo_expired");
            if (deleted.Any(row => !_tombstones.Any(stub => stub.Id == row.Id) || Items.Any(item => item.Id == row.Id)))
                return BuildErrorJson("todo.conflict");
            foreach (var row in deleted.OrderBy(t => t.SortOrder))
            {
                var restored = TodoWidgetStore.CloneItem(row);
                restored.UpdatedAt = CurrentUtcNow;
                restored.DeviceId = DeviceIdentity.Id;
                _tombstones.RemoveAll(stub => stub.Id == restored.Id);
                Items.Insert(Math.Clamp(row.SortOrder, 0, Items.Count), CreateItemViewModel(restored));
            }
            await CommitPersonalChangeAsync();
            AssistantUndo.Forget(previous.Id);
            return TodoSyncCommand.Result(WidgetId, Items.First(t => t.Id == previous.Id).Item, true);
        }

        if (cmd.Op == "todo.remove" && live is not null)
        {
            List<TodoItem> copies = [TodoWidgetStore.CloneItem(live.Item)];
            if (FindDeferredGeneratedOccurrence(live) is { } future)
            {
                if (future.IsEditing || future == SelectedDetailItem) return BuildErrorJson("todo.edit_in_progress");
                copies.Add(TodoWidgetStore.CloneItem(future.Item));
            }
            if (!await RemoveExternalItemAsync(live.Id, copies)) return BuildErrorJson("todo.remove_failed");
            return TodoSyncCommand.Result(WidgetId, live.Item, true);
        }

        var now = CurrentUtcNow;
        var candidate = previous is null
            ? new TodoItem { HasDueTime = false, CreatedAt = now, ExternalSource = cmd.ExternalSource, ExternalId = cmd.ExternalId }
            : TodoWidgetStore.CloneItem(previous);
        if (cmd.Priority is { } priority &&
            TodoCapabilityMutations.ResolvePriorityString(candidate) != priority.ToString().ToLowerInvariant())
            (candidate.IsImportant, candidate.ColorMarker) = MapExternalPriority(priority);
        cmd.Patch(candidate);
        int? position = cmd.Input.Number("position", 0, 1_000_000);
        if (previous is { IsCompleted: true, GeneratedNextItemId: not null } && cmd.Completed != false &&
            (cmd.ChangeDue || cmd.Input.Has("recurrence") || cmd.Input.Has("weekdays") || cmd.Input.Has("intervalDays")))
            return BuildErrorJson("todo.edit_next_occurrence");

        await using var files = new PersonalFiles(cmd.Input, _recycleAttachmentFileAsync);
        bool completionChange = cmd.Completed.HasValue && cmd.Completed != candidate.IsCompleted;
        var version = previous?.UpdatedAt;
        await files.ApplyAsync(candidate.Attachments, _store.AttachmentDirectory, candidate.Id, token);
        if (available?.Invoke() == false || IsDisposed || live is not null && (!Items.Contains(live) || live.IsEditing ||
            live == SelectedDetailItem || live.UpdatedAt != version))
            return BuildErrorJson("todo.conflict");
        if (previous is not null && !completionChange &&
            (position is null || Math.Min(position.Value, Items.Count - 1) == Items.IndexOf(live!)) &&
            SameEditableFields(previous, candidate))
            return TodoSyncCommand.Result(WidgetId, previous, false);

        var target = previous ?? candidate;
        if (previous is not null)
        {
            if (cmd.Priority is not null && FindDeferredGeneratedOccurrence(live!) is { } deferred)
            {
                deferred.IsImportant = candidate.IsImportant;
                deferred.ColorMarker = candidate.ColorMarker;
                deferred.UpdatedAt = now;
                deferred.Item.DeviceId = DeviceIdentity.Id;
            }
            CopyEditableFields(candidate, previous);
        }
        target.UpdatedAt = CurrentUtcNow;
        target.DeviceId = DeviceIdentity.Id;
        int index = live is null
            ? (NewTaskPosition == SettingsService.TodoNewTaskPositionBottom ? Items.Count : 0)
            : Items.IndexOf(live);
        if (live is not null)
        {
            live.ReleaseAttachmentThumbnails();
            Items.RemoveAt(index);
        }
        var next = CreateItemViewModel(target);
        Items.Insert(Math.Clamp(position ?? index, 0, Items.Count), next);
        if (completionChange)
        {
            if (!await ToggleExternalItemAsync(target.Id)) return BuildErrorJson("todo.update_failed");
        }
        else await CommitPersonalChangeAsync();
        files.Commit();
        return TodoSyncCommand.Result(WidgetId, target, true);
    }

    private static bool SameEditableFields(TodoItem before, TodoItem after) =>
        before.Text == after.Text && before.IsImportant == after.IsImportant && before.ColorMarker == after.ColorMarker &&
        before.Notes == after.Notes && before.DueDate == after.DueDate && before.HasDueTime == after.HasDueTime &&
        before.RecurrenceSeriesId == after.RecurrenceSeriesId &&
        TodoRecurrenceService.AreEquivalent(before.Recurrence, after.Recurrence) &&
        before.ReminderOffsetMinutes == after.ReminderOffsetMinutes && before.SnoozedUntil == after.SnoozedUntil &&
        before.Steps.Select(step => (step.Id, step.Text, step.IsCompleted)).SequenceEqual(
            after.Steps.Select(step => (step.Id, step.Text, step.IsCompleted))) &&
        PersonalFiles.SameAttachments(before.Attachments, after.Attachments);

    private static void CopyEditableFields(TodoItem source, TodoItem target)
    {
        target.Text = source.Text;
        target.IsImportant = source.IsImportant;
        target.ColorMarker = source.ColorMarker;
        target.Steps = source.Steps;
        target.Attachments = source.Attachments;
        target.Notes = source.Notes;
        target.DueDate = source.DueDate;
        target.HasDueTime = source.HasDueTime;
        target.Recurrence = source.Recurrence;
        target.RecurrenceSeriesId = source.RecurrenceSeriesId;
        target.ReminderOffsetMinutes = source.ReminderOffsetMinutes;
        target.ReminderLastNotifiedAt = source.ReminderLastNotifiedAt;
        target.ReminderDismissedForDueDate = source.ReminderDismissedForDueDate;
        target.SnoozedUntil = source.SnoozedUntil;
        target.SnoozeLastNotifiedAt = source.SnoozeLastNotifiedAt;
    }

    private async Task CommitPersonalChangeAsync()
    {
        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
    }

    internal Task<string> ReadTaskAttachmentAsync(PersonalInput args, CancellationToken token) =>
        PersonalFiles.ReadAsync(Items.FirstOrDefault(t => t.Id == args.Need("id"))?.Item.Attachments ?? [],
            args.Need("attachmentId"), _store.AttachmentDirectory, token);

    internal async Task<bool> SetNoteReferenceAsync(TodoItem task, string noteId, bool add, bool localEditor = false)
    {
        if (SyncReadOnly || Items.FirstOrDefault(row => row.Item == task) is not { } current ||
            (!localEditor && (current.IsEditing || current == SelectedDetailItem))) throw new InvalidOperationException("todo.unavailable");
        var ids = task.LinkedNoteIds?.ToList() ?? [];
        if (add == ids.Contains(noteId)) return false;
        if (add)
        {
            if (ids.Count >= 100) throw PersonalInput.Invalid("too many links");
            ids.Add(noteId);
        }
        else ids.Remove(noteId);
        var original = (task.LinkedNoteIds, task.UpdatedAt, task.DeviceId, task.ExternalSource, task.ExternalId, task.ChecklistSourceFingerprint);
        if (!add && task.ExternalSource == "deskbox" && (task.ExternalId == "note/" + noteId ||
            task.ExternalId?.StartsWith("note/" + noteId + "/", StringComparison.Ordinal) == true))
            task.ExternalSource = task.ExternalId = task.ChecklistSourceFingerprint = null;
        task.LinkedNoteIds = ids.Count > 0 ? ids : null;
        task.UpdatedAt = CurrentUtcNow;
        task.DeviceId = DeviceIdentity.Id;
        try { await SaveAsync(); }
        catch
        {
            if (task.LinkedNoteIds == ids || task.LinkedNoteIds is null && ids.Count == 0)
                (task.LinkedNoteIds, task.UpdatedAt, task.DeviceId, task.ExternalSource, task.ExternalId, task.ChecklistSourceFingerprint) = original;
            throw;
        }
        current.RefreshDetailProperties();
        return true;
    }
}
