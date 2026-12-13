using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeskBox.ViewModels;

/// <summary>
/// View model for the weather widget. Manages data fetching, refresh timers,
/// view mode switching, and adaptive layout based on available size.
/// </summary>
public sealed partial class WeatherWidgetViewModel : ObservableObject, IDisposable
{
    private readonly WidgetConfig _config;
    private readonly WeatherService _weatherService;
    private readonly LocalizationService _localizationService;
    private readonly SettingsService? _settingsService;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer? _refreshTimer;
    private bool _isDisposed;
    private bool _isRefreshing;
    private bool _isWidgetActive;
    private bool _isWindowRevealCompleted;
    private bool _refreshWasUserTriggered;
    private bool _refreshPending;
    private bool _pendingForceRefresh;
    private bool _pendingUserTriggeredRefresh;
    private int _refreshRequestVersion;
    private CancellationTokenSource? _activePlaceRequest;

    // Cached location settings for change detection
    private (string Id, double Lat, double Lon, string Name) _lastLocation;
    private double _lastAvailableWidth = 300;
    private double _lastAvailableHeight = 200;
    private double _systemTextScaleFactor =
        WindowsCompatibilityService.MinSystemTextScaleFactor;
    private bool _isResponsiveLayoutTransitionActive;

    // Cached raw data
    private WeatherData? _weatherData;

    // Location
    private double _latitude;
    private double _longitude;
    private string _locationName = string.Empty;
    private bool _locationInitialized;
    private DateTimeOffset _locationResolvedAtUtc;
    private DateTimeOffset _locationRetryNotBeforeUtc;
    private int _consecutiveRefreshFailures;
    private DateTimeOffset _automaticRefreshNotBeforeUtc;

    // Display settings
    private bool _isWeekView;
    private bool _hasViewModeOverride;
    private string _temperatureUnit = SettingsService.WeatherTemperatureUnitCelsius;
    private string _windSpeedUnit = SettingsService.WeatherWindSpeedUnitKmh;
    private string _skin = SettingsService.WeatherSkinStandard;
    private string _iconStyle = WeatherOptionKinds.DefaultIconStyle;
    private bool _showForecast = true;
    private bool _showSunrise = true;
    private bool _showUvIndex = true;
    private bool _showPrecipitation = true;
    private bool _showHumidity = true;
    private bool _showWind = true;
    private bool _showPressure;
    private double _textSize = SettingsService.DefaultTextSize;

    // Current weather display values
    private string _currentTemperatureText = "--\u00B0";
    private string _currentDescription = string.Empty;
    private string _currentIconGlyph = "\uE9CE";
    // Materialized lazily by the CurrentIcon getter: constructing an
    // SvgImageSource needs a live XAML runtime, which headless test hosts
    // do not have (the old eager field initializer made every view-model
    // construction throw COMException there).
    private ImageSource? _currentIcon;
    private string _apparentTemperatureText = string.Empty;
    private string _humidityText = string.Empty;
    private string _windText = string.Empty;
    private string _pressureText = string.Empty;
    private string _uvIndexText = string.Empty;
    private string _precipitationText = string.Empty;
    private string _humidityValueText = string.Empty;
    private string _windValueText = string.Empty;
    private string _pressureValueText = string.Empty;
    private string _uvIndexValueText = string.Empty;
    private string _precipitationValueText = string.Empty;
    private string _sunriseText = string.Empty;
    private string _sunsetText = string.Empty;
    private string _locationDisplay = string.Empty;
    private bool _isDay = true;
    private bool _hasData;
    private bool _hasAttemptedRefresh;
    private int _currentWeatherCode = WeatherCodeMapper.UnknownCode;
    private WeatherCodeMapper.WeatherCondition _currentCondition = WeatherCodeMapper.WeatherCondition.Unknown;

    // Layout
    private string _layoutMode = "Expanded"; // Mini, Compact, Wide, Expanded

    // View switch button
    private string _viewSwitchTooltip = string.Empty;
    private string _viewSwitchGlyph = "\uE8B7";

