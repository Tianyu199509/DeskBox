using DeskBox.Models;

namespace DeskBox.Services;

public static class TodoRecurrenceService
{
    public static bool IsRecurring(TodoItem item)
    {
        return item.DueDate is not null &&
               item.Recurrence is not null &&
               !string.Equals(
                   TodoRecurrenceMode.Normalize(item.Recurrence.Mode),
                   TodoRecurrenceMode.None,
                   StringComparison.Ordinal);
    }

    public static TodoRecurrence? CreateRecurrence(string? mode, DateTimeOffset? dueDate)
    {
        if (dueDate is not { } normalizedDueDate)
        {
            return null;
        }

        string normalizedMode = TodoRecurrenceMode.Normalize(mode);
        if (string.Equals(normalizedMode, TodoRecurrenceMode.None, StringComparison.Ordinal))
        {
            return null;
        }

        return new TodoRecurrence
        {
            Mode = normalizedMode,
            AnchorDueDate = normalizedDueDate
        };
    }

    public static string GetLocalizationKey(string? mode)
    {
        return TodoRecurrenceMode.Normalize(mode) switch
        {
            TodoRecurrenceMode.Daily => "Todo.Recurrence.Daily",
            TodoRecurrenceMode.Weekly => "Todo.Recurrence.Weekly",
            TodoRecurrenceMode.Monthly => "Todo.Recurrence.Monthly",
            TodoRecurrenceMode.Weekdays => "Todo.Recurrence.Weekdays",
            _ => "Todo.Recurrence.None"
        };
    }

    public static string Describe(TodoRecurrence recurrence, Func<string, string> translate)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (recurrence.Mode == TodoRecurrenceMode.Daily && recurrence.IntervalDays > 1)
        {
            return string.Format(culture, translate("Todo.Schedule.Interval"), recurrence.IntervalDays);
        }

