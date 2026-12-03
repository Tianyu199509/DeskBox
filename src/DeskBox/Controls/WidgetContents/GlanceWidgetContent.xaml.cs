using System.ComponentModel;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class GlanceWidgetContent : UserControl, IDisposable
{
    private const int CalendarColumnCount = 7;
    private const int CalendarRowCount = 6;
    private const int CalendarCellCount = CalendarColumnCount * CalendarRowCount;
    private static readonly DateOnly MinCalendarMonth = new(1900, 1, 1);
    private static readonly DateOnly MaxCalendarMonth = new(2100, 12, 1);
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly TimeSpan BackgroundSuspendGracePeriod = TimeSpan.FromSeconds(30);

    private readonly GlanceWidgetViewModel _viewModel;
    private readonly GlanceImagePaletteService _paletteService = GlanceImagePaletteService.Shared;
    private readonly DispatcherTimer _loadingDelayTimer = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private readonly DispatcherTimer _imageResizeDelayTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _layoutResizeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private DispatcherTimer? _calendarWheelGestureTimer;
    private readonly SolidColorBrush _calendarSolidMaterialBrush = new();
    private readonly LinearGradientBrush _calendarImageGradientBrush = new()
    {
        StartPoint = new Windows.Foundation.Point(0, 0),
        EndPoint = new Windows.Foundation.Point(1, 1)
    };
    private readonly GradientStop _calendarImageGradientStart = new() { Offset = 0 };
    private readonly GradientStop _calendarImageGradientEnd = new() { Offset = 1 };
    private Storyboard? _transitionStoryboard;
    private TextBlock[]? _calendarWeekdayLabels;
    private CalendarDayCellVisual[]? _calendarCellVisuals;
    private bool _isAActive;
    private bool _isLoaded;
    private bool _isCalendarWheelGestureActive;
    private bool _isCalendarNavigationInProgress;
    private readonly GlanceBackgroundPresenterState _background = new();
    // Keeps the last accepted frame across short hides (Show desktop, tray
    // toggles) so a reveal neither flashes nor re-decodes; the frame is dropped
    // when the hide outlasts the grace period.
    private readonly DispatcherTimer _backgroundReleaseTimer = new() { Interval = BackgroundSuspendGracePeriod };
    private DispatcherTimer? _backgroundRetryTimer;
    private GlanceBackgroundLoadTicket? _backgroundRetryTicket;
    private readonly SolidColorBrush _photoPrimaryTextBrush;
    private readonly SolidColorBrush _photoSecondaryTextBrush;
    private readonly SolidColorBrush _readabilityScrimBrush = new(Colors.Black);
    private bool _shellCustomBackgroundActive;
    private bool _isWindowVisible = true;
    private bool _isCompactCollapsed;
    private bool _isDisposed;
    private string? _imageAnalysisPath;
    private GlanceImageAnalysis? _imageAnalysis;
    private string? _displayedBackgroundPath;
    private GlanceTextPolarity? _lastAdaptivePolarity;
    private SolidColorBrush? _watchedHostForegroundBrush;
    private long _hostForegroundColorToken;
    private CancellationTokenSource? _paletteCts;
    private double _pendingAvailableWidth;
    private double _pendingAvailableHeight;
    private bool _hasPendingAvailableSize;
    private bool _pendingCalendarSurfaceRefresh;
    private bool _pendingStyleFacesRefresh;
    private bool _surfaceRefreshEnqueued;

    private sealed class CalendarDayCellVisual
    {
        public required Grid Root { get; init; }
        public required Border TodayPill { get; init; }
        public required StackPanel TextStack { get; init; }
        public required TextBlock PrimaryText { get; init; }
        public required TextBlock SecondaryText { get; init; }
        public required TextBlock HolidayBadge { get; init; }
        public required Microsoft.UI.Xaml.Shapes.Ellipse AgendaDot { get; init; }
        public DateOnly Date { get; set; }
        public bool IsCurrentMonth { get; set; }
        public bool IsToday { get; set; }
        public bool IsPointerOver { get; set; }
    }

    public GlanceWidgetContent(GlanceWidgetViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        _photoPrimaryTextBrush = (SolidColorBrush)Resources["GlancePhotoPrimaryTextBrush"];
        _photoSecondaryTextBrush = (SolidColorBrush)Resources["GlancePhotoSecondaryTextBrush"];
        ReadabilityLayer.Background = _readabilityScrimBrush;
        _calendarImageGradientBrush.GradientStops.Add(_calendarImageGradientStart);
        _calendarImageGradientBrush.GradientStops.Add(_calendarImageGradientEnd);
        DataContext = viewModel;
        _loadingDelayTimer.Tick += LoadingDelayTimer_Tick;
        _imageResizeDelayTimer.Tick += ImageResizeDelayTimer_Tick;
        _layoutResizeTimer.Tick += LayoutResizeTimer_Tick;
        _backgroundReleaseTimer.Tick += BackgroundReleaseTimer_Tick;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    public GlanceWidgetViewModel ViewModel => _viewModel;

    private bool ShouldKeepWarmWhileCollapsed =>
        (_viewModel.SettingsService ?? App.Current?.SettingsService) is { } settingsService &&
        PerformanceSettingsPolicy.ResolveEffectiveKeepCapsuleContentWarm(settingsService.Settings);

    private bool ShouldKeepWarmWhileHidden
    {
        get
        {
            SettingsService? settingsService = _viewModel.SettingsService ?? App.Current?.SettingsService;
            if (settingsService is null)
            {
                return true;
            }

            EffectivePerformanceSettings performance =
                PerformanceSettingsPolicy.Resolve(settingsService.Settings);
            return string.Equals(
                performance.HiddenCacheCleanupScope,
                PerformanceSettingsPolicy.HiddenCacheCleanupScopeWarm,
                StringComparison.Ordinal);
        }
    }

    public bool IsCalendarElementLoaded =>
        _isLoaded &&
        _viewModel.IsCalendarLayout &&
        (_isWindowVisible
            ? (!_isCompactCollapsed || ShouldKeepWarmWhileCollapsed)
            : ShouldKeepWarmWhileHidden);

    internal bool IsCalendarSurfaceRealized => CalendarSurfaceRoot is not null;

    internal bool IsNativeCalendarViewRealized => CalendarSurfaceRoot is not null;

    internal void OnWindowVisibilityChanged(bool visible)
    {
        if (_isWindowVisible == visible)
        {
            return;
        }

        _isWindowVisible = visible;
        ReconcileExpandedImageResidency();
        ReconcileCalendarSurfaceRealization();
        if (visible && !_isCompactCollapsed)
        {
            RefreshStyleFaces();
        }
    }

    internal void OnCompactStateChanged(bool collapsed)
    {
        if (_isCompactCollapsed == collapsed)
        {
            return;
        }

        _isCompactCollapsed = collapsed;
        ReconcileExpandedImageResidency();
        ReconcileCalendarSurfaceRealization();
        if (!collapsed && _isWindowVisible)
        {
            RefreshStyleFaces();
        }
    }

    internal void ApplyPerformanceSettings()
    {
        if (_isDisposed || !_isLoaded)
        {
            return;
        }

        ReconcileExpandedImageResidency();
        ReconcileCalendarSurfaceRealization();
    }

    private void ReconcileExpandedImageResidency()
    {
        if (!_isWindowVisible || _isCompactCollapsed)
        {
            CancelPaletteUpdate();
            _imageResizeDelayTimer.Stop();
            if (_isLoaded &&
                !_shellCustomBackgroundActive &&
                _isWindowVisible &&
                _isCompactCollapsed &&
                ShouldKeepWarmWhileCollapsed &&
                !_background.HasFrame)
            {
                WarmInitialCollapsedBackgroundImage();
            }

            SuspendBackground();
            return;
        }

        if (_isLoaded && !_shellCustomBackgroundActive)
        {
            QueueImageAnalysisUpdate(_viewModel.CurrentImagePath);
            SyncBackgroundImage(allowTransition: false);
        }
    }

    private DispatcherTimer EnsureCalendarWheelGestureTimer()
    {
        if (_calendarWheelGestureTimer is null)
        {
            _calendarWheelGestureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _calendarWheelGestureTimer.Tick += CalendarWheelGestureTimer_Tick;
        }

        return _calendarWheelGestureTimer;
    }

    private void ReconcileCalendarSurfaceRealization()
    {
        if (!_isLoaded)
        {
            return;
        }

        if (!IsCalendarElementLoaded)
        {
            _calendarWheelGestureTimer?.Stop();
            _isCalendarWheelGestureActive = false;
            _calendarWeekdayLabels = null;
            _calendarCellVisuals = null;
            Bindings.Update();
            UpdateTraditionalCalendarTitleVisibility();
            return;
        }

        if (_isCompactCollapsed || !_isWindowVisible)
        {
            _calendarWheelGestureTimer?.Stop();
            _isCalendarWheelGestureActive = false;
        }

        Bindings.Update();
        if (CalendarSurfaceRoot is not null)
        {
            EnsureCalendarGridInitialized();
            RefreshCalendarSurface();
        }

        UpdateTraditionalCalendarTitleVisibility();
    }

    private void CalendarSurfaceRoot_Loaded(object sender, RoutedEventArgs e)
    {
        if (!IsCalendarElementLoaded)
        {
            return;
        }

        EnsureCalendarGridInitialized();
        RefreshCalendarSurface();
    }

    private void CalendarSurfaceRoot_Unloaded(object sender, RoutedEventArgs e)
    {
        _isCalendarPointerInside = false;
        _calendarWeekdayLabels = null;
        _calendarCellVisuals = null;
        UpdateTraditionalCalendarTitleVisibility();
    }

    private void EnsureCalendarGridInitialized()
    {
        if (CalendarWeekdayHeaderGrid is not { } weekdayGrid ||
            CalendarDaysGrid is not { } daysGrid)
        {
            return;
        }

        if (_calendarWeekdayLabels is null || weekdayGrid.Children.Count != CalendarColumnCount)
        {
            weekdayGrid.Children.Clear();
            weekdayGrid.ColumnDefinitions.Clear();
            var labels = new TextBlock[CalendarColumnCount];
            for (int column = 0; column < CalendarColumnCount; column++)
            {
                weekdayGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });

                var weekdayLabel = new TextBlock
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 10.5,
                    MaxLines = 1,
                    TextAlignment = TextAlignment.Center,
                    IsTextSelectionEnabled = false
                };
                Grid.SetColumn(weekdayLabel, column);
                weekdayGrid.Children.Add(weekdayLabel);
                labels[column] = weekdayLabel;
            }

            _calendarWeekdayLabels = labels;
        }

        if (_calendarCellVisuals is null || daysGrid.Children.Count != CalendarCellCount)
        {
            daysGrid.Children.Clear();
            daysGrid.ColumnDefinitions.Clear();
            daysGrid.RowDefinitions.Clear();

            for (int column = 0; column < CalendarColumnCount; column++)
            {
                daysGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });
            }

            for (int row = 0; row < CalendarRowCount; row++)
            {
                daysGrid.RowDefinitions.Add(new RowDefinition
                {
                    Height = new GridLength(1, GridUnitType.Star)
                });
            }

            var cells = new CalendarDayCellVisual[CalendarCellCount];
            for (int index = 0; index < CalendarCellCount; index++)
            {
                int row = index / CalendarColumnCount;
                int column = index % CalendarColumnCount;

                var cellRoot = new Grid
                {
                    MinWidth = 26,
                    MinHeight = 22,
                    Background = TransparentBrush,
                    CornerRadius = new CornerRadius(6)
                };

                var todayPill = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };

                var primaryText = new TextBlock
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 11,
                    LineHeight = 13,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    IsTextSelectionEnabled = false
                };
                Typography.SetNumeralAlignment(primaryText, FontNumeralAlignment.Tabular);

                var secondaryText = new TextBlock
                {
                    MaxWidth = 32,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 7.5,
                    LineHeight = 10,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Visibility = Visibility.Collapsed,
                    IsTextSelectionEnabled = false
                };

                var textStack = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 0,
                    IsHitTestVisible = false
                };
                textStack.Children.Add(primaryText);
                textStack.Children.Add(secondaryText);

                // 休/班 corner mark and agenda dot: markers instead of more text,
                // so dense months stay legible at small sizes.
                var holidayBadge = new TextBlock
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 2, 0),
                    FontSize = 7.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    IsHitTestVisible = false,
                    IsTextSelectionEnabled = false,
                    Visibility = Visibility.Collapsed
                };
                var agendaDot = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 4,
                    Height = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 1.5),
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };

                cellRoot.Children.Add(todayPill);
                cellRoot.Children.Add(textStack);
                cellRoot.Children.Add(holidayBadge);
                cellRoot.Children.Add(agendaDot);
                Grid.SetRow(cellRoot, row);
                Grid.SetColumn(cellRoot, column);
                daysGrid.Children.Add(cellRoot);

                var visual = new CalendarDayCellVisual
                {
                    Root = cellRoot,
                    TodayPill = todayPill,
                    TextStack = textStack,
                    PrimaryText = primaryText,
                    SecondaryText = secondaryText,
                    HolidayBadge = holidayBadge,
                    AgendaDot = agendaDot
                };

                cellRoot.PointerEntered += (_, _) =>
                {
                    visual.IsPointerOver = true;
                    UpdateCalendarCellBackground(visual);
                };
                cellRoot.PointerExited += (_, _) =>
                {
                    visual.IsPointerOver = false;
                    UpdateCalendarCellBackground(visual);
                };
                cellRoot.Tapped += async (_, args) =>
                {
                    if (visual.Date == default)
                    {
                        return;
                    }

                    args.Handled = true;
                    if (!visual.IsCurrentMonth)
                    {
                        await NavigateToCalendarMonthAsync(new DateOnly(visual.Date.Year, visual.Date.Month, 1));
                        return;
                    }

                    ShowDayDetail(visual.Root, visual.Date);
                };

                cells[index] = visual;
            }

            _calendarCellVisuals = cells;
        }
    }

    private void UpdateCalendarCellBackground(CalendarDayCellVisual cell)
    {
        if (cell.IsPointerOver && !cell.IsToday)
        {
            cell.Root.Background = CalendarThemeProbe?.BorderBrush ?? TransparentBrush;
        }
        else
        {
            cell.Root.Background = TransparentBrush;
        }
    }

    private void RefreshCalendarSurface()
    {
        if (!IsCalendarElementLoaded || CalendarSurfaceRoot is null)
        {
            UpdateTraditionalCalendarTitleVisibility();
            return;
        }

        EnsureCalendarGridInitialized();
        if (_calendarWeekdayLabels is null || _calendarCellVisuals is null)
        {
            return;
        }

        Brush primaryBrush = CalendarMonthHeaderText?.Foreground ?? Foreground;
        Brush secondaryBrush = TraditionalCalendarTitlePresenter?.Foreground ?? primaryBrush;
        Brush accentBrush = CalendarThemeProbe?.Background ?? primaryBrush;
        Brush onAccentBrush = CalendarOnAccentThemeProbe?.Foreground ?? primaryBrush;

        if (CalendarMonthHeaderText is not null)
        {
            CalendarMonthHeaderText.Text = _viewModel.FormatDisplayedCalendarMonthHeader();
        }

        DateOnly displayedMonth = _viewModel.DisplayedCalendarMonth;
        if (CalendarPreviousMonthButton is not null)
        {
            CalendarPreviousMonthButton.IsEnabled = displayedMonth > MinCalendarMonth;
            string previousMonth = _viewModel.FormatPreviousMonth();
            ToolTipService.SetToolTip(CalendarPreviousMonthButton, previousMonth);
            AutomationProperties.SetName(CalendarPreviousMonthButton, previousMonth);
        }

        if (CalendarNextMonthButton is not null)
        {
            CalendarNextMonthButton.IsEnabled = displayedMonth < MaxCalendarMonth;
            string nextMonth = _viewModel.FormatNextMonth();
            ToolTipService.SetToolTip(CalendarNextMonthButton, nextMonth);
            AutomationProperties.SetName(CalendarNextMonthButton, nextMonth);
        }

        UpdateCalendarNavigationVisibility();

        var weekdayHeaders = _viewModel.WeekdayHeaders;
        for (int column = 0; column < CalendarColumnCount; column++)
        {
            TextBlock label = _calendarWeekdayLabels[column];
            label.Foreground = secondaryBrush;
            label.Text = column < weekdayHeaders.Count ? weekdayHeaders[column] : string.Empty;
        }

        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        bool showTraditional = _viewModel.ShowCalendarTraditionalDetails;
        string calendarLanguage = _viewModel.CalendarLanguage;
        double itemHeight = _viewModel.CalendarDayItemMinimumHeight;
        var days = _viewModel.CalendarDays;

        DateOnly fallbackStart = GetFallbackGridStartDate(displayedMonth);
        for (int index = 0; index < CalendarCellCount; index++)
        {
            CalendarDayCellVisual cell = _calendarCellVisuals[index];
            GlanceCalendarDay? day = index < days.Count ? days[index] : null;
            DateOnly date = day?.Date ?? fallbackStart.AddDays(index);

            GlanceCalendarDayDecoration decoration = GlanceCalendarDayDecorationBuilder.Build(
                day,
                date,
                today,
                showTraditional,
                displayedMonth,
                calendarLanguage);

            cell.Date = date;
            cell.IsCurrentMonth = day?.IsCurrentMonth ??
                (date.Year == displayedMonth.Year && date.Month == displayedMonth.Month);
            cell.IsToday = decoration.IsToday;
            if (Math.Abs(cell.Root.MinHeight - itemHeight) >= 0.1)
            {
                cell.Root.MinHeight = itemHeight;
            }

            cell.TodayPill.Background = accentBrush;
            cell.TodayPill.Visibility = decoration.IsToday
                ? Visibility.Visible
                : Visibility.Collapsed;
            UpdateCalendarCellBackground(cell);

            cell.TextStack.Opacity = decoration.IsToday ? 1.0 : decoration.PrimaryOpacity;
            cell.PrimaryText.Text = decoration.DayText;
            cell.PrimaryText.FontWeight = decoration.IsToday
                ? Microsoft.UI.Text.FontWeights.SemiBold
                : Microsoft.UI.Text.FontWeights.Normal;
            cell.PrimaryText.Foreground = decoration.IsToday ? onAccentBrush : primaryBrush;
            WidgetTextShadow.SetCast(cell.PrimaryText, !decoration.IsToday);

            if (decoration.HasSecondaryText)
            {
                cell.SecondaryText.Visibility = Visibility.Visible;
                cell.SecondaryText.Text = decoration.SecondaryText;
                cell.SecondaryText.FontWeight = decoration.IsFestival
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal;
                cell.SecondaryText.Foreground = decoration.IsToday ? onAccentBrush : secondaryBrush;
                cell.SecondaryText.Opacity = decoration.IsToday ? 0.86 : decoration.SecondaryOpacity;
                WidgetTextShadow.SetCast(cell.SecondaryText, !decoration.IsToday);
            }
            else
            {
                cell.SecondaryText.Visibility = Visibility.Collapsed;
                cell.SecondaryText.Text = string.Empty;
                WidgetTextShadow.SetCast(cell.SecondaryText, false);
            }

            ApplyHolidayBadge(cell.HolidayBadge, decoration.HolidayMark, decoration.IsToday, onAccentBrush);
            cell.HolidayBadge.Opacity = cell.IsCurrentMonth ? 1 : 0.5;
            cell.AgendaDot.Fill = decoration.IsToday ? onAccentBrush : accentBrush;
            cell.AgendaDot.Visibility = decoration.AgendaCount > 0 && cell.IsCurrentMonth
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        ApplyCalendarWeekRows(_calendarCellVisuals);
        if (CalendarTodayButton is not null)
        {
            CalendarTodayButton.Visibility = _viewModel.IsDisplayingCurrentMonth
                ? Visibility.Collapsed
                : Visibility.Visible;
            ToolTipService.SetToolTip(CalendarTodayButton, _viewModel.FormatBackToToday());
            AutomationProperties.SetName(CalendarTodayButton, _viewModel.FormatBackToToday());
        }

        UpdateTraditionalCalendarTitleVisibility();
    }

    /// <summary>
    /// Draws only the weeks the month occupies: rows outside the span collapse
    /// to zero height so a 5-week month does not reserve a sixth empty row.
    /// </summary>
    private void ApplyCalendarWeekRows(CalendarDayCellVisual[] cells)
    {
        if (CalendarDaysGrid is not { } daysGrid || daysGrid.RowDefinitions.Count != CalendarRowCount)
        {
            return;
        }

        IReadOnlyList<GlanceCalendarDay> days = _viewModel.CalendarDays;
        int firstRow = days.Count > 0 ? GlanceCalendarLayoutCalculator.GetFirstWeekRow(days) : 0;
        int rows = _viewModel.CalendarWeekRows;
        for (int row = 0; row < CalendarRowCount; row++)
        {
            bool visible = row >= firstRow && row < firstRow + rows;
            daysGrid.RowDefinitions[row].Height = visible
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            for (int column = 0; column < CalendarColumnCount; column++)
            {
                cells[row * CalendarColumnCount + column].Root.Visibility = visible
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    private static readonly SolidColorBrush HolidayOffBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x2F, 0xB3, 0x6F));
    private static readonly SolidColorBrush HolidayWorkBrush = new(Windows.UI.Color.FromArgb(0xFF, 0xE8, 0x83, 0x3A));

    private void ApplyHolidayBadge(TextBlock badge, GlanceHolidayMark mark, bool onAccent, Brush onAccentBrush)
    {
        if (mark == GlanceHolidayMark.None)
        {
            badge.Visibility = Visibility.Collapsed;
            badge.Text = string.Empty;
            return;
        }

        badge.Text = _viewModel.FormatHolidayBadge(mark);
        badge.Foreground = onAccent
            ? onAccentBrush
            : mark == GlanceHolidayMark.Off ? HolidayOffBrush : HolidayWorkBrush;
        badge.Visibility = Visibility.Visible;
    }

    private DateOnly GetFallbackGridStartDate(DateOnly displayedMonth)
    {
        DateOnly monthStart = new(displayedMonth.Year, displayedMonth.Month, 1);
        DayOfWeek firstDayOfWeek = DayOfWeek.Sunday;
        try
        {
            firstDayOfWeek = System.Globalization.CultureInfo
                .GetCultureInfo(_viewModel.CalendarLanguage)
                .DateTimeFormat
                .FirstDayOfWeek;
        }
        catch
        {
        }

        int offset = (7 + (monthStart.DayOfWeek - firstDayOfWeek)) % 7;
        return monthStart.AddDays(-offset);
    }

    private async void CalendarPreviousMonthButton_Click(object sender, RoutedEventArgs e)
    {
        DateOnly current = _viewModel.DisplayedCalendarMonth;
        if (current <= MinCalendarMonth)
        {
            return;
        }

        await NavigateToCalendarMonthAsync(current.AddMonths(-1));
    }

    private async void CalendarNextMonthButton_Click(object sender, RoutedEventArgs e)
    {
        DateOnly current = _viewModel.DisplayedCalendarMonth;
        if (current >= MaxCalendarMonth)
        {
            return;
        }

        await NavigateToCalendarMonthAsync(current.AddMonths(1));
    }

    private async void CalendarSurfaceRoot_PointerWheelChanged(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!IsCalendarElementLoaded || CalendarSurfaceRoot is not { } surfaceRoot)
        {
            return;
        }

        int wheelDelta = e.GetCurrentPoint(surfaceRoot).Properties.MouseWheelDelta;
        if (wheelDelta == 0)
        {
            return;
        }

        e.Handled = true;
        DispatcherTimer wheelTimer = EnsureCalendarWheelGestureTimer();
        wheelTimer.Stop();
        wheelTimer.Start();
        if (_isCalendarWheelGestureActive || _isCalendarNavigationInProgress)
        {
            return;
        }

        _isCalendarWheelGestureActive = true;
        DateOnly targetMonth = GlanceCalendarNavigationResolver.ResolveWheelTarget(
            _viewModel.DisplayedCalendarMonth,
            wheelDelta,
            MinCalendarMonth,
            MaxCalendarMonth);
        if (targetMonth == _viewModel.DisplayedCalendarMonth)
        {
            return;
        }

        await NavigateToCalendarMonthAsync(targetMonth);
    }

    private async Task NavigateToCalendarMonthAsync(DateOnly targetMonth)
    {
        DateOnly clamped = targetMonth < MinCalendarMonth
            ? MinCalendarMonth
            : targetMonth > MaxCalendarMonth
                ? MaxCalendarMonth
                : new DateOnly(targetMonth.Year, targetMonth.Month, 1);
        if (_isCalendarNavigationInProgress || clamped == _viewModel.DisplayedCalendarMonth)
        {
            return;
        }

        _isCalendarNavigationInProgress = true;
        try
        {
            await _viewModel.SetDisplayedCalendarMonthAsync(clamped);
        }
        finally
        {
            _isCalendarNavigationInProgress = false;
        }
    }

    private void CalendarWheelGestureTimer_Tick(object? sender, object e)
    {
        _calendarWheelGestureTimer?.Stop();
        _isCalendarWheelGestureActive = false;
    }

    private void UserControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _hasPendingAvailableSize = false;
        EnsureHostForegroundWatch();
        _viewModel.UpdateAvailableSize(ActualWidth, ActualHeight);
        ApplyBackgroundBrushOptions();
        ApplyBackgroundImageOpacity();
        ApplyImageAwareTheme();
        ReconcileCalendarSurfaceRealization();
        ApplyCalendarMaterial();
        ReconcileExpandedImageResidency();
        UpdateLoadingIndicator();
        RefreshStyleFaces();
    }

    /// <summary>
    /// Toggles whether a user-set widget background (applied by the hosting
    /// window) suppresses this surface's own background image.
    /// </summary>
    internal void SetShellCustomBackgroundActive(bool active)
    {
        if (_shellCustomBackgroundActive == active)
        {
            return;
        }

        _shellCustomBackgroundActive = active;
        if (_isLoaded)
        {
            if (active)
            {
                CancelPaletteUpdate();
                ClearBackgroundImage();
            }
            else
            {
                QueueImageAnalysisUpdate(_viewModel.CurrentImagePath);
                SyncBackgroundImage(allowTransition: false);
            }

            ApplyImageAwareTheme();
        }
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        CancelPaletteUpdate();
        UnwatchHostForeground();
        _loadingDelayTimer.Stop();
        _imageResizeDelayTimer.Stop();
        _layoutResizeTimer.Stop();
        _hasPendingAvailableSize = false;
        _calendarWheelGestureTimer?.Stop();
        _isCalendarWheelGestureActive = false;
        DelayedLoadingRing.IsActive = false;
        DelayedLoadingRing.Visibility = Visibility.Collapsed;
        SuspendBackground();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isLoaded = false;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _loadingDelayTimer.Stop();
        _loadingDelayTimer.Tick -= LoadingDelayTimer_Tick;
        _imageResizeDelayTimer.Stop();
        _imageResizeDelayTimer.Tick -= ImageResizeDelayTimer_Tick;
        _layoutResizeTimer.Stop();
        _layoutResizeTimer.Tick -= LayoutResizeTimer_Tick;
        _backgroundReleaseTimer.Stop();
        _backgroundReleaseTimer.Tick -= BackgroundReleaseTimer_Tick;
        StopBackgroundRetry();
        if (_backgroundRetryTimer is not null)
        {
            _backgroundRetryTimer.Tick -= BackgroundRetryTimer_Tick;
            _backgroundRetryTimer = null;
        }
        if (_calendarWheelGestureTimer is not null)
        {
            _calendarWheelGestureTimer.Stop();
            _calendarWheelGestureTimer.Tick -= CalendarWheelGestureTimer_Tick;
            _calendarWheelGestureTimer = null;
        }

        _hasPendingAvailableSize = false;
        _pendingCalendarSurfaceRefresh = false;
        _pendingStyleFacesRefresh = false;
        _surfaceRefreshEnqueued = false;
        _isCalendarWheelGestureActive = false;
        _isCalendarPointerInside = false;
        CancelPaletteUpdate();
        UnwatchHostForeground();
        ClearBackgroundImage();
        _agendaColorBrushes.Clear();
        _calendarWeekdayLabels = null;
        _calendarCellVisuals = null;
        _weekCells = null;
        Bindings?.StopTracking();
        StopAndClearTransitionStoryboard();
        DataContext = null;
        Content = null;
    }

    private void UserControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _pendingAvailableWidth = e.NewSize.Width;
        _pendingAvailableHeight = e.NewSize.Height;
        _hasPendingAvailableSize = true;
        // Debounce responsive layout sizing during drag resize and settle once.
        _layoutResizeTimer.Stop();
        _layoutResizeTimer.Start();

        QueueImageQualityRefresh();
    }

    private void LayoutResizeTimer_Tick(object? sender, object e)
    {
        _layoutResizeTimer.Stop();
        if (!_isLoaded || !_hasPendingAvailableSize)
        {
            return;
        }

        _hasPendingAvailableSize = false;
        _viewModel.UpdateAvailableSize(_pendingAvailableWidth, _pendingAvailableHeight);
        ApplyImageAwareTheme();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(GlanceWidgetViewModel.IsCalendarLayout))
        {
            ReconcileCalendarSurfaceRealization();
            if (!string.IsNullOrEmpty(e.PropertyName))
            {
                return;
            }
        }

        if (e.PropertyName == nameof(GlanceWidgetViewModel.CurrentImagePath))
        {
            SyncBackgroundImage();
            QueueImageAnalysisUpdate(_viewModel.CurrentImagePath);
            ApplyImageAwareTheme();
        }
        else if (e.PropertyName is nameof(GlanceWidgetViewModel.ImageFit) or nameof(GlanceWidgetViewModel.ImageFocus))
        {
            ApplyBackgroundBrushOptions();
            ApplyImageAwareTheme();
        }
        else if (e.PropertyName == nameof(GlanceWidgetViewModel.BackgroundImageOpacity))
        {
            ApplyBackgroundImageOpacity();
            ApplyImageAwareTheme();
        }
        else if (e.PropertyName is
            nameof(GlanceWidgetViewModel.HasVisibleCurrentImage) or
            nameof(GlanceWidgetViewModel.TextColorMode) or
            nameof(GlanceWidgetViewModel.EffectiveStyle) or
            nameof(GlanceWidgetViewModel.PhotoClockAlignment) or
            nameof(GlanceWidgetViewModel.IsCompactCalendarPresentation) or
            nameof(GlanceWidgetViewModel.AppearanceRevision))
        {
            if (e.PropertyName is nameof(GlanceWidgetViewModel.TextColorMode) or
                nameof(GlanceWidgetViewModel.HasVisibleCurrentImage) or
                nameof(GlanceWidgetViewModel.AppearanceRevision))
            {
                QueueImageAnalysisUpdate(_viewModel.CurrentImagePath);
            }

            ApplyImageAwareTheme();
        }
        else if (e.PropertyName == nameof(GlanceWidgetViewModel.IsLoading))
        {
            UpdateLoadingIndicator();
        }
        else if (e.PropertyName is
            nameof(GlanceWidgetViewModel.CalendarDays) or
            nameof(GlanceWidgetViewModel.WeekdayHeaders) or
            nameof(GlanceWidgetViewModel.DisplayedCalendarMonth) or
            nameof(GlanceWidgetViewModel.CalendarLanguage) or
            nameof(GlanceWidgetViewModel.CalendarDayItemMinimumHeight) or
            nameof(GlanceWidgetViewModel.ShowCalendarTraditionalDetails) or
            nameof(GlanceWidgetViewModel.CalendarWeekRows) or
            nameof(GlanceWidgetViewModel.IsDisplayingCurrentMonth))
        {
            QueueSurfaceRefresh(includeCalendar: true, includeStyleFaces: true);
        }
        else if (e.PropertyName is
            nameof(GlanceWidgetViewModel.WeekDays) or
            nameof(GlanceWidgetViewModel.TodayAgenda) or
            nameof(GlanceWidgetViewModel.TodayCardAgendaCapacity) or
            nameof(GlanceWidgetViewModel.HolidayCountdownText) or
            nameof(GlanceWidgetViewModel.IsTodayHolidayOff) or
            nameof(GlanceWidgetViewModel.IsTodayCardStyle) or
            nameof(GlanceWidgetViewModel.IsWeekStripStyle) or
            nameof(GlanceWidgetViewModel.WeekStripShowsSecondaryText) or
            nameof(GlanceWidgetViewModel.ShowSeconds) or
            nameof(GlanceWidgetViewModel.Settings))
        {
            if (e.PropertyName == nameof(GlanceWidgetViewModel.Settings))
            {
                ApplyImageAwareTheme();
            }

            QueueSurfaceRefresh(includeCalendar: false, includeStyleFaces: true);
        }
        else if (e.PropertyName == nameof(GlanceWidgetViewModel.TraditionalCalendarTitle))
        {
            UpdateTraditionalCalendarTitleVisibility();
        }
        else if (e.PropertyName is
            nameof(GlanceWidgetViewModel.CalendarMaterialType) or
            nameof(GlanceWidgetViewModel.CalendarMaterialOpacity) or
            nameof(GlanceWidgetViewModel.CalendarMaterialIntensity) or
            nameof(GlanceWidgetViewModel.CalendarMaterialMode) or
            nameof(GlanceWidgetViewModel.CalendarImageMaterialTransparency))
        {
            ApplyCalendarMaterial();
            if (e.PropertyName == nameof(GlanceWidgetViewModel.CalendarMaterialMode))
            {
                QueueImageAnalysisUpdate(_viewModel.CurrentImagePath);
            }
        }
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isLoaded)
        {
            EnsureHostForegroundWatch();
            ApplyImageAwareTheme();
            ApplyCalendarMaterial();
            RefreshCalendarSurface();
            RefreshStyleFaces();
        }
    }

    private void ApplyImageAwareTheme()
    {
        ImageForegroundThemeScope.RequestedTheme = ElementTheme.Default;
        CalendarGlassSurface.RequestedTheme = RootGrid.ActualTheme;
        WeekStripSurface.RequestedTheme = RootGrid.ActualTheme;

        bool isHostDarkTheme = RootGrid.ActualTheme == ElementTheme.Dark;
        bool hasVisibleImage = _viewModel.HasVisibleCurrentImage &&
            !_shellCustomBackgroundActive &&
            !string.IsNullOrWhiteSpace(_viewModel.CurrentImagePath) &&
            _background.HasFrame;

        string? analysisPath = !string.IsNullOrWhiteSpace(_displayedBackgroundPath)
            ? _displayedBackgroundPath
            : _viewModel.CurrentImagePath;
        GlanceImageAnalysis? analysis = null;
        if (hasVisibleImage && !string.IsNullOrWhiteSpace(analysisPath))
        {
            if (string.Equals(_imageAnalysisPath, analysisPath, StringComparison.OrdinalIgnoreCase) &&
                _imageAnalysis is not null)
            {
                analysis = _imageAnalysis;
            }
            else if (_paletteService.TryGetCachedAnalysis(analysisPath, out GlanceImageAnalysis? cached))
            {
                analysis = cached;
            }
        }

        double viewportWidth = ActualWidth > 0 ? ActualWidth : 360;
        double viewportHeight = ActualHeight > 0 ? ActualHeight : 260;
        GlanceResolvedTextAppearance resolved = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            _viewModel.TextColorMode,
            WindowsCompatibilityService.IsHighContrast,
            hasVisibleImage,
            _shellCustomBackgroundActive,
            isHostDarkTheme,
            analysis,
            _viewModel.EffectiveStyle,
            _viewModel.PhotoClockAlignment,
            _viewModel.IsCompactCalendarPresentation,
            viewportWidth,
            viewportHeight,
            _viewModel.ImageFit,
            _viewModel.ImageFocus,
            _viewModel.BackgroundImageOpacity,
            _lastAdaptivePolarity,
            hasExplicitWidgetForeground: _viewModel.HasExplicitWidgetForeground);

        bool effectiveUseLightScrim = resolved.UseLightScrim;
        if (resolved.UseOverride)
        {
            _lastAdaptivePolarity = _viewModel.TextColorMode == GlanceTextColorMode.Adaptive
                ? resolved.Polarity
                : null;
            _photoPrimaryTextBrush.Color = resolved.PrimaryColor;
            _photoSecondaryTextBrush.Color = resolved.SecondaryColor;
        }
        else
        {
            _lastAdaptivePolarity = null;
            Windows.UI.Color hostPrimary = (HostForegroundProbe.Background as SolidColorBrush)?.Color
                ?? resolved.PrimaryColor;
            Windows.UI.Color hostSecondary = (HostForegroundProbe.BorderBrush as SolidColorBrush)?.Color
                ?? resolved.SecondaryColor;
            _photoPrimaryTextBrush.Color = hostPrimary;
            _photoSecondaryTextBrush.Color = hostSecondary;
            double hostLum =
                (0.2126 * (hostPrimary.R / 255.0)) +
                (0.7152 * (hostPrimary.G / 255.0)) +
                (0.0722 * (hostPrimary.B / 255.0));
            effectiveUseLightScrim = hostLum < 0.45;
        }

        ApplyReadabilityScrimPolarity(effectiveUseLightScrim);
    }

    private void ApplyReadabilityScrimPolarity(bool useLightScrim)
    {
        if (useLightScrim)
        {
            _readabilityScrimBrush.Color = Colors.White;
            CalendarReadabilityLayer.Background = _readabilityScrimBrush;
            NonCalendarBottomScrimStop0.Color = Windows.UI.Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
            NonCalendarBottomScrimStop1.Color = Windows.UI.Color.FromArgb(0x5C, 0xFF, 0xFF, 0xFF);
            ExpandedCalendarTopScrimStop0.Color = Windows.UI.Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF);
            ExpandedCalendarTopScrimStop1.Color = Windows.UI.Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
            return;
        }

        _readabilityScrimBrush.Color = Colors.Black;
        CalendarReadabilityLayer.Background = _readabilityScrimBrush;
        NonCalendarBottomScrimStop0.Color = Windows.UI.Color.FromArgb(0x00, 0x00, 0x00, 0x00);
        NonCalendarBottomScrimStop1.Color = Windows.UI.Color.FromArgb(0x78, 0x00, 0x00, 0x00);
        ExpandedCalendarTopScrimStop0.Color = Windows.UI.Color.FromArgb(0x70, 0x00, 0x00, 0x00);
        ExpandedCalendarTopScrimStop1.Color = Windows.UI.Color.FromArgb(0x00, 0x00, 0x00, 0x00);
    }

    private void EnsureHostForegroundWatch()
    {
        if (HostForegroundProbe.Background is not SolidColorBrush brush)
        {
            return;
        }

        if (ReferenceEquals(brush, _watchedHostForegroundBrush))
        {
            return;
        }

        UnwatchHostForeground();
        _watchedHostForegroundBrush = brush;
        _hostForegroundColorToken = brush.RegisterPropertyChangedCallback(
            SolidColorBrush.ColorProperty,
            HostForegroundBrush_ColorChanged);
    }

    private void UnwatchHostForeground()
    {
        if (_watchedHostForegroundBrush is not null)
        {
            _watchedHostForegroundBrush.UnregisterPropertyChangedCallback(
                SolidColorBrush.ColorProperty,
                _hostForegroundColorToken);
            _watchedHostForegroundBrush = null;
            _hostForegroundColorToken = 0;
        }
    }

    private void HostForegroundBrush_ColorChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_isLoaded && !_isDisposed)
        {
            ApplyImageAwareTheme();
        }
    }

    private void ApplyBackgroundImageOpacity()
    {
        BackgroundImageLayer.Opacity = _viewModel.BackgroundImageOpacity;
    }

    private void ApplyCalendarMaterial()
    {
        ApplyCalendarMaterialCore();
        // The week strip sits on the same material as the month panel.
        WeekStripMaterialSurface.Background = CalendarMaterialSurface.Background;
        WeekStripMaterialSurface.Opacity = CalendarMaterialSurface.Opacity;
    }

    private void ApplyCalendarMaterialCore()
    {
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        var accentColor = App.Current.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        string materialType = _viewModel.CalendarMaterialType;

        if (_viewModel.CalendarMaterialMode == GlanceCalendarMaterialMode.FollowImage)
        {
            var fallbackTint = WidgetMaterialVisualCalculator.BuildContentTintColor(isDark, accentColor);
            GlanceImagePalette palette = _imageAnalysis?.Palette ?? new GlanceImagePalette(
                accentColor,
                fallbackTint);
            WidgetMaterialGradientProfile gradient =
                WidgetMaterialVisualCalculator.BuildImagePaletteGradient(isDark, palette);
            _calendarImageGradientStart.Color = gradient.StartColor;
            _calendarImageGradientEnd.Color = gradient.EndColor;
            CalendarMaterialSurface.Background = _calendarImageGradientBrush;
            CalendarMaterialSurface.Opacity = 1.0 -
                _viewModel.CalendarImageMaterialTransparency;
            return;
        }

        CalendarMaterialSurface.Opacity = 1;

        if (SettingsService.IsMicaMaterial(materialType))
        {
            bool useAlt = materialType == SettingsService.WidgetMaterialTypeMicaAlt;
            _calendarSolidMaterialBrush.Color =
                WidgetMaterialVisualCalculator.BuildEmbeddedMicaTintOverlayColor(
                    isDark,
                    accentColor,
                    useAlt,
                    _viewModel.CalendarMaterialIntensity);
            CalendarMaterialSurface.Background = _calendarSolidMaterialBrush;
            return;
        }

        if (SettingsService.IsAcrylicMaterial(materialType) &&
            Resources["GlanceCalendarAcrylicBrush"] is AcrylicBrush acrylicBrush)
        {
            WidgetMaterialOpacityProfile profile = WidgetMaterialVisualCalculator.CalculateAcrylic(
                isDark,
                materialType == SettingsService.WidgetMaterialTypeAcrylicBase,
                _viewModel.CalendarMaterialOpacity,
                _viewModel.CalendarMaterialIntensity);
            var tintColor = WidgetMaterialVisualCalculator.BuildContentTintColor(isDark, accentColor);
            acrylicBrush.TintColor = tintColor;
            acrylicBrush.FallbackColor = Windows.UI.Color.FromArgb(
                0xFF,
                tintColor.R,
                tintColor.G,
                tintColor.B);
            acrylicBrush.TintOpacity = profile.TintOpacity;
            acrylicBrush.TintLuminosityOpacity = profile.LuminosityOpacity;
            CalendarMaterialSurface.Background = acrylicBrush;
            return;
        }

        Windows.UI.Color surfaceColor = materialType switch
        {
            SettingsService.WidgetMaterialTypeSolid =>
                WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
                    isDark,
                    accentColor,
                    _viewModel.CalendarMaterialOpacity),
            _ => WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
                isDark,
                accentColor,
                _viewModel.CalendarMaterialOpacity)
        };
        _calendarSolidMaterialBrush.Color = surfaceColor;
        CalendarMaterialSurface.Background = _calendarSolidMaterialBrush;
    }

    private void UpdateTraditionalCalendarTitleVisibility()
    {
        TraditionalCalendarTitlePresenter.Visibility =
            IsCalendarElementLoaded &&
            CalendarSurfaceRoot is not null &&
            _viewModel.ShowCalendarTraditionalDetails &&
            _viewModel.HasTraditionalCalendar
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private bool NeedsImageAnalysis =>
        _viewModel.CalendarMaterialMode == GlanceCalendarMaterialMode.FollowImage ||
        (_viewModel.TextColorMode == GlanceTextColorMode.Adaptive &&
         !_viewModel.HasExplicitWidgetForeground &&
         _viewModel.HasVisibleCurrentImage);

    private void QueueImageAnalysisUpdate(string? path)
    {
        if (!_isLoaded || !_isWindowVisible || _isCompactCollapsed || _shellCustomBackgroundActive || !NeedsImageAnalysis)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(path) &&
            string.Equals(_imageAnalysisPath, path, StringComparison.OrdinalIgnoreCase) &&
            _imageAnalysis is not null &&
            _paletteService.TryGetCachedAnalysis(path, out GlanceImageAnalysis? currentCached) &&
            ReferenceEquals(_imageAnalysis, currentCached))
        {
            return;
        }

        CancelPaletteUpdate();
        if (string.IsNullOrWhiteSpace(path))
        {
            _imageAnalysisPath = null;
            _imageAnalysis = null;
            ApplyCalendarMaterial();
            ApplyImageAwareTheme();
            return;
        }

        if (_paletteService.TryGetCachedAnalysis(path, out GlanceImageAnalysis? cached) && cached is not null)
        {
            _imageAnalysisPath = path;
            _imageAnalysis = cached;
            if (_viewModel.CalendarMaterialMode == GlanceCalendarMaterialMode.FollowImage)
            {
                ApplyCalendarMaterial();
            }

            if (string.IsNullOrWhiteSpace(_displayedBackgroundPath) ||
                string.Equals(_displayedBackgroundPath, path, StringComparison.OrdinalIgnoreCase))
            {
                ApplyImageAwareTheme();
            }

            return;
        }

        var paletteCts = new CancellationTokenSource();
        _paletteCts = paletteCts;
        _ = UpdateImageAnalysisAsync(path, paletteCts);
    }

    private async Task UpdateImageAnalysisAsync(
        string path,
        CancellationTokenSource paletteCts)
    {
        try
        {
            GlanceImageAnalysis? analysis = await _paletteService.GetAnalysisAsync(
                path,
                paletteCts.Token);
            if (paletteCts.IsCancellationRequested ||
                !_isLoaded ||
                !NeedsImageAnalysis ||
                !string.Equals(_viewModel.CurrentImagePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _imageAnalysisPath = path;
            _imageAnalysis = analysis;
            if (_viewModel.CalendarMaterialMode == GlanceCalendarMaterialMode.FollowImage)
            {
                ApplyCalendarMaterial();
            }

            if (string.IsNullOrWhiteSpace(_displayedBackgroundPath) ||
                string.Equals(_displayedBackgroundPath, path, StringComparison.OrdinalIgnoreCase))
            {
                ApplyImageAwareTheme();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_paletteCts, paletteCts))
            {
                _paletteCts = null;
            }

            paletteCts.Dispose();
        }
    }

    private void CancelPaletteUpdate()
    {
        CancellationTokenSource? paletteCts = _paletteCts;
        _paletteCts = null;
        if (paletteCts is null)
        {
            return;
        }

        try
        {
            paletteCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Drives the background surface toward the view model's current image.
    /// All residency rules (shell override, hidden, collapsed, missing file)
    /// funnel through here; the presenter state decides whether a decode is
    /// actually needed, so repeated calls are cheap and idempotent.
    /// </summary>
    private void SyncBackgroundImage(bool allowTransition = true)
    {
        if (!_isLoaded)
        {
            return;
        }

        // A user-set widget background wins over this surface's own
        // background image (per-widget customization rule): yield by keeping
        // the layer clear; removing the override restores it.
        if (_shellCustomBackgroundActive)
        {
            ClearBackgroundImage();
            return;
        }

        if (!_isWindowVisible || _isCompactCollapsed)
        {
            SuspendBackground();
            return;
        }

        string? path = _viewModel.CurrentImagePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ClearBackgroundImage();
            return;
        }

        _backgroundReleaseTimer.Stop();
        _background.Activate();
        GlanceBackgroundLoadTicket? ticket = _background.Request(
            path,
            CalculateImageDecodePixelWidth(),
            allowTransition);
        if (ticket is { } request)
        {
            StartBackgroundLoad(request);
        }
        else if (!_background.HasPending)
        {
            // The displayed frame already satisfies the request; drop any
            // superseded decode still parked on the inactive layer.
            StopBackgroundRetry();
            DiscardInactiveBackgroundLayer();
        }
    }

    private void StartBackgroundLoad(GlanceBackgroundLoadTicket ticket)
    {
        StopBackgroundRetry();
        SettleInterruptedTransition();

        string path = ticket.Path;
        int token = ticket.Token;
        // The inactive layer receives the new frame; it stays transparent
        // until the decode is accepted, so the current frame keeps showing.
        Border incoming = _background.HasFrame && _isAActive ? BackgroundB : BackgroundA;
        if (!_background.HasFrame)
        {
            _isAActive = false;
        }

        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Physical,
            DecodePixelWidth = ticket.DecodePixelWidth
        };
        bitmap.ImageOpened += (_, _) =>
        {
            if (!_isLoaded || !_background.TryAcceptOpened(token))
            {
                return;
            }

            App.LogVerbose(
                $"[GlanceWidgetContent] Image opened '{path}', " +
                $"requestedWidth={ticket.DecodePixelWidth}, decoded={bitmap.PixelWidth}x{bitmap.PixelHeight}, " +
                $"attempt={ticket.Attempt}");
            _displayedBackgroundPath = path;
            RunTransition(incoming, ticket.AllowTransition);
            ApplyImageAwareTheme();
        };
        bitmap.ImageFailed += (_, args) =>
        {
            App.Log(
                $"[GlanceWidgetContent] Image decode failed for '{path}' " +
                $"(attempt {ticket.Attempt}/{GlanceBackgroundPresenterState.MaxDecodeAttempts}): {args.ErrorMessage}");
            if (_background.OnFailed(token) is { } retry)
            {
                ScheduleBackgroundRetry(retry);
            }
        };

        ResetTransform(incoming);
        incoming.Opacity = 0;
        incoming.Background = CreateImageBrush(bitmap);
        // Rotation pins every decoded frame of the set when it goes through
        // the URI-keyed framework cache, which has no eviction API — and
        // small sets are the common case, so a size threshold cannot bound
        // it. Streamed sources stay out of that cache and keep the live
        // footprint at ~2 bitmaps; the crossfade runs only after
        // ImageOpened, so the re-decode on each rotation is invisible.
        _ = GlanceImageStreamLoader.LoadAsync(bitmap, path);
    }

    private void ScheduleBackgroundRetry(GlanceBackgroundLoadTicket retry)
    {
        if (_backgroundRetryTimer is null)
        {
            _backgroundRetryTimer = new DispatcherTimer();
            _backgroundRetryTimer.Tick += BackgroundRetryTimer_Tick;
        }

        _backgroundRetryTicket = retry;
        _backgroundRetryTimer.Stop();
        _backgroundRetryTimer.Interval = GlanceBackgroundPresenterState.GetRetryDelay(retry.Attempt);
        _backgroundRetryTimer.Start();
    }

    private void BackgroundRetryTimer_Tick(object? sender, object e)
    {
        _backgroundRetryTimer?.Stop();
        GlanceBackgroundLoadTicket? retry = _backgroundRetryTicket;
        _backgroundRetryTicket = null;
        if (retry is { } ticket &&
            _isLoaded &&
            _background.IsCurrent(ticket.Token) &&
            File.Exists(ticket.Path))
        {
            StartBackgroundLoad(ticket);
        }
    }

    private void StopBackgroundRetry()
    {
        _backgroundRetryTimer?.Stop();
        _backgroundRetryTicket = null;
    }

    /// <summary>
    /// Hidden, collapsed or unloaded: cancel in-flight decodes and keep the
    /// displayed frame for a grace period so quick hide/show cycles reuse it.
    /// </summary>
    private void WarmInitialCollapsedBackgroundImage()
    {
        string? path = _viewModel.CurrentImagePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        _backgroundReleaseTimer.Stop();
        _background.Activate();
        GlanceBackgroundLoadTicket? ticket = _background.Request(
            path,
            CalculateImageDecodePixelWidth(),
            allowTransition: false);
        if (ticket is { } request)
        {
            StartBackgroundLoad(request);
        }
    }

    private void SuspendBackground()
    {
        bool retainDisplayedFrame = _isWindowVisible
            ? ShouldKeepWarmWhileCollapsed
            : ShouldKeepWarmWhileHidden;
        if (retainDisplayedFrame && _background.HasPending)
        {
            // Let the single initial warm-up frame finish decoding so the first
            // expand shows a ready photo without blanking.
            _backgroundReleaseTimer.Stop();
            return;
        }

        _background.Suspend();
        StopBackgroundRetry();
        SettleInterruptedTransition();
        DiscardInactiveBackgroundLayer();

        if (!_background.HasFrame || _isDisposed)
        {
            ClearBackgroundImage();
            return;
        }

        _backgroundReleaseTimer.Stop();
        if (!retainDisplayedFrame)
        {
            _backgroundReleaseTimer.Start();
        }
    }

    private void BackgroundReleaseTimer_Tick(object? sender, object e)
    {
        _backgroundReleaseTimer.Stop();
        if (!_background.IsActive)
        {
            ClearBackgroundImage();
        }
    }

    private void DiscardInactiveBackgroundLayer()
    {
        // Without an accepted frame nothing is visible and ClearBackgroundImage
        // owns both layers; mid-crossfade the inactive layer is still fading.
        if (_transitionStoryboard is not null || !_background.HasFrame)
        {
            return;
        }

        Border inactive = _isAActive ? BackgroundB : BackgroundA;
        inactive.Background = null;
        inactive.Opacity = 0;
        ResetTransform(inactive);
    }

    private void QueueImageQualityRefresh()
    {
        _imageResizeDelayTimer.Stop();
        if (!_isLoaded ||
            string.IsNullOrWhiteSpace(_viewModel.CurrentImagePath) ||
            !File.Exists(_viewModel.CurrentImagePath))
        {
            return;
        }

        int requiredDecodePixelWidth = CalculateImageDecodePixelWidth();
        int knownDecodePixelWidth = _background.GetKnownDecodePixelWidth(_viewModel.CurrentImagePath);
        if (!GlanceImageDecodeSizeCalculator.NeedsRefresh(
                knownDecodePixelWidth,
                requiredDecodePixelWidth))
        {
            return;
        }

        _imageResizeDelayTimer.Start();
    }

    private void ImageResizeDelayTimer_Tick(object? sender, object e)
    {
        _imageResizeDelayTimer.Stop();
        SyncBackgroundImage(allowTransition: false);
    }

    private int CalculateImageDecodePixelWidth()
    {
        return GlanceImageDecodeSizeCalculator.Calculate(
            ActualWidth,
            ActualHeight,
            XamlRoot?.RasterizationScale ?? 1,
            resourceSaver: App.Current?.IsResourceSaverPerformanceMode == true);
    }

    private void StopAndClearTransitionStoryboard()
    {
        _transitionStoryboard?.Stop();
        _transitionStoryboard?.Children.Clear();
        _transitionStoryboard = null;
    }

    /// <summary>
    /// Completes an interrupted crossfade instantly: the incoming (already
    /// accepted) layer becomes the sole visible layer.
    /// </summary>
    private void SettleInterruptedTransition()
    {
        if (_transitionStoryboard is null)
        {
            return;
        }

        StopAndClearTransitionStoryboard();
        Border active = _isAActive ? BackgroundA : BackgroundB;
        Border inactive = _isAActive ? BackgroundB : BackgroundA;
        active.Opacity = 1;
        ResetTransform(active);
        inactive.Background = null;
        inactive.Opacity = 0;
        ResetTransform(inactive);
    }

    private void ClearBackgroundImage()
    {
        StopAndClearTransitionStoryboard();
        StopBackgroundRetry();
        _backgroundReleaseTimer.Stop();
        _background.ReleaseFrame();
        _displayedBackgroundPath = null;

        foreach (Border background in new[] { BackgroundA, BackgroundB })
        {
            background.Background = null;
            background.Opacity = 0;
            ResetTransform(background);
        }

        _isAActive = false;
        if (_isLoaded && !_isDisposed)
        {
            ApplyImageAwareTheme();
        }
    }

    private void RunTransition(Border incoming, bool allowTransition)
    {
        Border outgoing = ReferenceEquals(incoming, BackgroundA) ? BackgroundB : BackgroundA;
        StopAndClearTransitionStoryboard();
        ResetTransform(incoming);
        ResetTransform(outgoing);

        bool animate = allowTransition &&
            WindowsCompatibilityService.ShouldAnimate &&
            _viewModel.Transition != GlanceTransitionMode.None &&
            outgoing.Background is not null;
        if (!animate)
        {
            incoming.Opacity = 1;
            outgoing.Opacity = 0;
            outgoing.Background = null;
            _isAActive = ReferenceEquals(incoming, BackgroundA);
            return;
        }

        _isAActive = ReferenceEquals(incoming, BackgroundA);
        TimeSpan duration = TimeSpan.FromMilliseconds(_viewModel.TransitionSpeed switch
        {
            GlanceTransitionSpeed.Fast => 170,
            GlanceTransitionSpeed.Relaxed => 520,
            _ => 300
        });
        incoming.Opacity = 0;
        outgoing.Opacity = 1;

        var storyboard = new Storyboard();
        AddAnimation(storyboard, incoming, "Opacity", 0, 1, duration);
        AddAnimation(storyboard, outgoing, "Opacity", 1, 0, duration);

        if (_viewModel.Transition == GlanceTransitionMode.SlideFade && incoming.RenderTransform is CompositeTransform slide)
        {
            slide.TranslateY = 16;
            AddAnimation(storyboard, slide, "TranslateY", 16, 0, duration);
        }
        else if (_viewModel.Transition == GlanceTransitionMode.ZoomFade && incoming.RenderTransform is CompositeTransform zoom)
        {
            zoom.ScaleX = 1.035;
            zoom.ScaleY = 1.035;
            AddAnimation(storyboard, zoom, "ScaleX", 1.035, 1, duration);
            AddAnimation(storyboard, zoom, "ScaleY", 1.035, 1, duration);
        }

        EventHandler<object>? completedHandler = null;
        completedHandler = (_, _) =>
        {
            storyboard.Completed -= completedHandler;
            if (!ReferenceEquals(_transitionStoryboard, storyboard))
            {
                return;
            }

            _transitionStoryboard = null;
            // WinUI keeps HoldEnd storyboards in an active clock state during
            // Completed; Stop() must precede Children.Clear() to avoid 0x800F1000.
            storyboard.Stop();
            storyboard.Children.Clear();
            incoming.Opacity = 1;
            outgoing.Background = null;
            outgoing.Opacity = 0;
            ResetTransform(incoming);
            _isAActive = ReferenceEquals(incoming, BackgroundA);
        };
        storyboard.Completed += completedHandler;
        _transitionStoryboard = storyboard;
        storyboard.Begin();
    }

    private static void AddAnimation(
        Storyboard storyboard,
        DependencyObject target,
        string property,
        double from,
        double to,
        TimeSpan duration)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void ApplyBackgroundBrushOptions()
    {
        foreach (Border background in new[] { BackgroundA, BackgroundB })
        {
            if (background.Background is ImageBrush brush)
            {
                ApplyBackgroundBrushOptions(brush);
            }
        }
    }

    private ImageBrush CreateImageBrush(ImageSource source)
    {
        var brush = new ImageBrush { ImageSource = source };
        ApplyBackgroundBrushOptions(brush);
        return brush;
    }

    private void ApplyBackgroundBrushOptions(ImageBrush brush)
    {
        brush.Stretch = _viewModel.ImageFit == GlanceImageFitMode.Fit ? Stretch.Uniform : Stretch.UniformToFill;
        brush.AlignmentX = _viewModel.ImageFocus switch
        {
            GlanceImageFocus.Left => AlignmentX.Left,
            GlanceImageFocus.Right => AlignmentX.Right,
            _ => AlignmentX.Center
        };
        brush.AlignmentY = _viewModel.ImageFocus switch
        {
            GlanceImageFocus.Top => AlignmentY.Top,
            GlanceImageFocus.Bottom => AlignmentY.Bottom,
            _ => AlignmentY.Center
        };
    }

    private static void ResetTransform(Border border)
    {
        if (border.RenderTransform is CompositeTransform transform)
        {
            transform.TranslateX = 0;
            transform.TranslateY = 0;
            transform.ScaleX = 1;
            transform.ScaleY = 1;
        }
    }

    private void UpdateLoadingIndicator()
    {
        _loadingDelayTimer.Stop();
        if (!_viewModel.IsLoading)
        {
            DelayedLoadingRing.IsActive = false;
            DelayedLoadingRing.Visibility = Visibility.Collapsed;
            return;
        }

        _loadingDelayTimer.Start();
    }

    private void LoadingDelayTimer_Tick(object? sender, object e)
    {
        _loadingDelayTimer.Stop();
        if (_viewModel.IsLoading && _isLoaded)
        {
            DelayedLoadingRing.Visibility = Visibility.Visible;
            DelayedLoadingRing.IsActive = true;
        }
    }

    private void QueueSurfaceRefresh(bool includeCalendar, bool includeStyleFaces)
    {
        if (!_isLoaded)
        {
            return;
        }

        _pendingCalendarSurfaceRefresh |= includeCalendar;
        _pendingStyleFacesRefresh |= includeStyleFaces;
        if (_surfaceRefreshEnqueued)
        {
            return;
        }

        if (DispatcherQueue is { } dispatcherQueue &&
            dispatcherQueue.TryEnqueue(FlushPendingSurfaceRefresh))
        {
            _surfaceRefreshEnqueued = true;
            return;
        }

        FlushPendingSurfaceRefresh();
    }

    private void FlushPendingSurfaceRefresh()
    {
        _surfaceRefreshEnqueued = false;
        bool refreshCalendar = _pendingCalendarSurfaceRefresh;
        bool refreshFaces = _pendingStyleFacesRefresh;
        _pendingCalendarSurfaceRefresh = false;
        _pendingStyleFacesRefresh = false;
        if (!_isLoaded || _isDisposed)
        {
            return;
        }

        if (refreshCalendar)
        {
            RefreshCalendarSurface();
        }

        if (refreshFaces)
        {
            RefreshStyleFaces();
        }
    }

    private void Root_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        ActionLayer.Opacity = 1;
        ActionLayer.IsHitTestVisible = true;
    }

    private void Root_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        ActionLayer.Opacity = 0;
        ActionLayer.IsHitTestVisible = false;
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e) => _viewModel.TogglePause();
    private void NextButton_Click(object sender, RoutedEventArgs e) => _viewModel.NextImage();
    private async void PhotoInfoButton_Click(object sender, RoutedEventArgs e) => await _viewModel.OpenPhotoInfoAsync();
}

public sealed partial class GlanceBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

public sealed partial class GlanceInverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

public sealed partial class GlanceBoolToFontWeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
