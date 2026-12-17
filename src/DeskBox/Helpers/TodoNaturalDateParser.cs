using System.Globalization;
using System.Text.RegularExpressions;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Helpers;

internal readonly record struct TodoNaturalDateMatch(
    DateTimeOffset? DueDate,
    bool HasDueTime,
    string RecurrenceMode)
{
    public bool HasDueDate => DueDate is not null;

    public bool HasRecurrence =>
        !string.Equals(RecurrenceMode, TodoRecurrenceMode.None, StringComparison.Ordinal);

    public bool HasAny => HasDueDate || HasRecurrence;
}

internal static partial class TodoNaturalDateParser
{
    private const string Number = @"(?:\d{1,4}|[零〇一二两兩三四五六七八九十]{1,3})";
    private const string Unit = @"(?:分钟|分鐘|分|[個个]?小[时時]|天|日|minutes?|mins?|hours?|hrs?|days?|時間|시간|분|minuten|stunden?|heures?|minutos?|horas?|минут[уы]?|час(?:а|ов)?|dakika|saat|دقيقة|دقائق|ساعة|ساعات|मिनट|घंटे?|মিনিট|ঘণ্টা)";
    private static readonly Regex Duration = Pattern(
        @"(?<!\d)(?<prefix>提前|再过|再過|过|過|\bin\b|dans|en|daqui a|через|بعد)?\s*" +
        @"(?:(?<quarter>一刻钟|一刻鐘)|(?<half>半[个個]?小[时時]|half an hour)|(?<n>" + Number + @")\s*(?<extra>[个個]?半)?\s*(?<unit>" + Unit + @")(?<extra>半)?(?:\s*(?<more>" + Number + @")\s*(?:分钟|分鐘|分|minutes?|min))?)" +
        @"\s*(?<suffix>之?[后後]|以后|以後|前|before\b|earlier\b|later\b|뒤|후|sonra|बाद|পরে)?");
    private static readonly Regex Clock = Pattern(
        @"(?<![\d:./])(?:(?<at>\bat\b|\bum\b|às|a las|à|الساعة|saat|в)\s*)?(?<hour>" + Number + @")\s*" +
        @"(?:(?::(?<minute>\d\d)(?![\d:]))|(?:[点點时時시](?![子擊击赞贊滴评評积積])\s*(?:(?<half>半)|(?<quarter>[一三]刻)|(?<minute>" + Number + @")(?!对一|對一|起|共|家|人|件|个|個|号|號|楼|樓)\s*[分]?)?)|(?:h(?<minute>\d{2})?\b|Uhr\b|बजे|টায়|টায়))?" +
        @"\s*(?<ampm>am|pm|a\.m\.|p\.m\.)?(?![\d:])");
    private static readonly Regex Spacing = Pattern(@"[ \t]{2,}");
    private static readonly Regex SpecificMeeting = Pattern(@"^(?:开会|開會|会议|會議)[，,：:、\s]+(?<name>.+(?:会|會|会议|會議))$");
    private static readonly Regex MeetingBoundary = Pattern(@"(?<=[a-z0-9])(?=(?:周|週|例|年|月|晨|评审|評審)[会會]$)");

    public static bool TryParse(string? input, DateTimeOffset now, out TodoNaturalDateMatch match)
    {
        TodoSchedule result = Parse(input, now);
        match = new(result.Due, result.Timed, result.Mode);
        return match.HasAny;
    }

