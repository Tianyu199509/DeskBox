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

    internal DateTimeOffset? ReminderInstant(TodoSettingsSlice? settings)
    {
        if (Due is not { } date || settings?.TodoReminderEnabled == false ||
            TodoReminderOptions.IsReminderOff(Offset)) return null;
        if (!Timed)
        {
            if (settings?.TodoAllDayReminderEnabled == false) return null;
            return TodoReminderService.ComputeAllDayReminderAt(date,
                SettingsService.NormalizeTodoAllDayReminderTimeMinutes(settings?.TodoAllDayReminderTimeMinutes ?? 540),
                Offset, out _);
        }
        int lead = TodoReminderOptions.NormalizeOffsetMinutes(Offset) ??
            SettingsService.NormalizeTodoReminderOffsetMinutes(settings?.TodoDefaultReminderOffsetMinutes ?? 5);
        return TodoReminderOptions.IsReminderOff(lead) ? null : date.AddMinutes(-lead).ToLocalTime();
    }

    internal string? ReminderPreview(TodoSettingsSlice? settings, LocalizationService loc)
    {
        if (ReminderInstant(settings) is not { } instant) return null;
        var local = instant.ToLocalTime();
        var culture = LocalizationService.GetGregorianCulture(loc.CurrentCultureName);
        return loc.Format("Content.EffectiveReminder", local.ToString(local.Date == Due?.LocalDateTime.Date ? "t" : "g", culture));
    }

    internal bool IsPast(DateTimeOffset now, TodoSettingsSlice? prefs)
    {
        if (Due is not { } date) return false;
        if (!Timed)
        {
            if (Offset == TodoReminderOptions.ReminderOff || prefs?.TodoAllDayReminderEnabled == false)
                return date.Date < now.Date;
            int minute = Math.Clamp(prefs?.TodoAllDayReminderTimeMinutes ?? 540, 0, 1439);
            return TodoReminderService.ComputeAllDayReminderAt(date, minute, Offset, out _) <= now;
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
    private int _interval;
    private int _mask;
    private DateTimeOffset _anchor;
    private bool _recognitionEnabled = true;
    internal TodoSchedule Current { get; private set; } = new("", "");

    internal bool CanChooseDate => _manualDue && !_due.HasValue && Current.Source.Length > 0;

    internal TodoScheduleDraft Snapshot() => (TodoScheduleDraft)MemberwiseClone();

    internal void Update(string? input, DateTimeOffset now, TodoSettingsSlice? prefs = null,
        DateTimeOffset? existingDue = null, bool existingTimed = false)
    {
        string source = input?.Trim() ?? "";
        bool enabled = prefs?.TodoRecognizeTime != false;
        if (source == _parsed.Source && _recognitionEnabled == enabled) return;
        _recognitionEnabled = enabled;
        var parsed = TodoNaturalDateParser.Parse(source, now, prefs,
            existingDue: existingDue, existingTimed: existingTimed);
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
        if (!due.HasValue)
        {
            // A removed date must not re-arm an old alarm or series when a new date is added.
            _manualReminder = _manualRecurrence = true;
            _offset = TodoReminderOptions.ReminderOff;
            _mode = TodoRecurrenceMode.None;
            _interval = _mask = 0;
        }
        Refresh();
    }

    internal void SetReminder(int? offset)
    {
        _manualReminder = true;
        _offset = TodoReminderOptions.NormalizeOffsetMinutes(offset);
        Refresh();
    }

    internal void SetRecurrence(string? mode, int interval = 0, int mask = 0)
    {
        _manualRecurrence = true;
        _mode = TodoRecurrenceMode.Normalize(mode);
        _interval = _mode == TodoRecurrenceMode.Daily && interval is >= 2 and <= 365 ? interval : 0;
        _mask = _mode == TodoRecurrenceMode.Weekly ? mask & 127 : 0;
        int allowedDays = _mode == TodoRecurrenceMode.Weekdays ? 0b0111110 : _mask;
        if (allowedDays != 0 && Current.Due is { } date && (allowedDays & (1 << (int)date.DayOfWeek)) == 0)
        {
            // Start a newly chosen series on its first selected local weekday.
            DateTime first = date.LocalDateTime;
            do { first = first.AddDays(1); }
            while ((allowedDays & (1 << (int)first.DayOfWeek)) == 0);
            SetDue(new DateTimeOffset(first), Current.Timed);
            return;
        }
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
        if (_manualRecurrence) result = result with { Mode = _mode, Mask = _mask, Interval = _interval };
        Current = result.Due is null && result.Issue == ScheduleIssue.None
            ? new(result.Source, result.Source) : result;
    }
}
