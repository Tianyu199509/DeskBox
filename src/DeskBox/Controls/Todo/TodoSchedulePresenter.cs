using System.Globalization;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.System;

namespace DeskBox.Controls.Todo;

internal enum TodoSchedulePart { All, Quick, Date, Reminder, Repeat, Suggestion }

internal sealed partial class TodoSchedulePresenter
{
    private readonly ScrollViewer _host;
    private readonly Action? _editorChanged;
    private readonly object _key;
    private readonly List<Button> _chips = [];
    private readonly TodoScheduleDraft _draft;
    private readonly LocalizationService _loc;
    private readonly TodoSettingsSlice? _prefs;
    private readonly Action _changed;
    private readonly Panel _row;
    private readonly bool _compact;
    private readonly DateTimeOffset _now = DateTimeOffset.Now;

    private TodoSchedulePresenter(ScrollViewer host, TodoScheduleDraft draft, LocalizationService loc,
        TodoSettingsSlice? prefs, Action changed, Action? editorChanged, object key, TodoSchedulePart part)
    {
        _compact = part != TodoSchedulePart.All;
        _row = part == TodoSchedulePart.Quick
            ? new OrganizationWrapPanel { HorizontalSpacing = 5, VerticalSpacing = 4 }
            : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        _host = host;
        _editorChanged = editorChanged;
        _key = key;
        _draft = draft;
        _loc = loc;
        _prefs = prefs;
        _changed = changed;
    }

    internal static void Update(ScrollViewer? host, TodoScheduleDraft? draft, LocalizationService loc,
        TodoSettingsSlice? prefs, Action changed, TodoSchedulePart part = TodoSchedulePart.All,
        Action? editorChanged = null)
    {
        if (host is null) return;
        var previous = host.Tag as TodoSchedulePresenter;
        if (draft is null || (!draft.Current.Visible && !draft.CanChooseDate) ||
            (part is TodoSchedulePart.Reminder or TodoSchedulePart.Repeat &&
             (draft.Current.Due is null || draft.Current.Issue != ScheduleIssue.None)))
        {
            previous?.CloseMenu();
            host.Visibility = Visibility.Collapsed;
            host.Content = null;
            host.Tag = null;
            return;
        }

        var schedule = draft.Current;
        var key = (part, draft, schedule with { Source = "", Title = "" },
            schedule.IsPast(DateTimeOffset.Now, prefs), prefs?.TodoReminderEnabled, prefs?.TodoAllDayReminderEnabled,
            prefs?.TodoDefaultReminderOffsetMinutes, prefs?.TodoAllDayReminderTimeMinutes, loc.CurrentCultureName);
        if (previous is not null && key.Equals(previous._key)) return;
        previous?.CloseMenu();
        var presenter = new TodoSchedulePresenter(host, draft, loc, prefs, changed, editorChanged, key, part);
        presenter.Build(schedule, part);
        host.Tag = presenter;
        if (part is TodoSchedulePart.All or TodoSchedulePart.Quick) host.Content = presenter._row;
        else
        {
            var chip = presenter._row.Children[0];
            presenter._row.Children.Clear();
            host.Content = chip;
        }
        host.Visibility = Visibility.Visible;
        if (previous is null && schedule.Visible && editorChanged is null) Emphasize(host);
    }