    internal static bool HasRequest(string text)
    {
        if (text.Length is < 2 or > 1000) return false;
        try { return text.Contains("提醒", StringComparison.Ordinal) || Request.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    internal static TodoSchedule Parse(string? input, DateTimeOffset now, TodoSettingsSlice? prefs = null,
        CultureInfo? culture = null, DateTimeOffset? existingDue = null, bool existingTimed = false)
    {
        string source = input?.Trim() ?? "";
        if (source.Length is 0 or > 1000 || source.Contains('\n') || prefs?.TodoRecognizeTime == false)
            return new(source, source);
        try
        {
            if (Arithmetic.IsMatch(source) && source.IndexOfAny(['+', '*', '×', '÷', '=']) >= 0)
                return new(source, source);
            return new Reader(source, now.ToLocalTime(), prefs, existingDue, existingTimed).Read(culture ?? CultureInfo.CurrentCulture);
        }
        catch (RegexMatchTimeoutException)
        {
            // Incomplete or pathological input must remain editable as plain text.
            return new(source, source);
        }
    }

    private static int Value(string digits)
    {
        if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return n;
        int total = 0;
        foreach (char c in digits)
        {
            if (c == '十') total = Math.Max(1, total) * 10;
            else total += c is '两' or '兩' ? 2 : Math.Max(0, "零一二三四五六七八九".IndexOf(c));
        }
        return total;
    }

    private sealed partial class Reader
    {
        private readonly string _source;
        private readonly char[] _title;
        private readonly DateTimeOffset _now;
        private readonly DateTimeOffset? _existingDue;
        private readonly bool _existingTimed;
        private readonly TodoSettingsSlice? _prefs;
        private string _text;
        private ScheduleIssue _issue;
        private string? _relative;
        private int? _offset;
        private bool _intent;
        private bool _off;
        private DateTimeOffset? _due;
        private DateTimeOffset? _alternative;
        private bool _timed;

        internal Reader(string source, DateTimeOffset now, TodoSettingsSlice? prefs, DateTimeOffset? existingDue, bool existingTimed)
        {
            _existingDue = existingDue?.ToLocalTime();
            _existingTimed = existingTimed;
            _source = source;
            _title = source.ToCharArray();
            _now = now;
            _prefs = prefs;
            var chars = source.ToCharArray();
            for (int i = 0; i < chars.Length; ++i)
            {
                if (char.IsDigit(chars[i])) chars[i] = (char)('0' + (int)char.GetNumericValue(chars[i]));
                if (chars[i] == '：') chars[i] = ':';
            }
            _text = ProtectedText.Replace(new string(chars), m => new string(' ', m.Length));
        }

        // Replace spans in place. Offsets stay aligned with the original text, including
        // surrogate pairs, punctuation and localized digits. Never rewrite the live editor.
        private void Consume(Match match)
        {
            if (!match.Success) return;
            Array.Fill(_title, ' ', match.Index, match.Length);
            _text = _text.Remove(match.Index, match.Length).Insert(match.Index, new string(' ', match.Length));
        }

        internal TodoSchedule Read(CultureInfo culture)
        {
            var off = NoReminder.Match(_text);
            _off = off.Success;
            Consume(off);
            var request = Request.Match(_text);
            _intent = request.Success && !_off;
            Consume(request);
            ReadDurations();
            var reminder = ReminderWord.Match(_text);
            if (reminder.Success && ReminderIsNoun(reminder)) reminder = Match.Empty;
            Consume(reminder);
            if (_off) _offset = TodoReminderOptions.ReminderOff;
            else if (_intent || reminder.Success) _offset ??= 0;

            var vague = Vague.Match(_text);
            if (vague.Success)
            {
                Consume(vague);
                _issue = ScheduleIssue.Vague;
            }

            var periods = Period.Matches(_text).Cast<Match>().ToArray();
            // Preserve compound day words (明晚, 今早) while excluding the Spanish
            // time-of-day phrase "por la mañana" from relative date recognition.
            foreach (var p in periods.Where(p => !Day.Match(p.Value).Value.Equals(p.Value, StringComparison.OrdinalIgnoreCase)))
                Consume(p);
            ReadCalendar(culture);
            foreach (var p in periods) Consume(p);
            ReadTime(periods, request.Success ? request : reminder);
            if (!_intent && reminder.Success && (_due != null || _issue == ScheduleIssue.Vague))
                _intent = !_off;
            if (_otherDate != null && _due.HasValue)
            {
                _alternative = Local(_otherDate.Value + _due.Value.TimeOfDay);
                _issue = _issue == ScheduleIssue.None ? ScheduleIssue.Choice : ScheduleIssue.Conflict;
            }
            if (_due is null && _issue == ScheduleIssue.None && (_offset > 0 || _off) &&
                _existingDue is { } current)
            {
                _due = current;
                _timed = _existingTimed;
            }
            if (_due is null && _issue == ScheduleIssue.None && _offset > 0)
                _issue = ScheduleIssue.Invalid;

            if (_due == null && _issue == ScheduleIssue.None) return new(_source, _source);
            string title = CleanTitle();
            return new(_source, title)
            {
                Due = _due, Timed = _timed, Offset = _offset, Intent = _intent, Issue = _issue,
                Mode = _mode, Mask = _mode == TodoRecurrenceMode.Weekly ? _days : 0,
                Interval = _interval, Alternative = _alternative, RelativePhrase = _relative
            };
        }

        private bool ReminderIsNoun(Match word)
        {
            // Bare nouns in queries such as “今天的提醒” and “提醒设置” are not commands.
            if (word.Value != "提醒") return !_offset.HasValue;
            string before = _source[..word.Index].TrimEnd();
            string after = _source[(word.Index + word.Length)..].TrimStart();
            return before.EndsWith('的') || after.StartsWith("设置", StringComparison.Ordinal)
                || after.StartsWith("設定", StringComparison.Ordinal) || after.StartsWith("记录", StringComparison.Ordinal)
                || after.StartsWith("列表", StringComparison.Ordinal);
        }

        private string CleanTitle()
        {
            string text = Spacing.Replace(new string(_title), " ").Trim(' ', ',', '，', '。', ':', '：', '、', '-', '。', '！', '!');
            if (_issue is ScheduleIssue.Invalid or ScheduleIssue.Conflict) return _source;
            if (_intent)
            {
                if (text.StartsWith("请在 ", StringComparison.Ordinal) || text.StartsWith("請在 ", StringComparison.Ordinal))
                    text = text[3..].Trim();
                if (text.StartsWith("在 ", StringComparison.Ordinal)) text = text[2..].Trim();
                if (text.StartsWith("to ", StringComparison.OrdinalIgnoreCase)) text = text[3..].Trim();
                if (text.StartsWith("an ", StringComparison.OrdinalIgnoreCase) &&
                    _source.Contains("erinnere", StringComparison.OrdinalIgnoreCase)) text = text[3..].Trim();
                if (_source.Contains("リマインド", StringComparison.Ordinal))
                    text = text.TrimStart('に', 'の').TrimEnd('を').Trim();
                if (_source.Contains("알려", StringComparison.Ordinal) && text.StartsWith("에 ", StringComparison.Ordinal))
                    text = text[2..].Trim();
            }
            var specific = SpecificMeeting.Match(text);
            if (specific.Success) text = MeetingBoundary.Replace(specific.Groups["name"].Value, " ");
            return text.Length == 0 ? _source : text;
        }

        private void ReadDurations()
        {
            foreach (Match span in Duration.Matches(_text))
            {
                string prefix = span.Groups["prefix"].Value;
                string suffix = span.Groups["suffix"].Value.ToLowerInvariant();
                if (prefix.Length == 0 && suffix.Length == 0) continue;
                Consume(span);
                int count = Value(span.Groups["n"].Value);
                int multiplier = span.Groups["unit"].Value.ToLowerInvariant() switch
                {
                    "天" or "日" or "day" or "days" => 1440,
                    "分" or "分钟" or "分鐘" or "minute" or "minutes" or "min" or "mins" or "minuten" or "minuto" or "minutos" or "분" or "минут" or "минуты" or "минуту" or "dakika" or "دقيقة" or "دقائق" or "मिनट" or "মিনিট" => 1,
                    _ => 60
                };
                int minutes = span.Groups["quarter"].Success ? 15 : span.Groups["half"].Success ? 30 :
                    count * multiplier + (span.Groups["extra"].Success ? 30 : 0) + Value(span.Groups["more"].Value);
                if (prefix == "提前" || suffix is "before" or "earlier" or "前")
                {
                    if (minutes > TodoReminderOptions.MaximumLeadMinutes) _issue = ScheduleIssue.Invalid;
                    else _offset = minutes;
                }
                else if (_due != null || minutes is <= 0 or > 525600)
                {
                    _issue = ScheduleIssue.Conflict;
                }
                else
                {
                    _relative = span.Value.Trim();
                    _due = _now.AddMinutes(minutes).ToLocalTime();
                    _timed = true;
                    _offset ??= 0;
                }
            }
        }

        private void ReadTime(Match[] periods, Match reminder)
        {
            Match period = periods.FirstOrDefault() ?? Match.Empty;
            var times = new List<(int Minutes, bool Ambiguous, int Index)>();
            foreach (Match clock in Clock.Matches(_text))
            {
                if (times.Count < periods.Length) period = periods[times.Count];
                string hourText = clock.Groups["hour"].Value;
                string raw = clock.Value.Trim();
                bool bare = raw == hourText;
                if (bare && (!period.Success || !char.IsDigit(hourText[0]) ||
                    Math.Abs(clock.Index - period.Index) > period.Length + 4)) continue;
                if (hourText.Length > 2 && char.IsDigit(hourText[0])) continue;
                if (bare && clock.Index + clock.Length < _text.Length && char.IsLetter(_text[clock.Index + clock.Length]) &&
                    !clock.Groups["at"].Success && !IsBareTimeAllowed(clock)) continue;
                int h = Value(hourText);
                int m = clock.Groups["half"].Success ? 30 : clock.Groups["quarter"].Success
                    ? (clock.Groups["quarter"].Value[0] == '一' ? 15 : 45) : Value(clock.Groups["minute"].Value);
                bool hasPeriod = times.Count < periods.Length;
                string ampm = clock.Groups["ampm"].Value.ToLowerInvariant();
                bool pm = ampm.StartsWith('p') || (hasPeriod && (period.Groups["afternoon"].Success ||
                    period.Groups["evening"].Success || period.Groups["bed"].Success ||
                    period.Groups["noon"].Success && h < 6));
                bool am = ampm.StartsWith('a') || hasPeriod && (period.Groups["morning"].Success || period.Groups["midnight"].Success);
                if (h > 23 || m > 59 || (ampm.Length > 0 && h is 0 or > 12) || pm && am)
                {
                    _issue = ScheduleIssue.Invalid;
                    continue;
                }
                if (pm && h < 12) h += 12;
                if (am && h == 12) h = 0;
                bool ambiguous = !hasPeriod && ampm.Length == 0 && h is >= 1 and <= 11 &&
                    !raw.Contains(':') && !hourText.StartsWith('0') &&
                    (raw.Contains('点') || raw.Contains('點') || clock.Groups["at"].Success);
                times.Add((h * 60 + m, ambiguous, clock.Index));
                Consume(clock);
            }

            if (_relative != null)
            {
                if (_date != null || times.Count != 0) _issue = ScheduleIssue.Conflict;
                return;
            }
            if (periods.Length > Math.Max(1, times.Count)) _issue = ScheduleIssue.Conflict;
            if (times.Count == 0 && !period.Success && !_date.HasValue) return;
            _timed = times.Count != 0 || period.Success;
            int minutes = times.Count == 0 ? DefaultTime(period) : times[0].Minutes;
            bool ambiguousTime = times.Count != 0 && times[0].Ambiguous;
            if (times.Count > 1)
            {
                var first = times[0];
                var second = times[1];
                if (times.Count == 2 && reminder.Success && !_off && _offset is null or 0)
                {
                    bool reminderFirst = reminder.Index < first.Index ||
                        (reminder.Index < second.Index && !HasSeparator(first.Index, reminder.Index));
                    var alarm = reminderFirst ? first : second;
                    var task = reminderFirst ? second : first;
                    minutes = task.Minutes;
                    ambiguousTime = task.Ambiguous;
                    if (task.Ambiguous && alarm.Minutes >= 720 && minutes + 720 > alarm.Minutes)
                    {
                        minutes += 720;
                        ambiguousTime = false;
                    }
                    int lead = minutes - alarm.Minutes;
                    if (alarm.Ambiguous && lead > 720) lead -= 720;
                    if (lead is >= 0 and <= 720) _offset = lead;
                    else _issue = ScheduleIssue.Conflict;
                }
                else _issue = ScheduleIssue.Conflict;
            }
            if (ambiguousTime && times.Count > 1) _issue = ScheduleIssue.Conflict;
            // During rescheduling, changing only the date or clock keeps the other half.
            // Relative durations still use the actual current instant.
            var target = _date ?? _existingDue?.Date ?? _now.Date;
            if (!_timed && _existingTimed && _existingDue is { } original)
            {
                _timed = true;
                minutes = original.Hour * 60 + original.Minute;
            }
            if (_timed && !_fixedDay && _mode != TodoRecurrenceMode.None && target.AddMinutes(minutes) <= _now.DateTime)
                target = NextOccurrence(target);
            _due = Local(target.AddMinutes(minutes));
            if (ambiguousTime && _issue == ScheduleIssue.None)
            {
                _issue = ScheduleIssue.Choice;
                _alternative = Local(target.AddMinutes(minutes + 720));
            }
        }

        private bool HasSeparator(int start, int end) => _source[start..end].IndexOfAny([',', '，', '、', ';', '；']) >= 0;

        private bool IsBareTimeAllowed(Match clock) =>
            _source.AsSpan(clock.Index + clock.Groups["hour"].Length).StartsWith("提醒");

        private DateTimeOffset Local(DateTime date)
        {
            if (TimeZoneInfo.Local.IsInvalidTime(date) || TimeZoneInfo.Local.IsAmbiguousTime(date))
                _issue = ScheduleIssue.Invalid;
            return new DateTimeOffset(date);
        }

        private int DefaultTime(Match period)
        {
            int minutes = period.Groups["morning"].Success ? _prefs?.TodoMorningMinutes ?? 540
                : period.Groups["noon"].Success ? _prefs?.TodoNoonMinutes ?? 720
                : period.Groups["afternoon"].Success ? _prefs?.TodoAfternoonMinutes ?? 900
                : period.Groups["evening"].Success ? _prefs?.TodoEveningMinutes ?? 1200
                : period.Groups["bed"].Success ? _prefs?.TodoBedtimeMinutes ?? 1320 : 0;
            return Math.Clamp(minutes, 0, 1439);
        }
    }
}