    public WeatherWidgetViewModel(
        WidgetConfig config,
        WeatherService weatherService,
        LocalizationService localizationService,
        SettingsService? settingsService = null,
        Microsoft.UI.Dispatching.DispatcherQueue? dispatcherQueue = null)
    {
        _config = config;
        PreferredLayout = WeatherWidgetViewModeSettings.ReadLayout(config);
        _weatherService = weatherService;
        _localizationService = localizationService;
        _settingsService = settingsService;
        Places = settingsService is null ? null : new WeatherPlaceBook(settingsService);
        _dispatcherQueue = dispatcherQueue ?? TryGetCurrentDispatcherQueue();
        _hasViewModeOverride =
            WeatherWidgetViewModeSettings.TryGetWeekView(
                _config,
                out bool persistedWeekView);
        IsWeekView = _hasViewModeOverride
            ? persistedWeekView
            : settingsService?.Settings.Weather.WeatherDefaultView ==
              SettingsService.WeatherDefaultViewWeek;

        if (_settingsService is not null)
        {
            ApplyAppearance();
            CacheLocationSettings(_settingsService.Settings.Weather);
            _settingsService.SettingsChanged += OnSettingsChanged;
        }

        _localizationService.LanguageChanged += OnLanguageChanged;

        if (_dispatcherQueue is not null)
        {
            _refreshTimer = _dispatcherQueue.CreateTimer();
            _refreshTimer.IsRepeating = false;
            _refreshTimer.Tick += RefreshTimer_Tick;
            UpdateRefreshInterval();
        }
    }

    private static Microsoft.UI.Dispatching.DispatcherQueue? TryGetCurrentDispatcherQueue()
    {
        try
        {
            return Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        }
        catch
        {
            return null;
        }
    }

    // ─── Observable Properties ─────────────────────────────────

