using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeskBox.Controls.Todo;

internal sealed class TodoSchedulePresenter
{
    private readonly TodoScheduleDraft _draft;
    private readonly LocalizationService _loc;
    private readonly TodoSettingsSlice? _prefs;
    private readonly Action _changed;
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private readonly DateTimeOffset _now = DateTimeOffset.Now;

    private TodoSchedulePresenter(TodoScheduleDraft draft, LocalizationService loc,
        TodoSettingsSlice? prefs, Action changed)
    {
        _draft = draft;
        _loc = loc;
        _prefs = prefs;
        _changed = changed;
    }

    internal static void Update(ScrollViewer? host, TodoScheduleDraft? draft, LocalizationService loc,
        TodoSettingsSlice? prefs, Action changed, bool native = false)
    {
        if (host is null) return;
        if (draft?.Current.Visible != true)
        {
            host.Visibility = Visibility.Collapsed;
            host.Content = null;
            host.Tag = null;
            return;
        }

        var schedule = draft.Current;
        var key = (draft, schedule with { Source = "", Title = "" },
            schedule.IsPast(DateTimeOffset.Now, prefs), prefs?.TodoReminderEnabled, prefs?.TodoAllDayReminderEnabled);
        if (key.Equals(host.Tag)) return;
        var presenter = new TodoSchedulePresenter(draft, loc, prefs, changed);
        presenter.Build(schedule, native);
        host.Tag = key;
        host.Content = presenter._row;
        host.Visibility = Visibility.Visible;
    }

    internal static bool FocusChoice(ScrollViewer? host)
    {
        if (host?.Content is not StackPanel { Children.Count: > 0 } row ||
            row.Children[0] is not Button first) return false;
        return first.Focus(FocusState.Keyboard);
    }

    private string T(string key) => _loc.T(key);

    private void Build(TodoSchedule value, bool native)
    {
        if (value.Issue != ScheduleIssue.None)
        {
            if (value.Issue == ScheduleIssue.Choice && value.Due is { } first && value.Alternative is { } second)
            {
                foreach (var choice in new[] { first, second })
                    Chip("\uE823", DateLabel(choice, value.Timed), () => ChangeDue(choice, value.Timed));
            }
            else if (value.Issue == ScheduleIssue.Vague)
            {
                foreach (int min in new[] { 15, 30, 60 })
                    Chip("\uE823", string.Format(T("Todo.Schedule.Later"), min),
                        () => ChangeDue(DateTimeOffset.Now.AddMinutes(min).ToLocalTime(), true));
            }
            DueChip(T("Todo.Schedule.Choose"));
            return;
        }

        if (value.Due is not { } due) return;
        if (!native) DueChip(DateLabel(due, value.Timed));
        bool disabled = _prefs?.TodoReminderEnabled == false ||
            !value.Timed && _prefs?.TodoAllDayReminderEnabled == false;
        string reminder = value.Offset == TodoReminderOptions.ReminderOff ? T("Todo.Reminder.Off")
            : disabled ? T("Todo.Schedule.Disabled")
            : ReminderLabel(value.Offset, value.Timed);
        var alarmButton = Chip("\uE916", reminder);
        alarmButton.Click += (_, _) => ShowAlarm(alarmButton);
        if (!native)
        {
            string repeat = value.Recurrence is { } rule
                ? TodoRecurrenceService.Describe(rule, T) : T("Todo.Menu.Recurrence");
            var button = Chip("\uE8EE", repeat);
            button.Click += (_, _) => ShowRepeat(button);
        }
        if (value.IsPast(_now, _prefs)) DueChip(T("Todo.Schedule.Past"));
    }

    private string ReminderLabel(int? offset, bool timed)
    {
        if (!timed)
        {
            int min = _prefs?.TodoAllDayReminderTimeMinutes ?? 540;
            var when = _now.Date.AddMinutes(Math.Clamp(min, 0, 1439) - (offset ?? 0));
            return $"{T("Settings.Todo.AllDayReminder.ShortPrefix")} {when:t}";
        }
        int effective = offset ?? _prefs?.TodoDefaultReminderOffsetMinutes ?? 5;
        string label = effective == 0 ? T("Todo.Reminder.AtDueTime")
            : string.Format(T("Todo.Reminder.MinutesBefore"), effective);
        return offset.HasValue ? label : string.Format(T("Todo.Reminder.Default"), label);
    }

    private string DateLabel(DateTimeOffset date, bool timed)
    {
        string day = date.Date == _now.Date ? T("Todo.Due.Today") :
            date.Date == _now.Date.AddDays(1) ? T("Todo.Due.Tomorrow") : date.ToString("d");
        return timed ? $"{day} {date:t}" : day;
    }

