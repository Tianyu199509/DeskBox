using System.Globalization;
using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Compare slots in forecast-local time. Never join arrays by position across providers.</summary>
internal static class WeatherForecastQuality
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly record struct Day(int Code, double Low, double High, double Pop, double Uv, string Rise, string Set)
    {
        public bool Usable => double.IsFinite(Low) && double.IsFinite(High) && High >= Low;
        public bool Complete => Usable && WeatherCodeMapper.IsKnown(Code);
    }
    private readonly record struct Hour(int Code, double Temp, double Pop, int Daylight)
    {
        public bool Complete => double.IsFinite(Temp) && WeatherCodeMapper.IsKnown(Code);
    }

    internal static DateTimeOffset CityTime(DateTimeOffset utc, int? offsetSeconds, string? zone)
    {
        if (!string.IsNullOrWhiteSpace(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timezone))
            return TimeZoneInfo.ConvertTime(utc, timezone);
        if (offsetSeconds is >= -50400 and <= 50400 && offsetSeconds.Value % 60 == 0)
            return utc.ToOffset(TimeSpan.FromSeconds(offsetSeconds.Value));
        return utc.ToLocalTime();
    }

    internal static bool HasObservation(WeatherData? data) =>
        data?.Current is { } current && current.Temperature is >= -100 and <= 80 &&
        (data.UtcOffsetSeconds is null ||
            (data.UtcOffsetSeconds is >= -50400 and <= 50400 && data.UtcOffsetSeconds % 60 == 0));

    // MSN commonly starts at the next hour. Show the local observation in
    // that gap, without manufacturing a probability for the missing hour.
    internal static void IncludeCurrentHour(WeatherData? data, DateTimeOffset utc)
    {
        if (data?.Current is not { } current || !HasObservation(data) ||
            !WeatherCodeMapper.IsKnown(current.WeatherCode) ||
            !DateTimeOffset.TryParse(current.Time, Invariant, DateTimeStyles.None, out var observation)) return;
        var local = CityTime(utc, data.UtcOffsetSeconds, data.Timezone);
        var first = local.Date.AddHours(local.Hour);
        if (observation.Date != first.Date || observation.Hour != first.Hour) return;
        var hours = Hours(data.Hourly);
        if (hours.TryGetValue(first, out var existing) && existing.Complete) return;
        hours[first] = new Hour(current.WeatherCode, current.Temperature, double.NaN, current.IsDay);
        data.Hourly = BuildHours(hours, first);
    }

    internal static bool NeedsSupplement(WeatherData? data, DateTimeOffset now)
    {
        if (!HasObservation(data) || !WeatherCodeMapper.IsKnown(data!.Current!.WeatherCode)) return true;
        var local = CityTime(now, data.UtcOffsetSeconds, data.Timezone);
        var days = Days(data.Daily);
        var hours = Hours(data.Hourly);
        var hour = local.Date.AddHours(local.Hour);
        for (int i = 0; i < 7; i++)
        {
            if (!days.TryGetValue(local.Date.AddDays(i), out var day) || !day.Complete) return true;
        }
        for (int i = 0; i < 24; i++)
        {
            if (!hours.TryGetValue(hour.AddHours(i), out var row) || !row.Complete) return true;
        }
        return false;
    }

    internal static WeatherData? Combine(WeatherData? primary, WeatherData? alternate,
        string alternateName, DateTimeOffset now)
    {
        if (!HasObservation(primary))
        {
            return HasObservation(alternate) ? Normalize(alternate!, now) : null;
        }

        WeatherData result = primary!;
        var local = CityTime(now, result.UtcOffsetSeconds, result.Timezone);
        // Use whole alternate observations, never replace only the icon.
        if (alternate is not null &&
            CityTime(now, alternate.UtcOffsetSeconds, alternate.Timezone).Offset == local.Offset)
        {
            if (!WeatherCodeMapper.IsKnown(result.Current!.WeatherCode) &&
                HasObservation(alternate) && WeatherCodeMapper.IsKnown(alternate.Current!.WeatherCode))
            {
                result.Current = alternate.Current;
                result.SupplementalSources["current"] = alternateName;
            }
            var days = Days(result.Daily);
            foreach (var (date, row) in Days(alternate.Daily))
            {
                if (date < local.Date || date >= local.Date.AddDays(7) || !row.Complete ||
                    (days.TryGetValue(date, out var existing) && existing.Complete)) continue;
                days[date] = row;
                result.SupplementalSources[date.ToString("yyyy-MM-dd", Invariant)] = alternateName;
            }
            var hours = Hours(result.Hourly);
            var first = local.Date.AddHours(local.Hour);
            foreach (var (time, row) in Hours(alternate.Hourly))
            {
                if (time < first || time >= first.AddHours(24) || !row.Complete ||
                    (hours.TryGetValue(time, out var existing) && existing.Complete)) continue;
                hours[time] = row;
                result.SupplementalSources[time.ToString("yyyy-MM-ddTHH:mm", Invariant)] = alternateName;
            }
            result.Daily = BuildDays(days, local.Date);
            result.Hourly = BuildHours(hours, first);
            if (alternateName == SettingsService.WeatherDataSourceMsn)
            {
                foreach (var key in result.SupplementalSources.Keys)
                    if (alternate.MsnConditions.TryGetValue(key, out var sample)) result.MsnConditions[key] = sample;
            }
            return result;
        }
        return Normalize(result, now);
    }

    private static WeatherData Normalize(WeatherData data, DateTimeOffset now)
    {
        var local = CityTime(now, data.UtcOffsetSeconds, data.Timezone);
        data.Daily = BuildDays(Days(data.Daily), local.Date);
        data.Hourly = BuildHours(Hours(data.Hourly), local.Date.AddHours(local.Hour));
        return data;
    }

    // Older snapshots have no raw provider fields. An ambiguous legacy MSN
    // condition is neutral until a fresh request can establish its meaning.
    internal static void PrepareLegacy(WeatherCachedForecast entry)
    {
        if (entry.Data is { } cached)
        {
            cached.MsnConditions ??= [];
            cached.SupplementalSources ??= [];
            if (cached.Hourly is { } hours) hours.Daylight ??= [];
        }
        if (entry.ParserVersion >= WeatherCachedForecast.CurrentParserVersion ||
            entry.ActualSource != SettingsService.WeatherDataSourceMsn || entry.Data is not { } data) return;
        static int Repair(int code) => code is 29 or 45 or 77 ? WeatherCodeMapper.UnknownCode : code;
        if (data.Current is { } current) current.WeatherCode = Repair(current.WeatherCode);
        foreach (var codes in new[] { data.Daily?.WeatherCode, data.Hourly?.WeatherCode })
        {
            if (codes is null) continue;
            for (int i = 0; i < codes.Count; i++) codes[i] = Repair(codes[i]);
        }
    }

    internal static WeatherDaily? FromDate(WeatherDaily? daily, DateTime date) =>
        daily is null || daily.Time.Count == 0 || daily.Time[0] == date.ToString("yyyy-MM-dd", Invariant)
            ? daily : BuildDays(Days(daily), date);

    private static T At<T>(List<T>? values, int i, T missing) =>
        values is not null && i < values.Count ? values[i] : missing;

    private static double Probability(List<double>? values, int i) =>
        At(values, i, double.NaN) is >= 0 and <= 100 ? values![i] : double.NaN;

    private static SortedDictionary<DateTime, Day> Days(WeatherDaily? value)
    {
        var result = new SortedDictionary<DateTime, Day>();
        if (value?.Time is not { } times) return result;
        for (int i = 0; i < times.Count; i++)
        {
            if (!DateTime.TryParseExact(times[i], "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date)) continue;
            var day = new Day(At(value.WeatherCode, i, -1), At(value.TemperatureMin, i, double.NaN),
                At(value.TemperatureMax, i, double.NaN), Probability(value.PrecipitationProbabilityMax, i),
                At(value.UvIndexMax, i, double.NaN), At(value.Sunrise, i, ""), At(value.Sunset, i, ""));
            if (!result.TryGetValue(date, out var previous) || !previous.Complete) result[date] = day;
        }
        return result;
    }

    private static SortedDictionary<DateTime, Hour> Hours(WeatherHourly? value)
    {
        var result = new SortedDictionary<DateTime, Hour>();
        if (value?.Time is not { } times) return result;
        for (int i = 0; i < times.Count; i++)
        {
            if (!DateTime.TryParseExact(times[i], "yyyy-MM-ddTHH:mm", Invariant, DateTimeStyles.None, out var time)) continue;
            var row = new Hour(At(value.WeatherCode, i, -1), At(value.Temperature, i, double.NaN),
                Probability(value.PrecipitationProbability, i), At(value.Daylight, i, -1));
            if (!result.TryGetValue(time, out var previous) || !previous.Complete) result[time] = row;
        }
        return result;
    }

    private static WeatherDaily? BuildDays(SortedDictionary<DateTime, Day> days, DateTime start)
    {
        var result = new WeatherDaily();
        foreach (var (date, row) in days)
        {
            if (date < start || date >= start.AddDays(10)) continue;
            result.Time.Add(date.ToString("yyyy-MM-dd", Invariant));
            result.WeatherCode.Add(row.Code);
            result.TemperatureMin.Add(row.Low);
            result.TemperatureMax.Add(row.High);
            result.UvIndexMax.Add(row.Uv);
            result.PrecipitationProbabilityMax.Add(row.Pop);
            result.Sunrise.Add(row.Rise);
            result.Sunset.Add(row.Set);
        }
        return result.Time.Count == 0 ? null : result;
    }

    private static WeatherHourly? BuildHours(SortedDictionary<DateTime, Hour> hours, DateTime start)
    {
        var result = new WeatherHourly();
        foreach (var (time, row) in hours)
        {
            if (time < start || time >= start.AddDays(10)) continue;
            result.Time.Add(time.ToString("yyyy-MM-ddTHH:mm", Invariant));
            result.WeatherCode.Add(row.Code);
            result.Temperature.Add(row.Temp);
            result.PrecipitationProbability.Add(row.Pop);
            result.Daylight.Add(row.Daylight);
        }
        return result.Time.Count == 0 ? null : result;
    }
}