    public bool IsWidgetActive
    {
        get => _isWidgetActive;
        private set => SetProperty(ref _isWidgetActive, value);
    }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                OnPropertyChanged(nameof(LoadingVisibility));
                OnPropertyChanged(nameof(ErrorVisibility));
            }
        }
    }

    public string DisplayName => _config.IsDefaultTitle
        ? _localizationService.T("Weather.Title")
        : _config.Name;

    private object[] _cachedDailyForecastItemsSource = [];
    private object[] _cachedHourlyForecastItemsSource = [];

    public ObservableCollection<WeatherDayViewModel> DailyForecast { get; } = [];

    public object[] DailyForecastItemsSource => _cachedDailyForecastItemsSource;

    public ObservableCollection<WeatherHourViewModel> HourlyForecast { get; } = [];

    public object[] HourlyForecastItemsSource => _cachedHourlyForecastItemsSource;

    public string CurrentTemperatureText
    {
        get => _currentTemperatureText;
        private set => SetProperty(ref _currentTemperatureText, value);
    }

    public string CurrentDescription
    {
        get => _currentDescription;
        private set => SetProperty(ref _currentDescription, value);
    }

    /// <summary>Bundled SVG icon for the current condition.
    /// Lazily materializes the placeholder from the last known code/day pair
    /// so construction stays XAML-runtime-free.</summary>
    public ImageSource? CurrentIcon
    {
        get => _currentIcon ??= CreateIcon(_currentWeatherCode, IsDay);
        private set => SetProperty(ref _currentIcon, value);
    }

    /// <summary>Segoe Fluent Icons glyph for the current weather condition.</summary>
    public string CurrentIconGlyph
    {
        get => _currentIconGlyph;
        private set => SetProperty(ref _currentIconGlyph, value);
    }

    public string ApparentTemperatureText
    {
        get => _apparentTemperatureText;
        private set => SetProperty(ref _apparentTemperatureText, value);
    }

    public string HumidityText
    {
        get => _humidityText;
        private set => SetProperty(ref _humidityText, value);
    }

    public string WindText
    {
        get => _windText;
        private set => SetProperty(ref _windText, value);
    }

    public string PressureText
    {
        get => _pressureText;
        private set => SetProperty(ref _pressureText, value);
    }

    public string UvIndexText
    {
        get => _uvIndexText;
        private set => SetProperty(ref _uvIndexText, value);
    }

    public string PrecipitationText
    {
        get => _precipitationText;
        private set => SetProperty(ref _precipitationText, value);
    }

    public string HumidityValueText
    {
        get => _humidityValueText;
        private set => SetProperty(ref _humidityValueText, value);
    }

    public string WindValueText
    {
        get => _windValueText;
        private set => SetProperty(ref _windValueText, value);
    }

    public string PressureValueText
    {
        get => _pressureValueText;
        private set => SetProperty(ref _pressureValueText, value);
    }

    public string UvIndexValueText
    {
        get => _uvIndexValueText;
        private set => SetProperty(ref _uvIndexValueText, value);
    }

    public string PrecipitationValueText
    {
        get => _precipitationValueText;
        private set => SetProperty(ref _precipitationValueText, value);
    }

    public string SunriseText
    {
        get => _sunriseText;
        private set => SetProperty(ref _sunriseText, value);
    }

    public string SunsetText
    {
        get => _sunsetText;
        private set => SetProperty(ref _sunsetText, value);
    }

    public string LocationDisplay
    {
        get => _locationDisplay;
        private set => SetProperty(ref _locationDisplay, value);
    }

    // P0-2: Indicates the widget is showing a fallback city (not the user's real location).
    private bool _isUsingFallbackLocation;
    public bool IsUsingFallbackLocation
    {
        get => _isUsingFallbackLocation;
        private set
        {
            if (SetProperty(ref _isUsingFallbackLocation, value))
            {
                OnPropertyChanged(nameof(LocationFallbackVisibility));
            }
        }
    }

    public Visibility LocationFallbackVisibility =>
        _isUsingFallbackLocation ? Visibility.Visible : Visibility.Collapsed;

    public string LocationFallbackTooltip => LocationSourceText;

    public bool IsDay
    {
        get => _isDay;
        private set => SetProperty(ref _isDay, value);
    }

    public bool HasData
    {
        get => _hasData;
        private set
        {
            if (SetProperty(ref _hasData, value))
            {
                OnPropertyChanged(nameof(LoadingVisibility));
                OnPropertyChanged(nameof(ErrorVisibility));
            }
        }
    }

    /// <summary>
    /// Shows the loading overlay only while fetching the first usable snapshot.
    /// Existing weather remains visible during manual and automatic refreshes.
    /// </summary>
    public Visibility LoadingVisibility => _isRefreshing && !_hasData
        ? Visibility.Visible
        : Visibility.Collapsed;

    /// <summary>
    /// First-load failure state: a refresh has been attempted, nothing is in
    /// hand and no fetch is running. Success hides it via HasData; the next
    /// automatic retry hides it via IsRefreshing — both without extra flags.
    /// Stale data (HasData with a past timestamp) deliberately stays visible.
    /// </summary>
    public Visibility ErrorVisibility => _hasAttemptedRefresh && !_hasData && !_isRefreshing
        ? Visibility.Visible
        : Visibility.Collapsed;

    public int CurrentWeatherCode
    {
        get => _currentWeatherCode;
        private set => SetProperty(ref _currentWeatherCode, value);
    }

    public WeatherCodeMapper.WeatherCondition CurrentCondition
    {
        get => _currentCondition;
        private set => SetProperty(ref _currentCondition, value);
    }

    public bool IsWeekView
    {
        get => _isWeekView;
        private set
        {
            if (SetProperty(ref _isWeekView, value))
            {
                UpdateViewSwitchButton();
                NotifyWeatherPage();
            }
        }
    }

    public string LayoutMode
    {
        get => _layoutMode;
        private set
        {
            if (SetProperty(ref _layoutMode, value))
            {
                OnPropertyChanged(nameof(IsMiniLayout));
                OnPropertyChanged(nameof(IsCompactLayout));
                OnPropertyChanged(nameof(IsExpandedLayout));
            }
        }
    }

    public bool IsMiniLayout => _layoutMode == "Mini";
    public bool IsCompactLayout => _layoutMode == "Compact";
    public bool IsExpandedLayout => _layoutMode is "Expanded" or "Wide";

    public string ViewSwitchText => _isWeekView
        ? _localizationService.T("Weather.View.Today")
        : _localizationService.T("Weather.View.Week");

    public string ViewSwitchGlyph
    {
        get => _viewSwitchGlyph;
        private set => SetProperty(ref _viewSwitchGlyph, value);
    }

    public string ViewSwitchTooltip
    {
        get => _viewSwitchTooltip;
        private set => SetProperty(ref _viewSwitchTooltip, value);
    }

    public double TextSize
    {
        get => _textSize;
        private set
        {
            WeatherLayoutPresentationState previousLayoutState =
                CaptureLayoutPresentationState();
            if (SetProperty(ref _textSize, value))
            {
                OnPropertyChanged(nameof(TitleTextSize));
                OnPropertyChanged(nameof(BodyTextSize));
                OnPropertyChanged(nameof(CaptionTextSize));
                OnPropertyChanged(nameof(TemperatureTextSize));
                OnPropertyChanged(nameof(HeroTextSize));
                OnPropertyChanged(nameof(ConditionTextSize));
                OnPropertyChanged(nameof(ForecastHourTextSize));
                OnPropertyChanged(nameof(ForecastTempTextSize));
                OnPropertyChanged(nameof(WeekDayLabelTextSize));
                OnPropertyChanged(nameof(WeekTempMaxSize));
                OnPropertyChanged(nameof(WeekTempMinSize));
                UpdateHourlyForecastTypography();
                ApplyLayoutModeForSize(
                    _lastAvailableWidth,
                    _lastAvailableHeight,
                    previousLayoutState);
            }
        }
    }

    // The appearance text-size setting is the baseline for every weather label.
    // XAML applies the Windows accessibility scale to these logical sizes.
    public double TitleTextSize =>
        Math.Min(SettingsService.MaxTextSize + 1, TextSize + 1);
    public double BodyTextSize => TextSize;
    public double CaptionTextSize =>
        Math.Max(SettingsService.MinTextSize - 1, TextSize - 1);
    public double TemperatureTextSize => _layoutMode switch
    {
        "Mini" => Math.Min(32, TextSize + 17),
        "Compact" => Math.Min(30, TextSize + 16),
        _ => Math.Min(32, TextSize + 18)
    };

    // Condition-icon size scales with layout
    public double CurrentEmojiSize => IsMiniLayout ? 38 : HeroIconSize;
    public double ForecastEmojiSize => IsExpandedLayout ? 23 : 18;
    public double ForecastHourTextSize => BodyTextSize;
    public double ForecastTempTextSize => TitleTextSize;
    public double WeekDayLabelTextSize => TitleTextSize;
    public double WeekEmojiSize => _layoutMode == "Expanded" ? 18 : 16;
    public double WeekTempMaxSize => WeekDayLabelTextSize;
    public double WeekTempMinSize => WeekDayLabelTextSize;
    public double HourlyCardWidth
    {
        get
        {
            double available = Math.Max(0, _lastAvailableWidth - 28);
            double minimum = 52 * EffectiveTypographyScale;
            int columns = Math.Clamp((int)(available / minimum), 1, 24);
            return Math.Max(minimum, Math.Floor(available / columns));
        }
    }

    // Mini layout supplementary info — multiple chips for richer display
    public string MiniHumidityText => _humidityText;
    public string MiniWindText => _windText;
    public string MiniPrecipText => _precipitationText;
    public Visibility MiniHumidityVisibility => !string.IsNullOrEmpty(_humidityText) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiniWindVisibility => !string.IsNullOrEmpty(_windText) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiniPrecipVisibility => !string.IsNullOrEmpty(_precipitationText) ? Visibility.Visible : Visibility.Collapsed;

    // Rich skin gradient colors (updated based on weather condition)
    public Color RichBackdropTopColor { get; private set; } = Color.FromArgb(0xFF, 0x28, 0x5F, 0x8E);
    public Color RichBackdropBottomColor { get; private set; } = Color.FromArgb(0xFF, 0x3C, 0x76, 0x94);

    // Visibility helpers for settings-driven content
    public Visibility ForecastVisibility => !IsDetailsView && (IsWideLayout || !_isWeekView) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WeekForecastVisibility => !IsWideLayout && !IsDetailsView && _isWeekView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SunriseVisibility => _showSunrise && IsExpandedLayout ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UvIndexVisibility => _showUvIndex ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PrecipitationVisibility => _showPrecipitation ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HumidityVisibility => _showHumidity ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WindVisibility => _showWind ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PressureVisibility => _showPressure ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PrimaryMetricsVisibility =>
        (_showHumidity || _showWind || _showPrecipitation) &&
        (_layoutMode switch
        {
            "Compact" =>
                CompactHoursVisibility != Visibility.Visible &&
                _lastAvailableWidth >= CompactMetricsMinimumWidth &&
                _lastAvailableHeight >= CompactMetricsMinimumHeight,
            "Expanded" =>
                _lastAvailableWidth >= ExpandedMetricsMinimumWidth &&
                _lastAvailableHeight >= ExpandedMetricsMinimumHeight,
            _ => false
        })
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility ViewSwitchVisibility => _showForecast && !IsWideLayout ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiniLayoutVisibility => _layoutMode == "Mini" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiniHeaderVisibility =>
        _lastAvailableHeight >= MiniHeaderMinimumHeight
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility MiniLocationVisibility => !string.IsNullOrEmpty(_locationDisplay) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MiniDescriptionVisibility =>
        !string.IsNullOrEmpty(_currentDescription) &&
        _lastAvailableWidth >= MiniDescriptionMinimumWidth &&
        _lastAvailableHeight >= MiniDescriptionMinimumHeight
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility MiniDetailsVisibility =>
        !string.IsNullOrEmpty(_apparentTemperatureText) &&
        _lastAvailableHeight >= MiniDetailsMinimumHeight
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility CompactLayoutVisibility => _layoutMode == "Compact" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExpandedLayoutVisibility => IsExpandedLayout ? Visibility.Visible : Visibility.Collapsed;

    private bool _hasHourlyPrecipitation;
    public Visibility ExpandedHourlyPrecipVisibility =>
        IsExpandedLayout && _showPrecipitation &&
        _hasHourlyPrecipitation
            ? Visibility.Visible : Visibility.Collapsed;

    public double ExpandedHourlyCardHeight =>
        Math.Ceiling(84 + 52 * (EffectiveTypographyScale - 1));

    private double EffectiveTypographyScale => ResolveTypographyScale(
        TextSize,
        _systemTextScaleFactor);

    private double CompactMetricsMinimumHeight =>
        180 + (80 * (EffectiveTypographyScale - 1));

    private double CompactMetricsMinimumWidth =>
        190 + (80 * (EffectiveTypographyScale - 1));

    private double ExpandedMetricsMinimumHeight =>
        200 + (90 * (EffectiveTypographyScale - 1));

    private double ExpandedMetricsMinimumWidth =>
        300 + (170 * (EffectiveTypographyScale - 1));

    private double MiniDescriptionMinimumWidth =>
        145 + (80 * (EffectiveTypographyScale - 1));

    private double MiniHeaderMinimumHeight =>
        104 + (48 * (EffectiveTypographyScale - 1));

    private double MiniDescriptionMinimumHeight =>
        118 + (36 * (EffectiveTypographyScale - 1));

    private double MiniDetailsMinimumHeight =>
        118 + (48 * (EffectiveTypographyScale - 1));

    private void UpdateHourlyForecastTypography()
    {
        double textSize = ForecastHourTextSize;
        foreach (WeatherHourViewModel item in HourlyForecast)
        {
            item.ForecastHourTextSize = textSize;
        }
    }

    public bool UsesRichSkin => _skin == SettingsService.WeatherSkinRich;
    public Visibility RichSkinVisibility => UsesRichSkin ? Visibility.Visible : Visibility.Collapsed;
    public CornerRadius WidgetCornerRadius => new(
        WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
            WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
                _settingsService?.Settings.WidgetShell.WidgetCornerPreference)));

    /// <summary>
    /// Selects the foreground theme that provides the stronger worst-case
    /// contrast against both ends of the Rich skin gradient.
    /// </summary>
    public bool RichSkinUsesLightText { get; private set; } = true;

    private static double GetRelativeLuminance(Color color)
    {
        static double ToLinear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045
                ? value / 12.92
                : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * ToLinear(color.R) +
               0.7152 * ToLinear(color.G) +
               0.0722 * ToLinear(color.B);
    }

    private static bool ShouldUseLightText(Color top, Color bottom)
    {
        double topLuminance = GetRelativeLuminance(top);
        double bottomLuminance = GetRelativeLuminance(bottom);
        double minimumLightContrast = Math.Min(
            1.05 / (topLuminance + 0.05),
            1.05 / (bottomLuminance + 0.05));
        double minimumDarkContrast = Math.Min(
            (topLuminance + 0.05) / 0.05,
            (bottomLuminance + 0.05) / 0.05);
        return minimumLightContrast >= minimumDarkContrast;
    }

    // Animation visibility
    public Visibility RainAnimationVisibility =>
        _skin == SettingsService.WeatherSkinRich &&
        (_currentCondition == WeatherCodeMapper.WeatherCondition.Rain ||
         _currentCondition == WeatherCodeMapper.WeatherCondition.Drizzle)
        ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SnowAnimationVisibility =>
        _skin == SettingsService.WeatherSkinRich &&
        _currentCondition == WeatherCodeMapper.WeatherCondition.Snow
        ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ThunderAnimationVisibility =>
        _skin == SettingsService.WeatherSkinRich &&
        _currentCondition == WeatherCodeMapper.WeatherCondition.Thunderstorm
        ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ClearAnimationVisibility =>
        _skin == SettingsService.WeatherSkinRich &&
        _currentCondition == WeatherCodeMapper.WeatherCondition.Clear
        ? Visibility.Visible : Visibility.Collapsed;

    public string RefreshTooltip => _localizationService.T("Common.Refresh");

    public string LoadingText => _localizationService.T("Weather.Loading");
    public string ErrorTitle => _localizationService.T("Weather.Error.Title");
    public string ErrorBody => _localizationService.T(_locationUnavailable ? "Weather.Location.Choose" : "Weather.Error.Body");
    public string ErrorRetryText => _localizationService.T("Weather.Error.Retry");
    public string HumidityLabel => _localizationService.T("Weather.Metric.Humidity");
    public string WindLabel => _localizationService.T("Weather.Metric.Wind");
    public string PrecipitationLabel => _localizationService.T("Weather.Metric.Precipitation");
    public string UvIndexLabel => _localizationService.T("Weather.Metric.UV");
    public string PressureLabel => _localizationService.T("Weather.Metric.Pressure");
    public string SunriseLabel => _localizationService.T("Weather.Metric.Sunrise");
    public string SunsetLabel => _localizationService.T("Weather.Metric.Sunset");
    public string TodayViewText => _localizationService.T("Weather.View.Today");
    public string WeekViewText => _localizationService.T("Weather.View.Week");
    public string DayViewText => _localizationService.T("Weather.View.DayShort");
    public string WeekViewShortText => _localizationService.T("Weather.View.WeekShort");

    // ─── Refresh status toast ───

    private string _refreshStatusText = string.Empty;
    private bool _showRefreshStatus;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refreshStatusTimer;

    public string RefreshStatusText
    {
        get => _refreshStatusText;
        private set => SetProperty(ref _refreshStatusText, value);
    }

    public bool ShowRefreshStatus
    {
        get => _showRefreshStatus;
        private set
        {
            if (SetProperty(ref _showRefreshStatus, value))
            {
                OnPropertyChanged(nameof(RefreshStatusVisibility));
            }
        }
    }

    public Visibility RefreshStatusVisibility => _showRefreshStatus
        ? Visibility.Visible
        : Visibility.Collapsed;

    private void ShowRefreshStatusToast(bool success)
    {
        RefreshStatusText = success
            ? _localizationService.T("Weather.RefreshSuccess")
            : _localizationService.T("Weather.RefreshFailed");
        ShowRefreshStatus = true;

        _refreshStatusTimer?.Stop();
        if (_dispatcherQueue is not null)
        {
            if (_refreshStatusTimer is null)
            {
                _refreshStatusTimer = _dispatcherQueue.CreateTimer();
                _refreshStatusTimer.Interval = TimeSpan.FromSeconds(2);
                _refreshStatusTimer.Tick += RefreshStatusTimer_Tick;
            }
            _refreshStatusTimer.Start();
        }
    }

    private void RefreshStatusTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        ShowRefreshStatus = false;
        sender.Stop();
    }

    // ─── Lifecycle ─────────────────────────────────────────────

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _activePlaceRequest?.Cancel();
        StopNetworkWatch();
        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= RefreshTimer_Tick;
        }

        if (_refreshStatusTimer is not null)
        {
            _refreshStatusTimer.Stop();
            _refreshStatusTimer.Tick -= RefreshStatusTimer_Tick;
        }

        if (_forecastClock is not null)
        {
            _forecastClock.Stop();
            _forecastClock.Tick -= ForecastClock_Tick;
        }

        _localizationService.LanguageChanged -= OnLanguageChanged;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged -= OnSettingsChanged;
        }

        _weatherService.Dispose();
    }

    // ─── Private Methods ───────────────────────────────────────

    private void ApplyWeatherSettings(WeatherSettingsSlice weather)
    {
        bool changed = false;

        if (_temperatureUnit != weather.WeatherTemperatureUnit)
        {
            _temperatureUnit = weather.WeatherTemperatureUnit;
            changed = true;
        }

        if (_windSpeedUnit != weather.WeatherWindSpeedUnit)
        {
            _windSpeedUnit = weather.WeatherWindSpeedUnit;
            changed = true;
        }

        if (_skin != weather.WeatherSkin)
        {
            _skin = weather.WeatherSkin;
            OnPropertyChanged(nameof(UsesRichSkin));
            OnPropertyChanged(nameof(RichSkinVisibility));
            OnPropertyChanged(nameof(RainAnimationVisibility));
            OnPropertyChanged(nameof(SnowAnimationVisibility));
            OnPropertyChanged(nameof(ThunderAnimationVisibility));
            OnPropertyChanged(nameof(ClearAnimationVisibility));
            // Re-evaluate light text need when skin changes
            UpdateRichSkinColors();
        }

        if (_iconStyle != weather.WeatherIconStyle)
        {
            _iconStyle = WeatherOptionKinds.NormalizeIconStyle(weather.WeatherIconStyle);
            changed = true;
            OnPropertyChanged(nameof(CurrentIcon));
            if (_weatherData?.Current is not null)
            {
                CurrentIcon = CreateIcon(
                    _weatherData.Current.WeatherCode, IsDay);
            }
        }

        OnPropertyChanged(nameof(WidgetCornerRadius));

        bool wasDetails = IsDetailsView;
        changed |= _showForecast != weather.WeatherShowForecast ||
            _showPrecipitation != weather.WeatherShowPrecipitation ||
            _showUvIndex != weather.WeatherShowUvIndex;
        _showForecast = weather.WeatherShowForecast;
        _showSunrise = weather.WeatherShowSunrise;
        _showUvIndex = weather.WeatherShowUvIndex;
        _showPrecipitation = weather.WeatherShowPrecipitation;
        _showHumidity = weather.WeatherShowHumidity;
        _showWind = weather.WeatherShowWind;
        _showPressure = weather.WeatherShowPressure;

        if (!_hasViewModeOverride)
        {
            IsWeekView = weather.WeatherDefaultView == SettingsService.WeatherDefaultViewWeek;
            UpdateViewSwitchButton();
        }

        UpdateRefreshInterval();

        if (changed && _weatherData is not null)
        {
            ApplyWeatherData(_weatherData);
        }

        OnPropertyChanged(nameof(ForecastVisibility));
        OnPropertyChanged(nameof(WeekForecastVisibility));
        OnPropertyChanged(nameof(SunriseVisibility));
        OnPropertyChanged(nameof(UvIndexVisibility));
        OnPropertyChanged(nameof(PrecipitationVisibility));
        OnPropertyChanged(nameof(HumidityVisibility));
        OnPropertyChanged(nameof(WindVisibility));
        OnPropertyChanged(nameof(PressureVisibility));
        OnPropertyChanged(nameof(PrimaryMetricsVisibility));
        OnPropertyChanged(nameof(CompactHoursVisibility));
        if (!HasMetrics || !_showForecast)
        {
            _inspectingDetails = false;
        }
        if (wasDetails != IsDetailsView)
        {
            NotifyWeatherPage();
        }
        OnPropertyChanged(nameof(ForecastAlignment));
        OnPropertyChanged(nameof(OverviewDaysVisibility));
        OnPropertyChanged(nameof(DetailsTabVisibility));
        OnPropertyChanged(nameof(SelectedPageLabel));
        OnPropertyChanged(nameof(DaylightTrackVisibility));
        OnPropertyChanged(nameof(ExpandedHourlyPrecipVisibility));
        OnPropertyChanged(nameof(OutlookVisibility));
        OnPropertyChanged(nameof(ViewSwitchVisibility));
    }

    private void UpdateRefreshInterval()
    {
        if (_refreshTimer is null || _settingsService is null)
        {
            return;
        }

        if (_consecutiveRefreshFailures == 0 && _automaticRefreshNotBeforeUtc != default &&
            _weatherData is { IsStale: false, FetchedAtUtc: var fetchedAt } && fetchedAt != default)
            _automaticRefreshNotBeforeUtc = fetchedAt + GetConfiguredRefreshInterval();
        ScheduleRefresh();
    }

    private void UpdateViewSwitchButton()
    {
        ViewSwitchGlyph = _isWeekView ? "\uE8C9" : "\uE8B7";
        ViewSwitchTooltip = _isWeekView
            ? _localizationService.T("Weather.View.Today")
            : _localizationService.T("Weather.View.Week");
        OnPropertyChanged(nameof(ViewSwitchText));
    }

    private void RefreshTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || !_isWindowRevealCompleted)
        {
            return;
        }

        CheckForDelayedWake();
        _ = RefreshAsync();
    }

    private void OnSettingsChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_dispatcherQueue is not null && !_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(OnSettingsChanged);
            return;
        }

        ApplyAppearance();

        // Detect location change and auto-refresh
        if (_settingsService is not null)
        {
            WeatherSettingsSlice weather = _settingsService.Settings.Weather;
            if (_config.Metadata?.GetValueOrDefault(WeatherPlaceBook.SelectionKey) is { } id &&
                id != WeatherPlaceBook.Automatic && Places?.Find(id) is null)
            {
                _config.Metadata.Remove(WeatherPlaceBook.SelectionKey);
                _settingsService.UpdateWidget(_config, notifySubscribers: false);
            }

            var previous = _lastLocation;
            bool sourceChanged = _lastWeatherSource != weather.WeatherDataSource;
            CacheLocationSettings(weather);
            if (sourceChanged || previous.Id != _lastLocation.Id ||
                previous.Lat != _lastLocation.Lat || previous.Lon != _lastLocation.Lon)
            {
                _ = ReloadPlaceAsync();
            }
            else if (previous.Name != _lastLocation.Name) UpdatePlaceName();
        }
    }

    private void CacheLocationSettings(WeatherSettingsSlice weather)
    {
        _lastLocation = ActivePlace is { } place
            ? (place.Id, place.Latitude, place.Longitude, PlaceName(place))
            : AutoLocate ? (WeatherPlaceBook.Automatic, 0, 0, "")
            : ("", weather.WeatherLatitude, weather.WeatherLongitude, weather.WeatherCityName);
        _lastWeatherSource = weather.WeatherDataSource;
    }

    private void UpdatePlaceName()
    {
        if (ActivePlace is not { } place) return;
        _locationName = PlaceName(place);
        LocationDisplay = _locationName;
        if (_weatherData is not null) _weatherData.LocationName = _locationName;
    }

    private void OnLanguageChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_dispatcherQueue is { HasThreadAccess: false } dq)
        {
            dq.TryEnqueue(OnLanguageChanged);
            return;
        }

        OnPropertyChanged(nameof(DisplayName));
        UpdatePlaceName();
        OnPropertyChanged(nameof(LoadingText));
        OnPropertyChanged(nameof(RefreshTooltip));
        OnPropertyChanged(nameof(LocationFallbackTooltip));
        OnPropertyChanged(nameof(ErrorTitle));
        OnPropertyChanged(nameof(ErrorBody));
        OnPropertyChanged(nameof(ErrorRetryText));
        OnPropertyChanged(nameof(HumidityLabel));
        OnPropertyChanged(nameof(WindLabel));
        OnPropertyChanged(nameof(PrecipitationLabel));
        OnPropertyChanged(nameof(UvIndexLabel));
        OnPropertyChanged(nameof(PressureLabel));
        OnPropertyChanged(nameof(SunriseLabel));
        OnPropertyChanged(nameof(SunsetLabel));
        OnPropertyChanged(nameof(TodayViewText));
        OnPropertyChanged(nameof(WeekViewText));
        OnPropertyChanged(nameof(LocationSourceText));
        OnPropertyChanged(nameof(CitySettingsLabel));
        OnPropertyChanged(nameof(LocationLabel));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(UpdatedLabel));
        OnPropertyChanged(nameof(ObservedLabel));
        OnPropertyChanged(nameof(DetailsLabel));
        OnPropertyChanged(nameof(SelectedPageLabel));
        OnPropertyChanged(nameof(PeakPrecipitationLabel));
        OnPropertyChanged(nameof(DayViewText));
        OnPropertyChanged(nameof(WeekViewShortText));
        UpdateViewSwitchButton();
        if (_weatherData is not null)
        {
            ApplyWeatherData(_weatherData);
        }
    }
}

