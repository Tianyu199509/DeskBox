using DeskBox.Contracts;
using DeskBox.ViewModels;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Numerics;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace DeskBox.Controls.WidgetContents;

/// <summary>
/// Weather widget content view. Adapts its layout based on the available size
/// (Mini / Compact / Wide / Expanded) and switches between overview, week and details.
/// </summary>
public sealed partial class WeatherWidgetContent : UserControl, IWidgetFullBleedCornerContent, IDisposable
{
#if DESKBOX_NATIVE_AOT && DESKBOX_AOT_SMOKE_HARNESS
    private static readonly bool s_keepAllLayoutsLoadedForAotSmoke =
        string.Equals(
            Environment.GetEnvironmentVariable("DESKBOX_AOT_MANAGED_UI_SMOKE"),
            "WeatherSurfacePersistenceRestart",
            StringComparison.Ordinal);
#else
    private const bool s_keepAllLayoutsLoadedForAotSmoke = false;
#endif

    private readonly WeatherWidgetViewModel _viewModel;
    private Storyboard? _refreshRotationStoryboard;

    // Track the refresh icon elements across all layouts for rotation animation
    private readonly List<FrameworkElement> _refreshIcons = [];

    // Drag-to-scroll state for the forecast ScrollViewers (hourly horizontal / week vertical)
    private bool _forecastDragging;
    private Windows.Foundation.Point _forecastDragStart;
    private double _forecastDragStartHOffset;
    private double _forecastDragStartVOffset;

    public WeatherWidgetContent(WeatherWidgetViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        UpdateRichSkinColors();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Loaded += WeatherWidgetContent_Loaded;
        Unloaded += WeatherWidgetContent_Unloaded;
        ActualThemeChanged += WeatherWidgetContent_ActualThemeChanged;
    }

    public WeatherWidgetViewModel ViewModel => _viewModel;

    public bool IsMiniLayoutLoaded =>
        _isViewLoaded && (s_keepAllLayoutsLoadedForAotSmoke || _viewModel.IsMiniLayout);

    public bool IsCompactLayoutLoaded =>
        _isViewLoaded && (s_keepAllLayoutsLoadedForAotSmoke || _viewModel.IsCompactLayout);

    public bool IsExpandedLayoutLoaded =>
        _isViewLoaded && (s_keepAllLayoutsLoadedForAotSmoke || _viewModel.IsExpandedLayout);

    public bool IsExpandedHourlyForecastLoaded =>
        IsExpandedLayoutLoaded && (s_keepAllLayoutsLoadedForAotSmoke || _viewModel.ForecastVisibility == Visibility.Visible);

    public bool IsExpandedWeekForecastLoaded =>
        IsExpandedLayoutLoaded && (s_keepAllLayoutsLoadedForAotSmoke || _viewModel.WeekForecastVisibility == Visibility.Visible);

    internal bool IsLoadingActive(Visibility loadingVisibility) =>
        loadingVisibility == Visibility.Visible;

