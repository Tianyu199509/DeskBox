using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

// Session-only undo state. Store just the displaced steps, never an old copy
// of the task that could overwrite unrelated title, note or reminder edits.
internal sealed record TodoStepPromotion(
    string TaskId, DateTimeOffset CreatedAt, int CreatedIndex, TodoStepPromotion.Origin[] Origins)
{
    internal sealed record Origin(string OwnerId, int Index, TodoStep Step, bool Expanded)
    {
        internal static Origin Capture(TodoItemViewModel item, int index) =>
            new(item.Id, index, item.Steps[index].Step.CloneForStorage(), item.IsStepsExpanded);

        internal bool Apply(TodoItem owner, bool restore, DateTimeOffset now)
        {
            var steps = owner.Steps;
            int current = steps.FindIndex(s => s.Id == Step.Id);
            if (restore)
            {
                if (current >= 0) return false;
                steps.Insert(Math.Min(Index, steps.Count), Step.CloneForStorage());
            }
            else
            {
                // An editor can already have queued a new save during the write.
                // Preserve a newly changed step rather than dropping that edit.
                if (current < 0 || steps[current].Text != Step.Text ||
                    steps[current].IsCompleted != Step.IsCompleted) return false;
                steps.RemoveAt(current);
            }
            for (int i = 0; i < steps.Count; i++) steps[i].SortOrder = i;
            owner.UpdatedAt = now;
            return true;
        }
    }

    internal bool IsUnchangedTask(TodoItem task) =>
        task.Id == TaskId && !task.IsDeleted && task.CreatedAt == CreatedAt && task.UpdatedAt == CreatedAt &&
        task.SortOrder == CreatedIndex && task.ReminderOffsetMinutes is null &&
        task.Text == Origins[0].Step.Text && task.IsCompleted == Origins[0].Step.IsCompleted &&
        !task.IsImportant && task.ColorMarker is null && task.DueDate is null && task.Recurrence is null &&
        task.Notes is null && task.Steps.Count == 0 && task.Attachments.Count == 0 &&
        task.LinkedNoteIds is not { Count: > 0 } && task.ExternalId is null;
}

public sealed partial class TodoWidgetViewModel
{
    internal async Task<TodoItemViewModel?> PromoteStepAsync(string itemId, string stepId)
    {
        await _saveGate.WaitAsync();
        try
        {
            if (_isDisposed || !IsInitialized || _store.IsReadOnly ||
                FindItem(itemId) is not { } parent || !Items.Contains(parent)) return null;
            int index = parent.Item.Steps.FindIndex(s => s.Id == stepId);
            if (index < 0 || string.IsNullOrWhiteSpace(parent.Steps[index].Text) ||
                parent.Item.Steps.FindIndex(index + 1, s => s.Id == stepId) >= 0) return null;
            var source = TodoStepPromotion.Origin.Capture(parent, index);
            var now = CurrentUtcNow;
            var task = new TodoItem
            {
                Text = source.Step.Text, IsCompleted = source.Step.IsCompleted,
                CompletedAt = source.Step.IsCompleted ? now : null, HasDueTime = false,
                CreatedAt = now, UpdatedAt = now
            };
            var row = CreateItemViewModel(task);
            // A completed recurring parent has a hidden next occurrence with new
            // step IDs. Only mirror a removal while its checklist still matches.
            var deferred = FindDeferredGeneratedOccurrence(parent);
            bool append = NewTaskPosition == SettingsService.TodoNewTaskPositionBottom;
            var change = new TodoStepPromotion(row.Id, now, append ? Items.Count : 0,
                deferred is not null && deferred.Steps.Select(s => s.Text).SequenceEqual(parent.Steps.Select(s => s.Text))
                && !deferred.Steps[index].IsCompleted
                ? [source, TodoStepPromotion.Origin.Capture(deferred, index)] : [source]);

            var previousUndo = _undoSnapshot;
            // A single durable snapshot contains the new task and the removal.
            // Do not publish either change until the write has succeeded.
            await PersistBatchAsync([task], append, data => ProjectPromotion(data, change, false, now));
            if (_isDisposed) return row;
            Items.Insert(append ? Items.Count : 0, row);
            _lastSingleCreatedItemId = row.Id;
            bool removed = PublishStepChanges(change, false, now);
            if (removed && ReferenceEquals(previousUndo, _undoSnapshot))
                _undoSnapshot = new([], _localizationService.T("Todo.Undo.StepPromoted"), StepPromotion: change);
            NormalizeSortOrders();
            RefreshAfterWrite();
            RefreshUndoProperties();
            return row;
        }
        finally { _saveGate.Release(); }
    }

