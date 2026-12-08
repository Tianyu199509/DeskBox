using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Launcher = Windows.System.Launcher;

namespace DeskBox.ViewModels;

public sealed partial class GlanceWidgetViewModel : ObservableObject, IDisposable
{
    private const double CalendarPanelMaximumWidth = 360;
    private const double CalendarPanelMinimumWidth = 216;
    private const double CalendarPanelHorizontalInset = 28;

    private readonly GlanceWidgetStore _store;
    private readonly GlanceImageService _imageService;
    private readonly ICalendarPresentationSource _calendarSource;
    private readonly GlanceTraditionalCalendarService _traditionalCalendarService = new();
    private readonly GlanceFestivalService _festivalService = new();
    private readonly LocalizationService _localizationService;
    private readonly SettingsService? _settingsService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _clockTimer;
    private readonly DispatcherQueueTimer _rotationTimer;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private GlanceWidgetData _settings = new();
    private IReadOnlyList<GlanceImageInfo> _images = [];
    private GlanceImageInfo? _currentImage;
    private string _timeText = string.Empty;
    private string _dateText = string.Empty;
    private string _compactCalendarDateText = string.Empty;
    private string _weekdayText = string.Empty;
    private string _traditionalCalendarTitle = string.Empty;
    private string _statusText = string.Empty;
    private bool _isLoading;
    private bool _isPaused;
    private bool _isWindowVisible = true;
    private bool _isCompact;
    private bool _onlineRefreshCompletedForSession;
    private CancellationTokenSource? _onlineRefreshCts;
    private CancellationTokenSource? _compactAnalysisCts;
    private string? _compactAnalysisPath;
    private string? _failedCompactAnalysisPath;
    private int _compactAnalysisGeneration;
    private int _appearanceRevision;
    private int _compactForegroundRevision;
    private bool _isDisposed;
    private double _availableWidth = 360;
    private double _availableHeight = 260;
    private int _currentIndex = -1;
    private int _calendarLoadVersion;
    private DateOnly _displayedCalendarMonth = new(
        DateTime.Today.Year,
        DateTime.Today.Month,
        1);
    private DateOnly _lastObservedDate = DateOnly.FromDateTime(DateTime.Today);

    public GlanceWidgetViewModel(
        WidgetConfig config,
        LocalizationService localizationService,
        GlanceWidgetStore? store = null,
        GlanceImageService? imageService = null,
        ICalendarPresentationSource? calendarSource = null,
        DispatcherQueue? dispatcherQueue = null,
        SettingsService? settingsService = null,
        GlanceTodoAgendaSource? agendaSource = null)
    {
        if (config.WidgetKind != WidgetKind.Glance)
        {
            throw new ArgumentException("Glance content requires a Glance widget config.", nameof(config));
        }

        Config = config;
        _localizationService = localizationService;
        _store = store ?? GlanceWidgetStore.ForWidget(config.Id);
        _imageService = imageService ?? new GlanceImageService();
        _calendarSource = calendarSource ?? new LocalCalendarPresentationSource();
        _settingsService = settingsService;
        _agendaSource = agendaSource ?? new GlanceTodoAgendaSource(settingsService);
        _dispatcherQueue = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Glance content must be created on a UI thread.");

        _clockTimer = _dispatcherQueue.CreateTimer();
        _clockTimer.IsRepeating = false;
        _clockTimer.Tick += ClockTimer_Tick;
        _rotationTimer = _dispatcherQueue.CreateTimer();
        _rotationTimer.IsRepeating = true;
        _rotationTimer.Tick += RotationTimer_Tick;

        _store.Changed += Store_Changed;
        _localizationService.LanguageChanged += LocalizationService_LanguageChanged;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged += SettingsService_SettingsChanged;
        }

