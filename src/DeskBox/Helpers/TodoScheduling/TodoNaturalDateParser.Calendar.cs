using System.Globalization;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Helpers;

internal static partial class TodoNaturalDateParser
{
    private static readonly Regex CalendarDate = Pattern(
        @"(?<![a-z\d./_-])(?:(?<year>20\d\d)[-/年]|(?<next>明年)|(?<this>今年))?(?<first>\d{1,2})(?<separator>[-/月])(?<last>\d{1,2})(?:[号號日]|/(?<suffix>20\d\d))?(?![a-z\d./_-])");
    private static readonly Regex MonthDay = Pattern(
        @"(?:每[个個]?月|毎月)\s*(?<d>\d{1,2})\s*[号號日]");
    private static readonly Regex Week = Pattern(
        @"(?<prefix>每[个個]?|下|这|這|本)?(?:周|週|星期|礼拜|禮拜)(?<d>[一二三四五六日天1-7])(?:(?:[、,，和及]\s*(?:周|週|星期)?)?(?<d>[一二三四五六日天])(?![点點時时]))*");
    private static readonly Regex EveryDays = Pattern(
        @"(?:每隔?|every\s+)(?<n>" + Number + @")\s*(?:天|日|days\b)|every other day|隔天");

    private sealed partial class Reader
    {
        private DateTime? _date;
        private DateTime? _otherDate;
        private int _days;
        private int _interval;
        private int _monthlyDay;
        private string _mode = TodoRecurrenceMode.None;
        private bool _fixedDay;

