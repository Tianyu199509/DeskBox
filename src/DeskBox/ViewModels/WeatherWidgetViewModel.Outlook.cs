using System.Globalization;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class WeatherWidgetViewModel
{
    // Details is a transient inspection. Only the two forecast choices belong
    // in widget metadata, including when forecasts are disabled in Settings.
    private bool _inspectingDetails;
    private bool HasMetrics => _showHumidity || _showWind || _showPrecipitation ||
        _showUvIndex || _showPressure || _showSunrise;

    public bool IsDetailsView => !_showForecast || (_inspectingDetails && HasMetrics);
    public Visibility DetailsVisibility => IsDetailsView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailsTabVisibility => HasMetrics ? Visibility.Visible : Visibility.Collapsed;
    public string DetailsLabel => _localizationService.T("Weather.View.Details");
    public string PeakPrecipitationLabel => _localizationService.T("Weather.Metric.PeakPrecipitation");
    internal bool UsesCirrus => _iconStyle == WeatherOptionKinds.IconStyleCirrus;
    // Reserve room for three full forecast rows even at the lower hysteresis
    // boundary. Keep the two-line summary for taller widgets.
    private bool SmallHero => IsDetailsView || IsWeekView ||
        _lastAvailableHeight < 300 + (170 * (EffectiveTypographyScale - 1));
    public double HeroIconSize => SmallHero ? 54 : 82;
    public double HeroTextSize => SmallHero ? TextSize + 21 : TextSize + 34;
    public int OutlookLines => _lastAvailableHeight >= 340 + (180 * (EffectiveTypographyScale - 1)) ? 2 : 1;
    public double ConditionTextSize => TextSize + 5;
    public Visibility UmbrellaVisibility { get; private set; } = Visibility.Collapsed;
    public string OutlookText { get; private set; } = string.Empty;
    public string DaylightText { get; private set; } = string.Empty;
    public Visibility OutlookVisibility => _showForecast && OutlookText.Length > 0
        ? Visibility.Visible : Visibility.Collapsed;
    public object[] CompactHours { get; private set; } = [];
    public Visibility CompactHoursVisibility =>
        IsCompactLayout && _showForecast && CompactHours.Length > 0 &&
        _lastAvailableWidth >= CompactMetricsMinimumWidth &&
        _lastAvailableHeight >= CompactMetricsMinimumHeight + 15
            ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterVisibility =>
        (_showHumidity || _showWind || DaylightVisibility == Visibility.Visible) &&
        _lastAvailableHeight >= 280 + (165 * (EffectiveTypographyScale - 1))
            ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DaylightTrackVisibility =>
        SunriseVisibility == Visibility.Visible &&
        (IsDetailsView || (!IsWeekView && _lastAvailableHeight >= 400 + (180 * (EffectiveTypographyScale - 1))))
            ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DaylightVisibility =>
        ExpandedSunriseVisibility == Visibility.Visible && DaylightText.Length > 0 &&
        DaylightTrackVisibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

    internal void ShowDetails()
    {
        if (HasMetrics && !IsDetailsView)
        {
            _inspectingDetails = true;
            NotifyWeatherPage();
        }
    }

    private void NotifyWeatherPage()
    {
        OnPropertyChanged(nameof(IsDetailsView));
        OnPropertyChanged(nameof(DetailsVisibility));
        OnPropertyChanged(nameof(DaylightTrackVisibility));
        OnPropertyChanged(nameof(DaylightVisibility));
        OnPropertyChanged(nameof(FooterVisibility));
        OnPropertyChanged(nameof(ForecastVisibility));
        OnPropertyChanged(nameof(WeekForecastVisibility));
        OnPropertyChanged(nameof(HeroIconSize));
        OnPropertyChanged(nameof(HeroTextSize));
    }

    private void UpdateOutlook(WeatherData data)
    {
        var now = ResolveTargetCityNow(data.UtcOffsetSeconds, data.Timezone, null);
        CompactHours = [.. HourlyForecast.Take(3)];
        OnPropertyChanged(nameof(CompactHours));
        OnPropertyChanged(nameof(CompactHoursVisibility));
        OnPropertyChanged(nameof(PrimaryMetricsVisibility));
        OutlookText = BuildOutlook(data, now, out bool needsUmbrella);
        UmbrellaVisibility = needsUmbrella ? Visibility.Visible : Visibility.Collapsed;
        OnPropertyChanged(nameof(UmbrellaVisibility));
        DaylightText = string.Empty;
        if (!data.IsStale && data.Daily is { } daily)
        {
            for (int i = 0; i < Math.Min(2, daily.Time.Count); i++)
            {
                if (i < daily.Sunrise.Count && IsUpcoming(daily.Sunrise[i], now))
                {
                    DaylightText = $"{SunriseLabel} {FormatTime(daily.Sunrise[i])}";
                    break;
                }
                if (i < daily.Sunset.Count && IsUpcoming(daily.Sunset[i], now))
                {
                    DaylightText = $"{SunsetLabel} {FormatTime(daily.Sunset[i])}";
                    break;
                }
            }
        }
        OnPropertyChanged(nameof(OutlookText));
        OnPropertyChanged(nameof(OutlookVisibility));
        OnPropertyChanged(nameof(DaylightText));
        OnPropertyChanged(nameof(FooterVisibility));
        OnPropertyChanged(nameof(DaylightVisibility));
    }

    private static bool IsUpcoming(string time, DateTimeOffset now) =>
        DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var slot) &&
        slot.DateTime > now.DateTime && slot.DateTime <= now.DateTime.AddDays(1);

    internal string BuildOutlook(WeatherData data, DateTimeOffset now, out bool needsUmbrella)
    {
        needsUmbrella = false;
        if (data.IsStale)
        {
            return _localizationService.T("Weather.Brief.Stale");
        }

        // Compare wall-clock hours in the forecast city. Select a real forecast
        // slot, never interpolate a rain start or end from probabilities.
        if (_showPrecipitation && data.Hourly is { } hours)
        {
            int count = Math.Min(hours.Time.Count,
                Math.Min(hours.PrecipitationProbability.Count, hours.WeatherCode.Count));
            for (int i = 0; i < count; i++)
            {
                if (hours.PrecipitationProbability[i] is not (>= 60 and <= 100) ||
                    WeatherCodeMapper.GetCondition(hours.WeatherCode[i]) is not
                        (WeatherCodeMapper.WeatherCondition.Rain or WeatherCodeMapper.WeatherCondition.Drizzle) ||
                    !DateTimeOffset.TryParse(hours.Time[i], CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var slot) ||
                    slot.DateTime <= now.DateTime || slot.DateTime > now.DateTime.AddHours(5))
                {
                    continue;
                }

                needsUmbrella = true;
                return _localizationService.Format("Weather.Brief.Rain",
                    FormatTime(hours.Time[i]), $"{(int)hours.PrecipitationProbability[i]}%");
            }
        }

        if (data.Daily is not { } days || days.Time.Count == 0 ||
            !days.Time[0].StartsWith(now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (days.TemperatureMax.Count >= 2 && days.Time.Count >= 2 &&
            days.Time[1].StartsWith(now.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
            days.TemperatureMax[0] - days.TemperatureMax[1] >= 6)
        {
            return _localizationService.Format("Weather.Brief.Cooler", FormatTemperature(days.TemperatureMax[1]));
        }
        if (_showUvIndex && data.Current?.IsDay == 1 && now.Hour < 15 &&
            days.UvIndexMax.Count > 0 && days.UvIndexMax[0] >= 6)
        {
            return _localizationService.T("Weather.Brief.UV");
        }
        return days.TemperatureMin.Count > 0 && days.TemperatureMax.Count > 0
            ? _localizationService.Format("Weather.Brief.Range",
                FormatTemperature(days.TemperatureMin[0]), FormatTemperature(days.TemperatureMax[0]))
            : string.Empty;
    }
}