        InitializeDayInfo();
    }

    public WidgetConfig Config { get; }

    internal SettingsService? SettingsService => _settingsService;
    public ObservableCollection<string> WeekdayHeaders { get; } = [];
    public ObservableCollection<GlanceCalendarDay> CalendarDays { get; } = [];
    public DateOnly DisplayedCalendarMonth => _displayedCalendarMonth;
    public string CalendarLanguage => GetCulture().Name;

    public GlanceWidgetData Settings => _settings;
    public string TimeText { get => _timeText; private set => SetProperty(ref _timeText, value); }
    public string DateText { get => _dateText; private set => SetProperty(ref _dateText, value); }
    public string CompactCalendarDateText { get => _compactCalendarDateText; private set => SetProperty(ref _compactCalendarDateText, value); }
    public string WeekdayText { get => _weekdayText; private set => SetProperty(ref _weekdayText, value); }
    public string TraditionalCalendarTitle
    {
        get => _traditionalCalendarTitle;
        private set
        {
            if (SetProperty(ref _traditionalCalendarTitle, value))
            {
                OnPropertyChanged(nameof(HasTraditionalCalendar));
                OnPropertyChanged(nameof(ShowCalendarTraditionalDetails));
                OnPropertyChanged(nameof(CalendarPanelHeight));
            }
        }
    }
    public bool HasTraditionalCalendar => !string.IsNullOrWhiteSpace(TraditionalCalendarTitle);
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(CanAdvanceImage));
            }
        }
    }
    public bool IsPaused { get => _isPaused; private set { if (SetProperty(ref _isPaused, value)) { OnPropertyChanged(nameof(PauseToolTip)); UpdateRotationTimer(); } } }
    public string PauseToolTip => _localizationService.T(IsPaused ? "Glance.Actions.Resume" : "Glance.Actions.Pause");
    public string NextToolTip => _localizationService.T("Glance.Actions.Next");
    public GlanceImageInfo? CurrentImage
    {
        get => _currentImage;
        private set
        {
            string oldPhotoInfoText = PhotoInfoText;
            bool oldHasPhotoInfo = HasPhotoInfo;
            bool oldHasCurrentImageContextAction = HasCurrentImageContextAction;
            bool oldIsCurrentImageOnline = IsCurrentImageOnline;
            bool oldHasCurrentImage = HasCurrentImage;
            bool oldHasVisibleCurrentImage = HasVisibleCurrentImage;
            bool oldShowPhotoControls = ShowPhotoControls;
            bool oldShowNonCalendarImageReadability = ShowNonCalendarImageReadability;
            bool oldShowCalendarImageReadability = ShowCalendarImageReadability;
            bool oldShowExpandedCalendarImageReadability = ShowExpandedCalendarImageReadability;

            if (SetProperty(ref _currentImage, value))
            {
                CancelCompactAnalysis();
                OnPropertyChanged(nameof(CurrentImagePath));
                if (!string.Equals(oldPhotoInfoText, PhotoInfoText, StringComparison.Ordinal))
                {
                    OnPropertyChanged(nameof(PhotoInfoText));
                }
                if (oldHasPhotoInfo != HasPhotoInfo)
                {
                    OnPropertyChanged(nameof(HasPhotoInfo));
                }
                if (oldHasCurrentImageContextAction != HasCurrentImageContextAction)
                {
                    OnPropertyChanged(nameof(HasCurrentImageContextAction));
                }
                if (oldIsCurrentImageOnline != IsCurrentImageOnline)
                {
                    OnPropertyChanged(nameof(IsCurrentImageOnline));
                }
                if (oldHasCurrentImage != HasCurrentImage)
                {
                    OnPropertyChanged(nameof(HasCurrentImage));
                }
                if (oldHasVisibleCurrentImage != HasVisibleCurrentImage)
                {
                    OnPropertyChanged(nameof(HasVisibleCurrentImage));
                }
                if (oldShowPhotoControls != ShowPhotoControls)
                {
                    OnPropertyChanged(nameof(ShowPhotoControls));
                }
                if (oldShowNonCalendarImageReadability != ShowNonCalendarImageReadability)
                {
                    OnPropertyChanged(nameof(ShowNonCalendarImageReadability));
                }
                if (oldShowCalendarImageReadability != ShowCalendarImageReadability)
                {
                    OnPropertyChanged(nameof(ShowCalendarImageReadability));
                }
                if (oldShowExpandedCalendarImageReadability != ShowExpandedCalendarImageReadability)
                {
                    OnPropertyChanged(nameof(ShowExpandedCalendarImageReadability));
                }
            }
        }
    }
    public string? CurrentImagePath => CurrentImage?.LocalPath;
    public string PhotoInfoText => string.Join(" · ", new[] { CurrentImage?.Author, CurrentImage?.License }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public bool HasPhotoInfo => CurrentImage?.IsOnline == true;
    public int ImageCount => _images.Count;
    public bool CanAdvanceImage => !IsLoading && ImageCount > 1;
    public bool CanPauseRotation => _settings.RotationIntervalMinutes > 0 && ImageCount > 1;
    public bool IsCurrentImageOnline => CurrentImage?.IsOnline == true;
    public bool HasCurrentImage => CurrentImage is not null;
    public double BackgroundImageTransparency =>
        Math.Clamp(_settings.BackgroundImageTransparency, 0.0, 1.0);
    public double BackgroundImageOpacity => 1.0 - BackgroundImageTransparency;
    public bool HasVisibleCurrentImage => HasCurrentImage && BackgroundImageOpacity > 0.001;
    public bool HasCurrentImageContextAction => IsCurrentImageOnline ||
        (!string.IsNullOrWhiteSpace(CurrentImagePath) && File.Exists(CurrentImagePath));

    public bool ShowTime => _settings.ShowTime;
    public bool ShowSeconds => _settings.ShowTime && _settings.ShowSeconds;
    public bool ShowDate => _settings.ShowDate;
    public bool ShowYear => _settings.ShowYear;
    public bool ShowWeekday => _settings.ShowWeekday;
    /// <summary>
    /// True when the month grid renders (style + size). The legacy
    /// <see cref="GlanceWidgetData.ShowCalendar"/> flag is only a mirror now.
    /// </summary>
    public bool ShowCalendar => IsMonthCalendarStyle;
    public bool ShowPhotoControls => _settings.ShowPhotoControls && HasCurrentImage;
    public bool IsForegroundVisible =>
        ShowTime || ShowDate || ShowWeekday ||
        EffectiveStyle is GlanceStyle.MonthCalendar or GlanceStyle.WeekStrip or GlanceStyle.TodayCard;
    public bool IsImmersiveLayout =>
        EffectiveStyle == GlanceStyle.PhotoClock &&
        _settings.PhotoClockAlignment == GlancePhotoClockAlignment.BottomLeft;
    public bool IsCenteredLayout =>
        EffectiveStyle == GlanceStyle.PhotoClock &&
        _settings.PhotoClockAlignment != GlancePhotoClockAlignment.BottomLeft;
    public bool IsEditorialLayout => EffectiveStyle == GlanceStyle.Editorial;
    public bool IsCalendarLayout => IsMonthCalendarStyle;
    public bool IsNonCalendarForeground => IsForegroundVisible && !IsCalendarLayout;
    public bool IsCompactCalendarPresentation =>
        IsCalendarLayout && GlanceCalendarLayoutCalculator.IsCompact(_availableHeight);
    public bool IsExpandedCalendarPresentation => IsCalendarLayout && !IsCompactCalendarPresentation;
    public bool ShowNonCalendarImageReadability => HasVisibleCurrentImage && IsNonCalendarForeground;
    public bool ShowCalendarImageReadability => HasVisibleCurrentImage && IsCalendarLayout;
    public bool ShowExpandedCalendarImageReadability => HasVisibleCurrentImage && IsExpandedCalendarPresentation;
    public double ReadabilityStrengthOpacity => _settings.Readability switch
    {
        GlanceReadabilityMode.None => 0,
        GlanceReadabilityMode.Strong => 0.5,
        _ => 0.28
    };
    public double ReadabilityOpacity => IsForegroundVisible ? ReadabilityStrengthOpacity : 0;
    public FontFamily TimeFontFamily => new(string.IsNullOrWhiteSpace(_settings.TimeFontFamily)
        ? "XamlAutoFontFamily"
        : _settings.TimeFontFamily);
    public double TimeFontSize => RoundFontSize(
        Math.Clamp(
            Math.Min(_availableWidth * (ShowSeconds ? 0.122 : 0.18), _availableHeight * 0.28),
            ShowSeconds ? 24 : 38,
            ShowSeconds ? 62 : 78) * _settings.TimeScale);
    public double CompactTimeFontSize => RoundFontSize(
        Math.Clamp(
            Math.Min(_availableWidth * (ShowSeconds ? 0.092 : 0.13), _availableHeight * 0.2),
            ShowSeconds ? 22 : 30,
            ShowSeconds ? 46 : 60) * _settings.TimeScale);
    public double CalendarCompactTimeFontSize => RoundFontSize(Math.Clamp(
        Math.Min(_availableWidth * (ShowSeconds ? 0.058 : 0.078), _availableHeight * 0.095),
        ShowSeconds ? 16 : 22,
        ShowSeconds ? 22 : 28) * _settings.TimeScale);
    public double CalendarPanelHeight
        => Math.Round(GlanceCalendarLayoutCalculator.CalculatePanelHeight(
            _availableHeight,
            IsCompactCalendarPresentation,
            HasTraditionalCalendar,
            _calendarWeekRows));
    public double CalendarPanelMaxWidth => CalendarPanelMaximumWidth;
    public double CalendarPanelWidth => Math.Round(Math.Clamp(
        _availableWidth - CalendarPanelHorizontalInset,
        CalendarPanelMinimumWidth,
        CalendarPanelMaximumWidth));
    public double CalendarDayItemMinimumHeight =>
        Math.Round(GlanceCalendarLayoutCalculator.CalculateDayHeight(
            CalendarPanelHeight,
            IsCompactCalendarPresentation,
            HasTraditionalCalendar,
            _calendarWeekRows,
            _availableHeight) * 2) / 2;
    public bool ShowCalendarTraditionalDetails =>
        GlanceCalendarLayoutCalculator.ShouldShowTraditionalDetails(
            CalendarPanelWidth,
            CalendarDayItemMinimumHeight,
            IsCompactCalendarPresentation,
            HasTraditionalCalendar);
    public CornerRadius CalendarCornerRadius => new(
        WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
            WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
                _settingsService?.Settings.WidgetCornerPreference)));
    public string CalendarMaterialType =>
        WindowsCompatibilityService.ResolveWidgetMaterialType(
            _settingsService?.Settings.WidgetMaterialType ??
            SettingsService.WidgetMaterialTypeMica);
    public double CalendarMaterialOpacity => Math.Clamp(
        _settingsService?.Settings.WidgetOpacity ?? SettingsService.DefaultWidgetOpacity,
        SettingsService.MinWidgetOpacity,
        SettingsService.MaxWidgetOpacity);
    public double CalendarMaterialIntensity => Math.Clamp(
        _settingsService?.Settings.WidgetMaterialIntensity ?? SettingsService.DefaultWidgetMaterialIntensity,
        SettingsService.MinWidgetMaterialIntensity,
        SettingsService.MaxWidgetMaterialIntensity);
    public GlanceCalendarMaterialMode CalendarMaterialMode => _settings.CalendarMaterialMode;
    public double CalendarImageMaterialTransparency =>
        Math.Clamp(_settings.CalendarImageMaterialTransparency, 0.0, 1.0);
    public GlanceTraditionalCalendarMode TraditionalCalendarMode =>
        _settings.TraditionalCalendarMode;
    public bool ShowChineseFestivals => _settings.ShowChineseFestivals;
    public GlanceTransitionMode Transition => _settings.Transition;
    public GlanceTransitionSpeed TransitionSpeed => _settings.TransitionSpeed;
    public GlanceImageFitMode ImageFit => _settings.ImageFit;
    public GlanceImageFocus ImageFocus => _settings.ImageFocus;
    public GlanceTextColorMode TextColorMode => _settings.TextColorMode;
    public int AppearanceRevision => _appearanceRevision;
    public int CompactForegroundRevision => _compactForegroundRevision;

    internal void NotifyCompactBackgroundReady()
    {
        if (_isDisposed)
        {
            return;
        }

        void Notify()
        {
            if (_isDisposed)
            {
                return;
            }

            _compactForegroundRevision++;
            OnPropertyChanged(nameof(CompactForegroundRevision));
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            Notify();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(Notify);
        }
    }
    internal bool HasExplicitWidgetForeground =>
        WidgetForegroundSettings.HasExplicitNonDefaultForeground(Config, _settingsService?.Settings);

    internal bool? ResolveCompactUseLightForeground(
        bool isHostDarkTheme,
        bool hasShellCustomBackground,
        bool hasCompactBackgroundImage = true,
        double viewportWidth = 260,
        double viewportHeight = 48)
    {
        bool hasExplicitWidgetForeground = HasExplicitWidgetForeground;
        bool hasVisibleImage = HasVisibleCurrentImage && hasCompactBackgroundImage;
        string? path = CurrentImagePath;
        GlanceImageAnalysis? analysis = null;
        if (TextColorMode == GlanceTextColorMode.Adaptive &&
            !hasExplicitWidgetForeground &&
            hasVisibleImage &&
            !hasShellCustomBackground &&
            !string.IsNullOrWhiteSpace(path))
        {
            if (!GlanceImagePaletteService.Shared.TryGetCachedAnalysis(path, out analysis) &&
                _isCompact &&
                _isWindowVisible &&
                !_isDisposed &&
                !string.Equals(_failedCompactAnalysisPath, path, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(_compactAnalysisPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _ = EnsureCompactImageAnalysisAsync(path);
            }
        }

        return GlanceAdaptiveTextColorPolicy.ResolveCompactUseLightForeground(
            TextColorMode,
            WindowsCompatibilityService.IsHighContrast,
            hasVisibleImage,
            hasShellCustomBackground,
            isHostDarkTheme,
            analysis,
            BackgroundImageOpacity,
            viewportWidth,
            viewportHeight,
            hasExplicitWidgetForeground: hasExplicitWidgetForeground);
    }

    private async Task EnsureCompactImageAnalysisAsync(string path)
    {
        CancelCompactAnalysis();
        int generation = ++_compactAnalysisGeneration;
        _compactAnalysisPath = path;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _compactAnalysisCts = cts;
        try
        {
            GlanceImageAnalysis? analysis = await GlanceImagePaletteService.Shared
                .GetAnalysisAsync(path, cts.Token)
                .ConfigureAwait(false);
            if (analysis is null)
            {
                if (generation == _compactAnalysisGeneration && !_isDisposed)
                {
                    _failedCompactAnalysisPath = path;
                }

                return;
            }

            if (cts.IsCancellationRequested ||
                _isDisposed ||
                generation != _compactAnalysisGeneration ||
                !string.Equals(CurrentImagePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(_failedCompactAnalysisPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _failedCompactAnalysisPath = null;
            }

            void Notify()
            {
                if (_isDisposed ||
                    generation != _compactAnalysisGeneration ||
                    !string.Equals(CurrentImagePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _compactForegroundRevision++;
                OnPropertyChanged(nameof(CompactForegroundRevision));
            }

            if (_dispatcherQueue.HasThreadAccess)
            {
                Notify();
            }
            else
            {
                _dispatcherQueue.TryEnqueue(Notify);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_compactAnalysisCts, cts))
            {
                _compactAnalysisCts = null;
            }

            if (generation == _compactAnalysisGeneration)
            {
                _compactAnalysisPath = null;
            }

            cts.Dispose();
        }
    }

    private void CancelCompactAnalysis()
    {
        _compactAnalysisGeneration++;
        _compactAnalysisPath = null;
        CancellationTokenSource? cts = _compactAnalysisCts;
        _compactAnalysisCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
        }
    }

    public async Task InitializeAsync()
    {
        _settings = await _store.LoadAsync();
        ApplySettingsProperties();
        UpdateDateAndTime();
        await UpdateCalendarAsync();
        await ReloadImagesAsync(refreshOnline: false);
        UpdateTimers();

        if (IsOnlineSource(_settings.BackgroundSource))
        {
            _ = RefreshOnlineInBackgroundAsync();
        }
    }

    public async Task RefreshAsync()
    {
        _failedCompactAnalysisPath = null;
        await ReloadImagesAsync(refreshOnline: IsOnlineSource(_settings.BackgroundSource));
    }

    public void ApplyAppearance()
    {
        _failedCompactAnalysisPath = null;
        _appearanceRevision++;
        OnPropertyChanged(nameof(AppearanceRevision));
        OnPropertyChanged(nameof(ReadabilityStrengthOpacity));
        OnPropertyChanged(nameof(ReadabilityOpacity));
        OnPropertyChanged(nameof(CalendarCornerRadius));
        RaiseCalendarMaterialProperties();
    }

    public void OnActivated()
    {
        UpdateDateAndTime();
    }

    public void OnDeactivated()
    {
        CancelOnlineRefresh();
        CancelCompactAnalysis();
    }

    public void OnWindowVisibilityChanged(bool visible)
    {
        _isWindowVisible = visible;
        if (!visible)
        {
            CancelOnlineRefresh();
            CancelCompactAnalysis();
        }
        UpdateTimers();
        if (visible)
        {
            UpdateDateAndTime();
            // The clock timer stops while hidden; catch up on any day change
            // missed across midnight so the calendar is not stale on reveal.
            if (!RefreshIfObservedDateChanged(DateOnly.FromDateTime(DateTime.Now)))
            {
                FlushDeferredAgendaIfNeeded();
            }
            if (!_isCompact && IsOnlineSource(_settings.BackgroundSource) && !_onlineRefreshCompletedForSession)
            {
                _ = RefreshOnlineInBackgroundAsync();
            }
        }
    }

    public void OnCompactStateChanged(bool collapsed)
    {
        _isCompact = collapsed;
        if (collapsed)
        {
            CancelOnlineRefresh();
        }
        else
        {
            CancelCompactAnalysis();
        }
        UpdateTimers();
        if (!collapsed && _isWindowVisible)
        {
            if (!RefreshIfObservedDateChanged(DateOnly.FromDateTime(DateTime.Now)))
            {
                FlushDeferredAgendaIfNeeded();
            }
            if (IsOnlineSource(_settings.BackgroundSource) && !_onlineRefreshCompletedForSession)
            {
                _ = RefreshOnlineInBackgroundAsync();
            }
        }
    }

    public void OnWindowRevealCompleted()
    {
        if (_isWindowVisible && !_isCompact &&
            IsOnlineSource(_settings.BackgroundSource) &&
            !_onlineRefreshCompletedForSession &&
            _images.Count == 0)
        {
            _ = RefreshOnlineInBackgroundAsync();
        }
    }

    public void UpdateAvailableSize(double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (Math.Abs(_availableWidth - width) < 0.01 &&
            Math.Abs(_availableHeight - height) < 0.01)
        {
            return;
        }

        bool oldShowCalendar = ShowCalendar;
        GlanceStyle oldEffectiveStyle = EffectiveStyle;
        bool oldCompactCalendar = IsCompactCalendarPresentation;
        double oldTimeFontSize = TimeFontSize;
        double oldCompactTimeFontSize = CompactTimeFontSize;
        double oldCalendarCompactTimeFontSize = CalendarCompactTimeFontSize;
        double oldPanelHeight = CalendarPanelHeight;
        double oldPanelWidth = CalendarPanelWidth;
        double oldDayItemHeight = CalendarDayItemMinimumHeight;
        bool oldShowTraditionalDetails = ShowCalendarTraditionalDetails;
        _availableWidth = width;
        _availableHeight = height;
        if (oldTimeFontSize != TimeFontSize)
        {
            OnPropertyChanged(nameof(TimeFontSize));
        }
        if (oldCompactTimeFontSize != CompactTimeFontSize)
        {
            OnPropertyChanged(nameof(CompactTimeFontSize));
        }
        if (oldCalendarCompactTimeFontSize != CalendarCompactTimeFontSize)
        {
            OnPropertyChanged(nameof(CalendarCompactTimeFontSize));
        }
        if (oldPanelHeight != CalendarPanelHeight)
        {
            OnPropertyChanged(nameof(CalendarPanelHeight));
        }
        if (oldPanelWidth != CalendarPanelWidth)
        {
            OnPropertyChanged(nameof(CalendarPanelWidth));
        }
        if (oldDayItemHeight != CalendarDayItemMinimumHeight)
        {
            OnPropertyChanged(nameof(CalendarDayItemMinimumHeight));
        }
        if (oldShowTraditionalDetails != ShowCalendarTraditionalDetails)
        {
            OnPropertyChanged(nameof(ShowCalendarTraditionalDetails));
        }
        if (oldShowCalendar != ShowCalendar)
        {
            OnPropertyChanged(nameof(ShowCalendar));
            OnPropertyChanged(nameof(IsForegroundVisible));
            if (ShowCalendar && CalendarDays.Count == 0)
            {
                _ = UpdateCalendarAsync();
            }
        }
        if (oldShowCalendar != ShowCalendar || oldCompactCalendar != IsCompactCalendarPresentation)
        {
            RaiseLayoutProperties();
        }

        RaiseSizeDependentStyleProperties();
        if (oldEffectiveStyle != EffectiveStyle)
        {
            RaiseStyleProperties();
            RaiseLayoutProperties();
            OnPropertyChanged(nameof(IsForegroundVisible));
            EnsureCurrentMonthForWeekStrip();
        }
    }

    /// <summary>
    /// Non-month-calendar styles always reflect today/current week; when a
    /// navigated month calendar switches style or degrades to the strip, snap
    /// back to the current month.
    /// </summary>
    private void EnsureCurrentMonthForWeekStrip()
    {
        if (EffectiveStyle != GlanceStyle.MonthCalendar && !IsDisplayingCurrentMonth)
        {
            _ = ReturnToCurrentMonthAsync();
        }
    }

    private static double RoundFontSize(double value) => Math.Round(value * 2) / 2;

    public async Task SetDisplayedCalendarMonthAsync(DateOnly month)
    {
        DateOnly normalized = new(month.Year, month.Month, 1);
        if (_displayedCalendarMonth == normalized)
        {
            return;
        }

        _displayedCalendarMonth = normalized;
        OnPropertyChanged(nameof(DisplayedCalendarMonth));
        OnPropertyChanged(nameof(IsDisplayingCurrentMonth));
        await UpdateCalendarAsync();
    }

    internal string FormatDisplayedCalendarMonthHeader()
    {
        CultureInfo culture = GetCulture();
        DateTime monthStart = new(_displayedCalendarMonth.Year, _displayedCalendarMonth.Month, 1);
        return monthStart.ToString(culture.DateTimeFormat.YearMonthPattern, culture);
    }

    internal GlanceCalendarDay? FindCalendarDay(DateOnly date) =>
        CalendarDays.FirstOrDefault(day => day.Date == date);

    public void NextImage() => AdvanceImage(resetRotationTimer: true);

    private void AdvanceImage(bool resetRotationTimer)
    {
        if (_images.Count == 0)
        {
            if (IsOnlineSource(_settings.BackgroundSource))
            {
                _ = RefreshOnlineInBackgroundAsync();
            }
            return;
        }

        int nextIndex;
        if (_images.Count == 1)
        {
            nextIndex = 0;
        }
        else if (_settings.RandomOrder)
        {
            do
            {
                nextIndex = Random.Shared.Next(_images.Count);
            }
            while (nextIndex == _currentIndex);
        }
        else
        {
            nextIndex = (_currentIndex + 1 + _images.Count) % _images.Count;
        }

        _currentIndex = nextIndex;
        CurrentImage = _images[nextIndex];
        if (resetRotationTimer)
        {
            UpdateRotationTimer();
        }
    }

    public void TogglePause()
    {
        IsPaused = !IsPaused;
    }

    public async Task OpenPhotoInfoAsync()
    {
        if (Uri.TryCreate(CurrentImage?.SourcePageUrl, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            await Launcher.LaunchUriAsync(uri);
        }
    }

    public Task SetDisplayElementAsync(
        GlanceDisplayElement element,
        bool isVisible)
    {
        return _store.UpdateAsync(settings =>
            GlanceWidgetSettingsPolicy.SetDisplayElement(
                settings,
                element,
                isVisible));
    }

    public Task SetLayoutAsync(GlanceLayoutMode layout)
    {
        return _store.UpdateAsync(settings =>
            GlanceWidgetSettingsPolicy.SetLayout(settings, layout));
    }

    public Task SetLocalImageFilesAsync(IEnumerable<string> imagePaths)
    {
        return _store.UpdateAsync(settings =>
            GlanceWidgetSettingsPolicy.SetLocalImageFiles(settings, imagePaths));
    }

    public Task SetBackgroundImageTransparencyAsync(double transparency)
    {
        return _store.UpdateAsync(settings =>
            settings.BackgroundImageTransparency = Math.Clamp(transparency, 0.0, 1.0));
    }

    internal Task SetTextColorModeAsync(GlanceTextColorMode textColorMode)
    {
        GlanceTextColorMode normalized = Enum.IsDefined(textColorMode)
            ? textColorMode
            : GlanceTextColorMode.Adaptive;
        return _store.UpdateAsync(settings => settings.TextColorMode = normalized);
    }

    public Task SetPhotoPlaybackAsync(
        double rotationIntervalMinutes,
        bool randomOrder,
        GlanceTransitionMode transition,
        GlanceTransitionSpeed transitionSpeed,
        GlanceReadabilityMode readability,
        bool showPhotoControls)
    {
        return _store.UpdateAsync(settings =>
            GlanceWidgetSettingsPolicy.SetPhotoPlayback(
                settings,
                rotationIntervalMinutes,
                randomOrder,
                transition,
                transitionSpeed,
                readability,
                showPhotoControls));
    }

    private async Task ReloadSettingsAsync()
    {
        GlanceBackgroundSource previousSource = _settings.BackgroundSource;
        GlanceOnlineImageCategory previousOnlineCategory = _settings.OnlineImageCategory;
        _settings = await _store.LoadAsync();
        if (previousSource != _settings.BackgroundSource ||
            previousOnlineCategory != _settings.OnlineImageCategory)
        {
            CancelOnlineRefresh();
            _onlineRefreshCompletedForSession = false;
        }
        ApplySettingsProperties();
        UpdateDateAndTime();
        EnsureCurrentMonthForWeekStrip();
        await UpdateCalendarAsync();
        await ReloadImagesAsync(refreshOnline: false);
        UpdateTimers();
        if (IsOnlineSource(_settings.BackgroundSource) && !_onlineRefreshCompletedForSession)
        {
            _ = RefreshOnlineInBackgroundAsync();
        }
    }

    private async Task ReloadImagesAsync(bool refreshOnline)
    {
        IsLoading = true;
        try
        {
            string? previousId = CurrentImage?.Id;
            _images = refreshOnline
                ? await _imageService.RefreshOnlineImagesAsync(_settings, _lifetimeCts.Token)
                : await _imageService.GetAvailableImagesAsync(_settings, _lifetimeCts.Token);
            _images = _images.Where(image => File.Exists(image.LocalPath)).ToArray();
            RaiseImageCollectionProperties();
            if (_images.Count == 0)
            {
                _currentIndex = -1;
                CurrentImage = null;
                StatusText = IsOnlineSource(_settings.BackgroundSource)
                    ? _localizationService.T("Glance.Status.OnlineFallback")
                    : _localizationService.T("Glance.Status.NoLocalImages");
                return;
            }

            _currentIndex = previousId is null
                ? -1
                : _images.ToList().FindIndex(image => string.Equals(image.Id, previousId, StringComparison.Ordinal));
            if (_currentIndex < 0)
            {
                _currentIndex = _settings.RandomOrder ? Random.Shared.Next(_images.Count) : 0;
            }

            CurrentImage = _images[_currentIndex];
            StatusText = string.Empty;
        }
        catch (OperationCanceledException) when (_isDisposed || _lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[GlanceWidgetViewModel] Image reload failed: {ex}");
            StatusText = _localizationService.T(IsOnlineSource(_settings.BackgroundSource)
                ? "Glance.Status.OnlineFallback"
                : "Glance.Status.NoLocalImages");
        }
        finally
        {
            IsLoading = false;
            UpdateRotationTimer();
        }
    }

    private async Task RefreshOnlineInBackgroundAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        CancelOnlineRefresh();
        GlanceBackgroundSource requestedSource = _settings.BackgroundSource;
        GlanceOnlineImageCategory requestedCategory = _settings.OnlineImageCategory;
        if (!IsOnlineSource(requestedSource))
        {
            return;
        }

        var refreshSettings = new GlanceWidgetData
        {
            BackgroundSource = requestedSource,
            OnlineImageCategory = requestedCategory
        };
        var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _onlineRefreshCts = refreshCts;
        bool showLoading = _images.Count == 0;
        if (showLoading)
        {
            IsLoading = true;
        }

        try
        {
            IReadOnlyList<GlanceImageInfo> refreshed = await _imageService.RefreshOnlineImagesAsync(
                refreshSettings,
                refreshCts.Token);
            if (_isDisposed ||
                !MatchesOnlineRequest(requestedSource, requestedCategory) ||
                refreshed.Count == 0)
            {
                return;
            }

            void Apply()
            {
                if (_isDisposed || !MatchesOnlineRequest(requestedSource, requestedCategory))
                {
                    return;
                }

                string? previousId = CurrentImage?.Id;
                _images = refreshed.Where(image => File.Exists(image.LocalPath)).ToArray();
                RaiseImageCollectionProperties();
                int existingIndex = previousId is null
                    ? -1
                    : _images.ToList().FindIndex(image => string.Equals(image.Id, previousId, StringComparison.Ordinal));
                if (existingIndex >= 0)
                {
                    _currentIndex = existingIndex;
                }
                else if (_images.Count > 0)
                {
                    _currentIndex = _settings.RandomOrder ? Random.Shared.Next(_images.Count) : 0;
                    CurrentImage = _images[_currentIndex];
                }
                StatusText = string.Empty;
                IsLoading = false;
                UpdateRotationTimer();
            }
            if (MatchesOnlineRequest(requestedSource, requestedCategory))
            {
                _onlineRefreshCompletedForSession = refreshed.Count > 0;
            }

            if (_dispatcherQueue.HasThreadAccess)
            {
                Apply();
            }
            else
            {
                _dispatcherQueue.TryEnqueue(Apply);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[GlanceWidgetViewModel] Background refresh failed: {ex}");
        }
        finally
        {
            if (showLoading && !_isDisposed)
            {
                if (_dispatcherQueue.HasThreadAccess)
                {
                    IsLoading = false;
                }
                else
                {
                    _dispatcherQueue.TryEnqueue(() => IsLoading = false);
                }
            }
            if (ReferenceEquals(_onlineRefreshCts, refreshCts))
            {
                _onlineRefreshCts = null;
            }
            refreshCts.Dispose();
        }
    }

    private void ApplySettingsProperties()
    {
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(ShowTime));
        OnPropertyChanged(nameof(ShowSeconds));
        OnPropertyChanged(nameof(ShowDate));
        OnPropertyChanged(nameof(ShowYear));
        OnPropertyChanged(nameof(ShowWeekday));
        OnPropertyChanged(nameof(ShowCalendar));
        OnPropertyChanged(nameof(TodayMonthText));
        OnPropertyChanged(nameof(ShowPhotoControls));
        OnPropertyChanged(nameof(IsForegroundVisible));
        OnPropertyChanged(nameof(BackgroundImageTransparency));
        OnPropertyChanged(nameof(BackgroundImageOpacity));
        OnPropertyChanged(nameof(HasVisibleCurrentImage));
        OnPropertyChanged(nameof(ReadabilityStrengthOpacity));
        OnPropertyChanged(nameof(ReadabilityOpacity));
        OnPropertyChanged(nameof(TimeFontFamily));
        OnPropertyChanged(nameof(TimeFontSize));
        OnPropertyChanged(nameof(CompactTimeFontSize));
        OnPropertyChanged(nameof(CalendarCompactTimeFontSize));
        OnPropertyChanged(nameof(CalendarPanelHeight));
        OnPropertyChanged(nameof(CalendarPanelWidth));
        OnPropertyChanged(nameof(CalendarDayItemMinimumHeight));
        OnPropertyChanged(nameof(ShowCalendarTraditionalDetails));
        OnPropertyChanged(nameof(Transition));
        OnPropertyChanged(nameof(TransitionSpeed));
        OnPropertyChanged(nameof(ImageFit));
        OnPropertyChanged(nameof(ImageFocus));
        OnPropertyChanged(nameof(TextColorMode));
        OnPropertyChanged(nameof(CalendarMaterialMode));
        OnPropertyChanged(nameof(CalendarImageMaterialTransparency));
        OnPropertyChanged(nameof(TraditionalCalendarMode));
        OnPropertyChanged(nameof(ShowChineseFestivals));
        OnPropertyChanged(nameof(CanPauseRotation));
        RaiseStyleProperties();
        RaiseLayoutProperties();
    }

    private void RaiseLayoutProperties()
    {
        OnPropertyChanged(nameof(IsImmersiveLayout));
        OnPropertyChanged(nameof(IsCenteredLayout));
        OnPropertyChanged(nameof(IsEditorialLayout));
        OnPropertyChanged(nameof(IsCalendarLayout));
        OnPropertyChanged(nameof(IsNonCalendarForeground));
        OnPropertyChanged(nameof(IsCompactCalendarPresentation));
        OnPropertyChanged(nameof(IsExpandedCalendarPresentation));
        OnPropertyChanged(nameof(CalendarDayItemMinimumHeight));
        OnPropertyChanged(nameof(ShowCalendarTraditionalDetails));
        OnPropertyChanged(nameof(ShowNonCalendarImageReadability));
        OnPropertyChanged(nameof(ShowCalendarImageReadability));
        OnPropertyChanged(nameof(ShowExpandedCalendarImageReadability));
    }

    private void RaiseImageCollectionProperties()
    {
        OnPropertyChanged(nameof(ImageCount));
        OnPropertyChanged(nameof(CanAdvanceImage));
        OnPropertyChanged(nameof(CanPauseRotation));
    }

    private DateOnly _lastFormattedCalendarDay;
    private string? _lastFormattedCultureName;
    private bool _lastFormattedShowYear;

    private void UpdateDateAndTime()
    {
        CultureInfo culture = GetCulture();
        DateTime now = DateTime.Now;
        TimeText = FormatTimeText(now, _settings.TimeFormat, culture, includeSeconds: ShowSeconds);

        DateOnly today = DateOnly.FromDateTime(now);
        bool showYear = _settings.ShowYear;
        if (today != _lastFormattedCalendarDay ||
            _lastFormattedShowYear != showYear ||
            !string.Equals(_lastFormattedCultureName, culture.Name, StringComparison.Ordinal))
        {
            _lastFormattedCalendarDay = today;
            _lastFormattedShowYear = showYear;
            _lastFormattedCultureName = culture.Name;
            DateText = FormatDateText(now, culture, showYear);
            CompactCalendarDateText = FormatCompactCalendarDateText(now, culture);
            WeekdayText = now.ToString("dddd", culture);
        }
    }

    internal static string FormatTimeText(
        DateTime date,
        GlanceTimeFormatMode mode,
        CultureInfo displayCulture,
        CultureInfo? systemCulture = null,
        bool includeSeconds = false)
    {
        ArgumentNullException.ThrowIfNull(displayCulture);
        CultureInfo timeCulture = mode == GlanceTimeFormatMode.FollowSystem
            ? systemCulture ?? CultureInfo.CurrentCulture
            : displayCulture;
        string pattern = (mode, includeSeconds) switch
        {
            (GlanceTimeFormatMode.Hour24, false) => "HH:mm",
            (GlanceTimeFormatMode.Hour24, true) => "HH:mm:ss",
            (GlanceTimeFormatMode.Hour12, false) => "h:mm",
            (GlanceTimeFormatMode.Hour12, true) => "h:mm:ss",
            (GlanceTimeFormatMode.FollowSystem, true) => EnsureSecondsInPattern(
                RemoveAmPmDesignator(timeCulture.DateTimeFormat.LongTimePattern)),
            (GlanceTimeFormatMode.FollowSystem, false) => RemoveAmPmDesignator(
                timeCulture.DateTimeFormat.ShortTimePattern),
            (_, true) => EnsureSecondsInPattern(
                RemoveAmPmDesignator(CultureInfo.CurrentCulture.DateTimeFormat.LongTimePattern)),
            _ => RemoveAmPmDesignator(
                CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern)
        };
        return date.ToString(pattern, timeCulture);
    }

    private static string EnsureSecondsInPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "HH:mm:ss";
        }

        for (int index = 0; index < pattern.Length; index++)
        {
            char current = pattern[index];
            if (current is '\'' or '"')
            {
                char quote = current;
                while (++index < pattern.Length && pattern[index] != quote)
                {
                }
                continue;
            }

            if (current == '\\')
            {
                index++;
                continue;
            }

            if (current == 's')
            {
                return pattern;
            }
        }

        return $"{pattern}:ss";
    }

    private static string RemoveAmPmDesignator(string pattern)
    {
        StringBuilder result = new(pattern.Length);
        for (int index = 0; index < pattern.Length; index++)
        {
            char current = pattern[index];
            if (current is '\'' or '"')
            {
                char quote = current;
                result.Append(current);
                while (++index < pattern.Length)
                {
                    result.Append(pattern[index]);
                    if (pattern[index] == quote)
                    {
                        break;
                    }
                }
                continue;
            }

            if (current == '\\' && index + 1 < pattern.Length)
            {
                result.Append(current);
                result.Append(pattern[++index]);
                continue;
            }

            if (current == 't')
            {
                while (index + 1 < pattern.Length && pattern[index + 1] == 't')
                {
                    index++;
                }
                continue;
            }

            result.Append(current);
        }

        return result.ToString().Trim();
    }

    internal static string FormatCompactCalendarDateText(
        DateTime date,
        CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        CultureInfo gregorianCulture = LocalizationService.EnsureGregorianCalendar(culture);
        string day = date.Day.ToString(gregorianCulture);
        return gregorianCulture.TwoLetterISOLanguageName switch
        {
            "zh" or "ja" => $"{day}日",
            "ko" => $"{day}일",
            _ => day
        };
    }

    [GeneratedRegex(@"(?<!d)d{3,4}(?!d)", RegexOptions.CultureInvariant)]
    private static partial Regex WeekdayTokenStripRegex();

    internal static string FormatDateText(
        DateTime date,
        CultureInfo culture,
        bool includeYear)
    {
        ArgumentNullException.ThrowIfNull(culture);
        CultureInfo gregorianCulture = LocalizationService.EnsureGregorianCalendar(culture);
        if (!includeYear)
        {
            return date.ToString("M", gregorianCulture);
        }

        // LongDatePattern already carries the locale's natural year/month/day
        // order. Remove its weekday token because weekday is an independent
        // Glance display option.
        string pattern = WeekdayTokenStripRegex().Replace(
            gregorianCulture.DateTimeFormat.LongDatePattern,
            string.Empty);
        pattern = pattern.Trim().Trim(',', '，', '،').Trim();
        return date.ToString(pattern, gregorianCulture);
    }

    private Task UpdateCalendarAsync() => RebuildCalendarDays();

    private async Task RebuildCalendarDays()
    {
        // Every style surfaces "what's today" (traditional date, festival,
        // holiday, agenda), so the 42-day grid is always materialized; it is a
        // handful of records and keeps all faces in sync from one source.
        int loadVersion = Interlocked.Increment(ref _calendarLoadVersion);
        CultureInfo culture = GetCulture();
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        DateOnly requestedMonth = _displayedCalendarMonth;
        try
        {
            GlanceCalendarMonth month = await _calendarSource.GetMonthAsync(
                requestedMonth,
                culture,
                _lifetimeCts.Token);
            DateOnly currentMonth = new(today.Year, today.Month, 1);
            DateOnly traditionalTitleDate = requestedMonth == currentMonth
                ? today
                : requestedMonth.AddDays(14);
            month = _traditionalCalendarService.Apply(
                month,
                _settings.TraditionalCalendarMode,
                culture,
                traditionalTitleDate);
            month = _festivalService.Apply(
                month,
                _settings.ShowChineseFestivals,
                _settings.TraditionalCalendarMode,
                culture);
            month = GlanceHolidayMarkService.Apply(
                month,
                _settings.ShowStatutoryHolidays,
                culture);
            GlanceCalendarDay[] days = month.Days.ToArray();
            IReadOnlyList<GlanceAgendaItem> agenda = await LoadGridAgendaAsync(days);
            ApplyAgendaCounts(days, agenda);
            if (loadVersion != _calendarLoadVersion || requestedMonth != _displayedCalendarMonth)
            {
                return;
            }

            _agendaRefreshVersion++;
            _gridAgenda = agenda;
            TraditionalCalendarTitle = month.TraditionalTitle;
            WeekdayHeaders.Clear();
            foreach (string header in month.WeekdayHeaders)
            {
                WeekdayHeaders.Add(header);
            }

            CalendarDays.Clear();
            foreach (GlanceCalendarDay day in days)
            {
                CalendarDays.Add(day);
            }

            int weekRows = GlanceCalendarLayoutCalculator.CountWeekRows(days);
            if (weekRows != _calendarWeekRows)
            {
                _calendarWeekRows = weekRows;
                OnPropertyChanged(nameof(CalendarWeekRows));
                OnPropertyChanged(nameof(CalendarPanelHeight));
                OnPropertyChanged(nameof(CalendarDayItemMinimumHeight));
                OnPropertyChanged(nameof(ShowCalendarTraditionalDetails));
            }

            OnPropertyChanged(nameof(WeekdayHeaders));
            OnPropertyChanged(nameof(CalendarDays));
            UpdateDayInfo(days);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
    }

    private CultureInfo GetCulture()
    {
        try
        {
            return LocalizationService.EnsureGregorianCalendar(
                CultureInfo.GetCultureInfo(_localizationService.CurrentCultureName));
        }
        catch
        {
            return LocalizationService.EnsureGregorianCalendar(CultureInfo.CurrentCulture);
        }
    }

    private void UpdateTimers()
    {
        UpdateClockTimer();
        UpdateRotationTimer();
    }

    private void UpdateClockTimer()
    {
        _clockTimer.Stop();
        bool needsCalendarClock = _settings.ShowDate ||
            _settings.ShowWeekday ||
            _settings.Style != GlanceStyle.PhotoClock ||
            _settings.ShowStatutoryHolidays ||
            _settings.ShowTodoAgenda ||
            _settings.TraditionalCalendarMode != GlanceTraditionalCalendarMode.None;
        if (!_isWindowVisible || (!_settings.ShowTime && !needsCalendarClock) || _isDisposed)
        {
            return;
        }

        DateTime now = DateTime.Now;
        _clockTimer.Interval = ShowSeconds
            ? TimeSpan.FromMilliseconds(Math.Max(50, 1000 - now.Millisecond + 15))
            : _settings.ShowTime
                ? TimeSpan.FromSeconds(Math.Max(1, 60 - now.Second)) - TimeSpan.FromMilliseconds(now.Millisecond)
                : now.Date.AddDays(1).AddMilliseconds(100) - now;
        _clockTimer.Start();
    }

    private void UpdateRotationTimer()
    {
        _rotationTimer.Stop();
        if (!_isWindowVisible ||
            _isCompact ||
            IsPaused ||
            _isDisposed ||
            !GlanceImageAutoRotationEnabled() ||
            _settings.RotationIntervalMinutes <= 0 ||
            _images.Count < 2)
        {
            return;
        }

        _rotationTimer.Interval = TimeSpan.FromMinutes(_settings.RotationIntervalMinutes);
        _rotationTimer.Start();
    }

    private bool GlanceImageAutoRotationEnabled()
    {
        return _settingsService is null ||
            PerformanceSettingsPolicy.Resolve(_settingsService.Settings)
                .AllowGlanceImageAutoRotation;
    }

    private void ClockTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        DateOnly currentDate = DateOnly.FromDateTime(DateTime.Now);
        UpdateDateAndTime();
        RefreshIfObservedDateChanged(currentDate);
        UpdateClockTimer();
    }

    /// <summary>
    /// Single cross-day path: the midnight tick and every re-show/expand after
    /// the window was hidden or compact across midnight funnel through here.
    /// Calendar data, the text highlight and the today background all hang off
    /// this refresh, so none of them can lag the others.
    /// </summary>
    private bool RefreshIfObservedDateChanged(DateOnly currentDate)
    {
        if (currentDate == _lastObservedDate)
        {
            return false;
        }

        GlanceCalendarDayChangeDecision decision = GlanceCalendarDayChangePolicy.Evaluate(
            _lastObservedDate,
            currentDate,
            _displayedCalendarMonth);
        _lastObservedDate = currentDate;
        if (!decision.CalendarRefreshRequired)
        {
            // Today's surface (countdown, agenda cut-off, week slice) still moves.
            UpdateDayInfo(CalendarDays.ToArray());
            return false;
        }

        if (decision.DisplayedMonth != _displayedCalendarMonth)
        {
            _displayedCalendarMonth = decision.DisplayedMonth;
            OnPropertyChanged(nameof(DisplayedCalendarMonth));
            OnPropertyChanged(nameof(IsDisplayingCurrentMonth));
        }

        _ = UpdateCalendarAsync();
        return true;
    }

    private void RotationTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        AdvanceImage(resetRotationTimer: false);
    }

    private void Store_Changed(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            _ = ReloadSettingsAsync();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(() => _ = ReloadSettingsAsync());
        }
    }

    private void LocalizationService_LanguageChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        _dispatcherQueue.TryEnqueue(() =>
        {
            UpdateDateAndTime();
            OnPropertyChanged(nameof(CalendarLanguage));
            RaiseStyleProperties();
            _ = UpdateCalendarAsync();
            OnPropertyChanged(nameof(PauseToolTip));
            OnPropertyChanged(nameof(NextToolTip));
        });
    }

    private void SettingsService_SettingsChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            HandleSettingsServiceChanged();
        }
        else
        {
            _dispatcherQueue.TryEnqueue(HandleSettingsServiceChanged);
        }
    }

    private void HandleSettingsServiceChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        UpdateRotationTimer();
        OnPropertyChanged(nameof(CalendarCornerRadius));
        RaiseCalendarMaterialProperties();
        RefreshAgendaIfTodoWidgetsChanged();
    }

    private void RaiseCalendarMaterialProperties()
    {
        OnPropertyChanged(nameof(CalendarMaterialType));
        OnPropertyChanged(nameof(CalendarMaterialOpacity));
        OnPropertyChanged(nameof(CalendarMaterialIntensity));
    }

    private static bool IsOnlineSource(GlanceBackgroundSource source)
    {
        return source is GlanceBackgroundSource.Online or GlanceBackgroundSource.Bing;
    }

    private bool MatchesOnlineRequest(
        GlanceBackgroundSource source,
        GlanceOnlineImageCategory category)
    {
        return _settings.BackgroundSource == source &&
            (source != GlanceBackgroundSource.Online || _settings.OnlineImageCategory == category);
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _store.Changed -= Store_Changed;
        DisposeDayInfo();
        _localizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged -= SettingsService_SettingsChanged;
        }
        _clockTimer.Stop();
        _clockTimer.Tick -= ClockTimer_Tick;
        _rotationTimer.Stop();
        _rotationTimer.Tick -= RotationTimer_Tick;
        CancelOnlineRefresh();
        CancelCompactAnalysis();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    private void CancelOnlineRefresh()
    {
        try
        {
            _onlineRefreshCts?.Cancel();
        }
        catch
        {
        }
    }
}
