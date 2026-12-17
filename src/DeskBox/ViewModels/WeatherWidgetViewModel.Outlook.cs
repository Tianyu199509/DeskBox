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

    public bool IsDetailsView => !_showForecast || (!IsWideLayout && _inspectingDetails && HasMetrics);
    public Visibility DetailsVisibility => IsDetailsView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailsTabVisibility => HasMetrics ? Visibility.Visible : Visibility.Collapsed;
    public string SelectedPageLabel => IsDetailsView ? DetailsLabel : IsWeekView ? WeekViewShortText : DayViewText;
    public string DetailsLabel => _localizationService.T("Weather.View.Details");
    public string PeakPrecipitationLabel => _localizationService.T("Weather.Metric.PeakPrecipitation");
    internal bool UsesCirrus => _iconStyle == WeatherOptionKinds.IconStyleCirrus;
    // The same header stays anchored while the tall widget changes pages.
    public double HeroIconSize => 36;
    public double HeroTextSize => TextSize + 18;
    public double ConditionTextSize => TextSize + 1;
    public string HeroTemperature { get; private set; } = string.Empty;
    public string TodayRange { get; private set; } = string.Empty;
    public string ConditionsSubtitle { get; private set; } = string.Empty;
    public Visibility ConditionsSubtitleVisibility => ConditionsSubtitle.Length > 0
        ? Visibility.Visible : Visibility.Collapsed;
    public string ConditionsTooltip { get; private set; } = string.Empty;
    public string OutlookText { get; private set; } = string.Empty;
    public Visibility OutlookVisibility => _showForecast && OutlookText.Length > 0
        ? Visibility.Visible : Visibility.Collapsed;
    public object[] CompactHours { get; private set; } = [];
    public Visibility CompactHoursVisibility =>
        IsCompactLayout && _showForecast && CompactHours.Length > 0 &&
        _lastAvailableWidth >= CompactMetricsMinimumWidth &&
        _lastAvailableHeight >= CompactMetricsMinimumHeight + 15
            ? Visibility.Visible : Visibility.Collapsed;

    public bool IsWideLayout => LayoutMode == "Wide";
    public VerticalAlignment ForecastAlignment => IsWideLayout && _showForecast
        ? VerticalAlignment.Center : VerticalAlignment.Stretch;
    public Visibility DaylightTrackVisibility => IsDetailsView ? SunriseVisibility : Visibility.Collapsed;
    public Visibility MiniRangeVisibility =>
        IsMiniLayout && _lastAvailableHeight >= 145 * EffectiveTypographyScale &&
        _lastAvailableWidth >= 145 * EffectiveTypographyScale && TodayRange.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;

    // Approximate visible row count for sizing only. Scrolling always has
    // the remaining days. Include today when the full week fits.
    internal int OverviewCapacity
    {
        get
        {
            if (!IsExpandedLayout || IsWideLayout)
            {
                return 0;
            }

            double available = _lastAvailableHeight - 126 - ExpandedHourlyCardHeight
                - 96 * (EffectiveTypographyScale - 1);
            if (available >= 7 * 26 * EffectiveTypographyScale)
            {
                return 7;
            }
            return Math.Clamp((int)Math.Floor(available / (30 * EffectiveTypographyScale)), 0, 6);
        }
    }

    public object[] OverviewDays { get; private set; } = [];
    public Visibility OverviewDaysVisibility => ForecastVisibility == Visibility.Visible && OverviewDays.Length > 0
        ? Visibility.Visible : Visibility.Collapsed;
    public double OverviewDayHeight => OverviewCapacity switch
    {
        1 or 2 => 30,
        3 => 29,
        4 or 5 => 28,
        _ => 26
    };

    private void UpdateOverviewDays()
    {
        int capacity = OverviewCapacity;
        int start = capacity == 7 ? 0 : 1;
        // Capacity controls the viewport. Keep every remaining date in the
        // scrollable source, even when only one or two rows fit.
        int count = capacity == 0 ? 0 : Math.Max(0, DailyForecast.Count - start);
        if (OverviewDays.Length == count &&
            (count == 0 || OverviewDays.SequenceEqual(DailyForecast.Skip(start).Take(count))))
        {
            return;
        }

        OverviewDays = [.. DailyForecast.Skip(start).Take(count)];
        OnPropertyChanged(nameof(OverviewDays));
        OnPropertyChanged(nameof(OverviewDaysVisibility));
    }

    internal void ShowDetails()
    {
        if (!IsWideLayout && HasMetrics && !IsDetailsView)
        {
            _inspectingDetails = true;
            NotifyWeatherPage();
        }
    }

    private void NotifyWeatherPage()
    {
        OnPropertyChanged(nameof(SelectedPageLabel));
        OnPropertyChanged(nameof(OverviewDaysVisibility));
        OnPropertyChanged(nameof(ForecastAlignment));
        OnPropertyChanged(nameof(IsDetailsView));
        OnPropertyChanged(nameof(DetailsVisibility));
        OnPropertyChanged(nameof(DaylightTrackVisibility));
        OnPropertyChanged(nameof(ForecastVisibility));
        OnPropertyChanged(nameof(WeekForecastVisibility));
    }

    private void UpdateOutlook(WeatherData data)
    {
        var now = ResolveTargetCityNow(data.UtcOffsetSeconds, data.Timezone, null);
        _hasHourlyPrecipitation = HourlyForecast.Any(hour => !string.IsNullOrEmpty(hour.PrecipitationText));
        CompactHours = [.. HourlyForecast.Take(3)];
        OnPropertyChanged(nameof(CompactHours));
        OnPropertyChanged(nameof(CompactHoursVisibility));
        OnPropertyChanged(nameof(PrimaryMetricsVisibility));
        UpdateOverviewDays();
        HeroTemperature = FormatTemperature(data.Current!.Temperature, abbreviated: true);
        TodayRange = string.Empty;
        ConditionsSubtitle = string.Empty;
        if (data.Daily is { Time.Count: > 0, TemperatureMax.Count: > 0, TemperatureMin.Count: > 0 } daily &&
            daily.Time[0] == now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) &&
            double.IsFinite(daily.TemperatureMin[0]) && double.IsFinite(daily.TemperatureMax[0]))
        {
            string low = FormatTemperature(daily.TemperatureMin[0], abbreviated: true);
            string high = FormatTemperature(daily.TemperatureMax[0], abbreviated: true);
            TodayRange = _localizationService.Format("Weather.TodayRange", high, low);
            ConditionsSubtitle = low == high ? low : $"{low} – {high}";
        }

        OutlookText = BuildOutlook(data, now, out bool isRange);
        // The tooltip keeps the explicit high/low labels and any useful advice.
        // Stale data must be apparent even without hovering over the widget.
        ConditionsTooltip = CurrentDescription;
        if (data.IsStale)
        {
            ConditionsSubtitle = OutlookText;
        }
        else if (TodayRange.Length > 0)
        {
            ConditionsTooltip += "  " + TodayRange;
        }
        if (data.IsStale || (_showForecast && !isRange && OutlookText.Length > 0))
        {
            ConditionsTooltip += Environment.NewLine + OutlookText;
        }

        OnPropertyChanged(nameof(HeroTemperature));
        OnPropertyChanged(nameof(TodayRange));
        OnPropertyChanged(nameof(MiniRangeVisibility));
        OnPropertyChanged(nameof(OutlookText));
        OnPropertyChanged(nameof(OutlookVisibility));
        OnPropertyChanged(nameof(ConditionsSubtitle));
        OnPropertyChanged(nameof(ConditionsSubtitleVisibility));
        OnPropertyChanged(nameof(ConditionsTooltip));
        OnPropertyChanged(nameof(ExpandedHourlyPrecipVisibility));
    }

    internal string BuildOutlook(WeatherData data, DateTimeOffset now, out bool isRange)
    {
        isRange = false;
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
        isRange = days.TemperatureMin.Count > 0 && days.TemperatureMax.Count > 0 &&
            double.IsFinite(days.TemperatureMin[0]) && double.IsFinite(days.TemperatureMax[0]);
        return isRange
            ? _localizationService.Format("Weather.Brief.Range",
                FormatTemperature(days.TemperatureMin[0]), FormatTemperature(days.TemperatureMax[0]))
            : string.Empty;
    }
}
