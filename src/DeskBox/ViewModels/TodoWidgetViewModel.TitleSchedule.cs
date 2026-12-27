using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    internal TodoTitleSchedule? DetailSchedule { get; private set; }

    private void SetTitleSession(TodoItemViewModel? item)
    {
        if (item is null) DetailSchedule = null;
        else if (!ReferenceEquals(DetailSchedule?.Item, item))
            DetailSchedule = new(item, IsCreatingDetailItem);
    }

    internal void UpdateTitleSchedule(TodoTitleSchedule session, string? text)
    {
        session.Update(text, _clock(), _settingsService?.Settings.Todo);
    }

    private TodoTitleSchedule? ManualScheduleEdit(TodoItemViewModel item)
    {
        if (DetailSchedule is not { } session || !ReferenceEquals(session.Item, item)) return null;
        if (session.Creating) return session;
        session.Dismiss();
        return null;
    }

    // Auto-save keeps the editor's original sentence. Only a completed title
    // edit replaces it with the display title. A choice is never made on blur.
    internal async Task<TodoItemViewModel?> SaveNewDetailTitleAsync(string? text, bool closeDetail,
        bool keepEditing, bool allowUnresolvedText = false)
    {
        if (DetailSchedule is not { Creating: true } session || session.Item != SelectedDetailItem) return null;
        var item = session.Item;
        UpdateTitleSchedule(session, text);
        var plan = session.Draft.Current;
        if (session.IsUnresolved)
        {
            if (!allowUnresolvedText) return null;
            plan = new TodoSchedule(plan.Source, plan.Source);
        }
        if (plan.Source.Length == 0)
        {
            if (!keepEditing)
            {
                if (IsCreatingDetailItem || closeDetail) CloseDetail();
                else
                {
                    DetailSchedule = new(item, creating: false);
                    item.CancelEdit();
                    OnPropertyChanged(nameof(DetailSchedule));
                }
            }
            return null;
        }

        var now = CurrentUtcNow;
        if (plan.Due is not null || session.HadSchedule || session.Draft.CanChooseDate)
            WriteTitleSchedule(item, plan, now);
        session.HadSchedule = plan.Due.HasValue;
        // A checkpoint keeps the unmodified sentence recoverable without
        // copying it into the visible notes editor while the user types.
        if (!keepEditing) session.UpdateSourceNote(plan);
        item.Text = keepEditing ? plan.Source : NormalizeText(plan.Title);
        item.UpdatedAt = now;
        if (IsCreatingDetailItem)
        {
            if (NewTaskPosition == SettingsService.TodoNewTaskPositionBottom) Items.Add(item);
            else Items.Insert(0, item);
            IsCreatingDetailItem = false;
        }
        if (!keepEditing)
        {
            DetailSchedule = new(item, creating: false);
            // A still-open editor keeps literal input unless schedule parsing changed the title.
            if (!closeDetail && NormalizeText(item.EditText) == item.Text)
                item.IsEditing = false;
            else
                if (closeDetail)
            {
                item.CancelEdit();
                SelectedDetailItem = null;
            }
            else
            {
                item.IsEditing = false;
                if (plan.Title != plan.Source || string.IsNullOrWhiteSpace(item.EditText))
                    item.EditText = item.Text;
            }
            OnPropertyChanged(nameof(DetailSchedule));
        }
        NormalizeSortOrders();
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return item;
    }

    internal async Task<bool> ApplyTitleSuggestionAsync(TodoTitleSchedule session, string title)
    {
        var item = session.Item;
        if (!ReferenceEquals(FindItem(item.Id), item) || session.Suggestion is not { CanSave: true } plan ||
            !plan.Due.HasValue || plan.Source != title.Trim()) return false;

        var now = CurrentUtcNow;
        WriteTitleSchedule(item, plan, now);
        session.UpdateSourceNote(plan);
        item.Text = NormalizeText(plan.Title);
        item.UpdatedAt = now;
        if (FindDeferredGeneratedOccurrence(item) is { } next)
        {
            next.Text = item.Text;
            next.UpdatedAt = now;
        }
        session.Dismiss();
        if (ReferenceEquals(SelectedDetailItem, item))
        {
            DetailSchedule = new(item, creating: false);
            item.EditText = item.Text;
            OnPropertyChanged(nameof(DetailSchedule));
        }
        RefreshVisibleItems();
        RefreshCountProperties();
        await SaveAsync();
        return true;
    }

    private void WriteTitleSchedule(TodoItemViewModel item, TodoSchedule plan, DateTimeOffset now)
    {
        var due = NormalizeDueDate(plan.Due, plan.Timed);
        var rule = plan.Recurrence;
        if (rule is not null && item.Recurrence is { } existing && rule.Mode == existing.Mode)
            rule.CopyCalendarOptions(existing);
        if (rule?.Mode == TodoRecurrenceMode.Daily && item.Recurrence is { Mode: TodoRecurrenceMode.Daily } previous)
            rule.DayStartHour = previous.DayStartHour;
        if (item.DueDate == due && item.HasDueTime == plan.Timed && item.ReminderOffsetMinutes == plan.Offset &&
            item.RecurrenceMode == plan.Mode && (item.Recurrence?.WeekdayMask ?? 0) == plan.Mask &&
            (item.Recurrence?.IntervalDays ?? 0) == plan.Interval) return;

        var deferred = FindDeferredGeneratedOccurrence(item);
        if (rule is not null && item.DueDate == due && item.Recurrence is { } current &&
            current.Mode == rule.Mode && current.WeekdayMask == rule.WeekdayMask &&
            current.IntervalDays == rule.IntervalDays)
            rule.AnchorDueDate = current.AnchorDueDate;
        item.DueDate = due;
        item.HasDueTime = plan.Timed;
        item.ReminderOffsetMinutes = due.HasValue ? plan.Offset : null;
        item.Recurrence = rule;
        item.RecurrenceSeriesId = rule is null ? null : item.RecurrenceSeriesId ?? Guid.NewGuid().ToString("N");
        ResetTitleReminder(item);
        if (rule is null)
        {
            if (deferred is not null) TombstoneItem(deferred);
            item.Item.GeneratedNextItemId = null;
        }
        else if (deferred is not null &&
                 TodoRecurrenceService.TryGetNextDueDate(item.Item, item.CompletedAt ?? now, out var nextDue))
        {
            deferred.DueDate = nextDue;
            deferred.HasDueTime = plan.Timed;
            deferred.Recurrence = rule.Clone();
            deferred.RecurrenceSeriesId = item.RecurrenceSeriesId;
            deferred.ReminderOffsetMinutes = item.ReminderOffsetMinutes;
            deferred.UpdatedAt = now;
            ResetTitleReminder(deferred);
        }
        else if (item.IsCompleted && deferred is null && item.Item.GeneratedNextItemId is null &&
                 TodoRecurrenceService.TryCreateNextOccurrence(item.Item, item.CompletedAt ?? now, out var next, Items.Select(entry => entry.Item))
                 && next is not null)
        {
            item.Item.GeneratedNextItemId = next.Id;
            Items.Insert(Math.Max(0, Items.IndexOf(item) + 1), CreateItemViewModel(next));
        }
    }

    private static void ResetTitleReminder(TodoItemViewModel item)
    {
        item.Item.ReminderLastNotifiedAt = null;
        item.Item.ReminderDismissedForDueDate = null;
        item.SnoozedUntil = null;
        item.Item.SnoozeLastNotifiedAt = null;
        item.RefreshDateDependentProperties();
    }
}