    private Button Chip(string glyph, string label, Action? clicked = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var button = new Button
        {
            Content = content, Height = 28, MinHeight = 0, Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(8)
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        if (clicked is not null) button.Click += (_, _) => clicked();
        button.PreviewKeyDown += (_, e) =>
        {
            int delta = e.Key switch
            {
                Windows.System.VirtualKey.Left => -1,
                Windows.System.VirtualKey.Right => 1,
                _ => 0
            };
            if (delta == 0) return;
            int next = _row.Children.IndexOf(button) + delta;
            if (next >= 0 && next < _row.Children.Count && _row.Children[next] is Button target)
                e.Handled = target.Focus(FocusState.Keyboard);
        };
        _row.Children.Add(button);
        return button;
    }

    private void DueChip(string label)
    {
        var button = Chip("\uE787", label);
        button.Click += (_, _) => ShowDate(button);
    }

    private void ChangeDue(DateTimeOffset? date, bool timed)
    {
        _draft.SetDue(date, timed);
        _changed();
    }

    private static Flyout Panel(out StackPanel panel)
    {
        panel = new StackPanel { Spacing = 8, MinWidth = 225 };
        return new Flyout { Content = panel, ShouldConstrainToRootBounds = false };
    }

    private static Button AddCommand(StackPanel panel, Flyout flyout, string label, Action save)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += (_, _) =>
        {
            flyout.Hide();
            save();
        };
        panel.Children.Add(button);
        return button;
    }

    private void ShowDate(Button sender)
    {
        var value = _draft.Current;
        var date = value.Due ?? DateTimeOffset.Now.AddHours(1).ToLocalTime();
        var flyout = Panel(out var panel);
        var calendar = new CalendarDatePicker { Date = date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var includeTime = new CheckBox
        {
            Content = T("Todo.Due.IncludeTime"), IsChecked = value.Timed || value.Issue != ScheduleIssue.None
        };
        var time = new TimePicker { Time = date.TimeOfDay, IsEnabled = includeTime.IsChecked == true };
        AutomationProperties.SetName(calendar, T("Todo.Menu.DueDate"));
        AutomationProperties.SetName(time, T("Todo.Due.Custom.Time"));
        panel.Children.Add(calendar);
        panel.Children.Add(includeTime);
        panel.Children.Add(time);
        var apply = AddCommand(panel, flyout, T("Common.Save"), () =>
        {
            bool timed = includeTime.IsChecked == true;
            var local = calendar.Date!.Value.Date + (timed ? time.Time : TimeSpan.Zero);
            ChangeDue(new DateTimeOffset(local), timed);
        });
        void Validate()
        {
            time.IsEnabled = includeTime.IsChecked == true;
            apply.IsEnabled = calendar.Date is { } day &&
                (!time.IsEnabled || !TimeZoneInfo.Local.IsInvalidTime(day.Date + time.Time));
        }
        includeTime.Click += (_, _) => Validate();
        calendar.DateChanged += (_, _) => Validate();
        time.TimeChanged += (_, _) => Validate();
        Validate();
        AddCommand(panel, flyout, T("Todo.Due.Clear"), () => ChangeDue(null, false));
        flyout.ShowAt(sender);
    }

    private void ShowAlarm(Button sender)
    {
        var flyout = Panel(out var panel);
        void Set(int? min)
        {
            _draft.SetReminder(min);
            _changed();
        }
        var minutes = new NumberBox
        {
            Header = T("Todo.Schedule.Lead"), Minimum = 0, Maximum = TodoReminderOptions.MaximumLeadMinutes,
            Value = Math.Max(0, _draft.Current.Offset ?? _prefs?.TodoDefaultReminderOffsetMinutes ?? 5),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        panel.Children.Add(minutes);
        var apply = AddCommand(panel, flyout, T("Common.Save"), () => Set((int)minutes.Value));
        minutes.ValueChanged += (_, _) => apply.IsEnabled =
            double.IsFinite(minutes.Value) && minutes.Value == Math.Floor(minutes.Value);
        AddCommand(panel, flyout, T("Todo.Reminder.AtDueTime"), () => Set(0));
        AddCommand(panel, flyout, T("Todo.Reminder.DefaultShort"), () => Set(null));
        AddCommand(panel, flyout, T("Todo.Reminder.Off"), () => Set(TodoReminderOptions.ReminderOff));
        flyout.ShowAt(sender);
    }

    private void ShowRepeat(Button sender)
    {
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach (string mode in TodoRecurrenceMode.SupportedModes)
        {
            var item = new MenuFlyoutItem { Text = T(TodoRecurrenceService.GetLocalizationKey(mode)) };
            item.Click += (_, _) =>
            {
                _draft.SetRecurrence(mode);
                _changed();
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(sender);
    }
}