    private static void Emphasize(FrameworkElement host)
    {
        if (!host.IsLoaded || !WindowsCompatibilityService.ShouldAnimate) return;
        var visual = ElementCompositionPreview.GetElementVisual(host);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0.55f);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(160);
        visual.StartAnimation("Opacity", fade);
    }

    internal static bool FocusChoice(ScrollViewer? host)
    {
        if (host?.Tag is not TodoSchedulePresenter presenter || presenter._chips.Count == 0) return false;
        var first = presenter._chips[0];
        if (presenter._draft.Current.Issue != ScheduleIssue.None)
        {
            presenter.ShowDate(first);
            return true;
        }
        return first.Focus(FocusState.Keyboard);
    }

    private string T(string key) => _loc.T(key);

    private void Build(TodoSchedule value, TodoSchedulePart part)
    {
        if (value.Issue != ScheduleIssue.None || value.Due is not { } due)
        {
            DueChip(T("Todo.Schedule.Choose"), removable: value.Issue != ScheduleIssue.None && part != TodoSchedulePart.Suggestion);
            return;
        }

        bool past = value.IsPast(_now, _prefs);
        if (part is TodoSchedulePart.All or TodoSchedulePart.Quick or TodoSchedulePart.Date or TodoSchedulePart.Suggestion)
        {
            string label = _compact ? CompactDate(due, value.Timed) : DateLabel(due, value.Timed);
            if (part == TodoSchedulePart.Suggestion)
            {
                if (value.Offset is not null) label += " · " + ReminderLabel(value, _prefs, _loc.CurrentCultureName);
                if (value.Recurrence is { } recurrence) label += " · " + TodoRecurrenceService.Describe(recurrence, T);
            }
            DueChip(past ? $"{label} · {T("Todo.Schedule.Past")}" : label, removable: part != TodoSchedulePart.Suggestion);
        }
        if (part is TodoSchedulePart.All or TodoSchedulePart.Quick or TodoSchedulePart.Reminder)
        {
            bool disabled = _prefs?.TodoReminderEnabled == false ||
                (!value.Timed && _prefs?.TodoAllDayReminderEnabled == false);
            string reminder = ReminderLabel(value, _prefs, _loc.CurrentCultureName);
            // The compact row needs the effective time. Preserve the source of
            // an inherited reminder in the tooltip and its accessible name.
            string caption = part == TodoSchedulePart.Quick && value.Timed && value.Offset is null && !disabled
                ? ReminderLabel(value, _prefs, _loc.CurrentCultureName, includeSource: false)
                : reminder;
            Chip("\uE916", caption, ShowAlarm, clearKey: disabled || value.Offset == TodoReminderOptions.ReminderOff
                ? null : "Todo.Reminder.Off", clear: () => ChangeReminder(TodoReminderOptions.ReminderOff),
                accessibleLabel: $"{T("Todo.Menu.Reminder")} · {reminder}");
        }
        if (part is TodoSchedulePart.All or TodoSchedulePart.Quick or TodoSchedulePart.Repeat)
        {
            string repeat = value.Recurrence is { } rule
                ? TodoRecurrenceService.Describe(rule, T) : T("Todo.Menu.Recurrence");
            if (_compact && value.Mask != 0 && _loc.IsChinese)
            {
                string days = string.Concat(Enumerable.Range(1, 7)
                    .Where(i => (value.Mask & (1 << (i % 7))) != 0)
                    .Select(i => "日一二三四五六"[i % 7]));
                repeat = (_loc.IsTraditionalChinese ? "週" : "周") + days;
            }
            Chip("\uE8EE", repeat, ShowRepeat,
                clearKey: value.Recurrence is null ? null : "Todo.Recurrence.None",
                clear: () => ChangeRepeat(TodoRecurrenceMode.None));
        }
    }

    internal static string ReminderLabel(TodoSchedule value, TodoSettingsSlice? prefs, string cultureName, bool includeSource = true)
    {
        string Text(string key) => LocalizationService.TranslateForCulture(cultureName, key);
        if (value.Offset == TodoReminderOptions.ReminderOff) return Text("Todo.Reminder.Off");
        if (prefs?.TodoReminderEnabled == false || !value.Timed && prefs?.TodoAllDayReminderEnabled == false)
            return Text("Todo.Schedule.Disabled");

        if (!value.Timed && value.Due is { } date)
        {
            // Settings.* strings are filtered out of the resident search process.
            // Use the scheduler's local trigger, including leads that cross midnight.
            int minutes = Math.Clamp(prefs?.TodoAllDayReminderTimeMinutes ?? 540, 0, 1439);
            var when = TodoReminderService.ComputeAllDayReminderAt(date, minutes, value.Offset, out _).ToLocalTime();
            var culture = LocalizationService.GetGregorianCulture(cultureName);
            string clock = when.ToString(culture.DateTimeFormat.ShortTimePattern.Contains('H') ? "HH:mm" : "t", culture);
            if (when.Date != date.ToLocalTime().Date)
                clock = $"{when.ToString("d", culture)} {clock}";
            return LocalizationService.FormatForCulture(cultureName, "Todo.Reminder.AtClock", clock);
        }
        int effective = value.Offset ?? prefs?.TodoDefaultReminderOffsetMinutes ?? 5;
        string label = effective switch
        {
            0 => Text("Todo.Reminder.AtDueTime"),
            60 => Text("Todo.Reminder.OneHourBefore"),
            1440 => Text("Todo.Reminder.OneDayBefore"),
            _ => string.Format(Text("Todo.Reminder.MinutesBefore"), effective)
        };
        return value.Offset.HasValue || !includeSource ? label : string.Format(Text("Todo.Reminder.Default"), label);
    }

    private string CompactDate(DateTimeOffset date, bool timed)
    {
        var culture = LocalizationService.GetGregorianCulture(_loc.CurrentCultureName);
        var format = culture.DateTimeFormat;
        string day = (date.Date - _now.Date).Days switch
        {
            0 => T("Todo.Due.Today"),
            1 => T("Todo.Due.Tomorrow"),
            >= 2 and <= 6 => format.GetAbbreviatedDayName(date.DayOfWeek),
            _ when date.Year == _now.Year => date.ToString(
                format.ShortDatePattern.IndexOf('M') < format.ShortDatePattern.IndexOf('d') ? "M/d" : "d/M", culture),
            _ => date.ToString("d", culture)
        };
        return timed ? $"{day} {date.ToString("t", culture)}" : day;
    }

    private string DateLabel(DateTimeOffset date, bool timed)
    {
        string day = date.Date == _now.Date ? T("Todo.Due.Today") :
            date.Date == _now.Date.AddDays(1) ? T("Todo.Due.Tomorrow") : date.ToString("d");
        return timed ? $"{day} {date:t}" : day;
    }

    private void Chip(string glyph, string label, Action<Button> open, string? clearKey = null,
        Action? clear = null, string? accessibleLabel = null)
    {
        bool removable = clearKey is not null && clear is not null;
        var content = new Grid { ColumnSpacing = _compact ? 3 : 5 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(new FontIcon
        {
            Glyph = "\uE70D", FontSize = 8, Opacity = 0.68,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 1, 1, 0)
        });
        Grid.SetColumn((FrameworkElement)content.Children[1], 1);
        Grid.SetColumn((FrameworkElement)content.Children[2], 2);
        var button = new Button
        {
            Content = content, Height = 28, MinHeight = 0,
            Padding = _compact ? new Thickness(7, 0, removable ? 4 : 7, 0)
                : new Thickness(9, 0, removable ? 6 : 9, 0),
            BorderThickness = removable ? new Thickness(1, 1, 0, 1) : new Thickness(1),
            CornerRadius = removable ? new CornerRadius(8, 0, 0, 8) : new CornerRadius(8)
        };
        NameControl(button, accessibleLabel ?? label);
        button.Click += (_, _) => open(button);
        _chips.Add(button);
        button.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Down)
            {
                e.Handled = true;
                open(button);
                return;
            }
            if (e.Key == VirtualKey.Delete && removable)
            {
                e.Handled = true;
                clear!();
                return;
            }
            int delta = e.Key switch { VirtualKey.Left => -1, VirtualKey.Right => 1, _ => 0 };
            if (delta == 0) return;
            int next = _chips.IndexOf(button) + delta;
            if (next >= 0 && next < _chips.Count) e.Handled = _chips[next].Focus(FocusState.Keyboard);
        };

        if (removable)
        {
            // Siblings keep the dismiss target out of the edit button's click route.
            var group = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            group.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 9, Opacity = 0.78 },
                Height = 28, Width = 24, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(0, 8, 8, 0)
            };
            NameControl(remove, T(clearKey!));
            remove.Click += (_, _) => clear!();
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(remove, 1);
            group.Children.Add(button);
            group.Children.Add(remove);
            _row.Children.Add(group);
        }
        else _row.Children.Add(button);
    }

    private static void NameControl(FrameworkElement element, string label)
    {
        AutomationProperties.SetName(element, label);
        ToolTipService.SetToolTip(element, label);
    }

    private void DueChip(string label, bool removable)
    {
        Chip("\uE787", label, ShowDate, clearKey: removable ? "Todo.Due.Clear" : null,
            clear: () => ChangeDue(null, false));
    }

    private void ChangeDue(DateTimeOffset? date, bool timed)
    {
        _draft.SetDue(date, timed);
        FinishEdit();
    }

    private void ChangeReminder(int? offset)
    {
        _draft.SetReminder(offset);
        FinishEdit();
    }

    private void ChangeRepeat(string mode, int interval = 0, int mask = 0)
    {
        _draft.SetRecurrence(mode, interval, mask);
        FinishEdit();
    }
}