    private void WeatherWidgetContent_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateRichSkinTextTheme();
        UpdateWeatherPalette();
    }

    private void SubtreeLayout_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_isViewLoaded || _isDisposed)
        {
            return;
        }

        UpdateRefreshRotation();
    }

    private void ExpandedLayout_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_isViewLoaded || _isDisposed)
        {
            return;
        }

        UpdateRefreshRotation();
    }

    private void ReconcileActiveWeatherLayout()
    {
        if (_isDisposed || !_isViewLoaded)
        {
            return;
        }

        Bindings.Update();
        UpdateRefreshRotation();
    }

    private void FindRefreshIcons()
    {
        // The refresh buttons contain FontIcon children with glyph E72C
        // We find them by traversing the visual tree after load
        _refreshIcons.Clear();
        FindRefreshIconsRecursive(RootGrid);
    }

    private void FindRefreshIconsRecursive(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FontIcon icon)
            {
                var glyph = icon.Glyph;
                if (glyph == "\uE72C")
                {
                    _refreshIcons.Add(icon);
                }
            }
            FindRefreshIconsRecursive(child);
        }
    }

    private bool _isViewLoaded;
    private CornerRadius? _hostContentCornerRadius;
    private bool _hostRoundsTopCorners = true;

    public event Action? OuterCornerFillOpacityChanged;

    public bool HasOpaqueOuterCornerFill => _viewModel.UsesRichSkin;

    public void ApplyHostContentCornerRadius(CornerRadius contentCornerRadius)
    {
        _hostContentCornerRadius = contentCornerRadius;
        if (contentCornerRadius.BottomLeft > 0 || contentCornerRadius.BottomRight > 0)
        {
            _hostRoundsTopCorners = contentCornerRadius.TopLeft > 0 || contentCornerRadius.TopRight > 0;
        }

        ApplyRichSkinCornerRadius();
    }

    private void WeatherWidgetContent_Loaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = true;
        UpdateRichSkinTextTheme();
        ApplyRichSkinCornerRadius();
        UpdateWeatherPalette();
        WindowsCompatibilityService.TextScaleFactorChanged -=
            WeatherWidgetContent_TextScaleFactorChanged;
        WindowsCompatibilityService.TextScaleFactorChanged +=
            WeatherWidgetContent_TextScaleFactorChanged;
        RefreshWeatherTextScaleFactor();

        // Ensure the layout mode reflects the actual control size.
        // SizeChanged may fire with 0x0 before the control is fully laid out.
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            _viewModel.UpdateAvailableSize(ActualWidth, ActualHeight);
        }

        ReconcileActiveWeatherLayout();
    }

    private void WeatherWidgetContent_Unloaded(object sender, RoutedEventArgs e)
    {
        _isViewLoaded = false;
        WindowsCompatibilityService.TextScaleFactorChanged -=
            WeatherWidgetContent_TextScaleFactorChanged;
        try { _refreshRotationStoryboard?.Stop(); } catch { }
    }

    private bool _isDisposed;

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _isViewLoaded = false;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        Loaded -= WeatherWidgetContent_Loaded;
        Unloaded -= WeatherWidgetContent_Unloaded;
        ActualThemeChanged -= WeatherWidgetContent_ActualThemeChanged;
        WindowsCompatibilityService.TextScaleFactorChanged -=
            WeatherWidgetContent_TextScaleFactorChanged;
        StopAndClearRefreshStoryboard();
        _refreshIcons.Clear();
        Bindings?.StopTracking();
        DataContext = null;
        Content = null;
    }

    internal void OnWindowVisibilityChanged(bool isVisible)
    {
        _windowVisible = isVisible;
        if (!isVisible)
        {
            try { _refreshRotationStoryboard?.Stop(); } catch { }
        }
        else if (_isViewLoaded && !_isDisposed)
        {
            UpdateRefreshRotation();
        }
    }

    private void WeatherWidgetContent_TextScaleFactorChanged()
    {
        if (!_isViewLoaded || _isDisposed)
        {
            return;
        }

        if (!DispatcherQueue.HasThreadAccess)
        {
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isViewLoaded || _isDisposed)
                {
                    return;
                }

                RefreshWeatherTextScaleFactor();
            });
            return;
        }

        RefreshWeatherTextScaleFactor();
    }

    private void RefreshWeatherTextScaleFactor()
    {
        _viewModel.UpdateSystemTextScaleFactor(
            WindowsCompatibilityService.ResolveSystemTextScaleFactor());
    }

    private void UpdateWeatherPalette()
    {
        bool usesRichSkin = _viewModel.RichSkinVisibility == Visibility.Visible;
        bool usesLightText = _viewModel.RichSkinUsesLightText;
        bool usesDarkTheme = RootGrid.ActualTheme == ElementTheme.Dark;

        Color interactionColor = usesRichSkin
            ? usesLightText
                ? Color.FromArgb(0xFF, 0x8B, 0xD3, 0xFF)
                : Color.FromArgb(0xFF, 0x16, 0x5A, 0x8C)
            : usesDarkTheme
                ? Color.FromArgb(0xFF, 0x6C, 0xB8, 0xF0)
                : Color.FromArgb(0xFF, 0x1F, 0x6F, 0xAD);
        Color daylightColor = usesRichSkin
            ? usesLightText
                ? Color.FromArgb(0xFF, 0xFF, 0xD0, 0x8A)
                : Color.FromArgb(0xFF, 0x8A, 0x4F, 0x00)
            : usesDarkTheme
                ? Color.FromArgb(0xFF, 0xF2, 0xBC, 0x66)
                : Color.FromArgb(0xFF, 0xA8, 0x5F, 0x00);

        SetBrushColor("WeatherAccentBrush", interactionColor);
        SetBrushColor("WeatherDaylightBrush", daylightColor);
    }

    private void SetBrushColor(string resourceKey, Color color)
    {
        if (Resources.TryGetValue(resourceKey, out object? resource) &&
            resource is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(WeatherWidgetViewModel.LayoutMode) or
                nameof(WeatherWidgetViewModel.IsMiniLayout) or
                nameof(WeatherWidgetViewModel.IsCompactLayout) or
                nameof(WeatherWidgetViewModel.IsExpandedLayout) or
                nameof(WeatherWidgetViewModel.MiniLayoutVisibility) or
                nameof(WeatherWidgetViewModel.CompactLayoutVisibility) or
                nameof(WeatherWidgetViewModel.ExpandedLayoutVisibility))
        {
            ReconcileActiveWeatherLayout();
            if (!string.IsNullOrEmpty(e.PropertyName))
            {
                return;
            }
        }

        if (e.PropertyName is nameof(WeatherWidgetViewModel.RichBackdropTopColor) or
            nameof(WeatherWidgetViewModel.RichBackdropBottomColor))
        {
            UpdateRichSkinColors();
        }
        else if (e.PropertyName == nameof(WeatherWidgetViewModel.RichSkinUsesLightText))
        {
            UpdateRichSkinTextTheme();
            UpdateWeatherPalette();
        }
        else if (e.PropertyName is nameof(WeatherWidgetViewModel.RichSkinVisibility) or
            nameof(WeatherWidgetViewModel.UsesRichSkin))
        {
            UpdateRichSkinTextTheme();
            UpdateWeatherPalette();
            OuterCornerFillOpacityChanged?.Invoke();
        }
        else if (e.PropertyName == nameof(WeatherWidgetViewModel.WidgetCornerRadius))
        {
            ApplyRichSkinCornerRadius();
        }
        else if (e.PropertyName == nameof(WeatherWidgetViewModel.IsDetailsView))
        {
            if (_isViewLoaded && !_isDisposed)
            {
                Bindings.Update();
            }
        }
        else if (e.PropertyName == nameof(WeatherWidgetViewModel.IsRefreshing))
        {
            UpdateRefreshRotation();
        }
    }

    private void UpdateRichSkinColors()
    {
        // Sync the gradient stop colors from the ViewModel
        RichBackdropTop.Color = _viewModel.RichBackdropTopColor;
        RichBackdropBottom.Color = _viewModel.RichBackdropBottomColor;
    }

    private void ApplyRichSkinCornerRadius()
    {
        CornerRadius cornerRadius = ResolveEffectiveSurfaceCornerRadius();
        RichBackdrop.CornerRadius = cornerRadius;
        RichAtmosphereGlow.CornerRadius = cornerRadius;
        if (LoadingOverlay.CornerRadius != default)
        {
            LoadingOverlay.CornerRadius = default;
        }

        LoadingOverlayBackdrop.CornerRadius = cornerRadius;
        ErrorOverlayBackdrop.CornerRadius = cornerRadius;

        RichGlossOverlay.CornerRadius = new CornerRadius(
            Math.Max(0, cornerRadius.TopLeft),
            Math.Max(0, cornerRadius.TopRight),
            0,
            0);
    }

    private CornerRadius ResolveEffectiveSurfaceCornerRadius()
    {
        CornerRadius vmRadius = _viewModel.WidgetCornerRadius;
        if (_hostContentCornerRadius is not { } hostRadius)
        {
            return vmRadius;
        }

        if (Math.Abs(hostRadius.BottomLeft - vmRadius.BottomLeft) < 0.01)
        {
            return hostRadius;
        }

        double outer = Math.Max(0, vmRadius.BottomLeft);
        double top = _hostRoundsTopCorners ? outer : 0;
        return new CornerRadius(top, top, outer, outer);
    }

    private void UpdateRichSkinTextTheme()
    {
        // Foreground colors are owned by the widget window.  The window applies
        // the selected Follow theme / light / dark / custom palette to its local
        // semantic brushes, and every weather label resolves those same brushes.
        // Do not introduce a weather-local RequestedTheme here: a local theme
        // boundary would make ThemeResource labels resolve to framework white
        // brushes while inherited labels still use the user's selected color.
        RequestedTheme = ElementTheme.Default;
        RootGrid.RequestedTheme = ElementTheme.Default;
    }

    private void UserControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewModel.UpdateAvailableSize(e.NewSize.Width, e.NewSize.Height);
    }

    private void WeatherViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isViewLoaded || _isDisposed || sender is not Button button)
        {
            return;
        }

        var flyout = new MenuFlyout();
        AddPage(_viewModel.DayViewText, 0);
        AddPage(_viewModel.WeekViewShortText, 1);
        if (_viewModel.DetailsTabVisibility == Visibility.Visible)
        {
            AddPage(_viewModel.DetailsLabel, 2);
        }
        flyout.ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });

        void AddPage(string label, int index)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "WeatherPage",
                IsChecked = index == SelectedWeatherPage
            };
            item.Click += (_, _) => SelectWeatherPage(index);
            flyout.Items.Add(item);
        }
    }

    private int SelectedWeatherPage => _viewModel.IsDetailsView ? 2 : _viewModel.IsWeekView ? 1 : 0;

    private void SelectWeatherPage(int index)
    {
        if (!_isViewLoaded || _isDisposed)
        {
            return;
        }

        if (index == 2)
        {
            _viewModel.ShowDetails();
        }
        else
        {
            _viewModel.SetViewMode(useWeekView: index == 1);
        }
    }

    private bool _windowVisible = true;
    private long _lastArtMotion;

    private void WeatherArt_Loaded(object sender, RoutedEventArgs e) => PlayArtMotion((Image)sender);

    private void WeatherArt_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => PlayArtMotion((Image)sender);

    private void PlayArtMotion(Image image)
    {
        // Animate only the hero, on the compositor. No timer or idle render loop.
        long now = Environment.TickCount64;
        if (_isDisposed || !_windowVisible || !_viewModel.UsesCirrus ||
            !_viewModel.IsExpandedLayout || image.Source is null ||
            now - _lastArtMotion < 1600 || !AreSystemAnimationsEnabled())
        {
            return;
        }

        _lastArtMotion = now;
        ElementCompositionPreview.SetIsTranslationEnabled(image, true);
        var visual = ElementCompositionPreview.GetElementVisual(image);
        using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(680);
        animation.InsertKeyFrame(0, Vector3.Zero);
        animation.InsertKeyFrame(0.42f, _viewModel.CurrentCondition switch
        {
            WeatherCodeMapper.WeatherCondition.Rain or WeatherCodeMapper.WeatherCondition.Drizzle => new Vector3(-2, 3, 0),
            WeatherCodeMapper.WeatherCondition.Cloudy or WeatherCodeMapper.WeatherCondition.Fog => new Vector3(-4, 0, 0),
            _ => new Vector3(0, -3, 0)
        });
        animation.InsertKeyFrame(1, Vector3.Zero);
        visual.StartAnimation("Translation", animation);
    }

    private void CitySettings_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Places is not { } places) WidgetSettingsMenuHelper.OpenWeatherSettings();
        else WeatherPlaceFlyout.Show((FrameworkElement)sender, places, _viewModel.Strings, _viewModel);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            SpinRefreshIcon(btn);
        }
        _ = _viewModel.RefreshAsync(userTriggered: true);
    }

    private void SpinRefreshIcon(Button button)
    {
        // Find the FontIcon child
        if (button.Content is not FontIcon icon) return;

        // Ensure RenderTransform exists
        if (icon.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform { Angle = 0 };
            icon.RenderTransform = rotate;
            icon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }
        if (!AreSystemAnimationsEnabled())
        {
            rotate.Angle = 0;
            return;
        }

        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = TimeSpan.FromMilliseconds(
                WidgetMotion.SpatialMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, rotate);
        Storyboard.SetTargetProperty(anim, "Angle");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static bool IsControlKeyDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    private void HourlyScroll_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            var props = e.GetCurrentPoint(sv).Properties;
            // Horizontal scroll only while Ctrl is held; plain wheel is left unhandled.
            if (IsControlKeyDown() && props.MouseWheelDelta != 0)
            {
                // Natural horizontal scroll: wheel up scrolls left, wheel down scrolls right.
                // Amplify by 2x for smoother navigation through 24 hours.
                double offset = sv.HorizontalOffset - props.MouseWheelDelta * 2;
                sv.ChangeView(offset, null, null);
                e.Handled = true;
            }
        }
    }

    private void WeekScroll_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            var props = e.GetCurrentPoint(sv).Properties;
            if (!props.IsHorizontalMouseWheel && props.MouseWheelDelta != 0 && sv.ScrollableHeight > 0)
            {
                double step = ReferenceEquals(sv, OverviewScroll) ? _viewModel.OverviewDayHeight : 27;
                double offset = sv.VerticalOffset - props.MouseWheelDelta / 120.0 * step;
                sv.ChangeView(null, Math.Clamp(offset, 0, sv.ScrollableHeight), null, disableAnimation: true);
                e.Handled = true;
            }
        }
    }

    private void ForecastScroll_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            var point = e.GetCurrentPoint(sv);
            if (point.Properties.IsLeftButtonPressed &&
                point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                (sv.ScrollableWidth > 0 || sv.ScrollableHeight > 0))
            {
                _forecastDragging = sv.CapturePointer(e.Pointer);
                _forecastDragStart = point.Position;
                _forecastDragStartHOffset = sv.HorizontalOffset;
                _forecastDragStartVOffset = sv.VerticalOffset;
                e.Handled = _forecastDragging;
            }
        }
    }

    private void ForecastScroll_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_forecastDragging && sender is ScrollViewer sv)
        {
            var pos = e.GetCurrentPoint(sv).Position;
            if (ExpandedHourlyScroll is not null && ReferenceEquals(sv, ExpandedHourlyScroll))
            {
                // Horizontal drag: moving the pointer right drags content right (scrolls left).
                double delta = pos.X - _forecastDragStart.X;
                sv.ChangeView(_forecastDragStartHOffset - delta, null, null, disableAnimation: true);
            }
            else
            {
                // Vertical drag: moving the pointer down drags content down (scrolls up).
                double delta = pos.Y - _forecastDragStart.Y;
                sv.ChangeView(null, _forecastDragStartVOffset - delta, null, disableAnimation: true);
            }
        }
    }

    private void ForecastScroll_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            _forecastDragging = false;
            sv.ReleasePointerCapture(e.Pointer);
        }
    }

    private void ForecastScroll_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _forecastDragging = false;
    }

    private void StopAndClearRefreshStoryboard()
    {
        if (_refreshRotationStoryboard is null)
        {
            return;
        }

        try { _refreshRotationStoryboard.Stop(); } catch { }
        _refreshRotationStoryboard.Children.Clear();
        _refreshRotationStoryboard = null;
    }

    private void InitializeRefreshRotation()
    {
        // Rebuild storyboard each time icons may have changed (layout switch)
        StopAndClearRefreshStoryboard();
        _refreshRotationStoryboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };

        foreach (var icon in _refreshIcons)
        {
            // Ensure each icon has a RotateTransform
            if (icon.RenderTransform is not RotateTransform)
            {
                icon.RenderTransform = new RotateTransform { Angle = 0 };
                icon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            }

            var rotateAnim = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = new Duration(TimeSpan.FromSeconds(0.8)),
                RepeatBehavior = RepeatBehavior.Forever
            };
            Storyboard.SetTarget(rotateAnim, icon);
            Storyboard.SetTargetProperty(rotateAnim, "(UIElement.RenderTransform).(RotateTransform.Angle)");
            _refreshRotationStoryboard.Children.Add(rotateAnim);
        }
    }

    private void UpdateRefreshRotation()
    {
        if (!_isViewLoaded)
        {
            return;
        }

        if (_viewModel.IsRefreshing && AreSystemAnimationsEnabled())
        {
            // Rebuild in case layout changed and icons were recreated
            FindRefreshIcons();
            InitializeRefreshRotation();
            try { _refreshRotationStoryboard?.Begin(); } catch { }
        }
        else
        {
            try { _refreshRotationStoryboard?.Stop(); } catch { }
            foreach (var icon in _refreshIcons)
            {
                if (icon.RenderTransform is RotateTransform rt)
                {
                    rt.Angle = 0;
                }
            }
        }
    }

    private static bool AreSystemAnimationsEnabled()
    {
        return WindowsCompatibilityService.ShouldAnimate;
    }
}

/// <summary>
/// Converts a WeatherDayViewModel to a Thickness for the temperature range bar.
/// Left = TempBarOffset * BarWidth, Right = (1 - TempBarOffset - TempBarWidth) * BarWidth.
/// </summary>
internal sealed partial class TempBarMarginConverter : IValueConverter
{
    public double BarWidth { get; set; } = 80;

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is WeatherDayViewModel vm)
        {
            double left = vm.TempBarOffset * BarWidth;
            double right = (1.0 - vm.TempBarOffset - vm.TempBarWidth) * BarWidth;
            if (right < 0) right = 0;
            return new Thickness(left, 0, right, 0);
        }
        return new Thickness(0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// Converts a boolean to Visibility. Set Invert to reverse the logic
/// (true -> Collapsed, false -> Visible).
/// </summary>
internal sealed partial class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is true;
        if (Invert)
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
