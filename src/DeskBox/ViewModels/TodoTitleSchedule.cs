using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.ViewModels;

// One session per title editor. A delayed auto-save can materialize a new item
// while the user is still typing its title, so membership in Items isn't enough.
internal sealed class TodoTitleSchedule
{
    private TodoSchedule? _ignored;
    private TodoSchedule? _original;

    internal TodoTitleSchedule(TodoItemViewModel item, bool creating, TodoScheduleDraft? draft = null)
    {
        Item = item;
        Creating = creating;
        Draft = draft ?? new();
        OriginalTitle = item.Text;
    }

    internal TodoItemViewModel Item { get; }
    internal TodoScheduleDraft Draft { get; }
    internal bool Creating { get; }
    internal bool HadSchedule { get; set; }
    internal string OriginalTitle { get; }
    internal bool IsUnresolved => Creating && Draft.Current.Issue != ScheduleIssue.None;

    private static TodoSchedule Identity(TodoSchedule schedule) =>
        schedule with { Title = "", Source = "" };

    internal void Update(string? title, DateTimeOffset now, TodoSettingsSlice? prefs)
    {
        if (!Creating && _original is null)
            _original = Identity(TodoNaturalDateParser.Parse(OriginalTitle, now, prefs,
                existingDue: Item.DueDate, existingTimed: Item.HasDueTime));
        Draft.Update(title, now, prefs, Creating ? null : Item.DueDate, !Creating && Item.HasDueTime);
        if (_ignored != Identity(Draft.Current)) _ignored = null;
    }

    internal void Dismiss() => _ignored = Identity(Draft.Current);

    internal TodoSchedule? Suggestion
    {
        get
        {
            var value = Draft.Current;
            if (Creating || !value.Visible || value.Source == OriginalTitle.Trim() ||
                Identity(value) == _original || Identity(value) == _ignored)
                return null;

            // A new time by itself does not opt out of an existing lead or series.
            var rule = Item.Recurrence;
            if (rule is not null && value.Mode == TodoRecurrenceMode.None)
                value = value with { Mode = rule.Mode, Interval = rule.IntervalDays, Mask = rule.WeekdayMask };
            if (value.Offset is null) value = value with { Offset = Item.ReminderOffsetMinutes };

            if (value.Issue == ScheduleIssue.None && value.Due == Item.DueDate &&
                value.Timed == Item.HasDueTime && value.Offset == Item.ReminderOffsetMinutes &&
                value.Mode == Item.RecurrenceMode && value.Mask == (rule?.WeekdayMask ?? 0) &&
                value.Interval == (rule?.IntervalDays ?? 0))
                return null;
            // Rescheduling a named task should not leave a trailing “改到” in its title.
            if (OriginalTitle.Length > 0 && value.Title.StartsWith(OriginalTitle, StringComparison.Ordinal))
            {
                string tail = value.Title[OriginalTitle.Length..].Trim(' ', ',', '，', ':', '：').ToLowerInvariant();
                if (tail is "调整到" or "调整为" or "改到" or "改成" or "改为" or "推迟到" or
                    "調整到" or "調整為" or "改為" or "延到" or "移到" or "move to" or "rescheduled to")
                    value = value with { Title = OriginalTitle };
            }
            return value;
        }
    }

    internal void UpdateSourceNote(TodoSchedule value)
    {
        if (Item.Notes.Length != 0 || !value.Due.HasValue || value.Title == value.Source) return;
        Item.Item.Notes = value.Source;
        Item.RefreshDetailProperties();
    }
}
