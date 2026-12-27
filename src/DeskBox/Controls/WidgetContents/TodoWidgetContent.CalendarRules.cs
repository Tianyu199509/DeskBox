using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private void ChooseCalendarDay()
    {
        if (_isDisposed || ViewModel is not { } vm || !IsLoaded) return;
        bool active = vm.SelectedFilter == TodoFilter.CalendarDay;
        var date = new CalendarDatePicker
        {
            Date = active ? new DateTimeOffset(vm.AgendaDate.ToDateTime(TimeOnly.MinValue)) : DateTimeOffset.Now,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var basis = new ComboBox
        {
            ItemsSource = new object[] { TaskLabel("Todo.Export.Col.DueDate"), TaskLabel("Todo.Export.Col.CompletedAt") },
            SelectedIndex = active && vm.ByCompletionDate || vm.SelectedFilter == TodoFilter.Completed ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(date);
        stack.Children.Add(basis);
        var prompt = new ContentChoicePanel(RootGrid, stack, TaskLabel("Todo.CalendarDay"), TaskLabel("Common.Cancel"));
        var view = new Button { Content = TaskLabel("Common.Open") };
        date.DateChanged += (_, _) => view.IsEnabled = date.Date is not null;
        view.Click += async (_, _) =>
        {
            if (date.Date is not { } value) return;
            prompt.Hide();
            try { await RevealDayAsync(DateOnly.FromDateTime(value.LocalDateTime), basis.SelectedIndex == 1); }
            catch (Exception e) { TaskError(e); }
        };
        prompt.Present(view);
    }

    internal async Task<bool> RevealDayAsync(DateOnly date, bool completed = false)
    {
        if (_isDisposed || ViewModel is not { } vm) return false;
        if (vm.IsCreatingDetailItem || HasActiveInlineEdit || NeedsDetailTimeChoice())
        {
            TaskResult.Show(TaskLabel("Content.DraftMoved"));
            return false;
        }
        if (vm.SelectedDetailItem is not null)
        {
            await CloseDetailAsync();
            if (_isDisposed || ViewModel != vm || (!_isDualPane && vm.IsDetailPageOpen)) return false;
        }
        var previous = (vm.SelectedFilter, vm.SelectedColorFilter, vm.SearchQuery, vm.IsSearchOpen);
        _taskPositions.Leave(-2, TodoListView, vm.VisibleItems);
        CloseSearchBar(false);
        vm.SetColorFilter(TodoColorFilter.All);
        vm.ShowCalendarDay(date, completed);
        RefreshActionBar();
        RefreshFilterButtons();
        if (vm.VisibleItems.Count > 0) TodoListView.ScrollIntoView(vm.VisibleItems[0], ScrollIntoViewAlignment.Leading);
        string text = TaskLabel(completed ? "Todo.Export.Col.CompletedAt" : "Todo.Export.Col.DueDate") +
            " · " + date.ToString("d");
        TaskResult.Show(text, TaskLabel("Content.Back"), () =>
        {
            if (_isDisposed || vm != ViewModel) return;
            vm.SetFilter(previous.SelectedFilter == TodoFilter.CalendarDay ? TodoFilter.All : previous.SelectedFilter);
            vm.SetColorFilter(previous.SelectedColorFilter);
            vm.SearchQuery = previous.SearchQuery;
            vm.IsSearchOpen = previous.IsSearchOpen;
            _taskPositions.Enter(-2);
            _taskPositions.Restore(TodoListView, vm.VisibleItems);
        });
        TodoListView.Focus(FocusState.Programmatic);
        return true;
    }

    private void ReviewTaskMove(TodoItemViewModel source, TodoItemViewModel target)
    {
        if (ViewModel is not { } vm || target.DueDate is not { } day) return;
        if (day.LocalDateTime.Date == source.DueDate?.LocalDateTime.Date)
        {
            TaskResult.Show(TaskLabel("Todo.Order.Due"), TaskLabel("Todo.Order.Manual"), () =>
            {
                if (vm.SelectedFilter == TodoFilter.NextSevenDays) vm.SetFilter(TodoFilter.All);
                vm.SetListOrder(false);
            });
            return;
        }
        var revision = target.UpdatedAt;
        ReviewNewDay(source, day.LocalDateTime.Date, false,
            () => vm.VisibleItems.Contains(target) && revision == target.UpdatedAt);
    }

    private void ReviewNewDay(TodoItemViewModel source, DateTime day, bool skip, Func<bool>? check = null)
    {
        if (ViewModel is not { } vm || _isDisposed || !IsLoaded) return;
        var stamp = source.UpdatedAt;
        var next = TodoWidgetViewModel.ProjectDueDate(source, day);
        string format = source.HasDueTime ? "g" : "d";
        string date = next.LocalDateTime.ToString(format);
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = source.Text + "\n\n" + (source.DueDate?.LocalDateTime.ToString(format) ??
                TaskLabel("Todo.Filter.Undated")) + " → " + date
        };
        string label = TaskLabel(skip ? "Content.SkipOne" : "Todo.Overdue.RescheduleToday");
        var sheet = new ContentChoicePanel(RootGrid, text, label, TaskLabel("Common.Cancel"));
        var ok = new Button { Content = label };
        ok.Click += async (_, _) =>
        {
            if (_isDisposed || sheet.Busy || ViewModel != vm) return;
            try
            {
                ok.IsEnabled = false;
                sheet.Busy = true;
                bool done = (check?.Invoke() ?? true) && await vm.MoveToDayAsync(source.Id, stamp, day, skip);
                sheet.Hide();
                if (!done && !_isDisposed) TaskResult.Show(TaskLabel("Content.Conflict"));
            }
            catch (Exception e)
            {
                sheet.Hide();
                TaskError(e);
            }
        };
        sheet.Present(ok);
    }

    private void AddSkipOccurrence(MenuFlyout menu, TodoItemViewModel row)
    {
        if (row.IsCompleted || row.DueDate is not { } due ||
            !TodoRecurrenceService.TryGetNextDueDate(row.Item, due, out var next)) return;
        var option = new MenuFlyoutItem
        {
            Text = TaskLabel("Content.SkipOne") + " · " + next.LocalDateTime.ToString(row.HasDueTime ? "g" : "d")
        };
        option.Click += (_, _) => DispatcherQueue.TryEnqueue(() => ReviewNewDay(row, next.LocalDateTime.Date, true));
        menu.Items.Add(option);
    }

    private static bool TodoCalendarHasYear(int year) => CustomWidgetHolidaySchedule.IsYearOfficial(year);

    private void OpenCalendarRule(TodoItemViewModel row)
    {
        if (ViewModel is not { } vm || !IsLoaded || _isDisposed || row.IsCompleted) return;
        var initial = row.Recurrence;
        var stamp = row.UpdatedAt;
        var panel = new StackPanel { Spacing = 7 };
        var sheet = new ContentChoicePanel(RootGrid,panel,TaskLabel("Todo.Repeat.Custom"),TaskLabel("Common.Cancel"));
        var mode = new ComboBox
        {
            ItemsSource = new object[] { TaskLabel("Todo.Recurrence.Weekly"), TaskLabel("Todo.Recurrence.Monthly"), TaskLabel("Todo.Repeat.China") },
            SelectedIndex = initial?.ChinaWorkdays == true ? 2 : initial?.Mode == TodoRecurrenceMode.Monthly ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var interval = new NumberBox
        {
            Minimum = 1, Maximum = 52, SmallChange = 1, LargeChange = 4,
            Value = Math.Max(1,initial?.Period ?? 1), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        var label = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        var days = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        for (int i=0;i<7;i++) days.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i=0;i<5;i++) days.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var confirm = new Button { Content = TaskLabel("Common.Save") };
        var due = row.DueDate?.LocalDateTime ?? DateTime.Today;
        var week = new Grid { ColumnSpacing = 3 };
        var names = LocalizationService.GetGregorianCulture(vm.Localization.CurrentCultureName).DateTimeFormat;
        for (int i = 0; i < 7; i++)
        {
            var weekday = (DayOfWeek)((i + 1) % 7);
            week.ColumnDefinitions.Add(new ColumnDefinition());
            var button = new ToggleButton
            {
                Content = names.GetShortestDayName(weekday),
                IsChecked = initial is { WeekdayMask: > 0 }
                    ? (initial.WeekdayMask & (1 << (int)weekday)) != 0 : due.DayOfWeek == weekday,
                MinWidth = 0, MinHeight = 30, FontSize = 12, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            ContentActionBar.Name(button, names.GetDayName(weekday));
            Grid.SetColumn(button, i);
            week.Children.Add(button);
            button.Click += (_, _) => Update();
        }
        for (int i=0;i<31;i++)
        {
            var day = new ToggleButton
            {
                Content = (i+1).ToString(), MinWidth = 0, MinHeight = 28, FontSize = 12,
                Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                IsChecked = initial is { MonthDays: > 0 } ? (initial.MonthDays & (1<<i)) != 0 : due.Day == i+1
            };
            Grid.SetRow(day,i/7);
            Grid.SetColumn(day,i%7);
            days.Children.Add(day);
            day.Click += (_,_) => Update();
        }
        TodoRecurrence Rule()
        {
            var rule = new TodoRecurrence
            {
                Mode = mode.SelectedIndex switch { 0 => TodoRecurrenceMode.Weekly, 1 => TodoRecurrenceMode.Monthly, _ => TodoRecurrenceMode.Weekdays },
                ChinaWorkdays = mode.SelectedIndex==2,
                Period = mode.SelectedIndex == 2 || !double.IsFinite(interval.Value) ? 0 : (int)Math.Clamp(interval.Value,1,52),
                AnchorDueDate = row.DueDate ?? new DateTimeOffset(DateTime.Today)
            };
            if (mode.SelectedIndex == 0)
                for (int i = 0; i < 7; i++)
                    if (((ToggleButton)week.Children[i]).IsChecked == true) rule.WeekdayMask |= 1 << ((i + 1) % 7);
            if (mode.SelectedIndex == 1)
                for (int i=0;i<31;i++) if (((ToggleButton)days.Children[i]).IsChecked == true) rule.MonthDays |= 1<<i;
            return TodoRecurrence.Normalize(rule,rule.AnchorDueDate)!;
        }
        void Update()
        {
            var rule = Rule();
            bool monthly = rule.Mode == TodoRecurrenceMode.Monthly;
            days.Visibility = monthly ? Visibility.Visible : Visibility.Collapsed;
            week.Visibility = rule.Mode == TodoRecurrenceMode.Weekly ? Visibility.Visible : Visibility.Collapsed;
            interval.Visibility = rule.ChinaWorkdays ? Visibility.Collapsed : Visibility.Visible;
            label.Text = rule.ChinaWorkdays ? TaskLabel("Todo.Repeat.Fallback") :
                vm.Localization.Format(monthly ? "Todo.Repeat.Months" : "Todo.Repeat.Weeks", Math.Max(1,rule.Period));
            info.Text = monthly ? TaskLabel("Todo.Repeat.ShortMonth") : "";
            info.Visibility = monthly ? Visibility.Visible : Visibility.Collapsed;
            var sample = TodoWidgetStore.CloneItem(row.Item);
            sample.DueDate = rule.AnchorDueDate;
            sample.Recurrence = rule;
            bool valid = TodoRecurrenceService.TryGetNextDueDate(sample,DateTimeOffset.Now,out var next);
            confirm.IsEnabled = valid && (!monthly || rule.MonthDays != 0) &&
                (rule.Mode != TodoRecurrenceMode.Weekly || rule.WeekdayMask != 0) &&
                (rule.ChinaWorkdays || (double.IsFinite(interval.Value) && interval.Value == Math.Floor(interval.Value)));
            preview.Text = confirm.IsEnabled ? vm.Localization.Format("Todo.Repeat.Next", next.LocalDateTime.ToString(row.HasDueTime ? "g" : "d")) : "";
        }
        panel.Children.Add(mode);
        panel.Children.Add(label);
        panel.Children.Add(interval);
        panel.Children.Add(week);
        panel.Children.Add(days);
        panel.Children.Add(info);
        panel.Children.Add(preview);
        mode.SelectionChanged += (_,_) => Update();
        interval.ValueChanged += (_,_) => Update();
        confirm.Click += async (_,_) =>
        {
            if (_isDisposed || sheet.Busy || !confirm.IsEnabled) return;
            if (row.UpdatedAt != stamp || vm.FindItem(row.Id)!=row || row.IsCompleted)
            {
                sheet.Hide();
                TaskResult.Show(TaskLabel("Content.Conflict"));
                return;
            }
            var rule = Rule();
            confirm.IsEnabled = false;
            sheet.Busy = true;
            try
            {
                if (await vm.ApplyRecurrenceAsync(row.Id,rule.Mode,rule))
                {
                    sheet.Hide();
                    if (!_isDisposed) ShowTodoStatus("Todo.Status.Saved");
                }
            }
            catch (Exception e) { TaskError(e); }
            finally
            {
                if (!_isDisposed)
                {
                    sheet.Busy = false;
                    Update();
                }
            }
        };
        Update();
        sheet.Present(confirm);
    }
}
