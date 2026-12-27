using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    public void ToggleRecurringHistoryGroup(TodoItemViewModel? item) =>
        ToggleRecurringHistoryGroup(item is null ? null : GetRecurringHistoryGroupKey(item));

    public void ToggleRecurringHistoryGroup(string? groupKey)
    {
        string? normalizedGroupKey = NormalizeRecurringHistoryGroupKey(groupKey);
        if (normalizedGroupKey is null)
        {
            return;
        }

        if (!_expandedRecurringHistoryGroupKeys.Add(normalizedGroupKey))
        {
            _expandedRecurringHistoryGroupKeys.Remove(normalizedGroupKey);
        }

        RefreshVisibleItems();
        RefreshCountProperties();
    }

    public async Task<bool> SetDueDatePresetAsync(string itemId, TodoDuePreset preset)
    {
        DateTimeOffset? dueDate = ResolvePresetDueDate(preset);
        return await SetDueDateAsync(itemId, dueDate, hasDueTime: false);
    }

    public Task<int> SetDueDatePresetAsync(IEnumerable<string> itemIds, TodoDuePreset preset)
    {
        DateTimeOffset? dueDate = ResolvePresetDueDate(preset);
        return SetDueDateAsync(itemIds, dueDate, hasDueTime: false);
    }

    public void BeginEdit(string itemId)
    {
        var item = FindItem(itemId);
        if (item is null)
        {
            return;
        }

        foreach (var other in Items.Where(other => !string.Equals(other.Id, itemId, StringComparison.Ordinal)))
        {
            other.CancelEdit();
        }

        item.BeginEdit();
    }

    public void CancelEdit(string itemId)
    {
        FindItem(itemId)?.CancelEdit();
    }

    public async Task<bool> CommitEditAsync(string itemId)
    {
        var item = FindItem(itemId);
        if (item is null)
        {
            return false;
        }

        bool updated = await UpdateItemTextAsync(itemId, item.EditText);
        if (updated)
        {
            item.IsEditing = false;
        }

        return updated;
    }

    public async Task<bool> DeleteItemAsync(string itemId)
    {
        var item = FindItem(itemId);
        if (item is null)
        {
            return false;
        }

        if (IsCreatingDetailItem &&
            string.Equals(SelectedDetailItem?.Id, itemId, StringComparison.Ordinal))
        {
            item.CancelEdit();
            SelectedDetailItem = null;
            IsCreatingDetailItem = false;
            return true;
        }

        var itemsToDelete = new List<TodoItemViewModel> { item };
        if (FindDeferredGeneratedOccurrence(item) is { } deferred)
        {
            itemsToDelete.Add(deferred);
        }

        CaptureDeleteUndoSnapshot(itemsToDelete, _localizationService.T("Todo.Undo.Deleted"));
        if (SelectedDetailItem is not null &&
            itemsToDelete.Any(entry => string.Equals(entry.Id, SelectedDetailItem.Id, StringComparison.Ordinal)))
        {
            SelectedDetailItem = null;
        }
        foreach (TodoItemViewModel entry in itemsToDelete)
        {
            TombstoneItem(entry);
        }
        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        await ReclaimUnreferencedAttachmentsAsync();
        return true;
    }

    public async Task<int> DeleteItemsAsync(IEnumerable<string> itemIds)
    {
        var selectedIds = itemIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var itemsToDelete = Items
            .Where(item => selectedIds.Contains(item.Id))
            .ToList();
        if (itemsToDelete.Count == 0)
        {
            return 0;
        }

        int userSelectedCount = itemsToDelete.Count;
        foreach (TodoItemViewModel selectedItem in itemsToDelete.ToArray())
        {
            if (FindDeferredGeneratedOccurrence(selectedItem) is { } deferred &&
                !itemsToDelete.Contains(deferred))
            {
                itemsToDelete.Add(deferred);
            }
        }

        CaptureDeleteUndoSnapshot(itemsToDelete, _localizationService.Format("Todo.Undo.DeletedSelected", userSelectedCount));
        if (SelectedDetailItem is not null &&
            itemsToDelete.Any(entry => string.Equals(entry.Id, SelectedDetailItem.Id, StringComparison.Ordinal)))
        {
            SelectedDetailItem = null;
        }

        foreach (var item in itemsToDelete)
        {
            TombstoneItem(item);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        await ReclaimUnreferencedAttachmentsAsync();
        return userSelectedCount;
    }

    public async Task<int> ClearCompletedAsync()
    {
        var completedItems = Items.Where(item => item.IsCompleted).ToList();
        if (completedItems.Count == 0)
        {
            return 0;
        }

        CaptureDeleteUndoSnapshot(completedItems, _localizationService.Format("Todo.Undo.ClearedCompleted", completedItems.Count));
        foreach (var item in completedItems)
        {
            TombstoneItem(item);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        await ReclaimUnreferencedAttachmentsAsync();
        return completedItems.Count;
    }

    public async Task<int> ClearAllAsync()
    {
        if (Items.Count == 0)
        {
            return 0;
        }

        int removedCount = Items.Count;
        CaptureDeleteUndoSnapshot(Items, _localizationService.Format("Todo.Undo.ClearedAll", removedCount));
        var clearedAt = DateTimeOffset.UtcNow;
        foreach (var item in Items)
        {
            item.ReleaseAttachmentThumbnails();
            item.Item.IsDeleted = true;
            item.Item.UpdatedAt = clearedAt;
            TodoWidgetStore.StripTombstonePayload(item.Item);
            _tombstones.Add(item.Item);
        }

        Items.Clear();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        await ReclaimUnreferencedAttachmentsAsync();
        return removedCount;
    }

    public async Task<bool> MoveItemAsync(string itemId, int targetVisibleIndex)
    {
        if (IsCalendarOrder) return false;
        var item = FindItem(itemId);
        if (item is null || targetVisibleIndex < 0 || item.IsRecurringHistoryChild)
        {
            return false;
        }

        int currentIndex = Items.IndexOf(item);
        if (currentIndex < 0)
        {
            return false;
        }

        static string GetReorderUnitKey(TodoItemViewModel entry) =>
            !string.IsNullOrEmpty(entry.ActiveRecurringHistoryGroupKey)
                ? "group:" + entry.ActiveRecurringHistoryGroupKey
                : "item:" + entry.Id;

        bool IsInSamePartition(TodoItemViewModel candidate)
        {
            if (candidate.IsCompleted != item.IsCompleted)
            {
                return false;
            }

            return item.IsCompleted ||
                   SelectedFilter != TodoFilter.Today ||
                   IsOverdueFromPreviousDays(candidate) == IsOverdueFromPreviousDays(item);
        }

        int originalMovingVisibleIndex = VisibleItems.IndexOf(item);
        string movingUnitKey = GetReorderUnitKey(item);
        var visibleWithoutMovingItem = VisibleItems
            .Where(candidate => !string.Equals(GetReorderUnitKey(candidate), movingUnitKey, StringComparison.Ordinal))
            .ToList();
        int clampedVisibleIndex = Math.Clamp(targetVisibleIndex, 0, visibleWithoutMovingItem.Count);

        var unitBounds = new Dictionary<string, (int FirstIndex, int LastIndex)>(StringComparer.Ordinal);
        var orderedNonMovingUnitKeys = new List<string>();
        for (int index = 0; index < visibleWithoutMovingItem.Count; index++)
        {
            TodoItemViewModel candidate = visibleWithoutMovingItem[index];
            if (!IsInSamePartition(candidate))
            {
                continue;
            }

            string unitKey = GetReorderUnitKey(candidate);
            if (string.Equals(unitKey, movingUnitKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (!unitBounds.TryGetValue(unitKey, out var span))
            {
                orderedNonMovingUnitKeys.Add(unitKey);
                unitBounds[unitKey] = (index, index);
            }
            else
            {
                unitBounds[unitKey] = (span.FirstIndex, index);
            }
        }

        if (orderedNonMovingUnitKeys.Count == 0)
        {
            return true;
        }

        var desiredUnitKeys = new List<string>(orderedNonMovingUnitKeys.Count + 1);
        bool insertedMoving = false;
        foreach (string unitKey in orderedNonMovingUnitKeys)
        {
            (int firstIdx, int lastIdx) = unitBounds[unitKey];
            bool placeBeforeMoving = clampedVisibleIndex > lastIdx ||
                (clampedVisibleIndex > firstIdx &&
                 originalMovingVisibleIndex >= 0 &&
                 originalMovingVisibleIndex <= firstIdx);
            if (!placeBeforeMoving && !insertedMoving)
            {
                desiredUnitKeys.Add(movingUnitKey);
                insertedMoving = true;
            }

            desiredUnitKeys.Add(unitKey);
        }

        if (!insertedMoving)
        {
            desiredUnitKeys.Add(movingUnitKey);
        }

        List<TodoItemViewModel> ExpandReorderUnit(string unitKey)
        {
            if (unitKey.StartsWith("group:", StringComparison.Ordinal))
            {
                string groupKey = unitKey["group:".Length..];
                return Items
                    .Where(candidate =>
                        candidate.IsCompleted &&
                        string.Equals(candidate.ActiveRecurringHistoryGroupKey, groupKey, StringComparison.Ordinal))
                    .OrderByDescending(candidate => candidate.CompletedAt ?? candidate.UpdatedAt)
                    .ThenByDescending(candidate => candidate.UpdatedAt)
                    .ToList();
            }

            string targetId = unitKey["item:".Length..];
            TodoItemViewModel? resolved = Items.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, targetId, StringComparison.Ordinal));
            return resolved is not null ? [resolved] : [];
        }

        var desiredPartitionOrder = new List<TodoItemViewModel>(desiredUnitKeys.Count);
        foreach (string unitKey in desiredUnitKeys)
        {
            desiredPartitionOrder.AddRange(ExpandReorderUnit(unitKey));
        }

        var partitionSet = desiredPartitionOrder.ToHashSet(ReferenceEqualityComparer.Instance);
        var slotIndices = new List<int>(desiredPartitionOrder.Count);
        for (int i = 0; i < Items.Count; i++)
        {
            if (partitionSet.Contains(Items[i]))
            {
                slotIndices.Add(i);
            }
        }

        if (slotIndices.Count != desiredPartitionOrder.Count)
        {
            return false;
        }

        bool slotsChanged = false;
        bool sortOrdersStrictlyIncreasing = true;
        for (int i = 0; i < slotIndices.Count; i++)
        {
            int slotIndex = slotIndices[i];
            if (!ReferenceEquals(Items[slotIndex], desiredPartitionOrder[i]))
            {
                slotsChanged = true;
            }

            if (i > 0 &&
                desiredPartitionOrder[i - 1].SortOrder >= desiredPartitionOrder[i].SortOrder)
            {
                sortOrdersStrictlyIncreasing = false;
            }
        }

        if (!slotsChanged && sortOrdersStrictlyIncreasing)
        {
            return true;
        }

        if (slotsChanged)
        {
            for (int i = 0; i < slotIndices.Count; i++)
            {
                int slotIndex = slotIndices[i];
                if (!ReferenceEquals(Items[slotIndex], desiredPartitionOrder[i]))
                {
                    Items[slotIndex] = desiredPartitionOrder[i];
                }
            }
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        await SaveAsync();
        return true;
    }

    public async Task<string?> AddExternalLinkedFileItemAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        string fileName = Path.GetFileName(filePath);
        DateTimeOffset now = CurrentUtcNow;
        var todoItem = new TodoItem
        {
            Text = fileName,
            Notes = filePath,
            CreatedAt = now,
            UpdatedAt = now
        };
        todoItem.Attachments.Add(new TodoAttachment
        {
            FilePath = filePath,
            DisplayName = fileName,
            Type = AttachmentStorageService.GetAttachmentType(filePath),
            StorageMode = TodoAttachment.LinkedStorageMode,
            AddedAt = now
        });

        TodoItemViewModel vm = CreateItemViewModel(todoItem);
        if (NewTaskPosition == SettingsService.TodoNewTaskPositionBottom)
        {
            int firstCompletedIndex = -1;
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].IsCompleted)
                {
                    firstCompletedIndex = i;
                    break;
                }
            }

            if (firstCompletedIndex >= 0)
            {
                Items.Insert(firstCompletedIndex, vm);
            }
            else
            {
                Items.Add(vm);
            }
        }
        else
        {
            Items.Insert(0, vm);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return vm.Id;
    }

    public void ToggleTodayOverdueExpanded()
    {
        _isTodayOverdueExpanded = !_isTodayOverdueExpanded;
        OnPropertyChanged(nameof(IsTodayOverdueExpanded));
        OnPropertyChanged(nameof(TodayOverdueExpandGlyph));
        RefreshVisibleItems();
    }

    public Task<int> RollOverdueToTodayAsync() => RescheduleOverdueToTodayAsync();

    internal sealed record OverdueChoice(string Id, string Text, DateTimeOffset Due, bool Timed, DateTimeOffset Updated);

    private bool IsInOverdueScope(TodoItemViewModel row) =>
        IsOverdueFromPreviousDays(row) && MatchesActiveColorFilter(row) && MatchesSearchQuery(row) &&
        !IsDeferredFutureOccurrence(row);

    internal IReadOnlyList<OverdueChoice> PreviewOverdue() =>
        Items.Where(IsInOverdueScope)
            .Select(row => new OverdueChoice(row.Id, row.Text, row.DueDate!.Value, row.HasDueTime, row.UpdatedAt))
            .OrderBy(row => row.Due).ToArray();

    private void NotifyOverdueScope()
    {
        OnPropertyChanged(nameof(TodayOverdueCount));
        OnPropertyChanged(nameof(ShowTodayOverdueSection));
        OnPropertyChanged(nameof(TodayOverdueBarVisibility));
        OnPropertyChanged(nameof(TodayOverdueHeaderText));
        OnPropertyChanged(nameof(OverdueTabSummaryText));
    }

    public Task<int> RescheduleOverdueToTodayAsync() => RescheduleOverdueAsync(PreviewOverdue(), null);

    internal async Task<int> RescheduleOverdueAsync(IReadOnlyList<OverdueChoice> selection, DateTime? date)
    {
        if (selection.Count == 0 || _store.IsReadOnly) return 0;
        var confirmed = selection.ToDictionary(row => row.Id, StringComparer.Ordinal);
        await _persistenceGate.WaitAsync();
        try
        {
            var targets = Items.Where(row => confirmed.TryGetValue(row.Id, out var old) &&
                row.UpdatedAt == old.Updated && old.Due == row.DueDate && old.Timed == row.HasDueTime &&
                IsInOverdueScope(row)).ToList();
            if (targets.Count != selection.Count) return 0;
            return await CommitDateChangeAsync(targets, date);
        }
        finally { _persistenceGate.Release(); }
    }

    private async Task<int> CommitDateChangeAsync(List<TodoItemViewModel> targets, DateTime? date,
        bool skipOccurrence = false, bool manualMove = false)
    {
        DateTimeOffset now = _clock().ToLocalTime();
        DateTimeOffset utcNow = now.ToUniversalTime();
        var previousVersions = targets.Select(row => row.UpdatedAt).ToArray();
        var modifiedEntries = new List<TodoUndoModifiedEntry>(targets.Count);

        foreach (TodoItemViewModel item in targets)
        {
            modifiedEntries.Add(new TodoUndoModifiedEntry(
                item.Id,
                item.DueDate,
                item.HasDueTime,
                item.Item.ReminderDismissedForDueDate,
                item.SnoozedUntil,
                item.Recurrence?.Clone(),
                PreviousSnoozeLastNotifiedAt: item.Item.SnoozeLastNotifiedAt,
                PreviousReminderLastNotifiedAt: item.Item.ReminderLastNotifiedAt,
                AppliedAt: utcNow));

            DateTime todayDate = date?.Date ?? TodoRecurrenceService.ScheduleDate(item.Item, now);
            bool keepExplicitTime = item.HasDueTime && item.DueDate is not null;
            DateTimeOffset nextDueDate = ProjectDueDate(item, todayDate);

            item.Item.ReminderDismissedForDueDate = null;
            item.Item.ReminderLastNotifiedAt = null;
            item.Item.SnoozeLastNotifiedAt = null;
            item.SnoozedUntil = null;
            item.DueDate = nextDueDate;
            item.HasDueTime = keepExplicitTime;
            if (!skipOccurrence && item.Recurrence is not null)
            {
                var rule = item.Recurrence.Clone();
                rule.AnchorDueDate = nextDueDate;
                item.Recurrence = rule;
            }

            item.UpdatedAt = utcNow;
        }

        try { await PersistCurrentAsync([], insertAtTop: false); }
        catch
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].UpdatedAt != utcNow) continue;
                RestoreOverdue(targets[i], modifiedEntries[i]);
                targets[i].UpdatedAt = previousVersions[i];
            }
            RefreshVisibleItems();
            RefreshCountProperties();
            throw;
        }
        _undoSnapshot = new TodoUndoSnapshot(
            [],
            skipOccurrence ? _localizationService.T("Content.SkipOne") :
            manualMove ? _localizationService.Format("Todo.Overdue.Moved", modifiedEntries.Count) :
            _localizationService.Format(date is null || date.Value.Date == now.Date
                ? "Todo.Overdue.Rescheduled" : "Todo.Overdue.Moved", modifiedEntries.Count),
            modifiedEntries);
        RefreshVisibleItems();
        RefreshCountProperties();
        RefreshUndoProperties();
        return modifiedEntries.Count;
    }

    private static void RestoreOverdue(TodoItemViewModel row, TodoUndoModifiedEntry mod)
    {
        row.DueDate = mod.PreviousDueDate;
        row.HasDueTime = mod.PreviousHasDueTime;
        row.Recurrence = mod.PreviousRecurrence?.Clone();
        row.SnoozedUntil = mod.PreviousSnoozedUntil;
        row.Item.ReminderDismissedForDueDate = mod.PreviousReminderDismissedForDueDate;
        row.Item.SnoozeLastNotifiedAt = mod.PreviousSnoozeLastNotifiedAt;
        row.Item.ReminderLastNotifiedAt = mod.PreviousReminderLastNotifiedAt;
    }

    private Dictionary<string, TodoItem>? SnapshotGeneratedItems(IReadOnlyList<string>? ids)
    {
        if (ids is not { Count: > 0 }) return null;
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        return Items.Where(row => requested.Contains(row.Id))
            .ToDictionary(row => row.Id, row => TodoWidgetStore.CloneItem(row.Item), StringComparer.Ordinal);
    }

    private static bool CanRetract(TodoItem row, TodoItem saved) =>
        row.UpdatedAt == saved.UpdatedAt && row.IsCompleted == saved.IsCompleted &&
        (row.LinkedNoteIds ?? []).SequenceEqual(saved.LinkedNoteIds ?? []) && SameEditableFields(row, saved);

    public async Task<bool> UndoLastActionAsync()
    {
        if (_undoSnapshot is null)
        {
            return false;
        }

        bool retractedItems = false;
        if (_undoSnapshot.AddedItemIdsToRetract is { Count: > 0 } retractIds)
        {
            foreach (string retractId in retractIds)
            {
                TodoItemViewModel? addedItem = FindItem(retractId);
                if (addedItem is null || addedItem.IsEditing ||
                    (_undoSnapshot.AddedSnapshots?.TryGetValue(retractId, out var saved) == true &&
                     !CanRetract(addedItem.Item, saved)))
                {
                    continue;
                }

                if (SelectedDetailItem is not null &&
                    string.Equals(SelectedDetailItem.Id, addedItem.Id, StringComparison.Ordinal))
                {
                    SelectedDetailItem = null;
                    IsCreatingDetailItem = false;
                }

                TombstoneItem(addedItem);
                retractedItems = true;
            }
        }

        if (_undoSnapshot.ModifiedEntries is { Count: > 0 } modifiedEntries)
        {
            DateTimeOffset utcNow = DateTimeOffset.UtcNow;
            foreach (TodoUndoModifiedEntry mod in modifiedEntries)
            {
                TodoItemViewModel? item = FindItem(mod.ItemId);
                if (item is null)
                {
                    continue;
                }

                if (mod.AppliedAt is { } applied)
                {
                    if (applied != item.UpdatedAt) continue;
                    RestoreOverdue(item, mod);
                    item.UpdatedAt = utcNow;
                    continue;
                }
                item.DueDate = mod.PreviousDueDate;
                item.HasDueTime = mod.PreviousHasDueTime;
                item.Item.ReminderDismissedForDueDate = mod.PreviousReminderDismissedForDueDate;
                item.SnoozedUntil = mod.PreviousSnoozedUntil;
                item.Recurrence = mod.PreviousRecurrence?.Clone();
                if (mod.PreviousIsCompleted is { } previousIsCompleted)
                {
                    item.Item.GeneratedNextItemId = mod.PreviousGeneratedNextItemId;
                    item.RecurrenceSeriesId = mod.PreviousRecurrenceSeriesId;
                    item.Item.SnoozeLastNotifiedAt = mod.PreviousSnoozeLastNotifiedAt;
                    item.CompletedAt = mod.PreviousCompletedAt;
                    item.IsCompleted = previousIsCompleted;
                    item.RefreshDateDependentProperties();
                }

                item.UpdatedAt = utcNow;
            }
        }

        var existingLiveIds = Items
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (TodoUndoDeletedEntry entry in _undoSnapshot.DeletedEntries.OrderBy(entry => entry.OriginalIndex))
        {
            TodoItem restored = TodoWidgetStore.CloneItem(entry.ItemSnapshot);
            restored.IsDeleted = false;
            restored.UpdatedAt = DateTimeOffset.UtcNow;
            _tombstones.RemoveAll(stub => string.Equals(stub.Id, restored.Id, StringComparison.Ordinal));
            if (!existingLiveIds.Add(restored.Id))
            {
                continue;
            }

            int insertIndex = Math.Clamp(entry.OriginalIndex, 0, Items.Count);
            Items.Insert(insertIndex, CreateItemViewModel(restored));
        }

        _undoSnapshot = null;
        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        RefreshUndoProperties();
        await SaveAsync();
        if (retractedItems)
        {
            await ReclaimUnreferencedAttachmentsAsync();
        }

        return true;
    }

    public void DismissUndo()
    {
        _ = DismissUndoAsync();
    }

    public async Task DismissUndoAsync()
    {
        if (_undoSnapshot is null)
        {
            return;
        }

        _undoSnapshot = null;
        RefreshUndoProperties();
        await ReclaimUnreferencedAttachmentsAsync();
    }

    internal async Task<int> ReclaimUnreferencedAttachmentsAsync(bool startupSweep = false)
    {
        if (_recycleAttachmentFileAsync is null)
        {
            return 0;
        }

        var referencedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddAttachmentPaths(IEnumerable<TodoAttachment>? attachments)
        {
            if (attachments is null)
            {
                return;
            }

            foreach (TodoAttachment attachment in attachments)
            {
                if (attachment is null || string.IsNullOrWhiteSpace(attachment.FilePath))
                {
                    continue;
                }

                try
                {
                    referencedPaths.Add(Path.GetFullPath(attachment.FilePath));
                }
                catch
                {
                    referencedPaths.Add(attachment.FilePath);
                }
            }
        }

        foreach (var entries in AssistantUndo.Snapshots)
            foreach (var copy in entries) AddAttachmentPaths(copy.Attachments);

        foreach (TodoItemViewModel liveItem in Items)
        {
            AddAttachmentPaths(liveItem.Item.Attachments);
        }

        if (IsCreatingDetailItem && SelectedDetailItem is not null)
        {
            AddAttachmentPaths(SelectedDetailItem.Item.Attachments);
        }

        if (_undoSnapshot is not null)
        {
            foreach (TodoUndoDeletedEntry undoEntry in _undoSnapshot.DeletedEntries)
            {
                AddAttachmentPaths(undoEntry.ItemSnapshot.Attachments);
            }
        }

        var knownTombstoneIds = _tombstones
            .Select(stub => stub.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return await AttachmentStorageService.RecycleUnreferencedManagedCopiesAsync(
            _store.AttachmentDirectory,
            referencedPaths,
            _recycleAttachmentFileAsync,
            knownTombstoneIds,
            startupSweep ? TimeSpan.Zero : TimeSpan.FromMinutes(2));
    }

    // Soft-delete: the record stays in the store file as a tombstone (via
    // SaveAsync) so a merge restore cannot resurrect it as "unknown".
    private void TombstoneItem(TodoItemViewModel item)
    {
        item.ReleaseAttachmentThumbnails();
        item.Item.IsDeleted = true;
        item.Item.UpdatedAt = DateTimeOffset.UtcNow;
        TodoWidgetStore.StripTombstonePayload(item.Item);
        Items.Remove(item);
        _tombstones.Add(item.Item);
    }

    public Task<bool> AddExternalItemAsync(
        string title,
        DateTimeOffset? dueDate,
        TodoPriority priority,
        string? explicitItemId = null,
        string? externalSource = null,
        string? externalId = null,
        bool completed = false) =>
        AddExternalCoreAsync(title, dueDate, priority, explicitItemId, externalSource, externalId, completed, null);

    internal Task<bool> AddScheduledItemAsync(Helpers.TodoSchedule schedule, string itemId) =>
        AddExternalCoreAsync(schedule.Title, null, TodoPriority.Normal, itemId, null, null, false, schedule);

    private async Task<bool> AddExternalCoreAsync(
        string title, DateTimeOffset? dueDate, TodoPriority priority, string? explicitItemId,
        string? externalSource, string? externalId, bool completed, Helpers.TodoSchedule? schedule)
    {
        string normalizedText = NormalizeText(title);
        if (string.IsNullOrWhiteSpace(normalizedText))
        {
            return false;
        }

        DateTimeOffset now = CurrentUtcNow;
        DateTimeOffset? normalizedDueDate = dueDate is null
            ? null
            : TodoWidgetStore.NormalizeAllDayDueDate(dueDate.Value);
        (bool isImportant, string? colorMarker) = MapExternalPriority(priority);
        string effectivePosition = _settingsService is not null
            ? NormalizeNewTaskPosition(_settingsService.Settings.Todo.TodoNewTaskPosition)
            : NewTaskPosition;

        var item = new TodoItem
        {
            Id = string.IsNullOrWhiteSpace(explicitItemId) ? Guid.NewGuid().ToString("N") : explicitItemId,
            ExternalSource = externalSource,
            ExternalId = externalId,
            IsCompleted = completed,
            CompletedAt = completed ? now : null,
            Text = normalizedText,
            IsImportant = isImportant,
            ColorMarker = colorMarker,
            DueDate = normalizedDueDate,
            HasDueTime = false,
            CreatedAt = now,
            UpdatedAt = now,
            DeviceId = DeviceIdentity.Id,
            SortOrder = 0
        };
        schedule?.ApplyTo(item);
        TodoItemViewModel viewModel = CreateItemViewModel(item);
        if (string.Equals(effectivePosition, SettingsService.TodoNewTaskPositionBottom, StringComparison.Ordinal))
        {
            Items.Add(viewModel);
        }
        else
        {
            Items.Insert(0, viewModel);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return true;
    }

    public async Task<bool> ToggleExternalItemAsync(string itemId)
    {
        TodoItemViewModel? item = FindLiveItemByIdCaseInsensitive(itemId);
        if (item is null)
        {
            return false;
        }

        DateTimeOffset now = CurrentUtcNow;
        bool nextCompleted = !item.IsCompleted;
        if (nextCompleted)
        {
            if (item.Recurrence is not null)
            {
                item.RecurrenceSeriesId ??= Guid.NewGuid().ToString("N");
            }

            item.SnoozedUntil = null;
            item.Item.SnoozeLastNotifiedAt = null;
            item.Item.GeneratedNextItemId = null;

            if (TodoRecurrenceService.TryCreateNextOccurrence(item.Item, now, out TodoItem? nextItem, Items.Select(entry => entry.Item)) &&
                nextItem is not null)
            {
                item.Item.GeneratedNextItemId = nextItem.Id;
                int currentIndex = Items.IndexOf(item);
                TodoItemViewModel nextViewModel = CreateItemViewModel(nextItem);
                Items.Insert(Math.Clamp(currentIndex + 1, 0, Items.Count), nextViewModel);
            }

            item.CompletedAt = now;
            item.IsCompleted = true;
            item.RefreshDateDependentProperties();
        }
        else
        {
            TodoItemViewModel? generatedOccurrence = FindGeneratedOccurrence(item);
            if (generatedOccurrence is not null &&
                TodoRecurrenceService.ShouldRemoveGeneratedOccurrence(item.Item, generatedOccurrence.Item))
            {
                if (SelectedDetailItem is not null &&
                    string.Equals(SelectedDetailItem.Id, generatedOccurrence.Id, StringComparison.Ordinal))
                {
                    SelectedDetailItem = null;
                    IsCreatingDetailItem = false;
                }

                TombstoneItem(generatedOccurrence);
            }

            item.Item.GeneratedNextItemId = null;
            item.CompletedAt = null;
            item.IsCompleted = false;
            item.RefreshDateDependentProperties();
        }

        item.UpdatedAt = now;
        item.Item.DeviceId = DeviceIdentity.Id;
        RefreshVisibleItems(item);
        RefreshCountProperties();
        await SaveAsync();
        return true;
    }

    public Task<bool> RemoveExternalItemAsync(string itemId) => RemoveExternalItemAsync(itemId, null);

    private async Task<bool> RemoveExternalItemAsync(string itemId, List<TodoItem>? undo)
    {
        TodoItemViewModel? item = FindLiveItemByIdCaseInsensitive(itemId);
        if (item is null)
        {
            return false;
        }

        if (IsCreatingDetailItem &&
            string.Equals(SelectedDetailItem?.Id, item.Id, StringComparison.Ordinal))
        {
            item.CancelEdit();
            SelectedDetailItem = null;
            IsCreatingDetailItem = false;
            return true;
        }

        var itemsToDelete = new List<TodoItemViewModel> { item };
        if (FindDeferredGeneratedOccurrence(item) is { } deferred)
        {
            itemsToDelete.Add(deferred);
        }

        if (SelectedDetailItem is not null &&
            itemsToDelete.Any(entry => string.Equals(entry.Id, SelectedDetailItem.Id, StringComparison.Ordinal)))
        {
            SelectedDetailItem = null;
            IsCreatingDetailItem = false;
        }

        foreach (TodoItemViewModel entry in itemsToDelete)
        {
            TombstoneItem(entry);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        if (undo is not null) AssistantUndo.Keep(item.Id, item.Item.UpdatedAt, undo);
        await ReclaimUnreferencedAttachmentsAsync();
        return true;
    }

    public async Task<bool> CycleExternalItemPriorityAsync(string itemId)
    {
        TodoItemViewModel? item = FindLiveItemByIdCaseInsensitive(itemId);
        if (item is null)
        {
            return false;
        }

        TodoPriority current = ResolveExternalPriority(item.Item);
        TodoPriority next = current switch
        {
            TodoPriority.Normal => TodoPriority.Medium,
            TodoPriority.Medium => TodoPriority.High,
            _ => TodoPriority.Normal
        };
        (bool isImportant, string? colorMarker) = MapExternalPriority(next);
        DateTimeOffset now = CurrentUtcNow;

        item.IsImportant = isImportant;
        item.ColorMarker = colorMarker;
        item.UpdatedAt = now;
        item.Item.DeviceId = DeviceIdentity.Id;
        if (FindDeferredGeneratedOccurrence(item) is { } deferred)
        {
            deferred.IsImportant = isImportant;
            deferred.ColorMarker = colorMarker;
            deferred.UpdatedAt = now;
            deferred.Item.DeviceId = DeviceIdentity.Id;
        }

        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return true;
    }

    public async Task<int> ClearCompletedExternalAsync(DateOnly? filterDueDate)
    {
        var completedItems = Items
            .Where(item =>
            {
                if (!item.IsCompleted)
                {
                    return false;
                }

                if (!filterDueDate.HasValue)
                {
                    return true;
                }

                if (!item.DueDate.HasValue)
                {
                    return false;
                }

                DateOnly localDate = DateOnly.FromDateTime(item.DueDate.Value.ToLocalTime().DateTime);
                return localDate == filterDueDate.Value;
            })
            .ToList();

        if (completedItems.Count == 0)
        {
            return 0;
        }

        int clearedCount = completedItems.Count;
        var itemsToDelete = new List<TodoItemViewModel>(completedItems);
        foreach (TodoItemViewModel completedItem in completedItems)
        {
            if (FindDeferredGeneratedOccurrence(completedItem) is { } deferred &&
                !itemsToDelete.Contains(deferred))
            {
                itemsToDelete.Add(deferred);
            }
        }

        if (SelectedDetailItem is not null &&
            itemsToDelete.Any(entry => string.Equals(entry.Id, SelectedDetailItem.Id, StringComparison.Ordinal)))
        {
            SelectedDetailItem = null;
            IsCreatingDetailItem = false;
        }

        foreach (TodoItemViewModel entry in itemsToDelete)
        {
            TombstoneItem(entry);
        }

        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        await ReclaimUnreferencedAttachmentsAsync();
        return clearedCount;
    }

    public async Task<bool> UpdateExternalItemAsync(
        string itemId,
        string? title,
        DateTimeOffset? dueDate,
        bool updateDueDate,
        TodoPriority? priority,
        bool? completed = null)
    {
        TodoItemViewModel? item = FindLiveItemByIdCaseInsensitive(itemId);
        if (item is null)
        {
            return false;
        }

        string? normalizedText = string.IsNullOrWhiteSpace(title) ? null : NormalizeText(title);
        if (normalizedText is null && !updateDueDate && priority is null && !completed.HasValue)
        {
            return false;
        }

        DateTimeOffset now = CurrentUtcNow;
        if (normalizedText is not null)
        {
            item.Text = normalizedText;
        }

        if (updateDueDate)
        {
            item.DueDate = dueDate.HasValue
                ? TodoWidgetStore.NormalizeAllDayDueDate(dueDate.Value)
                : null;
            item.HasDueTime = false;
            item.Item.ReminderLastNotifiedAt = null;
            item.Item.ReminderDismissedForDueDate = null;
            item.SnoozedUntil = null;
            item.Item.SnoozeLastNotifiedAt = null;
        }

        if (priority.HasValue)
        {
            (bool isImportant, string? colorMarker) = MapExternalPriority(priority.Value);
            item.IsImportant = isImportant;
            item.ColorMarker = colorMarker;
            if (FindDeferredGeneratedOccurrence(item) is { } deferred)
            {
                deferred.IsImportant = isImportant;
                deferred.ColorMarker = colorMarker;
                deferred.UpdatedAt = now;
                deferred.Item.DeviceId = DeviceIdentity.Id;
            }
        }

        // Use the same recurrence and deferred occurrence handling, with a single save.
        if (completed.HasValue && item.IsCompleted != completed.Value)
        {
            return await ToggleExternalItemAsync(itemId);
        }
        item.UpdatedAt = now;
        item.Item.DeviceId = DeviceIdentity.Id;
        item.RefreshDateDependentProperties();
        RefreshVisibleItems(item);
        RefreshCountProperties();
        await SaveAsync();
        return true;
    }

    public async Task<int> RolloverOverdueExternalAsync(DateOnly targetDate)
    {
        DateTimeOffset scheduleNow = _clock();
        DateTime localMidnight = targetDate.ToDateTime(TimeOnly.MinValue);
        DateTimeOffset normalizedTarget = TodoWidgetStore.NormalizeAllDayDueDate(
            new DateTimeOffset(localMidnight, TimeZoneInfo.Local.GetUtcOffset(localMidnight)));

        var overdueItems = Items
            .Where(item =>
                !item.IsCompleted &&
                item.DueDate.HasValue &&
                item.DueDate.Value.ToLocalTime().Date < TodoRecurrenceService.ScheduleDate(item.Item, scheduleNow))
            .ToList();

        if (overdueItems.Count == 0)
        {
            return 0;
        }

        DateTimeOffset now = CurrentUtcNow;
        foreach (TodoItemViewModel item in overdueItems)
        {
            item.DueDate = normalizedTarget;
            item.HasDueTime = false;
            item.SnoozedUntil = null;
            item.Item.SnoozeLastNotifiedAt = null;
            item.UpdatedAt = now;
            item.Item.DeviceId = DeviceIdentity.Id;
            item.RefreshDateDependentProperties();
        }

        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return overdueItems.Count;
    }

    private TodoItemViewModel? FindLiveItemByIdCaseInsensitive(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        string trimmed = itemId.Trim();
        return Items.FirstOrDefault(entry => string.Equals(entry.Id, trimmed, StringComparison.Ordinal))
            ?? Items.FirstOrDefault(entry => string.Equals(entry.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static (bool IsImportant, string? ColorMarker) MapExternalPriority(TodoPriority priority) =>
        priority switch
        {
            TodoPriority.High => (true, TodoItem.RedColorMarker),
            TodoPriority.Medium => (false, TodoItem.OrangeColorMarker),
            _ => (false, null)
        };

    private static TodoPriority ResolveExternalPriority(TodoItem item)
    {
        string? normalizedColor = TodoItem.NormalizeColorMarker(item.ColorMarker);
        if (item.IsImportant || string.Equals(normalizedColor, TodoItem.RedColorMarker, StringComparison.Ordinal))
        {
            return TodoPriority.High;
        }

        if (normalizedColor is TodoItem.OrangeColorMarker or TodoItem.YellowColorMarker)
        {
            return TodoPriority.Medium;
        }

        return TodoPriority.Normal;
    }
}
