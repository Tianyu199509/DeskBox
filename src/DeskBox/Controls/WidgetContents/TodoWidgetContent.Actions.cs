using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private ContentActionBar? _tasksBar;
    private ContentReceipt? _taskResult;
    private bool _quickSaving;
    private readonly ReadingPositions<TodoItemViewModel> _taskPositions = new(row => row.Id);
    private TodoFilter _extraTab = TodoFilter.NextSevenDays;

    private string TaskLabel(string key) => ViewModel?.Localization.T(key) ?? key;
    private Grid TaskResultSlot => ListHeaderArea.Visibility == Visibility.Collapsed &&
        TodoDetailReceiptHost is { } host ? host : TodoReceiptHost;

    private ContentReceipt TaskResult => _taskResult ??= new ContentReceipt(TaskResultSlot, TaskLabel("Common.Close"));

    private void DayQuickAdd_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: TodoItemViewModel { DueDate: { } date } } ||
            ViewModel is not { SelectedFilter: TodoFilter.NextSevenDays } vm) return;
        if (string.IsNullOrWhiteSpace(vm.InputText)) vm.SetDraftDueDate(date, hasDueTime: false);
        FocusQuickAdd();
    }

    private void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not FrameworkElement button) return;
        if (vm.HasItems || vm.HasSearchQuery || vm.SelectedColorFilter != TodoColorFilter.All)
        {
            vm.ExecuteEmptyAction();
            return;
        }
        var guide = WidgetFirstRunGuideFactory.CreateTodoGuide(vm.Localization);
        ContentActionBar.Example(button, guide.Text, string.Join("\n",guide.Steps.Select(step => "• " + step.Text)),
            vm.AddPlaceholderText, FocusQuickAdd);
    }

    private void RefreshActionBar()
    {
        if (_isDisposed || !IsLoaded || ViewModel is not { } vm || TaskActionHost is null) return;
        bool compact = vm.UseCompactHeader;
        ClassicFilterHost.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TaskActionHost.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        QuickAddBar.HideEmptyEntry(compact && vm.HasItems);
        if (!compact) return;
        if (_tasksBar is null)
        {
            _tasksBar = new ContentActionBar(TaskActionHost, i => ChangeTaskView(i switch
            {
                0 => TodoFilter.Today, 1 => TodoFilter.All, _ => _extraTab
            }), OpenSearchBar, TaskMenu, FocusQuickAdd);
            foreach (int index in new[] { 0, 1, 2 })
            {
                Button tab = _tasksBar.Tab(index);
                tab.AllowDrop = true;
                tab.DragOver += TodoTab_DragOver;
                tab.Drop += TodoTab_Drop;
            }
        }
        _extraTab = vm.SelectedFilter is TodoFilter.Today or TodoFilter.All ? TodoFilter.NextSevenDays : vm.SelectedFilter;
        _tasksBar.Tab(0).Tag = nameof(TodoFilter.Today);
        _tasksBar.Tab(1).Tag = nameof(TodoFilter.All);
        _tasksBar.Tab(2).Tag = _extraTab.ToString();
        _tasksBar.SetTabs(vm.TodayFilterLabelText, vm.AllFilterLabelText,
            _extraTab == TodoFilter.CalendarDay ? vm.AgendaDate.ToString("M/d") : TaskLabel("Todo.Filter." + _extraTab), vm.SelectedFilter == TodoFilter.Today ? 0 : vm.SelectedFilter == TodoFilter.All ? 1 : 2,
            vm.SegmentTextSize, vm.SearchPlaceholderText, TaskLabel("Content.ViewMenu"), vm.AddPlaceholderText, false);
    }

    private async void ChangeTaskView(TodoFilter filter)
    {
        try { await ChangeFilterAsync(filter); }
        catch (Exception error) { TaskError(error); }
    }

    private void ClassicFilterHost_ContextRequested(Microsoft.UI.Xaml.UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        args.Handled = true;
        TaskMenu(ClassicFilterHost);
    }

    private void TaskMenu(FrameworkElement anchor)
    {
        if (ViewModel is not { } vm) return;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach (var filter in new[] { TodoFilter.Today, TodoFilter.All, TodoFilter.NextSevenDays, TodoFilter.Undated,
                     TodoFilter.Important, TodoFilter.Overdue, TodoFilter.Completed, TodoFilter.Active, TodoFilter.ThisWeek, TodoFilter.ThisMonth })
        {
            var count = filter switch
            {
                TodoFilter.Today => vm.TodayFilterCount, TodoFilter.All => vm.AllFilterCount,
                TodoFilter.NextSevenDays => vm.NextSevenCount, TodoFilter.Undated => vm.UndatedCount,
                TodoFilter.Important => vm.ImportantFilterCount, TodoFilter.Overdue => vm.OverdueFilterCount,
                TodoFilter.Completed => vm.CompletedCount, TodoFilter.Active => vm.ActiveCount,
                TodoFilter.ThisWeek => vm.ThisWeekFilterCount, _ => vm.ThisMonthFilterCount
            };
            ContentActionBar.Command(menu, TaskLabel("Todo.Filter." + filter) + $"   {count}",
                () => ChangeTaskView(filter), vm.SelectedFilter == filter);
        }
        ContentActionBar.Command(menu, TaskLabel("Todo.CalendarDay"),
            () => DispatcherQueue.TryEnqueue(ChooseCalendarDay), vm.SelectedFilter == TodoFilter.CalendarDay);
        menu.Items.Add(new MenuFlyoutSeparator());
        ContentActionBar.Command(menu, vm.SearchPlaceholderText, OpenSearchBar);
        ContentActionBar.Command(menu, TaskLabel("Todo.Order.Due"), () => vm.SetListOrder(true), vm.SortByDeadline);
        ContentActionBar.Command(menu, TaskLabel("Todo.Order.Manual"), () => vm.SetListOrder(false), !vm.SortByDeadline);
        ContentActionBar.Command(menu, TaskLabel("Content.Density"), vm.ToggleListDensity, vm.DenseList);
        CaptureShortcutEditor.AddTo(menu, anchor, WidgetKind.Todo, LinkManager?.CaptureHotkeys, TaskLabel);
        ContentActionBar.Command(menu, TaskLabel("Content.ClassicHeader"), () => vm.SetClassicHeader(!vm.ClassicHeader), vm.ClassicHeader);
        menu.ShowAt(anchor);
    }

    private void TaskError(Exception error)
    {
        App.Log($"[Todo] Operation failed hr=0x{error.HResult:X8}");
        if (!_isDisposed) TaskResult.Show(TaskLabel("Content.WriteFailed"));
    }

    private void ReviewLateReminder(TodoWidgetViewModel vm, DateTimeOffset trigger, bool keepOpen)
    {
        var content = new StackPanel { Spacing = 6 };
        var popup = new ContentChoicePanel(RootGrid, content, TaskLabel("Todo.Schedule.Past"), TaskLabel("Common.Cancel"));
        long version = vm.DraftRevision;
        content.Children.Add(new TextBlock
        {
            Text = TaskLabel("Todo.Menu.Reminder") + " · " + trigger.ToLocalTime().ToString("g") +
                "\n" + vm.ScheduleDraft.Current.Title,
            TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis
        });
        void Choice(string key, TodoWidgetViewModel.FirstReminder decision)
        {
            var button = new Button { Content = TaskLabel(key), HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) =>
            {
                popup.Hide();
                if (vm != ViewModel || _isDisposed) return;
                if (version == vm.DraftRevision) _ = SubmitQuickDraftAsync(keepOpen, decision);
                else TaskResult.Show(TaskLabel("Content.DraftMoved"));
            };
            content.Children.Add(button);
        }
        Choice("Content.SilentOnce", TodoWidgetViewModel.FirstReminder.Skip);
        Choice("Content.RemindNow", TodoWidgetViewModel.FirstReminder.Now);
        Choice("Todo.Snooze.10Minutes", TodoWidgetViewModel.FirstReminder.Later);
        popup.Present();
    }

    private async Task SubmitQuickDraftAsync(bool keepOpen,
        TodoWidgetViewModel.FirstReminder reminder = TodoWidgetViewModel.FirstReminder.Normal)
    {
        if (_quickSaving || ViewModel is not { } vm) return;
        var schedule = vm.ScheduleDraft.Current;
        if (reminder == TodoWidgetViewModel.FirstReminder.Normal && schedule.CanSave &&
            schedule.ReminderInstant(vm.SettingsService?.Settings.Todo) is { } when && when <= DateTimeOffset.Now)
        {
            ReviewLateReminder(vm, when, keepOpen);
            return;
        }
        _quickSaving = true;
        long revision = vm.DraftRevision;
        TodoItemViewModel? row = null;
        try
        {
            row = await vm.AddInputAsync(reminder);
            if (row is null || _isDisposed || ViewModel != vm) return;
            if (!keepOpen && string.IsNullOrEmpty(vm.InputText)) QuickAddBar.CloseComposer(clearDraft: false);
            else if (QuickAddBar.IsComposerOpen) QuickAddBar.FocusInput();
            if (vm.NeedsPresentationRefresh)
            {
                OfferPresentationRetry(vm);
                return;
            }
            if (vm.VisibleItems.Contains(row))
            {
                TodoListView.ScrollIntoView(row);
                _taskResult?.Hide();
                ShowTodoStatus("Todo.Status.Saved");
            }
            else
            {
                string destination = row.DueDate is null ? TaskLabel("Todo.Filter.Undated") : row.DueStatusText;
                TaskResult.Show(vm.Localization.Format("Todo.SavedElsewhere", destination),
                    TaskLabel("Common.Open"), () => RevealSavedRow(row.Id));
            }
        }
        catch (Exception error)
        {
            if (_isDisposed || ViewModel != vm) return;
            if (row is not null) OfferPresentationRetry(vm);
            else if (error.Message == "todo.read_only") TaskResult.Show(TaskLabel("Content.ReadOnly"));
            else
            {
                App.Log($"[Todo] Write failed hr=0x{error.HResult:X8}");
                TaskResult.Show(TaskLabel("Content.WriteFailed"), TaskLabel("Content.Retry"), () =>
                {
                    if (vm.DraftRevision == revision) _ = SubmitQuickDraftAsync(keepOpen, reminder);
                    else TaskResult.Show(TaskLabel("Content.DraftMoved"));
                });
            }
        }
        finally { _quickSaving = false; }
    }

    private void OfferPresentationRetry(TodoWidgetViewModel vm)
    {
        TaskResult.Show(TaskLabel("Content.Durable"), TaskLabel("Content.Retry"), () =>
        {
            if (ViewModel == vm && !_isDisposed && !vm.RetryPresentation())
                OfferPresentationRetry(vm);
        });
    }

    private void RevealSavedRow(string id)
    {
        if (ViewModel is not { } vm || vm.FindItem(id) is not { } row) return;
        var previous = (vm.SelectedFilter, vm.SelectedColorFilter, vm.SearchQuery, vm.IsSearchOpen);
        string? originalListAnchor = TodoListView.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 } stack &&
            stack.FirstVisibleIndex < vm.VisibleItems.Count ? vm.VisibleItems[stack.FirstVisibleIndex].Id : null;
        CloseSearchBar(false);
        vm.SetColorFilter(TodoColorFilter.All);
        vm.SetFilter(row.IsCompleted ? TodoFilter.Completed : row.DueDate is null ? TodoFilter.Undated : TodoFilter.NextSevenDays);
        if (!vm.VisibleItems.Contains(row)) vm.SetFilter(TodoFilter.All);
        if (vm.VisibleItems.Contains(row)) TodoListView.ScrollIntoView(row);
        TaskResult.Show(row.Text, TaskLabel("Content.Back"), () =>
        {
            vm.SetFilter(previous.SelectedFilter);
            vm.SetColorFilter(previous.SelectedColorFilter);
            vm.IsSearchOpen = previous.IsSearchOpen;
            vm.SearchQuery = previous.SearchQuery;
            if (originalListAnchor is { } first && vm.FindItem(first) is { } anchor && vm.VisibleItems.Contains(anchor))
                TodoListView.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        });
    }

    private void PreviewPaste(string text)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var rows = TodoWidgetViewModel.ParsePasteRows(text,501);
        var card = new StackPanel { Width = 244, Spacing = 6 };
        var pop = new ContentChoicePanel(RootGrid, card, TaskLabel("Todo.Title"), TaskLabel("Common.Cancel"));
        var preview = new TextBlock
        {
            Text = text, MaxLines = 5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis
        };
        card.Children.Add(preview);
        var single = new Button { Content = TaskLabel("Todo.Paste.One"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var separate = new Button { Content = vm.Localization.Format("Todo.Paste.Rows",rows.Count),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var steps = new Button { Content = TaskLabel("Content.AsSteps"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var title = new TextBox { PlaceholderText = TaskLabel("Todo.AddPlaceholder"), MaxLength = 512 };
        card.Children.Add(single);
        if (rows.Count is > 0 and <= 500)
        {
            title.Text = rows[0].Text;
            card.Children.Add(separate);
            card.Children.Add(title);
            card.Children.Add(steps);
        }
        single.Click += (_,_) => _ = AcceptAsync(0);
        separate.Click += (_,_) => _ = AcceptAsync(1);
        steps.Click += (_,_) => _ = AcceptAsync(2);
        pop.Present();

        async Task AcceptAsync(int mode)
        {
            if (!single.IsEnabled || ViewModel != vm || _isDisposed) return;
            if (mode == 2 && string.IsNullOrWhiteSpace(title.Text)) { title.Focus(FocusState.Programmatic); return; }
            pop.Busy = true;
            single.IsEnabled = separate.IsEnabled = steps.IsEnabled = false;
            try
            {
                var first = mode switch
                {
                    1 => (await vm.AddPastedTextItemsWithUndoAsync(text,500)).FirstOrDefault(),
                    2 => await vm.AddPastedGroupAsync(text,title.Text),
                    _ => await vm.AddItemAsync(text, vm.SelectedFilter == TodoFilter.Important,
                        vm.ContextDate, hasDueTime:false)
                };
                pop.Hide();
                if (first is not null && !_isDisposed)
                {
                    if (vm.VisibleItems.Contains(first)) TodoListView.ScrollIntoView(first);
                    else TaskResult.Show(TaskLabel("Todo.Status.Saved"),TaskLabel("Common.Open"),() => RevealSavedRow(first.Id));
                }
            }
            catch (Exception e)
            {
                pop.Busy = false;
                preview.Text = TaskLabel("Content.WriteFailed");
                single.IsEnabled = separate.IsEnabled = steps.IsEnabled = true;
                TaskError(e);
            }
        }
    }

    private Task ChooseOverdueAsync()
    {
        if (ViewModel is not { } vm) return Task.CompletedTask;
        var preview = vm.PreviewOverdue();
        if (preview.Count == 0) return Task.CompletedTask;
        var date = new CalendarDatePicker
        {
            Date = DateTimeOffset.Now, MinDate = new DateTimeOffset(DateTime.Today), HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var panel = new StackPanel { Spacing = 6, Width = 244 };
        var summary = new TextBlock { Text = TaskLabel("Todo.Overdue.Preview"), TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var picker = new ListView
        {
            ItemTemplate = (DataTemplate)Application.Current.Resources["DeskBoxChoiceTextTemplate"],
            SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 164,
            ItemsSource = preview.Select((r,i) => (object)$"{i + 1}. {r.Due.LocalDateTime.ToString(r.Timed ? "g" : "d")} · {r.Text}").ToArray()
        };
        picker.SelectAll();
        var commit = new Button { HorizontalAlignment = HorizontalAlignment.Stretch };
        void Update()
        {
            bool past = date.Date is { } d && d.LocalDateTime.Date == DateTime.Today &&
                picker.SelectedRanges.Any(range => preview.Skip(range.FirstIndex).Take((int)range.Length)
                    .Any(row => row.Timed && row.Due.LocalDateTime.TimeOfDay <= DateTime.Now.TimeOfDay));
            summary.Text = TaskLabel(past ? "Todo.Overdue.Past" : "Todo.Overdue.Preview");
            commit.IsEnabled = date.Date.HasValue && picker.SelectedItems.Count > 0;
            commit.Content = vm.Localization.Format("Todo.Overdue.Move", picker.SelectedItems.Count);
        }
        picker.SelectionChanged += (_, _) => Update();
        date.DateChanged += (_, _) => Update();
        panel.Children.Add(summary);
        panel.Children.Add(picker);
        panel.Children.Add(date);
        var popup = new ContentChoicePanel(RootGrid,panel,TaskLabel("Todo.Overdue.RescheduleToday"),TaskLabel("Common.Cancel"));
        commit.Click += async (_, _) =>
        {
            if (!commit.IsEnabled || date.Date is not { } target || _isDisposed || ViewModel != vm) return;
            commit.IsEnabled = false;
            var confirmed = picker.SelectedRanges.SelectMany(range => preview.Skip(range.FirstIndex).Take((int)range.Length)).ToArray();
            popup.Hide();
            try
            {
                if (await vm.RescheduleOverdueAsync(confirmed, target.LocalDateTime.Date) == 0 && !_isDisposed)
                    TaskResult.Show(TaskLabel("Content.Conflict"));
            }
            catch (Exception e) { TaskError(e); }
        };
        Update();
        popup.Present(commit);
        return Task.CompletedTask;
    }
}
