using System.Globalization;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;

namespace DeskBox.Controls.Todo;

internal sealed partial class TodoSchedulePresenter
{
    private Func<bool>? _commit;
    private Flyout? _flyout;

    internal static bool IsEditing(ScrollViewer host) =>
        host.Tag is TodoSchedulePresenter { _flyout: not null };

    internal static bool TryCommit(ScrollViewer host) =>
        host.Tag is not TodoSchedulePresenter presenter || presenter._commit?.Invoke() != false;

    internal static bool CancelEdit(ScrollViewer host)
    {
        if (host.Tag is not TodoSchedulePresenter { _flyout: not null } presenter) return false;
        presenter.FinishEdit();
        return true;
    }

    private void CloseMenu()
    {
        if (_flyout is not { } menu) return;
        _flyout = null;
        _commit = null;
        menu.Hide();
        _editorChanged?.Invoke();
    }

    private void FinishEdit()
    {
        CloseMenu();
        if (_host.Tag == this) _changed();
    }

    private void ShowMenu(Button anchor, StackPanel list, Control focus, Func<bool>? commit = null)
    {
        if (_host.Tag != this || _flyout is not null) return;
        var flyout = new Flyout
        {
            Content = list,
            ShouldConstrainToRootBounds = false,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
            {
                BasedOn = (Style)Application.Current.Resources[typeof(FlyoutPresenter)],
                Setters =
                {
                    new Setter(Control.PaddingProperty, new Thickness(5)),
                    new Setter(Control.CornerRadiusProperty, new CornerRadius(10)),
                    new Setter(FrameworkElement.RequestedThemeProperty, anchor.ActualTheme)
                }
            }
        };
        _flyout = flyout;
        _commit = commit;
        _editorChanged?.Invoke();
        list.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || ImeCompositionGuard.IsImeCompositionKeyEvent(args)) return;
            if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                FinishEdit();
            }
            else if (args.Key is VirtualKey.Up or VirtualKey.Down && list.XamlRoot is { } root &&
                Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Button current)
            {
                var options = list.Children.OfType<Button>().ToList();
                int index = options.IndexOf(current);
                if (index < 0) return;
                int step = args.Key == VirtualKey.Up ? -1 : 1;
                args.Handled = options[(index + step + options.Count) % options.Count].Focus(FocusState.Keyboard);
            }
        };
        flyout.Opened += (_, _) =>
        {
            if (_flyout != flyout) return;
            focus.Focus(FocusState.Programmatic);
            if (focus is TextBox field) field.SelectAll();
        };
        flyout.Closed += (_, _) =>
        {
            // A light dismiss must not apply unfinished numeric input or steal focus.
            if (_flyout != flyout) return;
            _flyout = null;
            _commit = null;
            _editorChanged?.Invoke();
        };
        flyout.ShowAt(anchor);
    }

    private static StackPanel Menu(double width = 218) => new() { Width = width, Spacing = 2 };

    private static Button Option(StackPanel list, string label, Action? action,
        bool selected = false, bool more = false)
    {
        var content = new Grid { ColumnSpacing = 6 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var icon = new FontIcon { Glyph = more ? "\uE76C" : "\uE73E", FontSize = 10 };
        Grid.SetColumn(icon, 1);
        content.Children.Add(icon);
        var button = new Button
        {
            Content = content, Height = 28, MinHeight = 0, Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(7), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        MarkOption(button, selected, more);
        AutomationProperties.SetName(button, label);
        if (action is not null) button.Click += (_, _) => action();
        list.Children.Add(button);
        return button;
    }

    private static void MarkOption(Button button, bool selected, bool more = false)
    {
        var content = (Grid)button.Content;
        content.Children[1].Opacity = selected || more ? 0.85 : 0;
        if (selected) button.ClearValue(FrameworkElement.StyleProperty);
        else button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
    }

    private static Grid CustomRow(StackPanel list)
    {
        var row = new Grid { Margin = new Thickness(4, 5, 3, 3), ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        list.Children.Add(row);
        return row;
    }

    private TextBox Field(Grid row, string text, string label, double width)
    {
        var field = new TextBox
        {
            Text = text, Width = width, Height = 28, MinWidth = 0, MinHeight = 0,
            FontSize = 12, Padding = new Thickness(6, 2, 4, 2), CornerRadius = new CornerRadius(7),
            VerticalContentAlignment = VerticalAlignment.Center, PlaceholderText = "–",
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        NameControl(field, label);
        field.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || ImeCompositionGuard.IsImeCompositionKeyEvent(args)) return;
            args.Handled = true;
            _commit?.Invoke();
        };
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return field;
    }

    private Button ApplyButton(Grid row)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE73E", FontSize = 10 },
            Width = 24, Height = 24, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(7), VerticalAlignment = VerticalAlignment.Center
        };
        NameControl(button, T("Common.Done"));
        button.Click += (_, _) => _commit?.Invoke();
        Grid.SetColumn(button, 2);
        row.Children.Add(button);
        return button;
    }

    private void ShowDate(Button anchor)
    {
        var value = _draft.Current;
        var date = value.Due ?? DateTimeOffset.Now.AddHours(1).ToLocalTime();
        var list = Menu(264);
        var calendar = new CalendarDatePicker
        {
            Date = date, MinWidth = 0, Height = 28, MinHeight = 0, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(7)
        };
        NameControl(calendar, T("Todo.Menu.DueDate"));
        // The two common choices are one click. More precise edits use the same date
        // and time controls regardless of whether the draft began with a vague phrase.
        Button? focus = null;
        if (value.Issue == ScheduleIssue.Choice && value.Due is { } first && value.Alternative is { } second)
        {
            foreach (var choice in new[] { first, second })
            {
                var option = Option(list, DateLabel(choice, value.Timed), () => ChangeDue(choice, value.Timed));
                focus ??= option;
            }
        }
        else if (value.Issue == ScheduleIssue.Vague)
        {
            foreach (int min in new[] { 15, 30, 60 })
            {
                var option = Option(list, string.Format(T("Todo.Schedule.Later"), min),
                    () => ChangeDue(DateTimeOffset.Now.AddMinutes(min).ToLocalTime(), true));
                focus ??= option;
            }
        }

        var custom = new StackPanel();
        var row = CustomRow(custom);
        row.Children.Add(calendar);
        bool allDay = value.Due.HasValue && !value.Timed && value.Issue == ScheduleIssue.None;
        var time = Field(row, allDay ? "" : date.ToString("HH:mm", CultureInfo.InvariantCulture),
            T("Todo.Due.Custom.Time"), 79);
        time.PlaceholderText = T("Todo.Schedule.AllDay");
        bool TryRead(DateTime? day, out DateTime local)
        {
            local = day?.Date ?? default;
            if (day is null) return false;
            if (string.IsNullOrWhiteSpace(time.Text)) return true;
            if (!TodoScheduleInput.TryTime(time.Text, out var clock)) return false;
            local += clock;
            return !TimeZoneInfo.Local.IsInvalidTime(local);
        }
        bool Commit(DateTime? day)
        {
            if (!TryRead(day, out var local)) return false;
            ChangeDue(new DateTimeOffset(local), !string.IsNullOrWhiteSpace(time.Text));
            return true;
        }

        if (focus is null)
        {
            foreach (int delta in new[] { 0, 1 })
            {
                DateTime day = _now.Date.AddDays(delta);
                Option(list, T(delta == 0 ? "Todo.Due.Today" : "Todo.Due.Tomorrow"),
                    () => Commit(day), value.Due?.Date == day);
            }
        }
        Option(list, T("Todo.Schedule.AllDay"), () =>
            ChangeDue(new DateTimeOffset(calendar.Date?.Date ?? date.Date), false), allDay);
        list.Children.Add(custom);
        var apply = ApplyButton(row);
        void Validate() => apply.IsEnabled = TryRead(calendar.Date?.Date, out _);
        time.TextChanged += (_, _) => Validate();
        calendar.DateChanged += (_, _) => Validate();
        Validate();
        ShowMenu(anchor, list, focus ?? (Control)time, () => Commit(calendar.Date?.Date));
    }

    private void ShowAlarm(Button anchor)
    {
        var value = _draft.Current;
        var list = Menu();
        if (value.ReminderPreview(_prefs, _loc) is { } preview)
            list.Children.Add(new TextBlock
            {
                Text = preview, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 4, 8, 5)
            });
        Button? focus = null;
        void Add(int? offset, string label)
        {
            bool selected = value.Offset == offset;
            var option = Option(list, label, () => ChangeReminder(offset), selected);
            if (selected) focus = option;
        }

        foreach (int min in TodoReminderOptions.SupportedOffsetMinutes)
        {
            string label = min switch
            {
                0 when !value.Timed && _prefs?.TodoReminderEnabled != false && _prefs?.TodoAllDayReminderEnabled != false =>
                    ReminderLabel(value with { Offset = 0 }, _prefs, _loc.CurrentCultureName),
                0 => T("Todo.Reminder.AtDueTime"),
                60 => T("Todo.Reminder.OneHourBefore"),
                1440 => T("Todo.Reminder.OneDayBefore"),
                _ => string.Format(T("Todo.Reminder.MinutesBefore"), min)
            };
            Add(min, label);
        }
        Add(null, T("Todo.Reminder.DefaultShort"));
        Add(TodoReminderOptions.ReminderOff, T("Todo.Reminder.Off"));
        Option(list, T("Content.Notifications"), async () =>
        {
            CloseMenu();
            try { await Launcher.LaunchUriAsync(new Uri("ms-settings:notifications")); }
            catch (Exception error) { App.Log($"[Todo] Notification settings unavailable hr=0x{error.HResult:X8}"); }
        }, false);
        string custom = focus is null ? value.Offset?.ToString(CultureInfo.InvariantCulture) ?? "" : "";
        var field = NumberRow(list, T("Todo.Schedule.Lead"), custom, 0,
            TodoReminderOptions.MaximumLeadMinutes, lead => ChangeReminder(lead), out var commit);
        ShowMenu(anchor, list, focus ?? (Control)field, commit);
    }

    private TextBox NumberRow(StackPanel list, string label, string initial, int min, int max,
        Action<int> save, out Func<bool> commit)
    {
        var row = CustomRow(list);
        string[] parts = label.Split("{0}", StringSplitOptions.None);
        var caption = new TextBlock
        {
            Text = parts[0].Trim(), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(5, 0, 0, 0)
        };
        string hint = label.Replace("{0}", "…", StringComparison.Ordinal);
        ToolTipService.SetToolTip(caption, hint);
        row.Children.Add(caption);
        var field = Field(row, initial, hint, 76);
        var apply = ApplyButton(row);
        if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var suffix = new TextBlock
            {
                Text = parts[1].Trim(), FontSize = 12, MaxWidth = 56,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(suffix, 2);
            Grid.SetColumn(apply, 3);
            row.Children.Add(suffix);
        }
        bool Read(out int number) => TodoScheduleInput.TryNumber(field.Text, min, max, out number);
        apply.IsEnabled = Read(out _);
        field.TextChanged += (_, _) => apply.IsEnabled = Read(out _);
        commit = () =>
        {
            if (!Read(out int number)) return false;
            save(number);
            return true;
        };
        return field;
    }

    private void ShowRepeat(Button anchor)
    {
        var value = _draft.Current;
        var list = Menu();
        Button? selected = null;
        foreach (string mode in TodoRecurrenceMode.SupportedModes)
        {
            bool active = value.Mode == mode && value.Interval < 2;
            bool weekly = mode == TodoRecurrenceMode.Weekly;
            var option = Option(list, T(TodoRecurrenceService.GetLocalizationKey(mode)), () =>
            {
                if (weekly) ShowWeekdays(list);
                else ChangeRepeat(mode);
            }, active, weekly);
            if (active) selected = option;
        }
        var field = NumberRow(list, T("Todo.Schedule.Interval"),
            value.Interval > 1 ? value.Interval.ToString(CultureInfo.InvariantCulture) : "",
            1, 365, interval => ChangeRepeat(TodoRecurrenceMode.Daily, interval), out var commit);
        ShowMenu(anchor, list, selected ?? (Control)field, commit);
    }

    private void ShowWeekdays(StackPanel list)
    {
        var current = _draft.Current;
        if (current.Due is not { } date) return;
        int mask = current.Mask != 0 ? current.Mask : 1 << (int)date.DayOfWeek;
        list.Children.Clear();
        var header = CustomRow(list);
        header.Children.Add(new TextBlock
        {
            Text = T("Todo.Recurrence.Weekly"), FontSize = 12,
            Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        });
        var apply = ApplyButton(header);
        _commit = () =>
        {
            if (mask == 0) return false;
            ChangeRepeat(TodoRecurrenceMode.Weekly, mask: mask);
            return true;
        };
        var format = CultureInfo.CurrentCulture.DateTimeFormat;
        Button? firstSelected = null;
        for (int i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)format.FirstDayOfWeek + i) % 7);
            int bit = 1 << (int)day;
            bool selected = (mask & bit) != 0;
            var option = Option(list, format.GetDayName(day), null, selected);
            option.Click += (_, _) =>
            {
                mask ^= bit;
                MarkOption(option, (mask & bit) != 0);
                apply.IsEnabled = mask != 0;
            };
            if (selected) firstSelected ??= option;
        }
        firstSelected?.Focus(FocusState.Programmatic);
    }
}
