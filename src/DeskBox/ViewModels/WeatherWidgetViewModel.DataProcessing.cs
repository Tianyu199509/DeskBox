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
        if (_isDisposed || !_isWindowRevealCompleted || !_showForecast ||
            _dispatcherQueue is null || _weatherData?.Hourly is not { Time.Count: > 0 })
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
        if (!_isDisposed && _isWindowRevealCompleted && _showForecast &&
            _weatherData is { Current: not null, Hourly: { } hourly } data)
        {
            PopulateHourlyForecast(hourly, data.UtcOffsetSeconds, data.Timezone);
            UpdateOutlook(data);
            ScheduleForecastClock();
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
            _refreshTimer?.Start();
            AdvanceForecastClock();
            if (!_hasData ||
                _weatherData?.IsStale == true ||
                DateTimeOffset.UtcNow >= _automaticRefreshNotBeforeUtc)
            {
                _ = RefreshAsync();
            }
        }
    }

    private async Task LoadCachedWeatherAsync()
    {
        WeatherCacheState state = await _weatherService.LoadCacheStateAsync();
        if (_isDisposed)
        {
            return;
        }

        WeatherCachedForecast? forecast = state.LastForecast;
        if (forecast?.IsValid == true &&
            forecast.Data is not null &&
            CanUseCachedForecast(forecast))
        {
            _latitude = forecast.Latitude;
            _longitude = forecast.Longitude;
            _locationName = forecast.LocationName;
            _locationInitialized = true;
            _locationResolvedAtUtc = state.LastLocation?.IsValid == true &&
                WeatherCacheStore.IsSameLocation(
                    state.LastLocation.Latitude,
                    state.LastLocation.Longitude,
                    forecast.Latitude,
                    forecast.Longitude)
                    ? state.LastLocation.ResolvedAtUtc
                    : default;

            TimeSpan refreshInterval = GetConfiguredRefreshInterval();
            bool isStale = DateTimeOffset.UtcNow - forecast.FetchedAtUtc >= refreshInterval;
            forecast.Data.LocationName = forecast.LocationName;
            forecast.Data.IsStale = isStale;
            forecast.Data.IsFallback = !string.Equals(
                forecast.RequestedSource,
                forecast.ActualSource,
                StringComparison.Ordinal);
            _weatherData = forecast.Data;
            ApplyWeatherData(forecast.Data);
            HasData = true;
            _automaticRefreshNotBeforeUtc = isStale
                ? DateTimeOffset.MinValue
                : forecast.FetchedAtUtc + refreshInterval;
            App.Log(
                $"[WeatherWidget] Restored cached forecast " +
                $"location='{forecast.LocationName}' stale={isStale}");
            return;
        }

        if ((_settingsService?.Settings.Weather.WeatherAutoLocation ?? true) &&
            state.LastLocation?.IsValid == true)
        {
            _latitude = state.LastLocation.Latitude;
            _longitude = state.LastLocation.Longitude;
            _locationName = state.LastLocation.Name;
            _locationInitialized = true;
            _locationResolvedAtUtc = state.LastLocation.ResolvedAtUtc;
        }
    }

    private bool CanUseCachedForecast(WeatherCachedForecast forecast)
    {
        if (_settingsService is null || _settingsService.Settings.Weather.WeatherAutoLocation)
        {
            return true;
        }

        WeatherSettingsSlice weather = _settingsService.Settings.Weather;
        if (weather.WeatherLatitude != 0 || weather.WeatherLongitude != 0)
        {
            return WeatherCacheStore.IsSameLocation(
                weather.WeatherLatitude,
                weather.WeatherLongitude,
                forecast.Latitude,
                forecast.Longitude);
        }

        return !string.IsNullOrWhiteSpace(weather.WeatherCityName) &&
            string.Equals(
                weather.WeatherCityName.Trim(),
                forecast.LocationName.Trim(),
                StringComparison.OrdinalIgnoreCase);
    }

    private async Task EnsureLocationAsync()
    {
        string lang = _localizationService.CurrentCultureName;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_settingsService is null)
        {
            if (_locationInitialized &&
                now - _locationResolvedAtUtc < WeatherRefreshBackoffPolicy.LocationReuseDuration)
            {
                return;
            }

            // No settings service: try auto-detect, fall back to a well-known default.
            var autoLoc = await WindowsLocationHelper.GetLocationAsync(_localizationService);
            if (autoLoc is not null)
            {
                _latitude = autoLoc.Value.Lat;
                _longitude = autoLoc.Value.Lon;
                _locationName = RefineLocationName(autoLoc.Value.Lat, autoLoc.Value.Lon, autoLoc.Value.Name, lang);
                _locationInitialized = true;
                _locationResolvedAtUtc = now;
                _locationRetryNotBeforeUtc = default;
                IsUsingFallbackLocation = false;
                await _weatherService.SaveResolvedLocationAsync(
                    _latitude,
                    _longitude,
                    _locationName,
                    now);
            }
            else
            {
                _latitude = 39.9042;
                _longitude = 116.4074;
                _locationName = _localizationService.T("Weather.LocationFallbackCity");
                _locationInitialized = true;
                _locationRetryNotBeforeUtc = now + WeatherRefreshBackoffPolicy.LocationFailureDelay;
                IsUsingFallbackLocation = true;
            }
            return;
        }

        WeatherSettingsSlice weather = _settingsService.Settings.Weather;
        if (weather.WeatherAutoLocation)
        {
            if (_locationInitialized && now < _locationRetryNotBeforeUtc)
            {
                return;
            }

            if (_locationInitialized &&
                !IsUsingFallbackLocation &&
                now - _locationResolvedAtUtc < WeatherRefreshBackoffPolicy.LocationReuseDuration)
            {
                return;
            }

            // Try Windows location API + multi-source IP fallback
            var result = await WindowsLocationHelper.GetLocationAsync(_localizationService);
            if (result is not null)
            {
                _latitude = result.Value.Lat;
                _longitude = result.Value.Lon;
                _locationName = RefineLocationName(result.Value.Lat, result.Value.Lon, result.Value.Name, lang);
                _locationInitialized = true;
                _locationResolvedAtUtc = now;
                _locationRetryNotBeforeUtc = default;
                IsUsingFallbackLocation = false;
                await _weatherService.SaveResolvedLocationAsync(
                    _latitude,
                    _longitude,
                    _locationName,
                    now);
                return;
            }

            _locationRetryNotBeforeUtc = now + WeatherRefreshBackoffPolicy.LocationFailureDelay;
            if (_locationInitialized)
            {
                App.Log("[Weather] Auto-location failed, retaining cached location");
                return;
            }

            // Auto-location failed: if user has a saved city, use it.
            // Otherwise fall back to a well-known default so the widget still shows data.
            App.Log("[Weather] Auto-location failed, using saved city or default");
            if (!string.IsNullOrWhiteSpace(weather.WeatherCityName))
            {
                var item = await _weatherService.ResolveCityAsync(
                    weather.WeatherCityName,
                    lang);
                if (item is not null)
                {
                    _latitude = item.Latitude;
                    _longitude = item.Longitude;
                    _locationName = item.DisplayName;
                    _locationInitialized = true;
                    _locationResolvedAtUtc = now;
                    IsUsingFallbackLocation = false;
                    return;
                }
            }

            // Last resort: use a neutral default so the widget renders something.
            _latitude = 39.9042;
            _longitude = 116.4074;
            _locationName = _localizationService.T("Weather.LocationFallbackCity");
            _locationInitialized = true;
            IsUsingFallbackLocation = true;
        }
        else
        {
            if (weather.WeatherLatitude != 0 || weather.WeatherLongitude != 0)
            {
                _latitude = weather.WeatherLatitude;
                _longitude = weather.WeatherLongitude;
                _locationName = weather.WeatherCityName;
                _locationInitialized = true;
                _locationResolvedAtUtc = now;
                IsUsingFallbackLocation = false;
            }
            else
            {
                // Try to resolve the saved city name
                if (!string.IsNullOrWhiteSpace(weather.WeatherCityName))
                {
                    var item = await _weatherService.ResolveCityAsync(
                        weather.WeatherCityName,
                        lang);
                    if (item is not null)
                    {
                        _latitude = item.Latitude;
                        _longitude = item.Longitude;
                        _locationName = item.DisplayName;
                        _locationInitialized = true;
                        _locationResolvedAtUtc = now;
                        IsUsingFallbackLocation = false;
                        weather.WeatherLatitude = _latitude;
                        weather.WeatherLongitude = _longitude;
                        _settingsService.SaveDebounced();
                    }
                }

                if (!_locationInitialized)
                {
                    _latitude = 39.9042;
                    _longitude = 116.4074;
                    _locationName = _localizationService.T("Weather.LocationFallbackCity");
                    _locationInitialized = true;
                    IsUsingFallbackLocation = true;
                }
            }
        }
    }

    private TimeSpan GetConfiguredRefreshInterval()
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

        IsDay = current.IsDay == 1;
        CurrentWeatherCode = current.WeatherCode;
        CurrentCondition = WeatherCodeMapper.GetCondition(current.WeatherCode);
        CurrentIconGlyph = WeatherCodeMapper.GetGlyph(current.WeatherCode, IsDay);
        CurrentIcon = CreateIcon(current.WeatherCode, IsDay);
        CurrentDescription = WeatherCodeMapper.GetDescription(current.WeatherCode, _localizationService);
        CurrentTemperatureText = FormatTemperature(current.Temperature);

        ApparentTemperatureText = _localizationService.Format("Weather.FeelsLike", FormatTemperature(current.ApparentTemperature, abbreviated: true));

        HumidityValueText = $"{(int)current.Humidity}%";
        HumidityText = _localizationService.Format("Weather.HumidityLabel", HumidityValueText);

        WindValueText = FormatWindSpeed(current.WindSpeed);
        WindText = $"{WindValueText} {GetWindDirectionText(current.WindDirection)}";

        PressureValueText = $"{(int)current.Pressure} hPa";
        PressureText = _localizationService.Format("Weather.PressureLabel", PressureValueText);

        LocationDisplay = string.IsNullOrWhiteSpace(data.LocationName)
            ? _locationName
            : data.LocationName;

        // Daily forecast
        if (data.Daily is not null)
        {
            PopulateDailyForecast(data.Daily);
            if (data.Daily.UvIndexMax.Count == 0)
            {
                UvIndexText = UvIndexValueText = string.Empty;
            }
            if (data.Daily.PrecipitationProbabilityMax.Count == 0)
            {
                PrecipitationText = PrecipitationValueText = string.Empty;
            }

            if (data.Daily.UvIndexMax.Count > 0)
            {
                double uv = data.Daily.UvIndexMax[0];
                UvIndexValueText = $"{uv:0}";
                UvIndexText = _localizationService.Format("Weather.UVLabel", UvIndexValueText);
            }

            if (data.Daily.PrecipitationProbabilityMax.Count > 0)
            {
                double precip = data.Daily.PrecipitationProbabilityMax[0];
                PrecipitationValueText = $"{(int)precip}%";
                PrecipitationText = _localizationService.Format("Weather.PrecipChance", PrecipitationValueText);
            }

            SunriseText = data.Daily.Sunrise.Count > 0 ? FormatTime(data.Daily.Sunrise[0]) : string.Empty;
            SunsetText = data.Daily.Sunset.Count > 0 ? FormatTime(data.Daily.Sunset[0]) : string.Empty;
        }
        else
        {
            DailyForecast.Clear();
            _cachedDailyForecastItemsSource = [];
            OnPropertyChanged(nameof(DailyForecastItemsSource));
            UvIndexValueText = string.Empty;
            UvIndexText = string.Empty;
            PrecipitationValueText = string.Empty;
            PrecipitationText = string.Empty;
            SunriseText = string.Empty;
            SunsetText = string.Empty;
        }

        // Hourly forecast
        if (data.Hourly is not null)
        {
            PopulateHourlyForecast(data.Hourly, data.UtcOffsetSeconds, data.Timezone);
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
            WeatherCodeMapper.WeatherCondition.Snow =>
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

    private void PopulateDailyForecast(WeatherDaily daily)
    {
        int count = Math.Min(daily.Time.Count, 7);
        bool requiresItemsSourceRefresh =
            DailyForecast.Count != count ||
            _cachedDailyForecastItemsSource.Length != count;

        // First pass: find the overall weekly min/max for the temperature range bar
        double weekMin = double.MaxValue, weekMax = double.MinValue;
        for (int i = 0; i < count; i++)
        {
            double tMax = i < daily.TemperatureMax.Count ? daily.TemperatureMax[i] : 0;
            double tMin = i < daily.TemperatureMin.Count ? daily.TemperatureMin[i] : 0;
            if (tMax > weekMax) weekMax = tMax;
            if (tMin < weekMin) weekMin = tMin;
        }
        double weekRange = weekMax - weekMin;
        if (weekRange < 1) weekRange = 1; // avoid division by zero

        string lang = _localizationService.CurrentCultureName;
        for (int i = 0; i < count; i++)
        {
            string dateStr = i < daily.Time.Count ? daily.Time[i] : string.Empty;
            int wmoCode = i < daily.WeatherCode.Count ? daily.WeatherCode[i] : 0;
            double tempMax = i < daily.TemperatureMax.Count ? daily.TemperatureMax[i] : 0;
            double tempMin = i < daily.TemperatureMin.Count ? daily.TemperatureMin[i] : 0;
            double precipProb = i < daily.PrecipitationProbabilityMax.Count ? daily.PrecipitationProbabilityMax[i] : 0;

            string dayLabel;
            if (i == 0)
            {
                dayLabel = _localizationService.T("Weather.Today");
            }
            else if (i == 1)
            {
                dayLabel = _localizationService.T("Weather.Tomorrow");
            }
            else
            {
                dayLabel = ParseDateToDayLabel(dateStr, lang);
            }

            double barOffset = Math.Clamp((tempMin - weekMin) / weekRange, 0, 1);
            double barWidth = Math.Clamp((tempMax - tempMin) / weekRange, 0.04, 1); // minimum visible width
            string iconGlyph = WeatherCodeMapper.GetGlyph(wmoCode, isDay: true);
            ImageSource? icon = CreateIcon(wmoCode, isDay: true);
            string description = WeatherCodeMapper.GetDescription(wmoCode, _localizationService);
            string tempMaxText = FormatTemperature(tempMax, abbreviated: true);
            string tempMinText = FormatTemperature(tempMin, abbreviated: true);
            string precipitationText = _showPrecipitation && i < daily.PrecipitationProbabilityMax.Count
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
        string? timezone = null)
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
            double temp = idx < hourly.Temperature.Count ? hourly.Temperature[idx] : 0;
            double precip = idx < hourly.PrecipitationProbability.Count ? hourly.PrecipitationProbability[idx] : 0;
            int wmoCode = idx < hourly.WeatherCode.Count ? hourly.WeatherCode[idx] : 0;

            string hourLabel = FormatHourLabel(timeStr);
            if (_localizationService.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                hourLabel = hourLabel.Replace(":00", _localizationService.CurrentCultureName == "zh-TW" ? "時" : "时", StringComparison.Ordinal);
            }
            bool isDaytime = IsDaytimeHour(timeStr);
            string temperatureText = FormatTemperature(temp, abbreviated: true);
            string precipitationText = precip > 0 ? $"{(int)precip}%" : "";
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
        DateTimeOffset utcNow = (utcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        if (utcOffsetSeconds is int offsetSec and >= -18 * 3600 and <= 18 * 3600)
        {
            return utcNow.ToOffset(TimeSpan.FromSeconds(offsetSec));
        }

        if (!string.IsNullOrWhiteSpace(timezone) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out TimeZoneInfo? tz))
        {
            return TimeZoneInfo.ConvertTime(utcNow, tz);
        }

        return utcNowOverride?.ToLocalTime() ?? DateTimeOffset.Now;
    }

    private static bool IsDaytimeHour(string isoTime)
    {
        if (DateTimeOffset.TryParse(
                isoTime,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out DateTimeOffset dt))
        {
            return dt.Hour >= 6 && dt.Hour < 19;
        }

        return true;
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

    private string FormatTemperature(double celsius, bool abbreviated = false)
    {
        double value = _temperatureUnit == SettingsService.WeatherTemperatureUnitFahrenheit
            ? celsius * 9 / 5 + 32
            : celsius;
        string unit = _temperatureUnit == SettingsService.WeatherTemperatureUnitFahrenheit
            ? "\u00B0F" : abbreviated ? "\u00B0" : "\u00B0C";
        return $"{Math.Round(value)}{unit}";
    }

    private string FormatWindSpeed(double kmh)
    {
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
        string[] keys = ["Weather.Wind.N", "Weather.Wind.NE", "Weather.Wind.E", "Weather.Wind.SE", "Weather.Wind.S", "Weather.Wind.SW", "Weather.Wind.W", "Weather.Wind.NW"];
        int index = (int)Math.Round(direction / 45) % 8;
        return _localizationService.T(keys[index]);
    }

    /// <summary>
    /// P2-1: Refines the IP-location city name by looking up the nearest city
    /// in the local database. If a close match is found (within 80 km),
    /// returns the localized database name; otherwise keeps the original.
    /// </summary>
    private static string RefineLocationName(double lat, double lon, string originalName, string language)
    {
        try
        {
            var nearest = Services.CitySearchService.GetNearestCityName(lat, lon, language);
            if (!string.IsNullOrEmpty(nearest))
            {
                App.Log($"[Weather] Refined location name: '{originalName}' → '{nearest}'");
                return nearest;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Weather] RefineLocationName failed: {ex.Message}");
        }

        return originalName;
    }
}
