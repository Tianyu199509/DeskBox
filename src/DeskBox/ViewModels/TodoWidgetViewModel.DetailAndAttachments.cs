using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    public void SetFilter(TodoFilter filter)
    {
        SelectedFilter = filter;
    }

    public void SetDraftDueDatePreset(TodoDuePreset preset)
    {
        DateTimeOffset? dueDate = ResolvePresetDueDate(preset);
        SetDraftDueDate(dueDate, hasDueTime: false);
    }

    public void SetColorFilter(TodoColorFilter filter)
    {
        SelectedColorFilter = filter;
    }

    public TodoItemViewModel? OpenDetail(string itemId)
    {
        TodoItemViewModel? item = FindItem(itemId);
        if (item is null)
        {
            return null;
        }

        foreach (TodoItemViewModel entry in Items)
        {
            entry.CancelEdit();
        }

        IsCreatingDetailItem = false;
        SelectedDetailItem = item;
        return item;
    }

    private void ResolveDraftContextMetadata(
        out bool isImportant,
        out DateTimeOffset? dueDate,
        out bool hasDueTime,
        out string? colorMarker,
        out string recurrenceMode)
    {
        isImportant = _draftImportant || SelectedFilter == TodoFilter.Important;
        recurrenceMode = TodoRecurrenceMode.Normalize(_draftRecurrenceMode);
        bool hasRecurrence = !string.Equals(recurrenceMode, TodoRecurrenceMode.None, StringComparison.Ordinal);
        if (_draftDueDate is not null)
        {
            dueDate = _draftDueDate;
            hasDueTime = DraftHasDueTime;
        }
        else if (!ScheduleDraft.CanChooseDate && (SelectedFilter == TodoFilter.Today || hasRecurrence))
        {
            dueDate = TodoWidgetStore.NormalizeAllDayDueDate(_clock());
            hasDueTime = false;
        }
        else
        {
            dueDate = null;
            hasDueTime = false;
        }

        colorMarker = MapColorFilterToMarker(SelectedColorFilter);
    }

    public TodoItemViewModel OpenNewDetailFromDraft()
    {
        ResolveDraftContextMetadata(
            out bool isImportant,
            out DateTimeOffset? dueDate,
            out bool hasDueTime,
            out string? colorMarker,
            out string recurrenceMode);
        var draft = ScheduleDraft.Snapshot();
        string initialTitle = InputText ?? string.Empty;

        _suppressDraftManualOverrideTracking = true;
        try
        {
            InputText = string.Empty;
        }
        finally
        {
            _suppressDraftManualOverrideTracking = false;
        }

        ResetDraftComposerState(clearMetadata: true);

        CloseDetail();
        foreach (TodoItemViewModel entry in Items)
        {
            entry.CancelEdit();
        }

        var now = CurrentUtcNow;
        DateTimeOffset? normalizedDueDate = NormalizeDueDate(dueDate, hasDueTime);
        TodoRecurrence? recurrence = !string.Equals(recurrenceMode, TodoRecurrenceMode.None, StringComparison.Ordinal)
            ? TodoRecurrenceService.CreateRecurrence(recurrenceMode, normalizedDueDate)
            : null;
        var item = new TodoItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Text = string.Empty,
            IsImportant = isImportant,
            DueDate = normalizedDueDate,
            HasDueTime = normalizedDueDate is not null && hasDueTime,
            Recurrence = recurrence,
            RecurrenceSeriesId = recurrence is null ? null : Guid.NewGuid().ToString("N"),
            ColorMarker = TodoItem.NormalizeColorMarker(colorMarker),
            CreatedAt = now,
            UpdatedAt = now,
            SortOrder = NewTaskPosition == SettingsService.TodoNewTaskPositionBottom
                ? Items.Count
                : 0
        };
        var viewModel = CreateItemViewModel(item);
        DetailSchedule = new(viewModel, creating: true, draft) { HadSchedule = draft.Current.Due.HasValue };
        if (draft.Current.CanSave && draft.Current.Due.HasValue)
            WriteTitleSchedule(viewModel, draft.Current, now);
        else if (draft.Current.Issue != Helpers.ScheduleIssue.None)
        {
            viewModel.DueDate = null;
            viewModel.Recurrence = null;
            viewModel.RecurrenceSeriesId = null;
        }
        viewModel.BeginEdit();
        if (!string.IsNullOrEmpty(initialTitle))
        {
            viewModel.EditText = initialTitle;
        }

        IsCreatingDetailItem = true;
        SelectedDetailItem = viewModel;
        return viewModel;
    }

    public TodoItemViewModel OpenNewDetail()
    {
        CloseDetail();
        foreach (TodoItemViewModel entry in Items)
        {
            entry.CancelEdit();
        }

        var now = CurrentUtcNow;
        var item = new TodoItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Text = string.Empty,
            HasDueTime = false,
            CreatedAt = now,
            UpdatedAt = now,
            SortOrder = NewTaskPosition == SettingsService.TodoNewTaskPositionBottom
                ? Items.Count
                : 0
        };
        var viewModel = CreateItemViewModel(item);
        viewModel.BeginEdit();
        IsCreatingDetailItem = true;
        SelectedDetailItem = viewModel;
        return viewModel;
    }

    public async Task<TodoItemViewModel?> FinalizeDetailAsync(string? title, bool closeDetail = true)
    {
        TodoItemViewModel? item = SelectedDetailItem;
        if (item is null)
        {
            return null;
        }

        if (DetailSchedule is { Creating: true })
            return await SaveNewDetailTitleAsync(title, closeDetail, keepEditing: false);

        string normalizedTitle = NormalizeText(title);
        if (!string.IsNullOrWhiteSpace(normalizedTitle))
            await UpdateItemTextAsync(item.Id, normalizedTitle);

        if (closeDetail)
        {
            item.CancelEdit();
            SelectedDetailItem = null;
        }
        else item.IsEditing = false;
        return item;
    }

    public void CloseDetail()
    {
        SelectedDetailItem?.CancelEdit();
        SelectedDetailItem = null;
        IsCreatingDetailItem = false;
    }

    public async Task<TodoStepViewModel?> AddStepAsync(string itemId, string? text)
    {
        TodoItemViewModel? item = FindItem(itemId);
        string normalizedText = NormalizeText(text);
        if (item is null || string.IsNullOrWhiteSpace(normalizedText))
        {
            return null;
        }

        var now = CurrentUtcNow;
        var deferred = MatchingDeferredChecklist(item);
        int index = item.Steps.Count;
        var row = new Checklist(item).Insert(index, new TodoStep { Text = normalizedText }, now);
        deferred?.Insert(index, new TodoStep { Text = normalizedText }, now);
        await SaveAsync();
        return row;
    }

    public async Task<bool> ToggleStepCompletedAsync(string itemId, string stepId)
    {
        TodoItemViewModel? item = FindItem(itemId);
        TodoStepViewModel? step = item?.Steps.FirstOrDefault(entry => string.Equals(entry.Id, stepId, StringComparison.Ordinal));
        if (item is null || step is null)
        {
            return false;
        }

        return await SetStepCompletedAsync(itemId, stepId, !step.IsCompleted);
    }

    public async Task<bool> SetStepCompletedAsync(string itemId, string stepId, bool isCompleted)
    {
        TodoItemViewModel? item = FindItem(itemId);
        TodoStepViewModel? step = item?.Steps.FirstOrDefault(entry => string.Equals(entry.Id, stepId, StringComparison.Ordinal));
        if (item is null || step is null)
        {
            return false;
        }

        step.IsCompleted = isCompleted;
        item.UpdatedAt = CurrentUtcNow;
        item.RefreshDetailProperties();
        await SaveAsync();
        return true;
    }

    public async Task<bool> UpdateStepTextAsync(string itemId, string stepId, string? text)
    {
        string normalized = NormalizeText(text);
        if (FindItem(itemId) is not { } item || string.IsNullOrWhiteSpace(normalized)) return false;
        int index = Checklist.IndexOf(item.Item, stepId);
        if (index < 0) return false;

        var now = CurrentUtcNow;
        var deferred = MatchingDeferredChecklist(item);
        item.Steps[index].Text = normalized;
        item.UpdatedAt = now;
        if (deferred?.Row is { } next)
        {
            next.Steps[index].Text = normalized;
            next.UpdatedAt = now;
            next.RefreshDetailProperties();
        }
        await SaveAsync();
        return true;
    }

    public async Task<bool> DeleteStepAsync(string itemId, string stepId)
    {
        if (FindItem(itemId) is not { } item) return false;
        int index = Checklist.IndexOf(item.Item, stepId);
        if (index < 0) return false;

        var now = CurrentUtcNow;
        var deferred = MatchingDeferredChecklist(item);
        new Checklist(item).RemoveAt(index, now);
        if (deferred is { } next && !next.Item.Steps[index].IsCompleted)
            next.RemoveAt(index, now);
        await SaveAsync();
        return true;
    }

    // An occurrence owns its step IDs and checkmarks. Mirror just the edit
    // while the two ordered checklists still correspond, never rebuild all
    // rows or match the first step with a given title.
    private Checklist? MatchingDeferredChecklist(TodoItemViewModel parent) =>
        FindDeferredGeneratedOccurrence(parent) is { } next && Checklist.Matches(parent.Item, next.Item)
            ? new Checklist(next) : null;

    // Apply the same structural edits to live rows, storage projections and
    // deletion undo copies. Only a live checklist has an observable collection.
    private readonly record struct Checklist(TodoItem Item, TodoItemViewModel? Row = null)
    {
        internal Checklist(TodoItemViewModel row) : this(row.Item, row) { }

        internal static bool Matches(TodoItem parent, TodoItem next) =>
            !next.IsCompleted && next.Id != parent.Id &&
            parent.Steps.Select(s => s.Text).SequenceEqual(next.Steps.Select(s => s.Text));

        internal static int IndexOf(TodoItem owner, string stepId)
        {
            int index = owner.Steps.FindIndex(step => step.Id == stepId);
            return index >= 0 && owner.Steps.FindIndex(index + 1, step => step.Id == stepId) < 0
                ? index : -1;
        }

        internal TodoStepViewModel? Insert(int index, TodoStep step, DateTimeOffset now)
        {
            step.SortOrder = index;
            Item.Steps.Insert(index, step);
            var row = Row is null ? null : new TodoStepViewModel(step);
            if (row is not null) Row!.Steps.Insert(index, row);
            Refresh(index + 1, now);
            return row;
        }

        internal void RemoveAt(int index, DateTimeOffset now)
        {
            Item.Steps.RemoveAt(index);
            Row?.Steps.RemoveAt(index);
            Refresh(index, now);
        }

        private void Refresh(int index, DateTimeOffset now)
        {
            if (Row is { } row)
            {
                for (int i = index; i < row.Steps.Count; i++) row.Steps[i].SortOrder = i;
                if (row.UpdatedAt < now) row.UpdatedAt = now;
                row.RefreshDetailProperties();
            }
            else
            {
                for (int i = index; i < Item.Steps.Count; i++) Item.Steps[i].SortOrder = i;
                if (Item.UpdatedAt < now) Item.UpdatedAt = now;
            }
        }
    }

    public async Task<bool> UpdateNotesAsync(string itemId, string? notes)
    {
        TodoItemViewModel? item = FindItem(itemId);
        if (item is null)
        {
            return false;
        }

        // Markdown source is the user's document. Preserve significant leading,
        // trailing, and line-ending whitespace instead of normalizing it here.
        string? normalizedNotes = string.IsNullOrWhiteSpace(notes) ? null : notes;
        if (string.Equals(item.Item.Notes, normalizedNotes, StringComparison.Ordinal))
        {
            return true;
        }

        string? previousNotes = item.Item.Notes;
        DateTimeOffset previousUpdatedAt = item.UpdatedAt;
        TodoItemViewModel? deferred = FindDeferredGeneratedOccurrence(item);
        string? previousDeferredNotes = deferred?.Item.Notes;
        DateTimeOffset previousDeferredUpdatedAt = deferred?.UpdatedAt ?? default;
        var now = CurrentUtcNow;
        item.Item.Notes = normalizedNotes;
        item.UpdatedAt = now;
        item.RefreshDetailProperties();
        if (deferred is not null)
        {
            deferred.Item.Notes = normalizedNotes;
            deferred.UpdatedAt = now;
            deferred.RefreshDetailProperties();
        }
        try
        {
            await SaveAsync();
            return true;
        }
        catch
        {
            // Keep persistence transactional from the editor's point of view.
            // The source editor retains the draft and can safely retry.
            item.Item.Notes = previousNotes;
            item.UpdatedAt = previousUpdatedAt;
            item.RefreshDetailProperties();
            if (deferred is not null)
            {
                deferred.Item.Notes = previousDeferredNotes;
                deferred.UpdatedAt = previousDeferredUpdatedAt;
                deferred.RefreshDetailProperties();
            }
            throw;
        }
    }

    public async Task<TodoAttachmentViewModel?> AddAttachmentAsync(
        string itemId,
        string filePath,
        string displayName,
        string type)
    {
        TodoItemViewModel? item = FindItem(itemId);
        if (item is null || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var attachment = new TodoAttachment
        {
            Id = Guid.NewGuid().ToString("N"),
            FilePath = filePath.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(filePath) : displayName.Trim(),
            Type = string.IsNullOrWhiteSpace(type) ? "file" : type.Trim(),
            StorageMode = TodoAttachment.LinkedStorageMode,
            AddedAt = DateTimeOffset.UtcNow
        };
        return await AddAttachmentAsync(item, attachment);
    }

    public async Task<TodoAttachmentViewModel?> AddAttachmentPathAsync(
        string itemId,
        string filePath,
        bool? copyToManagedStorageOverride = null)
    {
        TodoItemViewModel? item = FindItem(itemId);
        if (item is null)
        {
            return null;
        }

        bool copyToManagedStorage = copyToManagedStorageOverride ??
            (_settingsService is not null &&
             SettingsService.NormalizeAttachmentStorageMode(_settingsService.Settings.AttachmentStorageMode) ==
             SettingsService.AttachmentStorageModeCopy);
        TodoAttachment? attachment = await AttachmentStorageService.ImportPathAsync(
            filePath,
            GetManagedAttachmentDirectory(itemId),
            copyToManagedStorage);
        return attachment is null ? null : await AddAttachmentAsync(item, attachment);
    }

    public async Task<int> AddDroppedAttachmentsAsync(
        string itemId,
        IReadOnlyList<DroppedFilePath> droppedFiles)
    {
        int addedCount = 0;
        foreach (DroppedFilePath droppedFile in droppedFiles)
        {
            TodoAttachmentViewModel? attachment = await AddAttachmentPathAsync(
                itemId,
                droppedFile.Path,
                droppedFile.ForceManagedCopy ? true : null);
            if (attachment is not null)
            {
                addedCount++;
            }
        }

        return addedCount;
    }

    private async Task<TodoAttachmentViewModel?> AddAttachmentAsync(
        TodoItemViewModel item,
        TodoAttachment attachment)
    {
        if (item.Attachments.Any(existing =>
                string.Equals(existing.FilePath, attachment.FilePath, StringComparison.OrdinalIgnoreCase)))
        {
            return item.Attachments.First(existing =>
                string.Equals(existing.FilePath, attachment.FilePath, StringComparison.OrdinalIgnoreCase));
        }

        var attachmentViewModel = new TodoAttachmentViewModel(attachment, PreviewCacheScope);
        item.Item.Attachments.Add(attachment);
        item.Attachments.Add(attachmentViewModel);
        item.UpdatedAt = DateTimeOffset.UtcNow;
        item.RefreshDetailProperties();
        await SaveAsync();
        return attachmentViewModel;
    }

    public async Task<bool> DeleteAttachmentAsync(
        string itemId,
        string attachmentId,
        Func<string, Task<bool>>? recycleFileAsync = null)
    {
        TodoItemViewModel? item = FindItem(itemId);
        TodoAttachmentViewModel? attachment = item?.Attachments.FirstOrDefault(entry =>
            string.Equals(entry.Id, attachmentId, StringComparison.Ordinal));
        if (item is null || attachment is null)
        {
            return false;
        }

        item.Attachments.Remove(attachment);
        item.Item.Attachments.RemoveAll(entry => string.Equals(entry.Id, attachmentId, StringComparison.Ordinal));
        item.UpdatedAt = DateTimeOffset.UtcNow;
        item.RefreshDetailProperties();
        await SaveAsync();
        if (attachment.Attachment.IsManagedCopy && File.Exists(attachment.FilePath))
        {
            // Only files inside the managed attachment tree are eligible for
            // deletion, and they go through the recycle kernel.
            await AttachmentStorageService.TryDeleteManagedCopyAsync(
                attachment.FilePath,
                _store.AttachmentDirectory,
                recycleFileAsync ?? _recycleAttachmentFileAsync);
        }
        return true;
    }

    private string GetManagedAttachmentDirectory(string itemId)
    {
        return Path.Combine(_store.AttachmentDirectory, itemId);
    }

    public void ToggleExpanded(string itemId)
    {
        var item = FindItem(itemId);
        if (item is null)
        {
            return;
        }

        if (item.IsExpanded)
        {
            item.IsExpanded = false;
            return;
        }

        foreach (var other in Items)
        {
            if (!string.Equals(other.Id, itemId, StringComparison.Ordinal))
            {
                other.IsExpanded = false;
                other.CancelEdit();
            }
        }

        item.IsExpanded = true;
    }

    public void CollapseAllExpanded()
    {
        foreach (var item in Items)
        {
            if (item.IsExpanded)
            {
                item.CancelEdit();
                item.IsExpanded = false;
            }
        }
    }

    public TodoItemViewModel? FocusReminderItem(string? itemId, bool preferTodayFilter)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        var item = FindItem(itemId);
        if (item is null)
        {
            return null;
        }

        SelectedColorFilter = TodoColorFilter.All;
        SelectedFilter = preferTodayFilter && IsDueToday(item)
            ? TodoFilter.Today
            : TodoFilter.All;

        if (!VisibleItems.Contains(item))
        {
            SelectedFilter = TodoFilter.All;
        }

        foreach (var visibleItem in Items)
        {
            visibleItem.IsCopySelected = false;
        }

        item.IsCopySelected = true;
        return item;
    }
}
