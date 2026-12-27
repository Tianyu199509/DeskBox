using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    public void ApplyAppearance()
    {
        if (_settingsService is null)
        {
            return;
        }

        TextSize = SettingsService.NormalizeTextSize(
            (_settingsService.Settings.TodoListTextSize > 0 ? _settingsService.Settings.TodoListTextSize : _settingsService.Settings.TextSize));
        ContentTextSize = SettingsService.NormalizeTextSize(
            (_settingsService.Settings.TodoContentTextSize > 0 ? _settingsService.Settings.TodoContentTextSize : _settingsService.Settings.TextSize));
        LayoutDensityScale = NormalizeDensity(_settingsService.Settings.LayoutDensityScale);
        ApplySettings(updateFilter: false);
    }

    public void ApplySettings(bool updateFilter)
    {
        if (_settingsService is null)
        {
            return;
        }

        ApplyTodoSettings(_settingsService.Settings, updateFilter);
        int lines = ItemPreviewLineCount;
        foreach (var row in Items) row.SetPreviewLines(lines);
    }

    internal TodoItemViewModel? FindItem(string itemId)  // internal: TodoReminderService single-writer routing (R15)
    {
        TodoItemViewModel? item = Items.FirstOrDefault(entry =>
            string.Equals(entry.Id, itemId, StringComparison.Ordinal));
        if (item is not null)
        {
            return item;
        }

        return IsCreatingDetailItem &&
               string.Equals(SelectedDetailItem?.Id, itemId, StringComparison.Ordinal)
            ? SelectedDetailItem
            : null;
    }

    private static double NormalizeDensity(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, SettingsService.MinLayoutDensityScale, SettingsService.MaxLayoutDensityScale)
            : SettingsService.DefaultLayoutDensityScale;

    private static double Lerp(double min, double max, double t) => min + ((max - min) * t);

    private TodoItemViewModel? FindGeneratedOccurrence(TodoItemViewModel item)
    {
        return string.IsNullOrWhiteSpace(item.Item.GeneratedNextItemId)
            ? null
            : FindItem(item.Item.GeneratedNextItemId);
    }

    private TodoItemViewModel? FindDeferredGeneratedOccurrence(TodoItemViewModel item)
    {
        if (!item.IsCompleted || string.IsNullOrWhiteSpace(item.Item.GeneratedNextItemId))
        {
            return null;
        }

        TodoItemViewModel? generated = FindItem(item.Item.GeneratedNextItemId);
        return generated is not null && IsDeferredFutureOccurrence(generated)
            ? generated
            : null;
    }

    private bool IsDeferredFutureOccurrence(TodoItemViewModel item) =>
        item.Item.IsGeneratedOccurrence && TodoRecurrenceService.IsDeferredOccurrence(item.Item, ScheduleToday(item));

    private DateTime ScheduleToday(TodoItemViewModel item) => TodoRecurrenceService.ScheduleDate(item.Item, _clock());

    private bool IsSameDayCompletedRecurringItem(TodoItemViewModel item)
    {
        return item.IsCompleted &&
               item.HasRecurrence &&
               !string.IsNullOrWhiteSpace(item.Item.GeneratedNextItemId) &&
               item.CompletedAt is { } completedAt &&
               TodoRecurrenceService.ScheduleDate(item.Item, completedAt) == ScheduleToday(item);
    }

    private bool IsSameDayCompletedRecurringInTodayView(TodoItemViewModel item)
    {
        return IsSameDayCompletedRecurringItem(item) &&
               item.DueDate is { } dueDate &&
               dueDate.ToLocalTime().Date <= ScheduleToday(item);
    }

    private int _lastScheduleHour = -1;

    public bool RefreshIfDateChanged()
    {
        DateTime currentLocalDate = CurrentLocalDate;
        int hour = _clock().ToLocalTime().Hour;
        bool crossedBoundary = hour != _lastScheduleHour &&
            Items.Any(entry => entry.Recurrence is { DayStartHour: > 0 });
        _lastScheduleHour = hour;
        if (currentLocalDate == _lastEvaluatedLocalDate && !crossedBoundary)
        {
            return false;
        }

        _lastEvaluatedLocalDate = currentLocalDate;
        foreach (TodoItemViewModel item in Items)
        {
            item.RefreshDateDependentProperties();
        }

        RefreshVisibleItems();
        RefreshCountProperties();
        return true;
    }

    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    internal bool NeedsPresentationRefresh { get; private set; }

    internal bool RetryPresentation()
    {
        try
        {
            RefreshVisibleItems();
            _visibleRows.RetryPresentation();
            _cachedVisibleItemsSource = null;
            OnPropertyChanged(nameof(VisibleItemsSource));
            RefreshCountProperties();
            NeedsPresentationRefresh = false;
            return true;
        }
        catch (Exception e)
        {
            RememberPresentationFault(e);
            return false;
        }
    }

    private void RememberPresentationFault(Exception error)
    {
        NeedsPresentationRefresh = true;
        App.Log($"[Todo] List refresh deferred after commit hr=0x{error.HResult:X8}");
    }

    internal async Task SaveAsync()
    {
        await _persistenceGate.WaitAsync();
        try { await PersistCurrentAsync([], insertAtTop: false); }
        finally { _persistenceGate.Release(); }
    }

    // Stage new records outside the live list. No ghost rows on I/O failure, and a
    // later save cannot overtake this one or mutate its snapshot during serialization.
    private async Task<List<TodoItemViewModel>> CommitNewItemsAsync(
        IReadOnlyList<TodoItem> additions, string? undoMessage = null,
        Func<TodoItem, bool>? stillNeeded = null)
    {
        if (additions.Count == 0) return [];
        bool atTop = NewTaskPosition != SettingsService.TodoNewTaskPositionBottom;
        await _persistenceGate.WaitAsync();
        try
        {
            if (_isDisposed) throw new ObjectDisposedException(nameof(TodoWidgetViewModel));
            if (stillNeeded is not null) additions = additions.Where(stillNeeded).ToArray();
            if (additions.Count == 0) return [];
            var rows = additions.Select(CreateItemViewModel).ToList();
            await PersistCurrentAsync(additions, atTop);
            // From here on the transaction is durable. A throwing binding is
            // a presentation problem. In particular, Retry must not Add again.
            for (int i = 0; i < rows.Count; i++)
            {
                try
                {
                    if (atTop) Items.Insert(i, rows[i]);
                    else Items.Add(rows[i]);
                }
                catch (Exception e) when (Items.Contains(rows[i]))
                {
                    // ObservableCollection raised an event after inserting.
                    RememberPresentationFault(e);
                }
            }
            try
            {
                NormalizeSortOrders();
                _lastSingleCreatedItemId = rows.Count == 1 ? rows[0].Id : null;
                if (undoMessage is not null)
                {
                    _undoSnapshot = new TodoUndoSnapshot([], undoMessage,
                        AddedItemIdsToRetract: rows.Select(row => row.Id).ToArray(),
                        AddedSnapshots: additions.ToDictionary(row => row.Id, TodoWidgetStore.CloneItem, StringComparer.Ordinal));
                    RefreshUndoProperties();
                }
                RefreshVisibleItems();
                RefreshCountProperties();
            }
            catch (Exception e) { RememberPresentationFault(e); }
            return rows;
        }
        finally { _persistenceGate.Release(); }
    }

    private Task PersistCurrentAsync(IReadOnlyList<TodoItem> additions, bool insertAtTop)
    {
        if (_store.IsReadOnly) throw new InvalidOperationException("todo.read_only");
        SynchronizeLinkedSteps();
        var snapshot = new List<TodoItem>(Items.Count + additions.Count + _tombstones.Count);
        if (insertAtTop) snapshot.AddRange(additions.Select(TodoWidgetStore.CloneItem));
        for (int index = 0; index < Items.Count; index++)
        {
            var row = Items[index];
            if (additions.Count == 0 && row.SortOrder != index) row.SortOrder = index;
            snapshot.Add(TodoWidgetStore.CloneItem(row.Item));
        }
        if (!insertAtTop) snapshot.AddRange(additions.Select(TodoWidgetStore.CloneItem));
        if (_tombstones.Count != 0)
        {
            var live = snapshot.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var retained = _tombstones.Where(item => !live.Contains(item.Id))
                .OrderByDescending(item => item.UpdatedAt).Take(MaxRetainedTombstones).ToList();
            _tombstones.Clear();
            _tombstones.AddRange(retained);
            snapshot.AddRange(retained.Select(TodoWidgetStore.CloneItem));
        }
        for (int i = 0; i < snapshot.Count; i++) snapshot[i].SortOrder = i;
        return _store.SaveOwnedSnapshotAsync(new TodoWidgetData { Items = snapshot });
    }

    private void RefreshVisibleItems(TodoItemViewModel? preferredMovedItem = null)
    {
        _scopedOverdue = null;
        _viewCounts = null;
        ResetRecurringHistoryState();
        ResetTodayGroupHeaderState();

        var filteredItems = Items.Where(ShouldShowItem).ToList();
        filteredItems.Sort((left, right) => CompareVisibleItemsForFilter(left, right, SelectedFilter));

        var activeItems = filteredItems
            .Where(item => !item.IsCompleted &&
                           (SelectedFilter != TodoFilter.Today ||
                            _isTodayOverdueExpanded ||
                            !IsOverdueFromPreviousDays(item)))
            .ToList();

        if (SelectedFilter == TodoFilter.Today &&
            _isTodayOverdueExpanded &&
            activeItems.Any(IsOverdueFromPreviousDays))
        {
            TodoItemViewModel? firstTodayActive = activeItems.FirstOrDefault(item => !IsOverdueFromPreviousDays(item));
            firstTodayActive?.UpdateTodayGroupHeaderState(true);
        }

        if (SelectedFilter == TodoFilter.NextSevenDays)
        {
            DateTime? lastDay = null;
            foreach (var item in activeItems)
            {
                if (item.DueDate is not { } due) continue;
                var day = due.LocalDateTime.Date;
                if (lastDay == day) continue;
                item.UpdateTodayGroupHeaderState(false, day);
                lastDay = day;
            }
        }

        var completedItems = filteredItems
            .Where(item => item.IsCompleted)
            .ToList();

        var desiredItems = new List<TodoItemViewModel>(filteredItems.Count);
        desiredItems.AddRange(activeItems);
        desiredItems.AddRange(BuildCompletedVisibleItems(completedItems));

        if (SynchronizeVisibleItems(desiredItems, preferredMovedItem))
        {
            _cachedVisibleItemsSource = null;
            OnPropertyChanged(nameof(VisibleItemsSource));
        }
        RefreshVisibleStateProperties();
        OnPropertyChanged(nameof(EmptyActionText));
    }

    private bool SynchronizeVisibleItems(
        IReadOnlyList<TodoItemViewModel> desiredItems,
        TodoItemViewModel? preferredMovedItem) => _visibleRows.Apply(desiredItems, preferredMovedItem);

    private void ResetRecurringHistoryState()
    {
        foreach (var item in Items)
        {
            item.UpdateRecurringHistoryState(isLead: false, isExpanded: false, itemCount: 0);
        }
    }

    private void ResetTodayGroupHeaderState()
    {
        foreach (var item in Items)
        {
            item.UpdateTodayGroupHeaderState(false);
        }
    }

    private List<TodoItemViewModel> BuildCompletedVisibleItems(IReadOnlyList<TodoItemViewModel> completedItems)
    {
        if (completedItems.Count == 0)
        {
            return [];
        }

        var groupBuckets = completedItems
            .Where(IsRecurringHistoryCandidate)
            .GroupBy(GetRecurringHistoryGroupKey, StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .ToDictionary(
                group => group.Key!,
                group => group
                    .OrderByDescending(item => item.CompletedAt ?? item.UpdatedAt)
                    .ThenByDescending(item => item.UpdatedAt)
                    .ToList(),
                StringComparer.Ordinal);

        var usedGroupKeys = new HashSet<string>(StringComparer.Ordinal);
        var completedDisplayItems = new List<TodoItemViewModel>();

        foreach (var item in completedItems)
        {
            string? groupKey = GetRecurringHistoryGroupKey(item);
            if (groupKey is null ||
                !groupBuckets.TryGetValue(groupKey, out List<TodoItemViewModel>? groupItems) ||
                groupItems.Count <= 1)
            {
                completedDisplayItems.Add(item);
                continue;
            }

            if (!usedGroupKeys.Add(groupKey))
            {
                continue;
            }

            bool isExpanded = _expandedRecurringHistoryGroupKeys.Contains(groupKey);
            groupItems[0].UpdateRecurringHistoryState(
                isLead: true,
                isExpanded: isExpanded,
                itemCount: groupItems.Count,
                groupKey: groupKey);
            completedDisplayItems.Add(groupItems[0]);

            for (int index = 1; index < groupItems.Count; index++)
            {
                groupItems[index].UpdateRecurringHistoryState(
                    isLead: false,
                    isExpanded: isExpanded,
                    itemCount: groupItems.Count,
                    groupKey: groupKey);
                if (isExpanded)
                {
                    completedDisplayItems.Add(groupItems[index]);
                }
            }
        }

        PruneRecurringHistoryExpansionState(
            groupBuckets
                .Where(entry => entry.Value.Count > 1)
                .Select(entry => entry.Key));
        return completedDisplayItems;
    }

    private bool MatchesActiveColorFilter(TodoItemViewModel item)
    {
        string? selectedColorMarker = MapColorFilterToMarker(SelectedColorFilter);
        return selectedColorMarker is null ||
               string.Equals(item.ColorMarker, selectedColorMarker, StringComparison.Ordinal);
    }

    private bool MatchesSearchQuery(TodoItemViewModel item)
    {
        if (string.IsNullOrWhiteSpace(_searchQuery))
        {
            return true;
        }

        string query = SettingsSearchMatcher.FoldTurkishI(_searchQuery.Trim());
        if (SettingsSearchMatcher.FoldTurkishI(item.Text).Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(item.Notes) &&
            SettingsSearchMatcher.FoldTurkishI(item.Notes).Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (TodoStepViewModel step in item.Steps)
        {
            if (SettingsSearchMatcher.FoldTurkishI(step.Text).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool ShouldShowItem(TodoItemViewModel item)
    {
        if (!MatchesSearchQuery(item))
        {
            return false;
        }

        if (!MatchesActiveColorFilter(item))
        {
            return false;
        }

        if (SelectedFilter == TodoFilter.CalendarDay) return MatchesAgendaDay(item);

        if (IsDeferredFutureOccurrence(item))
        {
            return SelectedFilter switch
            {
                TodoFilter.NextSevenDays => IsNextWeekWindow(item),
                TodoFilter.ThisWeek => IsDueThisWeek(item),
                TodoFilter.ThisMonth => IsDueThisMonth(item),
                _ => false
            };
        }

        if (!ShowCompletedTasks &&
            item.IsCompleted &&
            SelectedFilter != TodoFilter.Completed &&
            !IsSameDayCompletedRecurringItem(item))
        {
            return false;
        }

        return SelectedFilter switch
        {
            TodoFilter.Undated => item.DueDate is null && !item.IsCompleted,
            TodoFilter.Active => !item.IsCompleted,
            TodoFilter.Today => IsInTodayView(item) || IsSameDayCompletedRecurringInTodayView(item),
            TodoFilter.Overdue => item.IsOverdue,
            TodoFilter.NextSevenDays => IsNextWeekWindow(item),
            TodoFilter.ThisWeek => IsDueThisWeek(item),
            TodoFilter.ThisMonth => IsDueThisMonth(item),
            TodoFilter.Important => item.IsImportant,
            TodoFilter.Completed => item.IsCompleted,
            _ => true
        };
    }

    private void NormalizeSortOrders()
    {
        for (int index = 0; index < Items.Count; index++)
        {
            Items[index].SortOrder = index;
        }
    }

    private void RefreshCountProperties()
    {
        _scopedOverdue = null;
        _viewCounts = null;
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(AllFilterCount));
        OnPropertyChanged(nameof(TodayDueOnlyCount));
        OnPropertyChanged(nameof(TodayFilterCount));
        OnPropertyChanged(nameof(OverdueFilterCount));
        OnPropertyChanged(nameof(TodayOverdueCount));
        OnPropertyChanged(nameof(TodayOverdueBarVisibility));
        OnPropertyChanged(nameof(TodayOverdueHeaderText));
        OnPropertyChanged(nameof(OverdueTabSummaryText));
        OnPropertyChanged(nameof(ThisWeekFilterCount));
        OnPropertyChanged(nameof(ThisMonthFilterCount));
        OnPropertyChanged(nameof(ImportantFilterCount));
        OnPropertyChanged(nameof(RedColorFilterCount));
        OnPropertyChanged(nameof(OrangeColorFilterCount));
        OnPropertyChanged(nameof(YellowColorFilterCount));
        OnPropertyChanged(nameof(GreenColorFilterCount));
        OnPropertyChanged(nameof(BlueColorFilterCount));
        OnPropertyChanged(nameof(PurpleColorFilterCount));
        OnPropertyChanged(nameof(TealColorFilterCount));
        OnPropertyChanged(nameof(PinkColorFilterCount));
        OnPropertyChanged(nameof(AnyColorFilterCount));
        OnPropertyChanged(nameof(HasCompletedItems));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasVisibleItems));
        OnPropertyChanged(nameof(ItemsLeftText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(ActiveFilterText));
        OnPropertyChanged(nameof(TodayFilterText));
        OnPropertyChanged(nameof(OverdueFilterText));
        OnPropertyChanged(nameof(ThisWeekFilterText));
        OnPropertyChanged(nameof(ThisMonthFilterText));
        OnPropertyChanged(nameof(ImportantFilterText));
        OnPropertyChanged(nameof(CompletedFilterText));
        OnPropertyChanged(nameof(AllFilterCountVisibility));
        OnPropertyChanged(nameof(ActiveFilterCountVisibility));
        OnPropertyChanged(nameof(TodayFilterCountVisibility));
        OnPropertyChanged(nameof(OverdueFilterCountVisibility));
        OnPropertyChanged(nameof(ThisWeekFilterCountVisibility));
        OnPropertyChanged(nameof(ThisMonthFilterCountVisibility));
        OnPropertyChanged(nameof(ImportantFilterCountVisibility));
        OnPropertyChanged(nameof(CompletedFilterCountVisibility));
        OnPropertyChanged(nameof(ColorFilterVisibility));
        RefreshColorFilterVisibilityProperties();
        OnPropertyChanged(nameof(ListVisibility));
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(IsAllTasksCompletedEmptyState));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(ListHeaderText));
    }

    private void RefreshVisibleStateProperties()
    {
        OnPropertyChanged(nameof(HasVisibleItems));
        OnPropertyChanged(nameof(ListVisibility));
        OnPropertyChanged(nameof(TodayOverdueCount));
        OnPropertyChanged(nameof(TodayOverdueBarVisibility));
        OnPropertyChanged(nameof(TodayOverdueHeaderText));
        OnPropertyChanged(nameof(OverdueTabSummaryText));
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(ColorFilterVisibility));
        RefreshColorFilterVisibilityProperties();
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(AddPlaceholderText));
        OnPropertyChanged(nameof(ExpandInputTooltipText));
        OnPropertyChanged(nameof(CancelText));
        OnPropertyChanged(nameof(QuickComposerHintText));
        OnPropertyChanged(nameof(DraftImportantTooltipText));
        OnPropertyChanged(nameof(DraftDueDateText));
        OnPropertyChanged(nameof(DraftRecurrenceText));
        OnPropertyChanged(nameof(DraftRecurrenceTooltipText));
        OnPropertyChanged(nameof(TodayOverdueHeaderText));
        OnPropertyChanged(nameof(OverdueTabSummaryText));
        OnPropertyChanged(nameof(TodayOverdueToggleTooltipText));
        OnPropertyChanged(nameof(RescheduleOverdueText));
        OnPropertyChanged(nameof(AllFilterLabelText));
        OnPropertyChanged(nameof(ActiveFilterLabelText));
        OnPropertyChanged(nameof(TodayFilterLabelText));
        OnPropertyChanged(nameof(OverdueFilterLabelText));
        OnPropertyChanged(nameof(ThisWeekFilterLabelText));
        OnPropertyChanged(nameof(ThisMonthFilterLabelText));
        OnPropertyChanged(nameof(ImportantFilterLabelText));
        OnPropertyChanged(nameof(CompletedFilterLabelText));
        OnPropertyChanged(nameof(AllFilterText));
        OnPropertyChanged(nameof(ActiveFilterText));
        OnPropertyChanged(nameof(TodayFilterText));
        OnPropertyChanged(nameof(OverdueFilterText));
        OnPropertyChanged(nameof(ThisWeekFilterText));
        OnPropertyChanged(nameof(ThisMonthFilterText));
        OnPropertyChanged(nameof(ImportantFilterText));
        OnPropertyChanged(nameof(CompletedFilterText));
        OnPropertyChanged(nameof(AllFilterCountVisibility));
        OnPropertyChanged(nameof(ActiveFilterCountVisibility));
        OnPropertyChanged(nameof(TodayFilterCountVisibility));
        OnPropertyChanged(nameof(OverdueFilterCountVisibility));
        OnPropertyChanged(nameof(ThisWeekFilterCountVisibility));
        OnPropertyChanged(nameof(ThisMonthFilterCountVisibility));
        OnPropertyChanged(nameof(ImportantFilterCountVisibility));
        OnPropertyChanged(nameof(CompletedFilterCountVisibility));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(ClearCompletedText));
        OnPropertyChanged(nameof(ItemsLeftText));
        OnPropertyChanged(nameof(UndoActionText));
        OnPropertyChanged(nameof(ListHeaderText));
        OnPropertyChanged(nameof(DetailBackText));
        OnPropertyChanged(nameof(DetailSaveText));
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(RenameText));
        OnPropertyChanged(nameof(ConvertToQuickCaptureText));
        OnPropertyChanged(nameof(DueDateText));
        OnPropertyChanged(nameof(SearchPlaceholderText));
        OnPropertyChanged(nameof(CloseSearchText));
        OnPropertyChanged(nameof(ClearSearchText));
        OnPropertyChanged(nameof(ShowTodayOverdueSection));
        OnPropertyChanged(nameof(DetailAddFileText));
        OnPropertyChanged(nameof(DetailRemoveAttachmentText));
        OnPropertyChanged(nameof(DetailFileMissingText));
        OnPropertyChanged(nameof(DetailStepsText));
        OnPropertyChanged(nameof(DetailAddStepText));
        OnPropertyChanged(nameof(DetailNotesText));
        OnPropertyChanged(nameof(DetailNotesPlaceholderText));
        OnPropertyChanged(nameof(DetailNotesEditText));
        OnPropertyChanged(nameof(DetailNotesDoneText));
        OnPropertyChanged(nameof(DetailNotesRetryText));
        OnPropertyChanged(nameof(DetailNotesSaveFailedText));
        OnPropertyChanged(nameof(DetailMoreActionsText));
        OnPropertyChanged(nameof(DetailResizePanesText));
        OnPropertyChanged(nameof(DetailResizeTitleEditorText));
        OnPropertyChanged(nameof(WideDetailEmptyTitle));
        OnPropertyChanged(nameof(DeleteText));
        OnPropertyChanged(nameof(ColorMarkerText));
        OnPropertyChanged(nameof(RedColorText));
        OnPropertyChanged(nameof(OrangeColorText));
        OnPropertyChanged(nameof(YellowColorText));
        OnPropertyChanged(nameof(GreenColorText));
        OnPropertyChanged(nameof(BlueColorText));
        OnPropertyChanged(nameof(PurpleColorText));
        OnPropertyChanged(nameof(TealColorText));
        OnPropertyChanged(nameof(PinkColorText));
        foreach (var item in Items)
        {
            item.RefreshLocalizedText();
        }
    }

    private void ApplyTodoSettings(AppSettings settings, bool updateFilter)
    {
        string normalizedNewTaskPosition = NormalizeNewTaskPosition(settings.TodoNewTaskPosition);
        bool newTaskPositionChanged = !string.Equals(
            NewTaskPosition,
            normalizedNewTaskPosition,
            StringComparison.Ordinal);

        NewTaskPosition = normalizedNewTaskPosition;
        TabStyle = settings.TodoTabStyle;
        ApplyTabVisibilitySettings(settings);
        ShowCompletedTasks = settings.TodoShowCompletedTasks;
        ShowFooterStats = settings.TodoShowFooterStats;
        ShowClearCompletedButton = settings.TodoShowClearCompletedButton;
        OnPropertyChanged(nameof(LayoutPreference));
        OnPropertyChanged(nameof(UseWideDetailPane));
        OnPropertyChanged(nameof(AutoSelectFirstInWideLayout));
        OnPropertyChanged(nameof(ItemPreviewLineCount));
        OnPropertyChanged(nameof(EditorEnterBehavior));
        OnPropertyChanged(nameof(QuickComposerHintText));

        bool filterChanged = false;
        if (updateFilter)
        {
            TodoFilter defaultFilter = MapDefaultFilter(settings.TodoDefaultFilter);
            filterChanged = SelectedFilter != defaultFilter;
            SelectedFilter = defaultFilter;
        }
        else if (!IsFilterVisible(SelectedFilter))
        {
            TodoFilter fallbackFilter = MapDefaultFilter(SettingsService.GetFirstVisibleTodoTab(settings));
            filterChanged = SelectedFilter != fallbackFilter;
            SelectedFilter = fallbackFilter;
        }

        if (newTaskPositionChanged && !filterChanged)
        {
            RefreshVisibleItems();
            RefreshCountProperties();
        }
    }

    private static TodoFilter MapDefaultFilter(string? defaultFilter)
    {
        return defaultFilter switch
        {
            SettingsService.TodoDefaultFilterActive => TodoFilter.Active,
            SettingsService.TodoDefaultFilterToday => TodoFilter.Today,
            SettingsService.TodoDefaultFilterOverdue => TodoFilter.Overdue,
            SettingsService.TodoDefaultFilterThisWeek => TodoFilter.ThisWeek,
            SettingsService.TodoDefaultFilterThisMonth => TodoFilter.ThisMonth,
            SettingsService.TodoDefaultFilterImportant => TodoFilter.Important,
            SettingsService.TodoDefaultFilterCompleted => TodoFilter.Completed,
            _ => TodoFilter.All
        };
    }

    private static string NormalizeNewTaskPosition(string? value)
    {
        return SettingsService.NormalizeTodoNewTaskPosition(value);
    }

    private static DateTimeOffset? NormalizeDueDate(DateTimeOffset? dueDate, bool hasDueTime = true)
    {
        if (dueDate is not { } value)
        {
            return null;
        }

        if (!hasDueTime)
        {
            return TodoWidgetStore.NormalizeAllDayDueDate(value);
        }

        return new DateTimeOffset(
            value.Year,
            value.Month,
            value.Day,
            value.Hour,
            value.Minute,
            value.Second,
            value.Offset);
    }

    private DateTimeOffset? ResolvePresetDueDate(TodoDuePreset preset)
    {
        DateTimeOffset today = TodoWidgetStore.NormalizeAllDayDueDate(_clock());
        int daysUntilSunday = ((int)DayOfWeek.Sunday - (int)today.DayOfWeek + 7) % 7;
        int daysUntilMonday = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0)
        {
            daysUntilMonday = 7;
        }

        return preset switch
        {
            TodoDuePreset.Today => today,
            TodoDuePreset.Tomorrow => TodoWidgetStore.NormalizeAllDayDueDate(today.AddDays(1)),
            TodoDuePreset.ThisWeek => TodoWidgetStore.NormalizeAllDayDueDate(today.AddDays(daysUntilSunday)),
            TodoDuePreset.NextMonday => TodoWidgetStore.NormalizeAllDayDueDate(today.AddDays(daysUntilMonday)),
            TodoDuePreset.Clear => null,
            _ => null
        };
    }

    private bool IsDueToday(TodoItemViewModel item)
    {
        return item.DueDate is { } dueDate &&
               dueDate.ToLocalTime().Date == ScheduleToday(item);
    }

    internal bool IsOverdueFromPreviousDays(TodoItemViewModel item)
    {
        return IsOverdueFromPreviousDays(item, ScheduleToday(item));
    }

    internal static bool IsOverdueFromPreviousDays(TodoItemViewModel item, DateTime localToday)
    {
        return !item.IsCompleted &&
               item.DueDate is { } dueDate &&
               dueDate.ToLocalTime().Date < localToday.Date;
    }

    private bool IsInTodayView(TodoItemViewModel item)
    {
        return IsDueToday(item) || IsOverdueFromPreviousDays(item);
    }

    private bool IsDueThisWeek(TodoItemViewModel item)
    {
        if (item.DueDate is not { } dueDate)
        {
            return false;
        }

        DateTime today = CurrentLocalDate;
        int daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        DateTime weekStart = today.AddDays(-daysSinceMonday);
        DateTime nextWeekStart = weekStart.AddDays(7);
        DateTime localDueDate = dueDate.ToLocalTime().Date;
        return localDueDate >= weekStart && localDueDate < nextWeekStart;
    }

    private bool IsDueThisMonth(TodoItemViewModel item)
    {
        if (item.DueDate is not { } dueDate)
        {
            return false;
        }

        DateTime localDueDate = dueDate.ToLocalTime().Date;
        DateTime today = CurrentLocalDate;
        return localDueDate.Year == today.Year && localDueDate.Month == today.Month;
    }

    private void ApplyTabVisibilitySettings(AppSettings settings)
    {
        _showTabBar = settings.TodoShowTabBar;
        _showAllTab = settings.TodoShowAllTab;
        _showActiveTab = settings.TodoShowActiveTab;
        _showTodayTab = settings.TodoShowTodayTab;
        _showOverdueTab = settings.Todo.TodoShowOverdueTab;
        _showThisWeekTab = settings.TodoShowThisWeekTab;
        _showThisMonthTab = settings.TodoShowThisMonthTab;
        _showImportantTab = settings.TodoShowImportantTab;
        _showCompletedTab = settings.TodoShowCompletedTab;
        OnPropertyChanged(nameof(TabBarVisibility));
        OnPropertyChanged(nameof(AllTabVisibility));
        OnPropertyChanged(nameof(ActiveTabVisibility));
        OnPropertyChanged(nameof(TodayTabVisibility));
        OnPropertyChanged(nameof(OverdueTabVisibility));
        OnPropertyChanged(nameof(ThisWeekTabVisibility));
        OnPropertyChanged(nameof(ThisMonthTabVisibility));
        OnPropertyChanged(nameof(ImportantTabVisibility));
        OnPropertyChanged(nameof(CompletedTabVisibility));
        OnPropertyChanged(nameof(VisibleTabCount));
    }

    private bool IsFilterVisible(TodoFilter filter) => filter switch
    {
        TodoFilter.NextSevenDays or TodoFilter.Undated or TodoFilter.CalendarDay => true,
        TodoFilter.Active => _showActiveTab,
        TodoFilter.Today => _showTodayTab,
        TodoFilter.Overdue => _showOverdueTab,
        TodoFilter.ThisWeek => _showThisWeekTab,
        TodoFilter.ThisMonth => _showThisMonthTab,
        TodoFilter.Important => _showImportantTab,
        TodoFilter.Completed => _showCompletedTab,
        _ => _showAllTab
    };

    private int CompareVisibleItemsForFilter(
        TodoItemViewModel? left,
        TodoItemViewModel? right,
        TodoFilter filter)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        if (left.IsCompleted != right.IsCompleted)
        {
            return left.IsCompleted ? 1 : -1;
        }

        if (filter == TodoFilter.Today && !left.IsCompleted && !right.IsCompleted)
        {
            bool leftOverdue = IsOverdueFromPreviousDays(left);
            bool rightOverdue = IsOverdueFromPreviousDays(right);
            if (leftOverdue != rightOverdue)
            {
                return leftOverdue ? -1 : 1;
            }
        }

        if (SortByDeadline || filter is TodoFilter.NextSevenDays or TodoFilter.CalendarDay)
        {
            int order = CompareByDeadline(left, right);
            if (order != 0) return order;
        }
        return CompareVisibleItems(left, right);
    }

    private static int CompareVisibleItems(TodoItemViewModel? left, TodoItemViewModel? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        if (left.IsCompleted != right.IsCompleted)
        {
            return left.IsCompleted ? 1 : -1;
        }

        int sortCompare = left.SortOrder.CompareTo(right.SortOrder);
        if (sortCompare != 0)
        {
            return sortCompare;
        }

        if (left.IsCompleted && right.IsCompleted)
        {
            int completedCompare = Nullable.Compare(right.CompletedAt, left.CompletedAt);
            if (completedCompare != 0)
            {
                return completedCompare;
            }
        }

        return right.UpdatedAt.CompareTo(left.UpdatedAt);
    }

    private bool ShouldCountInNonCompletedFilter(TodoItemViewModel item)
    {
        return ShowCompletedTasks || !item.IsCompleted || IsSameDayCompletedRecurringItem(item);
    }

    private int GetColorFilterCount(string colorMarker) => Counts.Colors.GetValueOrDefault(colorMarker);

    private void RefreshColorFilterVisibilityProperties()
    {
        OnPropertyChanged(nameof(RedColorFilterVisibility));
        OnPropertyChanged(nameof(OrangeColorFilterVisibility));
        OnPropertyChanged(nameof(YellowColorFilterVisibility));
        OnPropertyChanged(nameof(GreenColorFilterVisibility));
        OnPropertyChanged(nameof(BlueColorFilterVisibility));
        OnPropertyChanged(nameof(PurpleColorFilterVisibility));
        OnPropertyChanged(nameof(TealColorFilterVisibility));
        OnPropertyChanged(nameof(PinkColorFilterVisibility));
    }

    private static string? MapColorFilterToMarker(TodoColorFilter filter)
    {
        return filter switch
        {
            TodoColorFilter.Red => TodoItem.RedColorMarker,
            TodoColorFilter.Orange => TodoItem.OrangeColorMarker,
            TodoColorFilter.Yellow => TodoItem.YellowColorMarker,
            TodoColorFilter.Green => TodoItem.GreenColorMarker,
            TodoColorFilter.Blue => TodoItem.BlueColorMarker,
            TodoColorFilter.Purple => TodoItem.PurpleColorMarker,
            TodoColorFilter.Teal => TodoItem.TealColorMarker,
            TodoColorFilter.Pink => TodoItem.PinkColorMarker,
            _ => null
        };
    }

    private static bool IsRecurringHistoryCandidate(TodoItemViewModel item)
    {
        return item.IsCompleted &&
               item.Recurrence is not null &&
               GetRecurringHistoryGroupKey(item) is not null;
    }

    private static string? GetRecurringHistoryGroupKey(TodoItemViewModel item)
    {
        if (item.Recurrence is null)
        {
            return null;
        }

        string? seriesId = TodoRecurrenceService.NormalizeSeriesId(item.RecurrenceSeriesId);
        if (!string.IsNullOrWhiteSpace(seriesId))
        {
            return seriesId;
        }

        if (item.DueDate is not { } dueDate)
        {
            return null;
        }

        string recurrenceMode = TodoRecurrenceMode.Normalize(item.Recurrence.Mode);
        long anchorTicks = (item.Recurrence.AnchorDueDate ?? dueDate).UtcTicks;
        return $"{recurrenceMode}|{anchorTicks}|{item.Text}";
    }

    private static string? NormalizeRecurringHistoryGroupKey(string? groupKey)
    {
        return string.IsNullOrWhiteSpace(groupKey)
            ? null
            : groupKey.Trim();
    }

    private void PruneRecurringHistoryExpansionState(IEnumerable<string> activeGroupKeys)
    {
        var activeKeys = activeGroupKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.Ordinal);
        _expandedRecurringHistoryGroupKeys.RemoveWhere(groupKey => !activeKeys.Contains(groupKey));
    }

    private string FormatFilterText(string key, int count)
    {
        string label = _localizationService.T(key);
        return count > 0 ? $"{label} {count}" : label;
    }

    internal bool CanReorderItemsTogether(
        TodoItemViewModel? left,
        TodoItemViewModel? right) =>
        CanReorderItemsTogether(left, right, SelectedFilter);

    internal bool CanReorderItemsTogether(
        TodoItemViewModel? left,
        TodoItemViewModel? right,
        TodoFilter filter)
    {
        if (SortByDeadline || filter is TodoFilter.NextSevenDays or TodoFilter.CalendarDay || left is null || right is null)
        {
            return false;
        }

        if (left.IsCompleted != right.IsCompleted)
        {
            return false;
        }

        if (left.IsCompleted)
        {
            if (left.IsRecurringHistoryChild || right.IsRecurringHistoryChild)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(left.ActiveRecurringHistoryGroupKey) &&
                string.Equals(left.ActiveRecurringHistoryGroupKey, right.ActiveRecurringHistoryGroupKey, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        if (filter == TodoFilter.Today)
        {
            return IsOverdueFromPreviousDays(left) == IsOverdueFromPreviousDays(right);
        }

        return true;
    }

    private void CaptureDeleteUndoSnapshot(IReadOnlyList<TodoItemViewModel> deletedItems, string message)
    {
        var deletedSet = deletedItems.ToHashSet(ReferenceEqualityComparer.Instance);
        var entries = new List<TodoUndoDeletedEntry>(deletedItems.Count);
        for (int index = 0; index < Items.Count; index++)
        {
            TodoItemViewModel candidate = Items[index];
            if (deletedSet.Contains(candidate))
            {
                entries.Add(new TodoUndoDeletedEntry(index, TodoWidgetStore.CloneItem(candidate.Item)));
            }
        }

        _undoSnapshot = new TodoUndoSnapshot(entries, message);
        RefreshUndoProperties();
    }

    private void RefreshUndoProperties()
    {
        OnPropertyChanged(nameof(CanUndoLastAction));
        OnPropertyChanged(nameof(UndoText));
        OnPropertyChanged(nameof(UndoBarVisibility));
    }

    private static bool AreRecurrenceEqual(TodoRecurrence? left, TodoRecurrence? right)
    {
        string leftMode = TodoRecurrenceMode.Normalize(left?.Mode);
        string rightMode = TodoRecurrenceMode.Normalize(right?.Mode);
        return string.Equals(leftMode, rightMode, StringComparison.Ordinal) &&
               left?.IntervalDays == right?.IntervalDays &&
               left?.DayStartHour == right?.DayStartHour &&
               left?.WeekdayMask == right?.WeekdayMask &&
               left?.Period == right?.Period && left?.MonthDays == right?.MonthDays &&
               left?.ChinaWorkdays == right?.ChinaWorkdays &&
               Nullable.Equals(left?.AnchorDueDate, right?.AnchorDueDate);
    }

    private static string NormalizeText(string? text)
    {
        return text?.Trim() ?? string.Empty;
    }
}
