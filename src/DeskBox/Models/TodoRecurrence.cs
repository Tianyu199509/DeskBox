namespace DeskBox.Models;

public static class TodoRecurrenceMode
{
    public const string None = "none";
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";
    public const string Weekdays = "weekdays";

    public static readonly string[] SupportedModes =
    [
        None,
        Daily,
        Weekly,
        Monthly,
        Weekdays
    ];

    public static string Normalize(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return None;
        }

        string normalized = mode.Trim().ToLowerInvariant();
        return SupportedModes.Contains(normalized, StringComparer.Ordinal)
            ? normalized
            : None;
    }
}

public sealed class TodoRecurrence
{
    public string Mode { get; set; } = TodoRecurrenceMode.None;

    public DateTimeOffset? AnchorDueDate { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int IntervalDays { get; set; }

    // Local wall-clock boundary for daily lists. Zero is the legacy
    // midnight boundary, and is omitted from older compatible JSON.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int DayStartHour { get; set; }

    // Sunday is bit zero, matching DayOfWeek. Zero retains the legacy weekly anchor.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int WeekdayMask { get; set; }

    // Optional v4 extensions. Old records retain their existing weekly,
    // monthly and Monday-Friday rules without writing any new defaults.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int Period { get; set; }

    // Bits 0 through 30 represent days 1 through 31.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int MonthDays { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChinaWorkdays { get; set; }

    internal void CopyCalendarOptions(TodoRecurrence other)
    {
        Period = other.Period;
        MonthDays = other.MonthDays;
        ChinaWorkdays = other.ChinaWorkdays;
    }

    public static TodoRecurrence? Normalize(TodoRecurrence? recurrence, DateTimeOffset? dueDate)
    {
        if (dueDate is not { } normalizedDueDate || recurrence is null)
        {
            return null;
        }

        string normalizedMode = TodoRecurrenceMode.Normalize(recurrence.Mode);
        if (string.Equals(normalizedMode, TodoRecurrenceMode.None, StringComparison.Ordinal))
        {
            return null;
        }

        recurrence.Mode = normalizedMode;
        recurrence.DayStartHour = normalizedMode == TodoRecurrenceMode.Daily &&
            recurrence.DayStartHour is >= 0 and < 24 ? recurrence.DayStartHour : 0;
        recurrence.IntervalDays = normalizedMode == TodoRecurrenceMode.Daily &&
            recurrence.IntervalDays is >= 2 and <= 365 ? recurrence.IntervalDays : 0;
        recurrence.WeekdayMask = normalizedMode == TodoRecurrenceMode.Weekly
            ? recurrence.WeekdayMask & 127 : 0;
        recurrence.Period = normalizedMode is TodoRecurrenceMode.Weekly or TodoRecurrenceMode.Monthly &&
            recurrence.Period is >= 2 and <= 52 ? recurrence.Period : 0;
        recurrence.MonthDays = normalizedMode == TodoRecurrenceMode.Monthly ? recurrence.MonthDays & int.MaxValue : 0;
        recurrence.ChinaWorkdays &= normalizedMode == TodoRecurrenceMode.Weekdays;
        recurrence.AnchorDueDate = NormalizeDueDate(recurrence.AnchorDueDate) ?? normalizedDueDate;
        return recurrence;
    }

    public TodoRecurrence Clone()
    {
        return new TodoRecurrence
        {
            Mode = TodoRecurrenceMode.Normalize(Mode),
            IntervalDays = IntervalDays,
            DayStartHour = DayStartHour,
            WeekdayMask = WeekdayMask,
            Period = Period,
            MonthDays = MonthDays,
            ChinaWorkdays = ChinaWorkdays,
            AnchorDueDate = NormalizeDueDate(AnchorDueDate)
        };
    }

    private static DateTimeOffset? NormalizeDueDate(DateTimeOffset? dueDate)
    {
        if (dueDate is not { } value)
        {
            return null;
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
}
