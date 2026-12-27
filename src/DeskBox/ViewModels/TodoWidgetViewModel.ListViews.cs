using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    internal bool SortByDeadline => _config.Metadata.GetValueOrDefault("Todo.ListOrder") == "Due";
    internal bool ClassicHeader => _config.Metadata.GetValueOrDefault("Todo.Header") == "Classic";
    internal bool UseCompactHeader => !ClassicHeader && _showTabBar && _showAllTab && _showTodayTab &&
        (_config.Metadata.GetValueOrDefault("Todo.Header") == "Compact" ||
         _showOverdueTab && _showImportantTab && _showCompletedTab && !_showThisWeekTab && !_showThisMonthTab && !_showActiveTab);
    internal int UndatedCount => Counts.Undated;
    internal int NextSevenCount => Counts.Upcoming;

    internal void SetListOrder(bool byDeadline)
    {
        if (SortByDeadline == byDeadline) return;
        _config.Metadata["Todo.ListOrder"] = byDeadline ? "Due" : "Manual";
        _settingsService?.SaveDebounced();
        RefreshVisibleItems();
        OnPropertyChanged(nameof(SortByDeadline));
    }

    internal void SetClassicHeader(bool value)
    {
        _config.Metadata["Todo.Header"] = value ? "Classic" : "Compact";
        _settingsService?.SaveDebounced();
        if (value && SelectedFilter is TodoFilter.Undated or TodoFilter.NextSevenDays) SetFilter(TodoFilter.All);
        OnPropertyChanged(nameof(ClassicHeader));
    }

    public string EmptyActionText => _localizationService.T(
        HasSearchQuery || SelectedColorFilter != TodoColorFilter.All ? "Content.ClearFilter" :
        !HasItems ? "Content.FirstUse" : SelectedFilter == TodoFilter.Today && UndatedCount > 0
            ? "Todo.Filter.Undated" : "Todo.Filter.All");

    internal void ExecuteEmptyAction()
    {
        if (HasSearchQuery || SelectedColorFilter != TodoColorFilter.All)
        {
            SearchQuery = string.Empty;
            SelectedColorFilter = TodoColorFilter.All;
            return;
        }
        SetFilter(SelectedFilter == TodoFilter.Today && UndatedCount > 0 ? TodoFilter.Undated : TodoFilter.All);
    }

    internal bool IsCalendarOrder => SortByDeadline || SelectedFilter is TodoFilter.NextSevenDays or TodoFilter.CalendarDay;

    // A calendar jump is a transient view, never a new default or a mutation
    // of task order. A completion-day lookup uses the local completion date.
    internal DateOnly AgendaDate { get; private set; }
    internal bool ByCompletionDate { get; private set; }

    internal void ShowCalendarDay(DateOnly day, bool completed)
    {
        AgendaDate = day;
        ByCompletionDate = completed;
        if (SelectedFilter != TodoFilter.CalendarDay)
            SelectedFilter = TodoFilter.CalendarDay;
        else
        {
            RefreshVisibleItems();
            OnPropertyChanged(nameof(SelectedFilter));
        }
    }

    private bool MatchesAgendaDay(TodoItemViewModel row)
    {
        if (row.IsCompleted != ByCompletionDate) return false;
        DateTimeOffset? timestamp = ByCompletionDate ? row.CompletedAt : row.DueDate;
        return timestamp is { } time && DateOnly.FromDateTime(time.LocalDateTime) == AgendaDate;
    }

    internal DateTimeOffset? ContextDate => SelectedFilter switch
    {
        TodoFilter.CalendarDay when !ByCompletionDate => new DateTimeOffset(AgendaDate.ToDateTime(TimeOnly.MinValue)),
        TodoFilter.Today => TodoWidgetStore.NormalizeAllDayDueDate(_clock()),
        _ => null
    };

    internal bool CanDropOnTask(TodoItemViewModel source, TodoItemViewModel target) =>
        IsCalendarOrder
            ? source != target && !source.IsCompleted && !target.IsCompleted && target.DueDate.HasValue
            : CanReorderItemsTogether(source, target);

    // Resolve the actual local instant once for both preview and commit.
    internal static DateTimeOffset ProjectDueDate(TodoItemViewModel row, DateTime day)
    {
        DateTime wall = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
        if (!row.HasDueTime || row.DueDate is not { } previous)
            return TodoWidgetStore.NormalizeAllDayDueDate(new DateTimeOffset(wall));
        var zone = TimeZoneInfo.Local;
        wall = wall.Add(previous.LocalDateTime.TimeOfDay);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        var offset = zone.IsAmbiguousTime(wall) && zone.GetAmbiguousTimeOffsets(wall).Contains(previous.Offset)
            ? previous.Offset : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    internal async Task<bool> MoveToDayAsync(string id, DateTimeOffset revision, DateTime day, bool skip = false)
    {
        await _persistenceGate.WaitAsync();
        try
        {
            if (FindItem(id) is not { IsCompleted: false } row || row.UpdatedAt != revision ||
                row.DueDate?.LocalDateTime.Date == day.Date) return false;
            if (skip)
            {
                if (row.DueDate is not { } due ||
                    !TodoRecurrenceService.TryGetNextDueDate(row.Item, due, out var candidate) ||
                    candidate.LocalDateTime.Date != day.Date) return false;
            }
            else if (!VisibleItems.Contains(row)) return false;
            if (row.RecurrenceSeriesId is { Length: > 0 } series &&
                Items.Any(t => t != row && t.RecurrenceSeriesId == series && t.DueDate?.LocalDateTime.Date == day.Date))
                return false;
            return await CommitDateChangeAsync([row], day, skip, manualMove: !skip) == 1;
        }
        finally { _persistenceGate.Release(); }
    }

    private bool IsNextWeekWindow(TodoItemViewModel item)
    {
        if (item.IsCompleted || item.DueDate is not { } due) return false;
        int days = (due.LocalDateTime.Date - ScheduleToday(item)).Days;
        return days is >= 1 and <= 7;
    }

    private static int CompareByDeadline(TodoItemViewModel a, TodoItemViewModel b)
    {
        if (a.IsCompleted) return Nullable.Compare(b.CompletedAt, a.CompletedAt);
        if (a.DueDate is not { } first) return b.DueDate.HasValue ? 1 : 0;
        if (b.DueDate is not { } second) return -1;
        int diff = first.LocalDateTime.Date.CompareTo(second.LocalDateTime.Date);
        if (diff != 0) return diff;
        if (a.HasDueTime != b.HasDueTime) return a.HasDueTime ? -1 : 1;
        if (a.HasDueTime && first != second) return first.CompareTo(second);
        return b.IsImportant.CompareTo(a.IsImportant);
    }

    private int? _scopedOverdue;
    private ViewCounts? _viewCounts;
    private ViewCounts Counts
    {
        get
        {
            var stamp = _clock().ToLocalTime();
            if (_viewCounts is not { } counts || counts.Minute != stamp.Ticks / TimeSpan.TicksPerMinute ||
                counts.ItemCount != Items.Count || counts.IncludeCompleted != ShowCompletedTasks)
                _viewCounts = new ViewCounts(this, stamp);
            return _viewCounts!;
        }
    }

    // Multiple bindings (badges, footer, empty states and visibility) share a
    // single pass over this revision. Searches have their own scoped overdue count.
    private sealed class ViewCounts
    {
        public readonly int TotalCount, ActiveCount, CompletedCount, AllFilterCount, TodayDueOnlyCount,
            TodayFilterCount, OverdueFilterCount, ThisWeekFilterCount, ThisMonthFilterCount, ImportantFilterCount,
            RedColorFilterCount, AnyColorFilterCount, Undated, Upcoming, ItemCount;
        public readonly long Minute;
        public readonly bool IncludeCompleted;
        public readonly Dictionary<string,int> Colors = new(StringComparer.Ordinal);

        internal ViewCounts(TodoWidgetViewModel vm, DateTimeOffset now)
        {
            ItemCount = vm.Items.Count;
            IncludeCompleted = vm.ShowCompletedTasks;
            Minute = now.Ticks / TimeSpan.TicksPerMinute;
            DateTime today = now.Date;
            int weekday = ((int)today.DayOfWeek + 6) % 7;
            foreach (var item in vm.Items)
            {
                bool deferred = vm.IsDeferredFutureOccurrence(item);
                bool count = vm.ShouldCountInNonCompletedFilter(item);
                if (item.DueDate is { } due)
                {
                    DateTime day = due.LocalDateTime.Date;
                    int offset = (day - today).Days;
                    if (count && offset + weekday is >= 0 and < 7) ThisWeekFilterCount++;
                    if (count && day.Year == today.Year && day.Month == today.Month) ThisMonthFilterCount++;
                    if (vm.IsNextWeekWindow(item)) Upcoming++;
                    if (!deferred && item.IsOverdue) OverdueFilterCount++;
                    if (!deferred && count)
                    {
                        if (vm.IsDueToday(item)) TodayDueOnlyCount++;
                        if (vm.IsInTodayView(item) || vm.IsSameDayCompletedRecurringInTodayView(item)) TodayFilterCount++;
                    }
                }
                else if (!item.IsCompleted) Undated++;
                if (deferred) continue;
                TotalCount++;
                if (item.IsCompleted) CompletedCount++;
                else ActiveCount++;
                if (!count) continue;
                AllFilterCount++;
                if (item.IsImportant) ImportantFilterCount++;
                if (item.HasRedMarker) RedColorFilterCount++;
                if (item.HasColorMarker && item.ColorMarker is { } color)
                {
                    AnyColorFilterCount++;
                    Colors[color] = Colors.GetValueOrDefault(color) + 1;
                }
            }
        }
    }
}