    private async Task<bool> UndoStepPromotionAsync(TodoStepPromotion change)
    {
        await _saveGate.WaitAsync();
        try
        {
            if (_isDisposed || _store.IsReadOnly || !ReferenceEquals(_undoSnapshot?.StepPromotion, change)) return false;
            var source = change.Origins[0];
            if (FindItem(change.TaskId) is not { } row || !change.IsUnchangedTask(row.Item) ||
                FindItem(source.OwnerId) is not { } owner || owner.Steps.Any(s => s.Id == source.Step.Id))
            {
                _undoSnapshot = null;
                RefreshUndoProperties();
                return false;
            }

            var now = CurrentUtcNow;
            await PersistBatchAsync([], false, data => ProjectPromotion(data, change, true, now));
            if (_isDisposed) return true;
            if (ReferenceEquals(_undoSnapshot?.StepPromotion, change)) _undoSnapshot = null;
            // Editors, drag reorder and deletion change Items before waiting for
            // the write gate. Revalidate both ends after the asynchronous save.
            bool retract = change.IsUnchangedTask(row.Item) && Items.Contains(row) &&
                PublishStepChanges(change, true, now);
            if (retract)
            {
                if (SelectedDetailItem == row) SelectedDetailItem = null;
                ClearLastSingleCreatedItemId(row.Id);
                TombstoneItem(row);
            }
            NormalizeSortOrders();
            RefreshAfterWrite();
            RefreshUndoProperties();
            return retract;
        }
        finally { _saveGate.Release(); }
    }

    private void ProjectPromotion(TodoWidgetData snapshot, TodoStepPromotion change, bool restore, DateTimeOffset now)
    {
        // At shutdown this projection can run again against a newer snapshot.
        // Never restore a second copy for an edited task, or retract the only
        // copy if its parent has been deleted since the original projection.
        var created = restore ? snapshot.Items.Find(change.IsUnchangedTask) : null;
        if (restore && created is null) return;
        foreach (var origin in change.Origins)
        {
            if (snapshot.Items.Find(i => i.Id == origin.OwnerId && !i.IsDeleted) is not { } owner ||
                !origin.Apply(owner, restore, now))
            {
                if (origin == change.Origins[0]) return;
            }
        }
        if (created is not null)
        {
            created.IsDeleted = true;
            created.UpdatedAt = now;
            _store.StripDeletedItem(created);
        }
    }

    private bool PublishStepChanges(TodoStepPromotion change, bool restore, DateTimeOffset now)
    {
        foreach (var origin in change.Origins)
        {
            var row = FindItem(origin.OwnerId);
            if (row is null || !Items.Contains(row) || !origin.Apply(row.Item, restore, now))
            {
                if (origin == change.Origins[0]) return false;
                continue;
            }
            if (restore)
            {
                int index = Math.Min(origin.Index, row.Steps.Count);
                row.Steps.Insert(index, new TodoStepViewModel(row.Item.Steps[index]));
                if (origin.Expanded) row.IsStepsExpanded = true;
            }
            else row.Steps.Remove(row.Steps.First(s => s.Id == origin.Step.Id));
            row.RefreshDetailProperties();
        }
        return true;
    }
}
