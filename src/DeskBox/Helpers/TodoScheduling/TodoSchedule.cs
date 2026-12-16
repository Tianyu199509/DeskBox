using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Helpers;

internal enum ScheduleIssue { None, Choice, Vague, Conflict, Invalid }

internal sealed record TodoSchedule(string Source, string Title)
{
    internal DateTimeOffset? Due { get; init; }
    internal bool Timed { get; init; }
    internal int? Offset { get; init; }
    internal string Mode { get; init; } = TodoRecurrenceMode.None;
    internal int Interval { get; init; }
    internal int Mask { get; init; }
    internal bool Intent { get; init; }
    internal ScheduleIssue Issue { get; init; }
    internal DateTimeOffset? Alternative { get; init; }
    internal string? RelativePhrase { get; init; }
    internal bool Visible => Due.HasValue || Issue != ScheduleIssue.None;
    internal bool CanSave => Title.Length != 0 && Issue == ScheduleIssue.None;
    internal bool ShouldLatch => Intent && Visible;

    internal TodoRecurrence? Recurrence => TodoRecurrence.Normalize(new TodoRecurrence
    {
        Mode = Mode, IntervalDays = Interval, WeekdayMask = Mask, AnchorDueDate = Due
    }, Due);

    internal bool IsPast(DateTimeOffset now, TodoSettingsSlice? prefs)
    {
        if (Due is not { } date) return false;
        if (!Timed)
        {
            if (Offset == TodoReminderOptions.ReminderOff || prefs?.TodoAllDayReminderEnabled == false)
                return date.Date < now.Date;
            int minute = Math.Clamp(prefs?.TodoAllDayReminderTimeMinutes ?? 540, 0, 1439);
            return date.Date.AddMinutes(minute - Math.Max(0, Offset ?? 0)) <= now.DateTime;
        }
        int lead = Offset ?? prefs?.TodoDefaultReminderOffsetMinutes ?? 0;
        return date.AddMinutes(-Math.Max(0, lead)) <= now;
    }

    internal void ApplyTo(TodoItem item)
    {
        if (Due is not { } due) return;
        item.Text = Title;
        if (Title != Source) item.Notes = Source;
        item.DueDate = Timed ? due : TodoWidgetStore.NormalizeAllDayDueDate(due);
        item.HasDueTime = Timed;
        item.ReminderOffsetMinutes = TodoReminderOptions.NormalizeOffsetMinutes(Offset);
        item.Recurrence = Recurrence;
        item.RecurrenceSeriesId = item.Recurrence is null ? null : Guid.NewGuid().ToString("N");
    }
}

// Kept only for the lifetime of a composer or its in-memory search draft.
// Manual edits are independent so changing one chip does not freeze the others.
internal sealed class TodoScheduleDraft
{
    private TodoSchedule _parsed = new("", "");
    private bool _manualDue;
    private bool _manualReminder;
    private bool _manualRecurrence;
    private DateTimeOffset? _due;
    private bool _timed;
    private int? _offset;
    private string _mode = TodoRecurrenceMode.None;
    private DateTimeOffset _anchor;
    internal TodoSchedule Current { get; private set; } = new("", "");

    internal TodoScheduleDraft Snapshot() => (TodoScheduleDraft)MemberwiseClone();

    internal void Update(string? input, DateTimeOffset now, TodoSettingsSlice? prefs = null)
    {
        string source = input?.Trim() ?? "";
        if (source == _parsed.Source) return;
        var parsed = TodoNaturalDateParser.Parse(source, now, prefs);
        if (parsed.RelativePhrase is not null && parsed.RelativePhrase == _parsed.RelativePhrase)
        {
            parsed = parsed with { Due = _anchor };
        }
        else if (parsed.RelativePhrase is not null && parsed.Due is { } due)
        {
            _anchor = due;
        }
        if (source.Length == 0 && _due is null)
        {
            _manualDue = _manualReminder = _manualRecurrence = false;
        }
        _parsed = parsed;
        Refresh();
    }

    internal void SetDue(DateTimeOffset? due, bool timed)
    {
        _manualDue = true;
        _due = due;
        _timed = timed && due.HasValue;
        Refresh();
    }

    internal void SetReminder(int? offset)
    {
        _manualReminder = true;
        _offset = TodoReminderOptions.NormalizeOffsetMinutes(offset);
        Refresh();
    }

    internal void SetRecurrence(string? mode)
    {
        _manualRecurrence = true;
        _mode = TodoRecurrenceMode.Normalize(mode);
        Refresh();
    }

    private void Refresh()
    {
        var result = _parsed;
        if (_manualDue)
        {
            result = result with
            {
                Due = _due, Timed = _timed, Issue = ScheduleIssue.None, Alternative = null
            };
        }
        if (_manualReminder) result = result with { Offset = _offset };
        if (_manualRecurrence) result = result with { Mode = _mode, Mask = 0, Interval = 0 };
        Current = result.Due is null && result.Issue == ScheduleIssue.None
            ? new(result.Source, result.Source) : result;
    }
}