/// <summary>
/// Represents a single day in the 7-day forecast.
/// </summary>
public sealed partial class WeatherDayViewModel : ObservableObject
{
    private string _dayLabel = string.Empty;
    private string _iconGlyph = "\uE706";
    private ImageSource? _icon;
    private string _description = string.Empty;
    private string _tempMaxText = string.Empty;
    private string _tempMinText = string.Empty;
    private string _precipitationText = string.Empty;
    private double _tempBarOffset;
    private double _tempBarWidth = 1.0;

    public string DayLabel
    {
        get => _dayLabel;
        set => SetProperty(ref _dayLabel, value);
    }

    public string IconGlyph
    {
        get => _iconGlyph;
        set => SetProperty(ref _iconGlyph, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    public string TempMaxText
    {
        get => _tempMaxText;
        set => SetProperty(ref _tempMaxText, value);
    }

    public string TempMinText
    {
        get => _tempMinText;
        set => SetProperty(ref _tempMinText, value);
    }

    public string PrecipitationText
    {
        get => _precipitationText;
        set => SetProperty(ref _precipitationText, value);
    }

    /// <summary>Temperature range bar: left offset as fraction (0..1) of the full weekly range.</summary>
    public double TempBarOffset
    {
        get => _tempBarOffset;
        set => SetProperty(ref _tempBarOffset, value);
    }

    /// <summary>Temperature range bar: width as fraction (0..1) of the full weekly range.</summary>
    public double TempBarWidth
    {
        get => _tempBarWidth;
        set => SetProperty(ref _tempBarWidth, value);
    }
}

/// <summary>
/// Represents a single hour in the 24-hour forecast.
/// </summary>
public sealed partial class WeatherHourViewModel : ObservableObject
{
    private string _hourLabel = string.Empty;
    private string _temperatureText = string.Empty;
    private string _precipitationText = string.Empty;
    private string _iconGlyph = "\uE706";
    private ImageSource? _icon;
    private bool _isCurrentHour;
    private double _forecastHourTextSize = 9;

    public string HourLabel
    {
        get => _hourLabel;
        set => SetProperty(ref _hourLabel, value);
    }

    public string TemperatureText
    {
        get => _temperatureText;
        set => SetProperty(ref _temperatureText, value);
    }

    public string PrecipitationText
    {
        get => _precipitationText;
        set => SetProperty(ref _precipitationText, value);
    }

    public string IconGlyph
    {
        get => _iconGlyph;
        set => SetProperty(ref _iconGlyph, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    /// <summary>Whether this is the current hour (used for highlight).</summary>
    public bool IsCurrentHour
    {
        get => _isCurrentHour;
        set => SetProperty(ref _isCurrentHour, value);
    }

    public double ForecastHourTextSize
    {
        get => _forecastHourTextSize;
        set => SetProperty(ref _forecastHourTextSize, value);
    }
}