        private void ReadCalendar(CultureInfo culture)
        {
            var month = MonthDay.Match(_text);
            if (month.Success)
            {
                Consume(month);
                _mode = TodoRecurrenceMode.Monthly;
                _monthlyDay = Value(month.Groups["d"].Value);
                if (_monthlyDay is < 1 or > 31) _issue = ScheduleIssue.Invalid;
                else _date = NextMonthDate(_now.Date, _monthlyDay);
            }

            var interval = EveryDays.Match(_text);
            if (interval.Success)
            {
                Consume(interval);
                _mode = TodoRecurrenceMode.Daily;
                _interval = interval.Groups["n"].Success ? Value(interval.Groups["n"].Value) : 2;
                if (_interval is < 1 or > 365) _issue = ScheduleIssue.Invalid;
            }

            var week = Week.Match(_text);
            if (week.Success)
            {
                Consume(week);
                foreach (Capture d in week.Groups["d"].Captures)
                {
                    int weekday = "日一二三四五六天".IndexOf(d.Value[0]);
                    _days |= 1 << ((weekday < 0 ? Value(d.Value) : weekday) % 7);
                }
                string prefix = week.Groups["prefix"].Value;
                if (prefix.StartsWith('每')) _mode = TodoRecurrenceMode.Weekly;
                else if (week.Groups["d"].Captures.Count > 1) _issue = ScheduleIssue.Conflict;
                DateTime first = _now.Date;
                if (prefix == "下") first = first.AddDays(7 - ((int)first.DayOfWeek + 6) % 7);
                _date = NextAllowed(first, _days);
            }
            else
            {
                var named = NamedDay.Value.Match(_text);
                if (named.Success && Weekdays.Value.TryGetValue(named.Groups["day"].Value, out var dow))
                {
                    Consume(named);
                    if (named.Groups["every"].Success) _mode = TodoRecurrenceMode.Weekly;
                    _days = 1 << (int)dow;
                    var first = _now.Date;
                    if (named.Groups["next"].Success)
                    {
                        int start = (int)culture.DateTimeFormat.FirstDayOfWeek;
                        first = first.AddDays(7 - ((int)first.DayOfWeek - start + 7) % 7);
                    }
                    _date = NextAllowed(first, _days);
                }
            }

            var repeat = Frequency.Match(_text);
            if (repeat.Success)
            {
                Consume(repeat);
                if (repeat.Groups["work"].Success)
                {
                    _mode = TodoRecurrenceMode.Weekdays;
                    _days = 0b0111110;
                }
                else if (repeat.Groups["weekend"].Success)
                {
                    _mode = TodoRecurrenceMode.Weekly;
                    _days = 0b1000001;
                }
                else _mode = repeat.Groups["daily"].Success ? TodoRecurrenceMode.Daily
                    : repeat.Groups["monthly"].Success ? TodoRecurrenceMode.Monthly : TodoRecurrenceMode.Weekly;
            }

            foreach (Match date in CalendarDate.Matches(_text))
            {
                bool yearFirst = date.Groups["year"].Success;
                bool suffix = date.Groups["suffix"].Success;
                bool yearSpecified = yearFirst || suffix || date.Groups["next"].Success || date.Groups["this"].Success;
                string sep = date.Groups["separator"].Value;
                if (sep == "-" && !yearFirst) continue;
                int year = yearFirst ? Value(date.Groups["year"].Value)
                    : suffix ? Value(date.Groups["suffix"].Value) : _now.Year + (date.Groups["next"].Success ? 1 : 0);
                if (yearFirst && suffix) _issue = ScheduleIssue.Invalid;
                int first = Value(date.Groups["first"].Value);
                int last = Value(date.Groups["last"].Value);
                if (!yearSpecified && sep == "/" && first > 31) continue;
                if (_date.HasValue) _issue = ScheduleIssue.Conflict;
                Consume(date);
                if (!yearFirst && sep == "/")
                {
                    var format = culture.DateTimeFormat.ShortDatePattern;
                    if (first > 12 || (last <= 12 && format.IndexOf('d') < format.IndexOf('M')))
                        (first, last) = (last, first);
                    if (first != last && last is >= 1 and <= 12 && first is >= 1 and <= 12)
                        _otherDate = NextDate(year, last, first, !yearSpecified);
                }
                _date = NextDate(year, first, last, !yearSpecified);
                if (!_date.HasValue) _issue = ScheduleIssue.Invalid;
                _fixedDay = true;
            }

            foreach (Match day in Day.Matches(_text))
            {
                if (_date.HasValue) _issue = ScheduleIssue.Conflict;
                Consume(day);
                _fixedDay = true;
                _date = _now.Date.AddDays(day.Groups["after"].Success ? 2 : day.Groups["tomorrow"].Success ? 1 : 0);
            }

            if (_mode != TodoRecurrenceMode.None)
                _date = NextAllowed(_date ?? _now.Date, _days);
        }

        private DateTime? NextDate(int year, int month, int day, bool upcoming)
        {
            if (month is < 1 or > 12 || day is < 1 or > 31) return null;
            for (int i = 0; i <= (upcoming ? 4 : 0); ++i)
            {
                if (day > DateTime.DaysInMonth(year + i, month)) continue;
                var candidate = new DateTime(year + i, month, day);
                if (!upcoming || candidate >= _now.Date) return candidate;
            }
            return null;
        }

        private static DateTime NextMonthDate(DateTime start, int day)
        {
            var first = new DateTime(start.Year, start.Month, 1);
            while (DateTime.DaysInMonth(first.Year, first.Month) < day || first.AddDays(day - 1) < start)
                first = first.AddMonths(1);
            return first.AddDays(day - 1);
        }

        private static DateTime NextAllowed(DateTime start, int mask)
        {
            if (mask == 0) return start;
            while ((mask & (1 << (int)start.DayOfWeek)) == 0) start = start.AddDays(1);
            return start;
        }

        private DateTime NextOccurrence(DateTime date)
        {
            if (_monthlyDay is >= 1 and <= 31) return NextMonthDate(date.AddDays(1), _monthlyDay);
            if (_days != 0) return NextAllowed(date.AddDays(1), _days);
            if (_mode == TodoRecurrenceMode.Monthly) return date.AddMonths(1);
            return date.AddDays(_mode == TodoRecurrenceMode.Weekly ? 7 : Math.Max(1, _interval));
        }
    }
}
