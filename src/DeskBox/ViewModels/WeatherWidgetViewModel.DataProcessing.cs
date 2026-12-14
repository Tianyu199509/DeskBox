using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeskBox.ViewModels;

public sealed partial class WeatherWidgetViewModel
{
    private bool _wasActiveBeforeHide;
    private DispatcherQueueTimer? _forecastClock;

    // Advance cached samples at the city's next hour without changing network
    // refresh or retry cadence. Hidden widgets catch up on reveal.
    private void ScheduleForecastClock()
    {
        _forecastClock?.Stop();
        if (_isDisposed || !_isWindowRevealCompleted || _dispatcherQueue is null ||
            _weatherData is null || (_weatherData.Hourly is null && _weatherData.Daily is null))
        {
            return;
        }

        if (_forecastClock is null)
        {
            _forecastClock = _dispatcherQueue.CreateTimer();
            _forecastClock.IsRepeating = false;
            _forecastClock.Tick += ForecastClock_Tick;
        }

        var now = ResolveTargetCityNow(_weatherData.UtcOffsetSeconds, _weatherData.Timezone, null);
        _forecastClock.Interval = TimeSpan.FromHours(now.Hour + 1) - now.TimeOfDay + TimeSpan.FromSeconds(1);
        _forecastClock.Start();
    }

    private void ForecastClock_Tick(DispatcherQueueTimer sender, object args) => AdvanceForecastClock();

    private void AdvanceForecastClock()
    {
        if (!_isDisposed && _isWindowRevealCompleted && _weatherData?.Current is not null)
        {
            ApplyWeatherData(_weatherData);
        }
    }

    public bool IsLoading => _isRefreshing && !_hasData;

