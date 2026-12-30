using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

// Session-only undo records exactly the removals that reached the live
// checklists, not old copies of unrelated task fields.
internal sealed record TodoStepPromotion(
    string TaskId, DateTimeOffset CreatedAt, int CreatedIndex,
    TodoStepPromotion.Origin Source, TodoStepPromotion.Origin? Next)
{
    internal sealed record Origin(string OwnerId, TodoStep Step, int Index,
        string? PreviousId, string? FollowingId, bool Expanded);

    internal bool IsUnchangedTask(TodoItem task) =>
        task.Id == TaskId && !task.IsDeleted && task.CreatedAt == CreatedAt && task.UpdatedAt == CreatedAt &&
        task.SortOrder == CreatedIndex && task.ReminderOffsetMinutes is null &&
        task.Text == Source.Step.Text && task.IsCompleted == Source.Step.IsCompleted &&
        !task.IsImportant && task.ColorMarker is null && task.DueDate is null && task.Recurrence is null &&
        task.Notes is null && task.Steps.Count == 0 && task.Attachments.Count == 0 &&
        task.LinkedNoteIds is not { Count: > 0 } && task.ExternalId is null;
}

public sealed partial class TodoWidgetViewModel
{
    private bool HasPendingStepTransfer(TodoItem item)
    {
        if (_writing?.Promotion is { } move)
            return item.Id == move.OwnerId || item.Id == move.NextId && move.PairedStepId is { } stepId &&
                Checklist.IndexOf(item, stepId) >= 0;
        return _writing?.Restoring is { } undo &&
            (item.Id == undo.TaskId || item.Id == undo.Source.OwnerId || item.Id == undo.Next?.OwnerId);
    }

    // The editor updates this step in place before queuing its save. Keep the
    // reference only for this write: deleting the row strips its tombstone and
    // another action can replace the deletion undo before publication.
    private sealed class StepSelection(TodoItem owner, int index, TodoStep? paired)
    {
        internal string OwnerId { get; } = owner.Id;
        internal TodoStep Step { get; private set; } = owner.Steps[index];
        internal string? NextId { get; private set; } = owner.GeneratedNextItemId;
        internal string? PairedStepId { get; private set; } = paired is { IsCompleted: false } ? paired.Id : null;

        internal void BindGeneratedOccurrence(TodoItem source, TodoItem next)
        {
            if (source.Id != OwnerId) return;
            // Generation copies the ordered source checklist once. After that,
            // even a replacement with the same text and index has its own ID.
            int position = Checklist.IndexOf(source, Step.Id);
            NextId = next.Id;
            PairedStepId = position < 0 ? null : next.Steps[position].Id;
        }

        internal void BeforeDelete(TodoItem source)
        {
            if (source.Id != OwnerId) return;
            int position = Checklist.IndexOf(source, Step.Id);
            if (position >= 0) Step = source.Steps[position];
            if (position < 0 || source.GeneratedNextItemId != NextId) PairedStepId = null;
        }
    }

    internal async Task<TodoItemViewModel?> PromoteStepAsync(string itemId, string stepId)
    {
        await _saveGate.WaitAsync();
        try
        {
            if (_isDisposed || !IsInitialized || _store.IsReadOnly ||
                FindItem(itemId) is not { } parent || !Items.Contains(parent)) return null;
            int index = Checklist.IndexOf(parent.Item, stepId);
            if (index < 0 || string.IsNullOrWhiteSpace(parent.Item.Steps[index].Text)) return null;
            var now = CurrentUtcNow;
            var selection = new StepSelection(parent.Item, index, MatchingDeferredChecklist(parent)?.Item.Steps[index]);
            var step = selection.Step;
            bool append = NewTaskPosition == SettingsService.TodoNewTaskPositionBottom;
            var task = new TodoItem
            {
                Text = step.Text, IsCompleted = step.IsCompleted,
                CompletedAt = step.IsCompleted ? now : null, HasDueTime = false,
                CreatedAt = now, UpdatedAt = now
            };

            var previousUndo = _undoSnapshot;
            // Do not publish either side until the entire move is durable.
            await PersistBatchAsync([task], append, data =>
                TransferStep(selection, data.Items.First(i => i.Id == task.Id), id => StoredChecklist(data, id)),
                promotion: selection);
            if (_isDisposed) return CreateItemViewModel(task);

            task.SortOrder = append ? Items.Count : 0;
            var change = TransferStep(selection, task, id =>
            {
                if (LiveChecklist(id) is { } current) return current;
                // Delete snapshots are taken before waiting for this gate. If
                // deletion won the UI race, undoing it must not duplicate the
                // already-promoted step. A failed write never reaches here.
                if (ReferenceEquals(previousUndo, _undoSnapshot)) return null;
                var deleted = _undoSnapshot?.DeletedEntries.FirstOrDefault(entry => entry.ItemSnapshot.Id == id);
                return deleted is null ? null : new Checklist(deleted.ItemSnapshot);
            });
            var row = CreateItemViewModel(task);
            Items.Insert(task.SortOrder, row);
            _lastSingleCreatedItemId = row.Id;
            if (ReferenceEquals(previousUndo, _undoSnapshot))
                _undoSnapshot = change is null ? null :
                    new([], _localizationService.T("Todo.Undo.StepPromoted"), StepPromotion: change);
            NormalizeSortOrders();
            RefreshAfterWrite();
            RefreshUndoProperties();
            return row;
        }
        finally { _saveGate.Release(); }
    }

    private Checklist? LiveChecklist(string id) =>
        Items.FirstOrDefault(item => item.Id == id) is { } row ? new Checklist(row) : null;