        if (recurrence.Mode == TodoRecurrenceMode.Weekdays && recurrence.ChinaWorkdays)
            return translate("Todo.Repeat.China");
        if (recurrence.Mode == TodoRecurrenceMode.Monthly && (recurrence.MonthDays != 0 || recurrence.Period > 1))
        {
            string label = recurrence.Period > 1
                ? string.Format(culture,translate("Todo.Repeat.Months"),recurrence.Period)
                : translate("Todo.Recurrence.Monthly");
            return recurrence.MonthDays == 0 ? label : label + " · " +
                string.Join(", ",Enumerable.Range(1,31).Where(day => (recurrence.MonthDays & (1 << (day-1))) != 0));
        }
        if (recurrence.Mode == TodoRecurrenceMode.Weekly && (recurrence.WeekdayMask != 0 || recurrence.Period > 1))
        {
            string interval = recurrence.Period > 1
                ? string.Format(culture, translate("Todo.Repeat.Weeks"), recurrence.Period)
                : string.Empty;
            string names = string.Join(" · ", Enumerable.Range(1, 7)
                .Where(i => (recurrence.WeekdayMask & (1 << (i % 7))) != 0)
                .Select(i => culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(i % 7))));
            return interval.Length == 0 ? names : names.Length == 0 ? interval : interval + " · " + names;
        }

        return translate(GetLocalizationKey(recurrence.Mode));
    }

    // The chosen boundary can defer an all-day task. It must never
    // suppress a timed task past its explicit local deadline.
    internal static int EffectiveDayStartHour(TodoItem item)
    {
        if (item.Recurrence is not { Mode: TodoRecurrenceMode.Daily, DayStartHour: > 0 and < 24 } rule)
            return 0;
        return item.HasDueTime && item.DueDate is { } due && due.ToLocalTime().Hour < rule.DayStartHour
            ? 0 : rule.DayStartHour;
    }

    public static DateTime ScheduleDate(TodoItem item, DateTimeOffset instant)
    {
        var local = instant.ToLocalTime();
        int hour = EffectiveDayStartHour(item);
        return local.Hour < hour && local.Date > DateTime.MinValue.Date
            ? local.Date.AddDays(-1) : local.Date;
    }

    public static bool TryCreateNextOccurrence(TodoItem sourceItem, DateTimeOffset completedAt,
        out TodoItem? nextItem, IEnumerable<TodoItem>? existing = null)
    {
        nextItem = null;
        if (!TryGetNextDueDate(sourceItem, completedAt, out DateTimeOffset nextDueDate))
        {
            return false;
        }

        string recurrenceSeriesId = NormalizeSeriesId(sourceItem.RecurrenceSeriesId) ?? Guid.NewGuid().ToString("N");

        // Completing an older occurrence after undo, sync or import must
        // never duplicate an existing round or claim it for a later undo.
        if (existing is not null && existing.Any(other =>
                !other.IsDeleted && other.Id != sourceItem.Id &&
                NormalizeSeriesId(other.RecurrenceSeriesId) == recurrenceSeriesId &&
                other.DueDate?.LocalDateTime.Date == nextDueDate.LocalDateTime.Date))
            return false;

        nextItem = new TodoItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Text = sourceItem.Text,
            IsCompleted = false,
            IsImportant = sourceItem.IsImportant,
            ColorMarker = sourceItem.ColorMarker,
            DueDate = nextDueDate,
            HasDueTime = sourceItem.HasDueTime,
            Recurrence = sourceItem.Recurrence?.Clone(),
            Steps = sourceItem.Steps
                .OrderBy(step => step.SortOrder)
                .Select(step => new TodoStep
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Text = step.Text,
                    IsCompleted = false,
                    SortOrder = step.SortOrder
                })
                .ToList(),
            Notes = sourceItem.Notes,
            LinkedNoteIds = sourceItem.LinkedNoteIds?.ToList(),
            Attachments = sourceItem.Attachments
                .Select(attachment => new TodoAttachment
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FilePath = attachment.FilePath,
                    ManagedRelativePath = attachment.ManagedRelativePath,
                    StorageMode = attachment.StorageMode,
                    DisplayName = attachment.DisplayName,
                    Type = attachment.Type,
                    AddedAt = completedAt
                })
                .ToList(),
            CompletedAt = null,
            ReminderLastNotifiedAt = null,
            ReminderDismissedForDueDate = null,
            ReminderOffsetMinutes = TodoReminderOptions.NormalizeOffsetMinutes(sourceItem.ReminderOffsetMinutes),
            SnoozedUntil = null,
            SnoozeLastNotifiedAt = null,
            RecurrenceSeriesId = recurrenceSeriesId,
            GeneratedNextItemId = null,
            IsGeneratedOccurrence = true,
            SortOrder = sourceItem.SortOrder + 1,
            CreatedAt = completedAt,
            UpdatedAt = completedAt
        };

        return true;
    }

    public static bool IsDeferredOccurrence(TodoItem item, DateTimeOffset now) =>
        IsDeferredOccurrence(item, ScheduleDate(item, now));

    public static bool IsDeferredOccurrence(TodoItem item, DateTime localToday)
    {
        return !item.IsCompleted &&
               item.IsGeneratedOccurrence &&
               item.DueDate is { } dueDate &&
               dueDate.ToLocalTime().Date > localToday.Date;
    }

    public static bool TryGetNextDueDate(TodoItem item, DateTimeOffset completedAt, out DateTimeOffset nextDueDate)
    {
        nextDueDate = default;
        if (!IsRecurring(item) || item.DueDate is not { } dueDate)
        {
            return false;
        }

        string mode = TodoRecurrenceMode.Normalize(item.Recurrence!.Mode);
        bool hasDueTime = item.HasDueTime;
        DateTimeOffset localDueDate = hasDueTime
            ? dueDate.ToLocalTime()
            : TodoWidgetStore.NormalizeAllDayDueDate(dueDate);
        DateTimeOffset anchorSource = item.Recurrence.AnchorDueDate ?? dueDate;
        DateTimeOffset anchorDueDate = hasDueTime
            ? anchorSource.ToLocalTime()
            : TodoWidgetStore.NormalizeAllDayDueDate(anchorSource);
        DateTimeOffset localCompletedAt = completedAt.ToLocalTime();

        nextDueDate = mode switch
        {
            TodoRecurrenceMode.Daily => AdvanceDaily(localDueDate, ScheduleDate(item, completedAt), hasDueTime ? localCompletedAt : null,
                item.Recurrence.IntervalDays is >= 2 and <= 365 ? item.Recurrence.IntervalDays : 1),
            TodoRecurrenceMode.Weekly when item.Recurrence.Period > 1 =>
                AdvanceCalendarWeek(localDueDate,anchorDueDate,localCompletedAt,item.Recurrence),
            TodoRecurrenceMode.Weekly when (item.Recurrence.WeekdayMask & 127) != 0 =>
                AdvanceWeekdays(localDueDate, localCompletedAt, hasDueTime, item.Recurrence.WeekdayMask),
            TodoRecurrenceMode.Weekly => AdvanceByFixedDays(localDueDate, localCompletedAt, 7, hasDueTime),
            TodoRecurrenceMode.Monthly when item.Recurrence.MonthDays != 0 || item.Recurrence.Period > 1 =>
                AdvanceCalendarMonth(localDueDate,anchorDueDate,localCompletedAt,item.Recurrence),
            TodoRecurrenceMode.Weekdays when item.Recurrence.ChinaWorkdays =>
                AdvanceOfficialWorkday(localDueDate,localCompletedAt),
            TodoRecurrenceMode.Monthly => AdvanceMonthly(localDueDate, anchorDueDate, localCompletedAt, hasDueTime),
            TodoRecurrenceMode.Weekdays => AdvanceWeekdays(localDueDate, localCompletedAt, hasDueTime),
            _ => default
        };

        return nextDueDate != default;
    }

    public static bool ShouldRemoveGeneratedOccurrence(TodoItem sourceItem, TodoItem generatedItem)
    {
        if (string.IsNullOrWhiteSpace(sourceItem.GeneratedNextItemId) ||
            !string.Equals(sourceItem.GeneratedNextItemId, generatedItem.Id, StringComparison.Ordinal))
        {
            return false;
        }

        if (generatedItem.IsCompleted)
        {
            return false;
        }

        if (generatedItem.CreatedAt != generatedItem.UpdatedAt)
        {
            if (!generatedItem.IsGeneratedOccurrence ||
                !(sourceItem.LinkedNoteIds ?? []).SequenceEqual(generatedItem.LinkedNoteIds ?? []) ||
                !sourceItem.Attachments.Select(f => f.FilePath).SequenceEqual(generatedItem.Attachments.Select(f => f.FilePath)) ||
                generatedItem.Steps.Any(step => step.IsCompleted) ||
                !string.Equals(sourceItem.Notes, generatedItem.Notes, StringComparison.Ordinal) ||
                !sourceItem.Steps.Select(step => step.Text).SequenceEqual(
                    generatedItem.Steps.Select(step => step.Text),
                    StringComparer.Ordinal))
            {
                return false;
            }

            if (TryGetNextDueDate(sourceItem, sourceItem.CompletedAt ?? generatedItem.CreatedAt, out DateTimeOffset expectedDueDate) &&
                !Nullable.Equals(generatedItem.DueDate, expectedDueDate))
            {
                return false;
            }
        }

        return string.Equals(sourceItem.Text, generatedItem.Text, StringComparison.Ordinal) &&
               sourceItem.IsImportant == generatedItem.IsImportant &&
               sourceItem.HasDueTime == generatedItem.HasDueTime &&
               string.Equals(sourceItem.ColorMarker, generatedItem.ColorMarker, StringComparison.Ordinal) &&
               Nullable.Equals(
                   TodoReminderOptions.NormalizeOffsetMinutes(sourceItem.ReminderOffsetMinutes),
                   TodoReminderOptions.NormalizeOffsetMinutes(generatedItem.ReminderOffsetMinutes)) &&
               string.Equals(
                   NormalizeSeriesId(sourceItem.RecurrenceSeriesId),
                   NormalizeSeriesId(generatedItem.RecurrenceSeriesId),
                   StringComparison.Ordinal) &&
               AreEquivalent(sourceItem.Recurrence, generatedItem.Recurrence);
    }

    public static string? NormalizeSeriesId(string? seriesId)
    {
        if (string.IsNullOrWhiteSpace(seriesId))
        {
            return null;
        }

        return seriesId.Trim();
    }

    internal static bool AreEquivalent(TodoRecurrence? left, TodoRecurrence? right)
    {
        string leftMode = TodoRecurrenceMode.Normalize(left?.Mode);
        string rightMode = TodoRecurrenceMode.Normalize(right?.Mode);
        if (!string.Equals(leftMode, rightMode, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(leftMode, TodoRecurrenceMode.None, StringComparison.Ordinal))
        {
            return true;
        }

        return left?.IntervalDays == right?.IntervalDays &&
               left?.DayStartHour == right?.DayStartHour &&
               left?.WeekdayMask == right?.WeekdayMask &&
               left?.Period == right?.Period && left?.MonthDays == right?.MonthDays &&
               left?.ChinaWorkdays == right?.ChinaWorkdays &&
               Nullable.Equals(left?.AnchorDueDate, right?.AnchorDueDate);
    }

    // Advance at least one scheduled slot, skipping missed days but never
    // today's slot just because the previous one was checked after midnight.
    private static DateTimeOffset AdvanceDaily(DateTimeOffset due, DateTime today, DateTimeOffset? completed, int interval)
    {
        int overdueDays = (today - due.LocalDateTime.Date).Days;
        int slots = Math.Max(1, (overdueDays + interval - 1) / interval);
        var next = AddLocalDays(due, slots * interval);
        // Do not schedule a reminder in the past. An all-day occurrence
        // stays available throughout its effective day.
        return completed is { } instant && next <= instant
            ? AddLocalDays(next, interval) : next;
    }

    private static DateTimeOffset AdvanceByFixedDays(
        DateTimeOffset currentDueDate,
        DateTimeOffset completedAt,
        int days,
        bool hasDueTime)
    {
        DateTimeOffset candidate = AddLocalDays(currentDueDate, days);
        while (HasCandidatePassed(candidate, completedAt, hasDueTime))
        {
            candidate = AddLocalDays(candidate, days);
        }

        return candidate;
    }

    private static DateTimeOffset AdvanceWeekdays(
        DateTimeOffset currentDueDate,
        DateTimeOffset completedAt,
        bool hasDueTime,
        int mask = 0b0111110)
    {
        DateTimeOffset candidate = currentDueDate;
        do
        {
            candidate = AddLocalDays(candidate, 1);
        }
        while (HasCandidatePassed(candidate, completedAt, hasDueTime) || (mask & (1 << (int)candidate.DayOfWeek)) == 0);

        return candidate;
    }

    private static DateTimeOffset AdvanceCalendarMonth(
        DateTimeOffset due, DateTimeOffset anchor, DateTimeOffset completed, TodoRecurrence rule)
    {
        DateTime after = due.Date > completed.Date ? due.Date : completed.Date;
        int interval = Math.Clamp(rule.Period, 1,52);
        int diff = (after.Year-anchor.Year)*12 + after.Month-anchor.Month;
        int start = Math.Max(0,diff);
        int months = ((start+interval-1)/interval)*interval;
        for (int attempt = 0; attempt < 2; attempt++, months+=interval)
        {
            if (months > (9999-anchor.Year)*12 + 12-anchor.Month) break;
            var first = new DateTime(anchor.Year,anchor.Month,1).AddMonths(months);
            int last = DateTime.DaysInMonth(first.Year,first.Month);
            for (int n=1;n<=31;n++)
            {
                if (rule.MonthDays == 0 ? n != anchor.Day : (rule.MonthDays & (1 << (n-1))) == 0) continue;
                var candidate = first.AddDays(Math.Min(n,last)-1);
                if (candidate > after) return AtLocalTime(candidate,due);
            }
        }
        return default;
    }

    private static DateTimeOffset AdvanceCalendarWeek(
        DateTimeOffset due, DateTimeOffset anchor, DateTimeOffset completed, TodoRecurrence rule)
    {
        int interval = Math.Clamp(rule.Period,1,52);
        int mask = rule.WeekdayMask & 127;
        if (mask == 0) mask = 1 << (int)anchor.DayOfWeek;
        var firstWeek = anchor.Date.AddDays(-(((int)anchor.DayOfWeek+6)%7));
        DateTime after = due.Date > completed.Date ? due.Date : completed.Date;
        for (int i=1;i<=interval*7+7 && (DateTime.MaxValue.Date-after).Days>=i;i++)
        {
            var day = after.AddDays(i);
            if (day >= firstWeek && ((day-firstWeek).Days / 7) % interval == 0 &&
                (mask & (1 << (int)day.DayOfWeek)) != 0) return AtLocalTime(day,due);
        }
        return default;
    }

    private static DateTimeOffset AdvanceOfficialWorkday(DateTimeOffset due, DateTimeOffset completed)
    {
        DateTime after = due.Date > completed.Date ? due.Date : completed.Date;
        for (int i=1;i<=45 && (DateTime.MaxValue.Date-after).Days>=i;i++)
        {
            var date = DateOnly.FromDateTime(after.AddDays(i));
            bool work = CustomWidgetHolidaySchedule.IsYearOfficial(date.Year)
                ? CustomWidgetHolidaySchedule.GetDayType(date) is CustomWidgetHolidayDayType.Ordinary or CustomWidgetHolidayDayType.SwapWorkday
                : date.DayOfWeek is not (DayOfWeek.Sunday or DayOfWeek.Saturday);
            if (work) return AtLocalTime(date.ToDateTime(TimeOnly.MinValue),due);
        }
        return default;
    }

    private static DateTimeOffset AtLocalTime(DateTime day, DateTimeOffset original)
    {
        var next = DateTime.SpecifyKind(day.Date + original.TimeOfDay, DateTimeKind.Unspecified);
        var zone = TimeZoneInfo.Local;
        if (zone.IsInvalidTime(next)) next = next.AddHours(1);
        return new DateTimeOffset(next,zone.GetUtcOffset(next));
    }

    private static DateTimeOffset AdvanceMonthly(
        DateTimeOffset currentDueDate,
        DateTimeOffset anchorDueDate,
        DateTimeOffset completedAt,
        bool hasDueTime)
    {
        int monthOffset = MonthsBetween(anchorDueDate, currentDueDate) + 1;
        DateTimeOffset candidate = CreateMonthlyCandidate(anchorDueDate, monthOffset);
        while (HasCandidatePassed(candidate, completedAt, hasDueTime))
        {
            monthOffset++;
            candidate = CreateMonthlyCandidate(anchorDueDate, monthOffset);
        }

        return candidate;
    }

    private static bool HasCandidatePassed(
        DateTimeOffset candidate,
        DateTimeOffset completedAt,
        bool hasDueTime)
    {
        _ = hasDueTime;
        return candidate.Date <= completedAt.Date;
    }

    private static int MonthsBetween(DateTimeOffset anchorDueDate, DateTimeOffset targetDueDate)
    {
        return ((targetDueDate.Year - anchorDueDate.Year) * 12) +
               (targetDueDate.Month - anchorDueDate.Month);
    }

    private static DateTimeOffset CreateMonthlyCandidate(DateTimeOffset anchorDueDate, int monthOffset)
    {
        DateTime anchorLocal = anchorDueDate.LocalDateTime;
        DateTime targetMonth = new(anchorLocal.Year, anchorLocal.Month, 1, anchorLocal.Hour, anchorLocal.Minute, anchorLocal.Second, anchorLocal.Kind);
        targetMonth = targetMonth.AddMonths(monthOffset);
        int targetDay = Math.Min(anchorLocal.Day, DateTime.DaysInMonth(targetMonth.Year, targetMonth.Month));
        DateTime localCandidate = new(
            targetMonth.Year,
            targetMonth.Month,
            targetDay,
            anchorLocal.Hour,
            anchorLocal.Minute,
            anchorLocal.Second,
            DateTimeKind.Local);
        return new DateTimeOffset(localCandidate);
    }

    private static DateTimeOffset AddLocalDays(DateTimeOffset value, int days)
    {
        DateTime localDateTime = value.LocalDateTime.AddDays(days);
        return new DateTimeOffset(localDateTime);
    }
}