    internal void OnAdapterWindowVisibilityChanged(bool isVisible)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!isVisible)
        {
            _wasActiveBeforeHide |= _isWindowRevealCompleted || (_refreshTimer?.IsRunning == true);
            OnWindowVisibilityChanged(false);
            return;
        }

        OnWindowVisibilityChanged(true);
        if (_wasActiveBeforeHide)
        {
            _wasActiveBeforeHide = false;
            _isWindowRevealCompleted = true;
            StartNetworkWatch();
            ScheduleRefresh();
            AdvanceForecastClock();
            if (!_hasData ||
                _weatherData?.IsStale == true ||
                DateTimeOffset.UtcNow >= _automaticRefreshNotBeforeUtc)
            {
                _ = RefreshAsync();
            }
        }
    }

    internal TimeSpan GetConfiguredRefreshInterval()
    {
        int minutes = _settingsService is null
            ? 30
            : Math.Clamp(
                _settingsService.Settings.Weather.WeatherRefreshIntervalMinutes,
                SettingsService.WeatherRefreshMinMinutes,
                SettingsService.WeatherRefreshMaxMinutes);
        return TimeSpan.FromMinutes(minutes);
    }

    internal void ApplyWeatherData(WeatherData data)
    {
        if (data.Current is null)
        {
            return;
        }

        var current = data.Current;
        var today = ResolveTargetCityNow(data.UtcOffsetSeconds, data.Timezone, null).Date;
        if (data.FetchedAtUtc != default)
            data.Daily = WeatherForecastQuality.FromDate(data.Daily, today);
        UpdateProvenance(data);

        IsDay = current.IsDay == 1;
        CurrentWeatherCode = current.WeatherCode;
        CurrentCondition = WeatherCodeMapper.GetCondition(current.WeatherCode);
        CurrentIconGlyph = WeatherCodeMapper.GetGlyph(current.WeatherCode, IsDay);
        CurrentIcon = CreateIcon(current.WeatherCode, IsDay);
        CurrentDescription = WeatherCodeMapper.GetDescription(current.WeatherCode, _localizationService);
        CurrentTemperatureText = FormatTemperature(current.Temperature);

        ApparentTemperatureText = _localizationService.Format("Weather.FeelsLike", FormatTemperature(current.ApparentTemperature, abbreviated: true));

        HumidityValueText = current.Humidity is >= 0 and <= 100 ? $"{(int)current.Humidity}%" : "—";
        HumidityText = _localizationService.Format("Weather.HumidityLabel", HumidityValueText);

        WindValueText = FormatWindSpeed(current.WindSpeed);
        WindText = $"{WindValueText} {GetWindDirectionText(current.WindDirection)}";

        PressureValueText = current.Pressure > 0 ? $"{(int)current.Pressure} hPa" : "—";
        PressureText = _localizationService.Format("Weather.PressureLabel", PressureValueText);

        LocationDisplay = string.IsNullOrWhiteSpace(data.LocationName)
            ? _locationName
            : data.LocationName;

        // Daily forecast
        if (data.Daily is not null)
        {
            PopulateDailyForecast(data.Daily, today);
        }
        else
        {
            DailyForecast.Clear();
            _cachedDailyForecastItemsSource = [];
            OnPropertyChanged(nameof(DailyForecastItemsSource));
        }

        var day = data.Daily;
        bool hasToday = day is { Time.Count: > 0 } && day.Time[0] ==
            today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        UvIndexValueText = hasToday && day!.UvIndexMax.Count > 0 && double.IsFinite(day.UvIndexMax[0])
            ? $"{day.UvIndexMax[0]:0}" : "—";
        UvIndexText = _localizationService.Format("Weather.UVLabel", UvIndexValueText);
        PrecipitationValueText = hasToday && day!.PrecipitationProbabilityMax.Count > 0 &&
            day.PrecipitationProbabilityMax[0] is >= 0 and <= 100
            ? $"{(int)day.PrecipitationProbabilityMax[0]}%" : "—";
        PrecipitationText = PrecipitationValueText == "—" ? string.Empty :
            _localizationService.Format("Weather.PrecipChance", PrecipitationValueText);
        SunriseText = hasToday && day!.Sunrise.Count > 0 ? FormatTime(day.Sunrise[0]) : string.Empty;
        SunsetText = hasToday && day!.Sunset.Count > 0 ? FormatTime(day.Sunset[0]) : string.Empty;

        // Hourly forecast
        if (data.Hourly is not null)
        {
            PopulateHourlyForecast(data.Hourly, data.UtcOffsetSeconds, data.Timezone, data.Daily);
        }
        else
        {
            HourlyForecast.Clear();
            _cachedHourlyForecastItemsSource = [];
            OnPropertyChanged(nameof(HourlyForecastItemsSource));
        }

        UpdateOutlook(data);
        ScheduleForecastClock();

        // Update rich skin gradient based on condition
        UpdateRichSkinColors();

        // Raise all visibility/animation property changes
        OnPropertyChanged(nameof(ForecastVisibility));
        OnPropertyChanged(nameof(WeekForecastVisibility));
        OnPropertyChanged(nameof(SunriseVisibility));
        OnPropertyChanged(nameof(UvIndexVisibility));
        OnPropertyChanged(nameof(PrecipitationVisibility));
        OnPropertyChanged(nameof(HumidityVisibility));
        OnPropertyChanged(nameof(WindVisibility));
        OnPropertyChanged(nameof(PressureVisibility));
        OnPropertyChanged(nameof(RainAnimationVisibility));
        OnPropertyChanged(nameof(SnowAnimationVisibility));
        OnPropertyChanged(nameof(ThunderAnimationVisibility));
        OnPropertyChanged(nameof(ClearAnimationVisibility));
        OnPropertyChanged(nameof(MiniHumidityText));
        OnPropertyChanged(nameof(MiniWindText));
        OnPropertyChanged(nameof(MiniPrecipText));
        OnPropertyChanged(nameof(MiniHumidityVisibility));
        OnPropertyChanged(nameof(MiniWindVisibility));
        OnPropertyChanged(nameof(MiniPrecipVisibility));
        OnPropertyChanged(nameof(MiniLocationVisibility));
        OnPropertyChanged(nameof(MiniDescriptionVisibility));
        OnPropertyChanged(nameof(MiniDetailsVisibility));
    }

    private void UpdateRichSkinColors()
    {
        // Each Rich gradient stop keeps at least a 4.5:1 contrast ratio against
        // white text. The same pair is also reused by the collapsed capsule so
        // both presentations remain visually identical.
        (Color top, Color bottom) = _currentCondition switch
        {
            WeatherCodeMapper.WeatherCondition.Clear when IsDay =>
                (Color.FromArgb(0xFF, 0x1F, 0x5F, 0x9B), Color.FromArgb(0xFF, 0x2D, 0x72, 0x97)),
            WeatherCodeMapper.WeatherCondition.Clear when !IsDay =>
                (Color.FromArgb(0xFF, 0x10, 0x19, 0x2E), Color.FromArgb(0xFF, 0x29, 0x3D, 0x69)),
            WeatherCodeMapper.WeatherCondition.Cloudy =>
                (Color.FromArgb(0xFF, 0x3C, 0x52, 0x66), Color.FromArgb(0xFF, 0x52, 0x68, 0x78)),
            WeatherCodeMapper.WeatherCondition.Rain or WeatherCodeMapper.WeatherCondition.Drizzle =>
                (Color.FromArgb(0xFF, 0x40, 0x5D, 0x79), Color.FromArgb(0xFF, 0x18, 0x2B, 0x42)),
            WeatherCodeMapper.WeatherCondition.Snow or WeatherCodeMapper.WeatherCondition.Sleet =>
                (Color.FromArgb(0xFF, 0x4B, 0x69, 0x7A), Color.FromArgb(0xFF, 0x5C, 0x72, 0x7E)),
            WeatherCodeMapper.WeatherCondition.Thunderstorm =>
                (Color.FromArgb(0xFF, 0x25, 0x21, 0x3E), Color.FromArgb(0xFF, 0x51, 0x4B, 0x74)),
            WeatherCodeMapper.WeatherCondition.Fog =>
                (Color.FromArgb(0xFF, 0x53, 0x62, 0x6F), Color.FromArgb(0xFF, 0x60, 0x71, 0x7E)),
            _ => (Color.FromArgb(0xFF, 0x28, 0x5F, 0x8E), Color.FromArgb(0xFF, 0x3C, 0x76, 0x94))
        };

        RichBackdropTopColor = top;
        RichBackdropBottomColor = bottom;

        bool needsLightText = UsesRichSkin && ShouldUseLightText(top, bottom);
        if (RichSkinUsesLightText != needsLightText)
        {
            RichSkinUsesLightText = needsLightText;
            OnPropertyChanged(nameof(RichSkinUsesLightText));
        }

        OnPropertyChanged(nameof(RichBackdropTopColor));
        OnPropertyChanged(nameof(RichBackdropBottomColor));
    }

    private void PopulateDailyForecast(WeatherDaily daily, DateTime today)
    {
        int count = Math.Min(daily.Time.Count, 7);
        bool requiresItemsSourceRefresh =
            DailyForecast.Count != count ||
            _cachedDailyForecastItemsSource.Length != count;

        // First pass: find the overall weekly min/max for the temperature range bar
        double weekMin = double.MaxValue, weekMax = double.MinValue;
        for (int i = 0; i < count; i++)
        {
            double tMax = i < daily.TemperatureMax.Count ? daily.TemperatureMax[i] : double.NaN;
            double tMin = i < daily.TemperatureMin.Count ? daily.TemperatureMin[i] : double.NaN;
            if (tMax > weekMax) weekMax = tMax;
            if (tMin < weekMin) weekMin = tMin;
        }
        double weekRange = weekMax - weekMin;
        if (!double.IsFinite(weekRange) || weekRange < 1) weekRange = 1; // avoid division by zero

        string lang = _localizationService.CurrentCultureName;
        for (int i = 0; i < count; i++)
        {
            string dateStr = i < daily.Time.Count ? daily.Time[i] : string.Empty;
            int wmoCode = i < daily.WeatherCode.Count ? daily.WeatherCode[i] : -1;
            double tempMax = i < daily.TemperatureMax.Count ? daily.TemperatureMax[i] : double.NaN;
            double tempMin = i < daily.TemperatureMin.Count ? daily.TemperatureMin[i] : double.NaN;
            double precipProb = i < daily.PrecipitationProbabilityMax.Count ? daily.PrecipitationProbabilityMax[i] : double.NaN;

            string dayLabel;
            if (dateStr == today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            {
                dayLabel = _localizationService.T("Weather.Today");
            }
            else if (dateStr == today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            {
                dayLabel = _localizationService.T("Weather.Tomorrow");
            }
            else
            {
                dayLabel = ParseDateToDayLabel(dateStr, lang);
            }

            bool validRange = double.IsFinite(tempMin) && double.IsFinite(tempMax) && tempMax >= tempMin;
            double barOffset = validRange ? Math.Clamp((tempMin - weekMin) / weekRange, 0, 1) : 0;
            double barWidth = validRange ? Math.Clamp((tempMax - tempMin) / weekRange, 0.04, 1) : 0; // minimum visible width
            string iconGlyph = WeatherCodeMapper.GetGlyph(wmoCode, isDay: true);
            ImageSource? icon = CreateIcon(wmoCode, isDay: true);
            string description = WeatherCodeMapper.GetDescription(wmoCode, _localizationService);
            string tempMaxText = FormatTemperature(tempMax, abbreviated: true);
            string tempMinText = FormatTemperature(tempMin, abbreviated: true);
            string precipitationText = _showPrecipitation && precipProb is >= 0 and <= 100
                ? $"{(int)precipProb}%" : string.Empty;

            if (i < DailyForecast.Count)
            {
                WeatherDayViewModel existing = DailyForecast[i];
                bool barGeometryChanged =
                    Math.Abs(existing.TempBarOffset - barOffset) > 0.001 ||
                    Math.Abs(existing.TempBarWidth - barWidth) > 0.001;
                if (barGeometryChanged)
                {
                    // TempBarMarginConverter binds to the item DataContext itself, so
                    // replace the slot only when the relative bar geometry actually shifts.
                    DailyForecast[i] = new WeatherDayViewModel
                    {
                        DayLabel = dayLabel,
                        IconGlyph = iconGlyph,
                        Icon = icon,
                        Description = description,
                        TempMaxText = tempMaxText,
                        TempMinText = tempMinText,
                        PrecipitationText = precipitationText,
                        TempBarOffset = barOffset,
                        TempBarWidth = barWidth
                    };
                    requiresItemsSourceRefresh = true;
                }
                else
                {
                    existing.DayLabel = dayLabel;
                    existing.IconGlyph = iconGlyph;
                    existing.Icon = icon;
                    existing.Description = description;
                    existing.TempMaxText = tempMaxText;
                    existing.TempMinText = tempMinText;
                    existing.PrecipitationText = precipitationText;
                    existing.TempBarOffset = barOffset;
                    existing.TempBarWidth = barWidth;
                }
            }
            else
            {
                DailyForecast.Add(new WeatherDayViewModel
                {
                    DayLabel = dayLabel,
                    IconGlyph = iconGlyph,
                    Icon = icon,
                    Description = description,
                    TempMaxText = tempMaxText,
                    TempMinText = tempMinText,
                    PrecipitationText = precipitationText,
                    TempBarOffset = barOffset,
                    TempBarWidth = barWidth
                });
                requiresItemsSourceRefresh = true;
            }
        }

        while (DailyForecast.Count > count)
        {
            DailyForecast.RemoveAt(DailyForecast.Count - 1);
            requiresItemsSourceRefresh = true;
        }

        if (requiresItemsSourceRefresh)
        {
            _cachedDailyForecastItemsSource = [.. DailyForecast];
            OnPropertyChanged(nameof(DailyForecastItemsSource));
        }
    }

    private static readonly object s_svgIconCacheGate = new();
    private static readonly Dictionary<string, SvgImageSource> s_svgIconCache = new(StringComparer.Ordinal);

    internal static void ClearIconCache()
    {
        lock (s_svgIconCacheGate)
        {
            s_svgIconCache.Clear();
        }
    }

    private ImageSource? CreateIcon(int wmoCode, bool isDay)
    {
        Uri uri = WeatherCodeMapper.GetIconUri(wmoCode, isDay, _iconStyle);
        string key = uri.AbsoluteUri;
        bool canShareOnUiThread = _dispatcherQueue?.HasThreadAccess == true;
        if (canShareOnUiThread)
        {
            lock (s_svgIconCacheGate)
            {
                if (s_svgIconCache.TryGetValue(key, out SvgImageSource? cached))
                {
                    return cached;
                }
            }
        }

        try
        {
            var created = new SvgImageSource(uri);
            if (canShareOnUiThread)
            {
                lock (s_svgIconCacheGate)
                {
                    if (s_svgIconCache.Count >= 128)
                    {
                        s_svgIconCache.Clear();
                    }

                    s_svgIconCache[key] = created;
                }
            }

            return created;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Only reachable in hosts without a live XAML runtime (the
            // headless test host): SvgImageSource construction needs one.
            // The icon simply stays unmaterialized there.
            return null;
        }
    }

    private void PopulateHourlyForecast(
        WeatherHourly hourly,
        int? utcOffsetSeconds = null,
        string? timezone = null,
        WeatherDaily? daily = null)
    {
        DateTimeOffset utcNow = DateTimeOffset.UtcNow;
        var cityNow = ResolveTargetCityNow(utcOffsetSeconds, timezone, utcNow);
        int startIndex = FindCurrentHourIndex(hourly.Time, utcOffsetSeconds, timezone, utcNow);
        int targetCount = Math.Max(0, Math.Min(24, hourly.Time.Count - startIndex));
        bool requiresItemsSourceRefresh =
            HourlyForecast.Count != targetCount ||
            _cachedHourlyForecastItemsSource.Length != targetCount;
        double textSize = this.ForecastHourTextSize;

        for (int i = 0; i < targetCount; i++)
        {
            int idx = startIndex + i;
            if (idx >= hourly.Time.Count)
            {
                targetCount = i;
                break;
            }

            string timeStr = hourly.Time[idx];
            double temp = idx < hourly.Temperature.Count ? hourly.Temperature[idx] : double.NaN;
            double precip = idx < hourly.PrecipitationProbability.Count ? hourly.PrecipitationProbability[idx] : double.NaN;
            int wmoCode = idx < hourly.WeatherCode.Count ? hourly.WeatherCode[idx] : -1;

            string hourLabel = FormatHourLabel(timeStr);
            if (_localizationService.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                hourLabel = hourLabel.Replace(":00", _localizationService.CurrentCultureName == "zh-TW" ? "時" : "时", StringComparison.Ordinal);
            }
            bool isDaytime = IsDaytimeHour(timeStr, daily, idx < hourly.Daylight.Count ? hourly.Daylight[idx] : -1);
            string temperatureText = FormatTemperature(temp, abbreviated: true);
            string precipitationText = precip is >= 0 and <= 100 ? $"{(int)precip}%" : "—";
            string iconGlyph = WeatherCodeMapper.GetGlyph(wmoCode, isDaytime);
            ImageSource? icon = CreateIcon(wmoCode, isDaytime);
            bool isCurrentHour = i == 0 && MatchesForecastHour(timeStr, cityNow);

            if (i < HourlyForecast.Count)
            {
                WeatherHourViewModel existing = HourlyForecast[i];
                existing.HourLabel = hourLabel;
                existing.TemperatureText = temperatureText;
                existing.PrecipitationText = precipitationText;
                existing.IconGlyph = iconGlyph;
                existing.Icon = icon;
                existing.IsCurrentHour = isCurrentHour;
                existing.ForecastHourTextSize = textSize;
            }
            else
            {
                HourlyForecast.Add(new WeatherHourViewModel
                {
                    HourLabel = hourLabel,
                    TemperatureText = temperatureText,
                    PrecipitationText = precipitationText,
                    IconGlyph = iconGlyph,
                    Icon = icon,
                    IsCurrentHour = isCurrentHour,
                    ForecastHourTextSize = textSize
                });
                requiresItemsSourceRefresh = true;
            }
        }

        while (HourlyForecast.Count > targetCount)
        {
            HourlyForecast.RemoveAt(HourlyForecast.Count - 1);
            requiresItemsSourceRefresh = true;
        }

        if (requiresItemsSourceRefresh)
        {
            _cachedHourlyForecastItemsSource = [.. HourlyForecast];
            OnPropertyChanged(nameof(HourlyForecastItemsSource));
        }
    }

    // The first available sample can be tomorrow or a fallback from a past
    // hour. Highlight only the actual wall-clock slot in the forecast city.
    internal static bool MatchesForecastHour(string time, DateTimeOffset cityNow) =>
        DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var slot) &&
        slot.Date == cityNow.Date && slot.Hour == cityNow.Hour;

    internal static int FindCurrentHourIndex(
        IReadOnlyList<string> times,
        int? utcOffsetSeconds = null,
        string? timezone = null,
        DateTimeOffset? utcNowOverride = null)
    {
        if (times.Count == 0)
        {
            return 0;
        }

        DateTimeOffset targetNow = ResolveTargetCityNow(utcOffsetSeconds, timezone, utcNowOverride);
        string nowPrefix = targetNow.ToString("yyyy-MM-ddTHH", System.Globalization.CultureInfo.InvariantCulture);
        for (int i = 0; i < times.Count; i++)
        {
            if (!string.IsNullOrEmpty(times[i]) &&
                times[i].StartsWith(nowPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        DateTime targetWallClock = targetNow.DateTime;
        int lastAtOrBefore = -1;
        DateTime lastAtOrBeforeTime = default;
        int firstAfter = -1;

        for (int i = 0; i < times.Count; i++)
        {
            if (!DateTimeOffset.TryParse(
                    times[i],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out DateTimeOffset parsed))
            {
                continue;
            }

            DateTime slotWallClock = parsed.DateTime;
            if (slotWallClock <= targetWallClock)
            {
                lastAtOrBefore = i;
                lastAtOrBeforeTime = slotWallClock;
            }
            else if (firstAfter < 0)
            {
                firstAfter = i;
            }
        }

        if (lastAtOrBefore >= 0 &&
            (firstAfter >= 0 || targetWallClock - lastAtOrBeforeTime <= TimeSpan.FromHours(3)))
        {
            return lastAtOrBefore;
        }

        return firstAfter >= 0 ? firstAfter : 0;
    }

    private static DateTimeOffset ResolveTargetCityNow(
        int? utcOffsetSeconds,
        string? timezone,
        DateTimeOffset? utcNowOverride)
    {
        return WeatherForecastQuality.CityTime(utcNowOverride ?? DateTimeOffset.UtcNow, utcOffsetSeconds, timezone);
    }

    internal static bool IsDaytimeHour(string isoTime, WeatherDaily? daily, int explicitDay = -1)
    {
        if (explicitDay is 0 or 1) return explicitDay == 1;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!DateTimeOffset.TryParse(isoTime, culture, System.Globalization.DateTimeStyles.None, out var slot))
            return true;
        int index = daily?.Time.IndexOf(slot.ToString("yyyy-MM-dd", culture)) ?? -1;
        if (daily is not null && index >= 0 && index < daily.Sunrise.Count && index < daily.Sunset.Count &&
            DateTimeOffset.TryParse(daily.Sunrise[index], culture, System.Globalization.DateTimeStyles.None, out var rise) &&
            DateTimeOffset.TryParse(daily.Sunset[index], culture, System.Globalization.DateTimeStyles.None, out var set) &&
            rise.TimeOfDay < set.TimeOfDay)
        {
            return slot.TimeOfDay >= rise.TimeOfDay && slot.TimeOfDay < set.TimeOfDay;
        }
        return slot.Hour >= 6 && slot.Hour < 19;
    }

    private static string FormatHourLabel(string isoTime)
    {
        if (DateTimeOffset.TryParse(
                isoTime,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateTimeOffset dt))
        {
            return dt.Hour == 0 ? "0:00" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{dt.Hour}:00");
        }

        return string.Empty;
    }

    private static string FormatTime(string isoTime)
    {
        if (DateTimeOffset.TryParse(
                isoTime,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateTimeOffset dt))
        {
            return dt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    private static string ParseDateToDayLabel(string dateStr, string language)
    {
        if (DateTimeOffset.TryParse(
                dateStr,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateTimeOffset dt))
        {
            var culture = LocalizationService.GetGregorianCulture(language);
            return dt.ToString("ddd", culture);
        }

        return dateStr;
    }

    internal string FormatTemperature(double celsius, bool abbreviated = false)
    {
        if (!double.IsFinite(celsius)) return "—";
        double value = _temperatureUnit == SettingsService.WeatherTemperatureUnitFahrenheit
            ? celsius * 9 / 5 + 32
            : celsius;
        string unit = _temperatureUnit == SettingsService.WeatherTemperatureUnitFahrenheit
            ? "\u00B0F" : abbreviated ? "\u00B0" : "\u00B0C";
        return $"{WeatherData.RoundedDegrees(value)}{unit}";
    }

    private string FormatWindSpeed(double kmh)
    {
        if (!double.IsFinite(kmh)) return "—";
        double value;
        string unit;
        if (_windSpeedUnit == SettingsService.WeatherWindSpeedUnitMs)
        {
            value = kmh / 3.6;
            unit = "m/s";
        }
        else if (_windSpeedUnit == SettingsService.WeatherWindSpeedUnitMph)
        {
            value = kmh / 1.609;
            unit = "mph";
        }
        else
        {
            value = kmh;
            unit = "km/h";
        }

        return $"{Math.Round(value, 1)} {unit}";
    }

    private string GetWindDirectionText(double direction)
    {
        if (direction is not (>= 0 and <= 360)) return string.Empty;
        string[] keys = ["Weather.Wind.N", "Weather.Wind.NE", "Weather.Wind.E", "Weather.Wind.SE", "Weather.Wind.S", "Weather.Wind.SW", "Weather.Wind.W", "Weather.Wind.NW"];
        int index = (int)Math.Round(direction / 45) % 8;
        return _localizationService.T(keys[index]);
    }

}