    private static Checklist? StoredChecklist(TodoWidgetData data, string id) =>
        data.Items.Find(item => item.Id == id && !item.IsDeleted) is { } item ? new Checklist(item) : null;

    // The first snapshot, the final shutdown snapshot and UI publication all
    // resolve the same step by ID. Edits can arrive between them. Re-read the
    // current value and the corresponding occurrence before changing either.
    private static TodoStepPromotion? TransferStep(StepSelection selection,
        TodoItem task, Func<string, Checklist?> find)
    {
        var now = task.CreatedAt;
        var source = find(selection.OwnerId);
        var parent = source?.Item;
        int index = parent is null ? -1 : Checklist.IndexOf(parent, selection.Step.Id);
        var step = index >= 0 && parent is not null ? parent.Steps[index] : selection.Step;
        task.Text = step.Text;
        task.IsCompleted = step.IsCompleted;
        task.CompletedAt = step.IsCompleted ? now : null;

        // An explicit step deletion already handled its own mirror. Clearing
        // completed parents, however, leaves the generated occurrence live.
        if (parent is not null && index < 0) return null;
        TodoStepPromotion.Origin? next = null;
        if (selection.NextId is { } nextId && selection.PairedStepId is { } pairedId &&
            (parent is null || parent.IsCompleted && parent.GeneratedNextItemId == nextId) &&
            find(nextId) is { } future &&
            TodoRecurrenceService.IsDeferredOccurrence(future.Item, now))
        {
            int pairedIndex = Checklist.IndexOf(future.Item, pairedId);
            if (pairedIndex >= 0 && future.Item.Steps[pairedIndex] is { IsCompleted: false } paired &&
                paired.Text == step.Text)
                next = Take(future, pairedIndex);
        }

        return source is { } owner ? new(task.Id, now, task.SortOrder, Take(owner, index), next) : null;

        TodoStepPromotion.Origin Take(Checklist list, int position)
        {
            var steps = list.Item.Steps;
            var origin = new TodoStepPromotion.Origin(list.Item.Id, steps[position].CloneForStorage(), position,
                position > 0 ? steps[position - 1].Id : null, position + 1 < steps.Count ? steps[position + 1].Id : null,
                list.Row?.IsStepsExpanded == true);
            list.RemoveAt(position, now);
            return origin;
        }
    }

    private async Task<bool> UndoStepPromotionAsync(TodoStepPromotion change)
    {
        await _saveGate.WaitAsync();
        try
        {
            if (_isDisposed || _store.IsReadOnly || !ReferenceEquals(_undoSnapshot?.StepPromotion, change)) return false;
            if (FindItem(change.TaskId) is not { } row || !change.IsUnchangedTask(row.Item) ||
                LiveChecklist(change.Source.OwnerId) is not { } owner ||
                owner.Item.Steps.Any(s => s.Id == change.Source.Step.Id))
            {
                _undoSnapshot = null;
                RefreshUndoProperties();
                return false;
            }

            var now = CurrentUtcNow;
            await PersistBatchAsync([], false, data =>
            {
                // Shutdown can replay this against a newer snapshot.
                if (data.Items.Find(change.IsUnchangedTask) is not { } saved ||
                    !RestoreSteps(change, id => StoredChecklist(data, id), now)) return;
                saved.IsDeleted = true;
                saved.UpdatedAt = now;
                _store.StripDeletedItem(saved);
            }, restoring: change);
            if (_isDisposed) return true;
            if (ReferenceEquals(_undoSnapshot?.StepPromotion, change)) _undoSnapshot = null;
            bool retract = change.IsUnchangedTask(row.Item) && Items.Contains(row) &&
                RestoreSteps(change, LiveChecklist, now);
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

    private static bool RestoreSteps(TodoStepPromotion change, Func<string, Checklist?> find, DateTimeOffset now)
    {
        if (find(change.Source.OwnerId) is not { } owner ||
            owner.Item.Steps.Any(step => step.Id == change.Source.Step.Id)) return false;

        // The occurrence may have become active since the move. Never replace
        // its independent edits or attach an old step to a different successor.
        if (change.Next is { } next && owner.Item.GeneratedNextItemId == next.OwnerId &&
            find(next.OwnerId) is { } future && future.Item.IsGeneratedOccurrence &&
            Checklist.Matches(owner.Item, future.Item) && future.Item.Steps.All(step => step.Id != next.Step.Id) &&
            SameAnchor(future, change.Source.PreviousId, next.PreviousId) &&
            SameAnchor(future, change.Source.FollowingId, next.FollowingId))
            Insert(future, next);

        Insert(owner, change.Source);
        return true;

        // Deleting a sibling on both lists is safe. Replacing it on only
        // one side with a same-named row is an independent change.
        bool SameAnchor(Checklist other, string? id, string? pairedId) =>
            id is null || pairedId is null ? id == pairedId :
                Checklist.IndexOf(owner.Item, id) == Checklist.IndexOf(other.Item, pairedId);

        void Insert(Checklist list, TodoStepPromotion.Origin origin)
        {
            int following = origin.FollowingId is { } right ? Checklist.IndexOf(list.Item, right) : -1;
            int previous = origin.PreviousId is { } left ? Checklist.IndexOf(list.Item, left) : -1;
            int index = following >= 0 ? following : previous >= 0 ? previous + 1 :
                Math.Min(origin.Index, list.Item.Steps.Count);
            list.Insert(index, origin.Step.CloneForStorage(), now);
            if (origin.Expanded && list.Row is { } row) row.IsStepsExpanded = true;
        }
    }
}
