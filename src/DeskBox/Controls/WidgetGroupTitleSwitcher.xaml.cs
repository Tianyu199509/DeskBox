using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace DeskBox.Controls;

/// <summary>
/// A title-bar-local selector for a widget group. The host owns content commits;
/// native tabs retain the requested selection until it commits or fails, while
/// the stacked title follows the committed <see cref="SetPresentation"/>.
/// </summary>
public sealed partial class WidgetGroupTitleSwitcher : UserControl
{
    private const string DetachDragFormat =
        "DeskBox.WidgetGroup.MemberDetach.v1";
    private const int DetachLongPressMilliseconds = 460;
    private const double DetachLongPressMovementTolerance = 12;
    private const double MaximumTitleWidth = 132;
    private const double IdentitySpacing = 5;
    internal const double TabsModeOuterInset = 4.5;
    private double _titleBarContentHeight = WidgetTitleBarMetricsCalculator.MinimumTitleContentHeight;
    private double _outerCornerRadius = 16.0;

    private WidgetGroupPresentation? _presentation;
    private IdentitySnapshot? _displayedIdentity;
    private MenuFlyout? _openFlyout;
    private FrameworkElement? _lastPickerAnchor;
    private bool dissolvePendingWhenClosed;
    private long _tabHoverSwitchGeneration;
    private string? _hoveredTabMemberId;
    private CancellationTokenSource? _tabHoverSwitchCancellation;
    private string? _draggingMemberId;
    private string? _pendingDetachMemberId;
    private UIElement? _detachLongPressSource;
    private Microsoft.UI.Input.PointerPoint? _detachLongPressPoint;
    private Windows.Foundation.Point _detachLongPressStartPosition;
    private uint? _detachLongPressPointerId;
    private CancellationTokenSource? _detachLongPressCancellation;
    private Storyboard? _detachHoldStoryboard;
    private bool _isDetachLongPressArmed;
    private bool _isStartingDetachDrag;
    private DateTimeOffset _suppressGroupTitleClickUntil;

    public static readonly DependencyProperty DisplayModeProperty =
        DependencyProperty.Register(
            nameof(DisplayMode),
            typeof(string),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(
                WidgetGroupTitleDisplayModes.IconAndText,
                OnDisplayModeChanged));

    public static readonly DependencyProperty NavigationStyleProperty =
        DependencyProperty.Register(
            nameof(NavigationStyle),
            typeof(string),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(
                WidgetGroupNavigationStyles.Stack,
                OnNavigationStyleChanged));

    public static readonly DependencyProperty WheelSwitchEnabledProperty =
        DependencyProperty.Register(
            nameof(WheelSwitchEnabled),
            typeof(bool),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(true));

    public static readonly DependencyProperty HoverSwitchEnabledProperty =
        DependencyProperty.Register(
            nameof(HoverSwitchEnabled),
            typeof(bool),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(false));

    public static readonly DependencyProperty TitleIconModeProperty =
        DependencyProperty.Register(
            nameof(TitleIconMode),
            typeof(string),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(
                WidgetTitleIconModeNames.Color,
                OnTitleIconAppearanceChanged));

    public static readonly DependencyProperty TitleIconAccentColorProperty =
        DependencyProperty.Register(
            nameof(TitleIconAccentColor),
            typeof(Color),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(
                AccentColorHelper.DefaultAccentColor,
                OnTitleIconAppearanceChanged));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(
            nameof(IconSize),
            typeof(double),
            typeof(WidgetGroupTitleSwitcher),
            new PropertyMetadata(14d, OnTitleIconAppearanceChanged));

    private long _fontSizeCallbackToken;
    private bool _visualHandlersReleased;
    private PointerEventHandler? _selectorPointerPressedHandler;
    private PointerEventHandler? _selectorPointerMovedHandler;
    private PointerEventHandler? _selectorPointerReleasedHandler;
    private PointerEventHandler? _selectorPointerCanceledHandler;
    private PointerEventHandler? _selectorPointerCaptureLostHandler;

    public WidgetGroupTitleSwitcher()
    {
        InitializeComponent();

        RegisterSelectorPointerHandlers();
        RegisterTabPointerHandlers();
        RegisterKeyboardAccelerators();
        ApplyWheelFeedbackAccent();
        // The wheel feedback and the position rail copy neutral colors at
        // paint time, so a light/dark flip must re-resolve both.
        ActualThemeChanged += OnActualThemeChanged;
        _fontSizeCallbackToken = CurrentTitle.RegisterPropertyChangedCallback(
            TextBlock.FontSizeProperty,
            OnCurrentTitleFontSizeChanged);
        ApplyDisplayMode();
        ApplyNavigationStyle();
        Unloaded += OnSwitcherUnloaded;
        Visibility = Visibility.Collapsed;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyWheelFeedbackAccent();
        SetPositionRail(CurrentPositionRailLayer, _displayedIdentity);
        SetPositionRail(OutgoingPositionRailLayer, null);
        UpdateTabVisuals();
    }

    private void OnCurrentTitleFontSizeChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_visualHandlersReleased)
        {
            return;
        }

        if (_displayedIdentity is { } identity &&
            _identityStoryboard is null)
        {
            UpdateIdentityViewportWidth(identity);
        }

        SynchronizeTabs();
    }

    private void OnSwitcherUnloaded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            return;
        }

        CancelDetachLongPress();
        CancelTabInteraction();
        CancelAllHoverSwitches();
        CancelDragHoverSwitch();
        CancelWheelFeedback();
        StopAndClearStoryboard(ref _identityStoryboard);
        StopAndClearStoryboard(ref _interactionChromeStoryboard);
        StopAndClearStoryboard(ref _detachHoldStoryboard);
        ExitFileDragStripFreeze();
        ResetDragMotion();
    }

    internal void ReleaseVisualHandlers()
    {
        if (_visualHandlersReleased)
        {
            return;
        }

        _visualHandlersReleased = true;
        ActualThemeChanged -= OnActualThemeChanged;
        Unloaded -= OnSwitcherUnloaded;
        if (_fontSizeCallbackToken != 0)
        {
            CurrentTitle.UnregisterPropertyChangedCallback(TextBlock.FontSizeProperty, _fontSizeCallbackToken);
            _fontSizeCallbackToken = 0;
        }

        if (_selectorPointerPressedHandler is not null)
        {
            SelectorButton.RemoveHandler(UIElement.PointerPressedEvent, _selectorPointerPressedHandler);
            _selectorPointerPressedHandler = null;
        }
        if (_selectorPointerMovedHandler is not null)
        {
            SelectorButton.RemoveHandler(UIElement.PointerMovedEvent, _selectorPointerMovedHandler);
            _selectorPointerMovedHandler = null;
        }
        if (_selectorPointerReleasedHandler is not null)
        {
            SelectorButton.RemoveHandler(UIElement.PointerReleasedEvent, _selectorPointerReleasedHandler);
            _selectorPointerReleasedHandler = null;
        }
        if (_selectorPointerCanceledHandler is not null)
        {
            SelectorButton.RemoveHandler(UIElement.PointerCanceledEvent, _selectorPointerCanceledHandler);
            _selectorPointerCanceledHandler = null;
        }
        if (_selectorPointerCaptureLostHandler is not null)
        {
            SelectorButton.RemoveHandler(UIElement.PointerCaptureLostEvent, _selectorPointerCaptureLostHandler);
            _selectorPointerCaptureLostHandler = null;
        }

        UnregisterTabPointerHandlers();
        ReleaseInteractionTimersAndAccelerators();
        CancelDetachLongPress();
        CancelTabInteraction();
        CancelAllHoverSwitches();
        CancelDragHoverSwitch();
        CancelWheelFeedback();
        StopAndClearStoryboard(ref _identityStoryboard);
        StopAndClearStoryboard(ref _interactionChromeStoryboard);
        StopAndClearStoryboard(ref _detachHoldStoryboard);
        ExitFileDragStripFreeze();
        ClearTabs(force: true);
        DisposeDragProxy();
        ClosePicker();
        MemberInvoked = null;
        RemoveMemberRequested = null;
        DetachMemberRequested = null;
        DetachDragStarted = null;
        DetachDragCompleted = null;
        DetachPreviewUpdated = null;
        ReorderRequested = null;
        DissolveRequested = null;
        PickerOpened = null;
        PickerClosed = null;
        WindowDragRequested = null;
    }

    public event EventHandler<WidgetGroupMemberEventArgs>? MemberInvoked;

    public event EventHandler<WidgetGroupMemberEventArgs>? RemoveMemberRequested;

    public event EventHandler<WidgetGroupMemberEventArgs>? DetachMemberRequested;

    public event EventHandler<WidgetGroupMemberEventArgs>? DetachDragStarted;

    public event EventHandler<WidgetGroupMemberEventArgs>? DetachDragCompleted;

    public event EventHandler<WidgetGroupDetachPreviewEventArgs>? DetachPreviewUpdated;

    public event EventHandler<WidgetGroupReorderEventArgs>? ReorderRequested;

    public event EventHandler? DissolveRequested;

    public event EventHandler? PickerOpened;

    public event EventHandler? PickerClosed;

    internal event EventHandler<PointerRoutedEventArgs>? WindowDragRequested;

    public string DisplayMode
    {
        get => (string)GetValue(DisplayModeProperty);
        set => SetValue(DisplayModeProperty, value);
    }

    public string NavigationStyle
    {
        get => (string)GetValue(NavigationStyleProperty);
        set => SetValue(NavigationStyleProperty, value);
    }

    public bool WheelSwitchEnabled
    {
        get => (bool)GetValue(WheelSwitchEnabledProperty);
        set => SetValue(WheelSwitchEnabledProperty, value);
    }

    public bool HoverSwitchEnabled
    {
        get => (bool)GetValue(HoverSwitchEnabledProperty);
        set => SetValue(HoverSwitchEnabledProperty, value);
    }

    public string TitleIconMode
    {
        get => (string)GetValue(TitleIconModeProperty);
        set => SetValue(TitleIconModeProperty, value);
    }

    public Color TitleIconAccentColor
    {
        get => (Color)GetValue(TitleIconAccentColorProperty);
        set => SetValue(TitleIconAccentColorProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public string? ActiveMemberId => _presentation?.ActiveMemberId;

    private void RegisterSelectorPointerHandlers()
    {
        _selectorPointerPressedHandler = SelectorButton_PointerPressed;
        _selectorPointerMovedHandler = GroupTitle_PointerMoved;
        _selectorPointerReleasedHandler = SelectorButton_PointerReleased;
        _selectorPointerCanceledHandler = GroupTitle_PointerCanceled;
        _selectorPointerCaptureLostHandler = GroupTitle_PointerCaptureLost;
        SelectorButton.AddHandler(
            UIElement.PointerPressedEvent,
            _selectorPointerPressedHandler,
            handledEventsToo: true);
        SelectorButton.AddHandler(
            UIElement.PointerMovedEvent,
            _selectorPointerMovedHandler,
            handledEventsToo: true);
        SelectorButton.AddHandler(
            UIElement.PointerReleasedEvent,
            _selectorPointerReleasedHandler,
            handledEventsToo: true);
        SelectorButton.AddHandler(
            UIElement.PointerCanceledEvent,
            _selectorPointerCanceledHandler,
            handledEventsToo: true);
        SelectorButton.AddHandler(
            UIElement.PointerCaptureLostEvent,
            _selectorPointerCaptureLostHandler,
            handledEventsToo: true);
    }

    /// <summary>
    /// Applies an already-committed group presentation. Pass
    /// <paramref name="animateIdentity"/> only when the host has atomically
    /// committed the corresponding content.
    /// </summary>
    internal void ApplyTitleBarMetrics(
        double contentHeight,
        double titleFontSize,
        double outerCornerRadius = 16.0)
    {
        CurrentTitle.FontSize = titleFontSize;
        OutgoingTitle.FontSize = titleFontSize;
        bool cornerChanged = Math.Abs(_outerCornerRadius - outerCornerRadius) > 0.05;
        _outerCornerRadius = outerCornerRadius;
        double pillHeight = UsesEqualTabs
            ? Math.Max(28, contentHeight)
            : Math.Max(24, contentHeight - TabsModeOuterInset);
        double concentricTopRadius = UsesEqualTabs
            ? 0
            : ComputeTabsConcentricCornerRadius();
        var tabCornerRadius = UsesEqualTabs
            ? new CornerRadius(0)
            : new CornerRadius(concentricTopRadius, concentricTopRadius, 0, 0);
        var tabMargin = UsesEqualTabs
            ? new Thickness(0)
            : new Thickness(0, TabsModeOuterInset, 0, 0);
        foreach (GroupTab row in _tabs.Values)
        {
            row.Title.FontSize = row.CaptionSize > 0 ? row.CaptionSize : titleFontSize;
            row.Tab.MinHeight = pillHeight;
            row.Tab.CornerRadius = tabCornerRadius;
            row.Tab.Margin = tabMargin;
        }
        if (_titleBarContentHeight == contentHeight && !cornerChanged)
        {
            InvalidateTabStripChrome();
            return;
        }

        _titleBarContentHeight = contentHeight;
        Root.MinHeight = contentHeight;
        SelectorButton.MinHeight = contentHeight;
        TabsRoot.MinHeight = contentHeight;
        TabsView.MinHeight = pillHeight;
        InvalidateTabStripChrome();
    }

    private double ComputeTabsConcentricCornerRadius() =>
        ComputeTabsConcentricCornerRadius(_outerCornerRadius);

    internal static double ComputeTabsConcentricCornerRadius(double outerCornerRadius) =>
        outerCornerRadius <= 0
            ? 4.5
            : Math.Clamp(outerCornerRadius * 0.5, 5.0, 8.0);

    internal void SetTabStripMargin(Thickness margin)
    {
        TabsRoot.Margin = margin;
        InvalidateTabStripChrome();
    }

    internal void InvalidateTabStripChrome()
    {
        if (!UsesTabs || _presentation is null)
        {
            return;
        }

        UpdateOverflowScrollButtons();
        UpdateConnectedTabContour();
    }

    public void SetPresentation(
        WidgetGroupPresentation? presentation,
        bool animateIdentity = false,
        WidgetGroupSwitchOrigin origin = WidgetGroupSwitchOrigin.Programmatic,
        bool forward = true)
    {
        IdentitySnapshot? previous = _displayedIdentity;
        _presentation = presentation;
        ReconcilePendingWheelTarget(presentation);
        IdentitySnapshot? next = ResolveActiveIdentity(presentation);

        if (next is null)
        {
            ClosePicker();
            CancelIdentityAnimation();
            CancelWheelFeedback();
            _displayedIdentity = null;
            SetIdentity(
                CurrentIcon,
                CurrentTitle,
                null);
            SetIdentity(
                OutgoingIcon,
                OutgoingTitle,
                null);
            ClearTabs();
            SetPositionRail(CurrentPositionRailLayer, null);
            SetPositionRail(OutgoingPositionRailLayer, null);
            PositionRailViewport.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
            LoadingRing.Opacity = 0;
            _isPointerOverSelector = false;
            _isSelectorPressed = false;
            CancelAllHoverSwitches();
            UpdateInteractionChrome(animate: false);
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        IsEnabled = presentation!.Members.Count > 1;
        _displayedIdentity = next;
        SelectorButton.Tag = next.WidgetId;
        PositionRailViewport.Visibility = next.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyNavigationStyle();

        bool identityChanged =
            previous is not null &&
            !string.Equals(
                previous.WidgetId,
                next.WidgetId,
                StringComparison.Ordinal);
        if (animateIdentity && identityChanged && CanAnimateIdentity())
        {
            AnimateIdentityTransition(previous!, next, origin, forward);
        }
        else
        {
            CancelIdentityAnimation();
            SetIdentity(
                CurrentIcon,
                CurrentTitle,
                next);
            SetIdentity(
                OutgoingIcon,
                OutgoingTitle,
                null);
            SetPositionRail(CurrentPositionRailLayer, next);
            SetPositionRail(OutgoingPositionRailLayer, null);
            CurrentPositionRailLayer.Opacity = 1;
            OutgoingPositionRailLayer.Opacity = 0;
            CurrentIdentityLayer.Opacity = 1;
            OutgoingIdentityLayer.Opacity = 0;
            ApplyDisplayMode();
            UpdateIdentityViewportWidth(next);
        }

        UpdateAccessibility(next);
    }

    public void OpenPicker(FrameworkElement? anchor = null)
    {
        if (_presentation is null ||
            _presentation.Members.Count == 0 ||
            _openFlyout is not null)
        {
            return;
        }

        MenuFlyout flyout = CreateMembersFlyout();
        _openFlyout = flyout;
        FrameworkElement pickerAnchor = anchor ??
            (UsesTabs ? TabsRoot : (FrameworkElement)SelectorButton);
        _lastPickerAnchor = pickerAnchor;
        flyout.ShowAt(pickerAnchor);
    }

    public void SetMemberLoading(string? widgetId, bool isLoading)
    {
        SetTabLoading(widgetId, isLoading);
        if (!isLoading ||
            string.IsNullOrWhiteSpace(widgetId) ||
            _presentation is null)
        {
            LoadingRing.IsActive = false;
            LoadingRing.Opacity = 0;
            return;
        }

        WidgetGroupMemberPresentation? member =
            _presentation.Members.FirstOrDefault(item =>
                string.Equals(
                    item.WidgetId,
                    widgetId,
                    StringComparison.Ordinal));
        if (member is null)
        {
            return;
        }

        LoadingRing.IsActive = true;
        LoadingRing.Opacity = 1;
        AutomationProperties.SetName(
            LoadingRing,
            T("Widget.Group.Switching").Replace(
                "{0}",
                member.Name,
                StringComparison.Ordinal));
    }

    private static void OnDisplayModeChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is WidgetGroupTitleSwitcher switcher)
        {
            switcher.ApplyDisplayMode();
            switcher.SynchronizeTabs();
        }
    }

    private static void OnNavigationStyleChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is WidgetGroupTitleSwitcher switcher)
        {
            switcher.ApplyNavigationStyle();
        }
    }

    private static void OnTitleIconAppearanceChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is WidgetGroupTitleSwitcher switcher)
        {
            switcher.ApplyWheelFeedbackAccent();
            switcher.ApplyDisplayMode();
            switcher.SynchronizeTabs();
        }
    }

    private void ApplyWheelFeedbackAccent()
    {
        // The wheel feedback flashes while the pointer scrolls the title, which
        // is a transient interaction state, so it uses the neutral tone rather
        // than the widget's accent.
        Color tone = NeutralInteractionBrush.Line(this);
        UpWheelFeedbackAccentStart.Color = tone;
        UpWheelFeedbackAccentEnd.Color = tone;
        DownWheelFeedbackAccentStart.Color = tone;
        DownWheelFeedbackAccentEnd.Color = tone;
        LeftWheelFeedbackAccentStart.Color = tone;
        LeftWheelFeedbackAccentEnd.Color = tone;
        RightWheelFeedbackAccentStart.Color = tone;
        RightWheelFeedbackAccentEnd.Color = tone;
    }

    private void ApplyNavigationStyle()
    {
        bool useTabs = UsesTabs;
        SelectorButton.Visibility = useTabs ? Visibility.Collapsed : Visibility.Visible;
        // Detach drags are started explicitly after the long-press threshold;
        // leaving native CanDrag enabled would reintroduce eager drag starts.
        SelectorButton.CanDrag = false;
        CapsuleSurface.Visibility = useTabs
            ? Visibility.Collapsed
            : Visibility.Visible;
        bool showTabs = useTabs && _presentation is not null;
        TabsRoot.Visibility = showTabs
            ? Visibility.Visible
            : Visibility.Collapsed;
        TabsView.Visibility = showTabs
            ? Visibility.Visible
            : Visibility.Collapsed;
        TitleInteractionChrome.Visibility = useTabs
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateInteractionChrome(animate: false);
        if (useTabs)
        {
            CancelDetachLongPress();
            SynchronizeTabs();
        }
        else
        {
            CancelTabInteraction();
        }
    }

    private void ApplyDisplayMode()
    {
        string displayMode = WidgetGroupTitleDisplayModes.Normalize(
            DisplayMode,
            allowFollowDefault: false);
        bool wantsIcon = displayMode is
            WidgetGroupTitleDisplayModes.IconAndText or
            WidgetGroupTitleDisplayModes.IconOnly;
        bool iconModeVisible =
            WidgetTitleIconModeNames.NormalizeMode(TitleIconMode) is not
                WidgetTitleIconMode.Hidden;
        bool showIcon = wantsIcon && iconModeVisible;
        bool showText = displayMode is
            WidgetGroupTitleDisplayModes.IconAndText or
            WidgetGroupTitleDisplayModes.TextOnly ||
            (displayMode == WidgetGroupTitleDisplayModes.IconOnly &&
             !showIcon);

        string effectiveIconMode = showIcon
            ? TitleIconMode
            : WidgetTitleIconModeNames.Hidden;
        CurrentIcon.Mode = effectiveIconMode;
        OutgoingIcon.Mode = effectiveIconMode;
        CurrentIcon.AccentColor = TitleIconAccentColor;
        OutgoingIcon.AccentColor = TitleIconAccentColor;
        CurrentIcon.IconSize = IconSize;
        OutgoingIcon.IconSize = IconSize;
        CurrentTitle.Visibility =
            showText ? Visibility.Visible : Visibility.Collapsed;
        OutgoingTitle.Visibility =
            showText ? Visibility.Visible : Visibility.Collapsed;

        if (_displayedIdentity is { } identity)
        {
            SetIdentity(
                CurrentIcon,
                CurrentTitle,
                identity);
            UpdateIdentityViewportWidth(identity);
        }
    }

    private double MeasureIdentityWidth(IdentitySnapshot identity)
    {
        string displayMode = WidgetGroupTitleDisplayModes.Normalize(
            DisplayMode,
            allowFollowDefault: false);
        bool wantsIcon = displayMode is
            WidgetGroupTitleDisplayModes.IconAndText or
            WidgetGroupTitleDisplayModes.IconOnly;
        bool showIcon =
            wantsIcon &&
            WidgetTitleIconModeNames.NormalizeMode(TitleIconMode) is not
                WidgetTitleIconMode.Hidden;
        bool showText = displayMode is
            WidgetGroupTitleDisplayModes.IconAndText or
            WidgetGroupTitleDisplayModes.TextOnly ||
            (displayMode == WidgetGroupTitleDisplayModes.IconOnly &&
             !showIcon);

        double iconWidth = 0;
        if (showIcon)
        {
            CurrentIcon.Measure(
                new Windows.Foundation.Size(72, 28));
            iconWidth = Math.Clamp(
                Math.Ceiling(CurrentIcon.DesiredSize.Width),
                15,
                70);
        }

        double textWidth = 0;
        if (showText)
        {
            CurrentTitle.Text = identity.Name;
            CurrentTitle.Measure(
                new Windows.Foundation.Size(MaximumTitleWidth, 28));
            textWidth = Math.Clamp(
                Math.Ceiling(CurrentTitle.DesiredSize.Width),
                8,
                MaximumTitleWidth);
        }

        return Math.Max(
            12,
            iconWidth +
            textWidth +
            (showIcon && showText ? IdentitySpacing : 0));
    }

    private void UpdateIdentityViewportWidth(IdentitySnapshot identity)
    {
        IdentityViewport.Width = MeasureIdentityWidth(identity);
    }

    private void SetPositionRail(
        StackPanel host,
        IdentitySnapshot? identity)
    {
        host.Children.Clear();
        if (identity is null)
        {
            return;
        }

        IReadOnlyList<WidgetGroupPositionRailSlot> slots =
            WidgetGroupNavigationInteractionPolicy.ResolvePositionRailSlots(
                identity.Index,
                identity.Count);
        foreach (WidgetGroupPositionRailSlot slot in slots)
        {
            bool active = slot.IsActive;
            // The pager dots are a selected-position indicator, so they draw
            // the neutral interaction tone rather than the identity accent.
            host.Children.Add(new Border
            {
                Width = 3,
                Height = active ? 7 : 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = SharedBrushCache.GetOrCreate(
                    NeutralInteractionBrush.Line(this)),
                CornerRadius = new CornerRadius(1.5),
                IsHitTestVisible = false,
                Opacity = active ? 0.94 : 0.3
            });
        }
    }

    private async void BeginTabHoverSwitch(string memberId)
    {
        if (_draggingMemberId is not null || IsTabInteractionBusy)
        {
            return;
        }

        // PointerEntered can leak through on some machines while an OLE file
        // drag is running; during a file drag the dwell switch owns member
        // switching, so the 80ms hover path must stay out of its way.
        if (_isFileDragStripFreeze)
        {
            return;
        }

        _hoveredTabMemberId = memberId;
        if (_tabHoverSwitchCancellation is { } oldHoverCts)
        {
            oldHoverCts.Cancel();
            oldHoverCts.Dispose();
        }
        var cancellation = new CancellationTokenSource();
        _tabHoverSwitchCancellation = cancellation;
        long generation = ++_tabHoverSwitchGeneration;
        try
        {
            await Task.Delay(80, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (generation != _tabHoverSwitchGeneration ||
            IsTabInteractionBusy ||
            !HoverSwitchEnabled ||
            !string.Equals(
                _hoveredTabMemberId,
                memberId,
                StringComparison.Ordinal) ||
            _presentation is null ||
            string.Equals(
                _presentation.ActiveMemberId,
                memberId,
                StringComparison.Ordinal))
        {
            return;
        }

        DispatchHoverSwitch(memberId);
    }

    private void DispatchHoverSwitch(string memberId)
    {
        MemberInvoked?.Invoke(
            this,
            new WidgetGroupMemberEventArgs(
                memberId,
                WidgetGroupSwitchOrigin.Picker));
    }

    private void CancelTabHoverSwitch(string memberId)
    {
        if (!string.Equals(
                _hoveredTabMemberId,
                memberId,
                StringComparison.Ordinal))
        {
            return;
        }

        _hoveredTabMemberId = null;
        if (_tabHoverSwitchCancellation is { } hoverCts)
        {
            hoverCts.Cancel();
            hoverCts.Dispose();
            _tabHoverSwitchCancellation = null;
        }
        _tabHoverSwitchGeneration++;
    }

    private void CancelAllHoverSwitches()
    {
        if (_tabHoverSwitchCancellation is { } hoverCts)
        {
            hoverCts.Cancel();
            hoverCts.Dispose();
            _tabHoverSwitchCancellation = null;
        }
        _hoveredTabMemberId = null;
        _tabHoverSwitchGeneration++;
    }

    private void GroupTitle_DragStarting(
        UIElement sender,
        DragStartingEventArgs e)
    {
        string? memberId =
            (sender as FrameworkElement)?.Tag as string ??
            _presentation?.ActiveMemberId;
        if (!_isStartingDetachDrag ||
            string.IsNullOrWhiteSpace(memberId) ||
            _presentation is null ||
            _presentation.Members.Count < 2 ||
            !string.Equals(
                memberId,
                _presentation.ActiveMemberId,
                StringComparison.Ordinal))
        {
            e.Cancel = true;
            return;
        }

        _draggingMemberId = memberId;
        DetachDragStarted?.Invoke(
            this,
            new WidgetGroupMemberEventArgs(memberId));
        _suppressGroupTitleClickUntil =
            DateTimeOffset.UtcNow.AddMilliseconds(500);
        CancelAllHoverSwitches();
        e.Data.SetData(DetachDragFormat, memberId);
        e.Data.RequestedOperation = DataPackageOperation.Move;
        string detachHint = T("Widget.Group.DetachDragHint");
        e.Data.Properties.Title = detachHint;
        e.AllowedOperations = DataPackageOperation.Move;
        Root.Opacity = 0.72;
        DetachScaleTransform.ScaleX = 0.985;
        DetachScaleTransform.ScaleY = 0.985;
    }

    private void GroupTitle_PointerMoved(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (_isStartingDetachDrag ||
            sender is not UIElement source ||
            !ReferenceEquals(source, _detachLongPressSource))
        {
            return;
        }

        if (_detachLongPressPointerId is { } activePointerId &&
            e.Pointer.PointerId != activePointerId)
        {
            return;
        }

        Microsoft.UI.Input.PointerPoint point = e.GetCurrentPoint(source);
        if (!IsPrimaryPointerPressed(point))
        {
            CancelDetachLongPress();
            return;
        }

        _detachLongPressPoint = point;
        if (_isDetachLongPressArmed)
        {
            e.Handled = true;
            _ = StartDetachDragAsync(source, point);
            return;
        }

        double deltaX =
            point.Position.X - _detachLongPressStartPosition.X;
        double deltaY =
            point.Position.Y - _detachLongPressStartPosition.Y;
        double effectiveTolerance =
            point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch
                ? Math.Max(DetachLongPressMovementTolerance, 10.0)
                : DetachLongPressMovementTolerance;
        double toleranceSquared = effectiveTolerance * effectiveTolerance;
        if ((deltaX * deltaX) + (deltaY * deltaY) > toleranceSquared)
        {
            CancelDetachLongPress();
        }
    }

    private void GroupTitle_PointerReleased(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isStartingDetachDrag &&
            (_detachLongPressPointerId is null ||
             e.Pointer.PointerId == _detachLongPressPointerId))
        {
            CancelDetachLongPress();
        }
    }

    private void GroupTitle_PointerCanceled(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isStartingDetachDrag &&
            (_detachLongPressPointerId is null ||
             e.Pointer.PointerId == _detachLongPressPointerId))
        {
            CancelDetachLongPress();
        }
    }

    private void GroupTitle_PointerCaptureLost(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (!_isStartingDetachDrag &&
            (_detachLongPressPointerId is null ||
             e.Pointer.PointerId == _detachLongPressPointerId))
        {
            CancelDetachLongPress(releasePointerCapture: false);
        }
    }

    private void BeginDetachLongPress(
        UIElement source,
        PointerRoutedEventArgs e)
    {
        if (DragDropPermissionService.IsCurrentProcessElevatedCached())
        {
            return;
        }

        Microsoft.UI.Input.PointerPoint point = e.GetCurrentPoint(source);
        string? memberId =
            (source as FrameworkElement)?.Tag as string ??
            _presentation?.ActiveMemberId;
        if (UsesTabs || !IsPrimaryPointerPressed(point) ||
            _isStartingDetachDrag ||
            _presentation is null ||
            _presentation.Members.Count < 2 ||
            string.IsNullOrWhiteSpace(memberId) ||
            !string.Equals(
                memberId,
                _presentation.ActiveMemberId,
                StringComparison.Ordinal))
        {
            return;
        }

        CancelDetachLongPress();
        CancelWheelFeedback();
        _pendingDetachMemberId = memberId;
        _detachLongPressSource = source;
        _detachLongPressPointerId = e.Pointer.PointerId;
        _detachLongPressPoint = point;
        _detachLongPressStartPosition = point.Position;
        _detachLongPressCancellation = new CancellationTokenSource();
        source.CapturePointer(e.Pointer);
        StartDetachHoldVisual();
        _ = ArmDetachDragAfterLongPressAsync(
            source,
            memberId,
            _detachLongPressCancellation.Token);
    }

    private async Task ArmDetachDragAfterLongPressAsync(
        UIElement source,
        string memberId,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(
                DetachLongPressMilliseconds,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested ||
            !ReferenceEquals(source, _detachLongPressSource) ||
            !string.Equals(
                memberId,
                _pendingDetachMemberId,
                StringComparison.Ordinal) ||
            _detachLongPressPoint is null)
        {
            return;
        }

        _isDetachLongPressArmed = true;
        _detachHoldStoryboard?.Stop();
        _detachHoldStoryboard = null;
        Root.Opacity = 0.78;
        DetachScaleTransform.ScaleX = 0.98;
        DetachScaleTransform.ScaleY = 0.98;
    }

    private async Task StartDetachDragAsync(
        UIElement source,
        Microsoft.UI.Input.PointerPoint pointerPoint)
    {
        if (_isStartingDetachDrag ||
            DragDropPermissionService.IsCurrentProcessElevatedCached() ||
            !_isDetachLongPressArmed ||
            !ReferenceEquals(source, _detachLongPressSource) ||
            string.IsNullOrWhiteSpace(_pendingDetachMemberId))
        {
            return;
        }

        string memberId = _pendingDetachMemberId;
        _isDetachLongPressArmed = false;
        _isStartingDetachDrag = true;
        _suppressGroupTitleClickUntil =
            DateTimeOffset.UtcNow.AddMilliseconds(750);
        _detachHoldStoryboard?.Stop();
        _detachHoldStoryboard = null;
        try
        {
            await source.StartDragAsync(pointerPoint);
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetGroup] Failed to start long-press detach drag " +
                $"id={memberId}: {ex}");
        }
        finally
        {
            _isStartingDetachDrag = false;
            ClearDetachLongPressState();
            RestoreDetachDragVisual();
        }
    }

    private void StartDetachHoldVisual()
    {
        _detachHoldStoryboard?.Stop();
        _detachHoldStoryboard = null;
        if (!AreSystemAnimationsEnabled() || XamlRoot is null)
        {
            return;
        }

        var storyboard = new Storyboard();
        AddAnimation(Root, nameof(UIElement.Opacity), 1, 0.86);
        AddAnimation(
            DetachScaleTransform,
            nameof(ScaleTransform.ScaleX),
            1,
            0.985);
        AddAnimation(
            DetachScaleTransform,
            nameof(ScaleTransform.ScaleY),
            1,
            0.985);
        _detachHoldStoryboard = storyboard;
        storyboard.Begin();

        void AddAnimation(
            DependencyObject target,
            string property,
            double from,
            double to)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(
                    DetachLongPressMilliseconds),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseInOut
                }
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
    }

    private void CancelDetachLongPress(bool releasePointerCapture = true)
    {
        if (_isStartingDetachDrag)
        {
            return;
        }

        UIElement? source = _detachLongPressSource;
        _detachLongPressCancellation?.Cancel();
        ClearDetachLongPressState();
        if (releasePointerCapture)
        {
            source?.ReleasePointerCaptures();
        }
        RestoreDetachDragVisual();
    }

    private void ClearDetachLongPressState()
    {
        _detachLongPressCancellation?.Dispose();
        _detachLongPressCancellation = null;
        _detachLongPressSource = null;
        _detachLongPressPointerId = null;
        _detachLongPressPoint = null;
        _pendingDetachMemberId = null;
        _isDetachLongPressArmed = false;
        _detachHoldStoryboard?.Stop();
        _detachHoldStoryboard = null;
    }

    private void GroupTitle_DropCompleted(
        UIElement sender,
        DropCompletedEventArgs e)
    {
        string? memberId = _draggingMemberId;
        _draggingMemberId = null;
        RestoreDetachDragVisual();
        if (e.DropResult == DataPackageOperation.None &&
            !string.IsNullOrWhiteSpace(memberId))
        {
            DetachMemberRequested?.Invoke(
                this,
                new WidgetGroupMemberEventArgs(memberId));
        }

        if (!string.IsNullOrWhiteSpace(memberId))
        {
            DetachDragCompleted?.Invoke(
                this,
                new WidgetGroupMemberEventArgs(memberId));
        }
    }

    private void RestoreDetachDragVisual()
    {
        _detachHoldStoryboard?.Stop();
        _detachHoldStoryboard = null;
        Root.Opacity = 1;
        DetachScaleTransform.ScaleX = 1;
        DetachScaleTransform.ScaleY = 1;
    }

    private Brush ResolveThemeBrush(
        string resourceKey,
        Brush fallback)
    {
        return NeutralInteractionBrush.ResolveThemedResource(resourceKey, this) ??
               fallback;
    }

    private void UpdateAccessibility(IdentitySnapshot identity)
    {
        string automationName = T("Widget.Group.Position")
            .Replace("{0}", identity.Name, StringComparison.Ordinal)
            .Replace(
                "{1}",
                (identity.Index + 1).ToString(),
                StringComparison.Ordinal)
            .Replace(
                "{2}",
                identity.Count.ToString(),
                StringComparison.Ordinal);

        AutomationProperties.SetName(this, automationName);
        AutomationProperties.SetName(SelectorButton, automationName);
        AutomationProperties.SetHelpText(
            SelectorButton,
            T("Widget.Group.OpenMembers"));
        AutomationProperties.SetPositionInSet(
            SelectorButton,
            identity.Index + 1);
        AutomationProperties.SetSizeOfSet(SelectorButton, identity.Count);
        ToolTipService.SetToolTip(SelectorButton, automationName);
    }

    private MenuFlyout CreateMembersFlyout()
    {
        var flyout = new MenuFlyout();
        flyout.Opened += MembersFlyout_Opened;
        flyout.Closed += MembersFlyout_Closed;

        if (_presentation is null)
        {
            return flyout;
        }

        foreach (WidgetGroupMemberPresentation member in _presentation.Members)
        {
            string memberId = member.WidgetId;
            bool isCurrent = string.Equals(
                member.WidgetId,
                _displayedIdentity?.WidgetId,
                StringComparison.Ordinal);
            // An emoji override renders as a colored text prefix: FontIcon
            // cannot be trusted to rasterize color emoji on every surface.
            string memberEmoji = member.CustomTitleIconEmoji;
            var item = new MenuFlyoutItem
            {
                Text = memberEmoji.Length > 0
                    ? $"{memberEmoji} {member.Name}"
                    : member.Name,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                Icon = CreateMemberMenuIcon(member, isCurrent, memberEmoji.Length > 0)
            };
            int index = FindMemberIndex(
                _presentation.Members,
                member.WidgetId);
            AutomationProperties.SetPositionInSet(item, index + 1);
            AutomationProperties.SetSizeOfSet(
                item,
                _presentation.Members.Count);
            item.Click += (_, _) =>
                MemberInvoked?.Invoke(
                    this,
                    new WidgetGroupMemberEventArgs(
                        memberId,
                        WidgetGroupSwitchOrigin.Picker));
            flyout.Items.Add(item);
        }

        AddGroupCommands(flyout);
        return flyout;
    }

    /// <summary>
    /// The members menu keeps the check glyph for the current member; a
    /// member with a custom image icon shows that instead of its default
    /// kind glyph. Emoji overrides skip the icon slot entirely — they ride
    /// the item text as a colored prefix (FontIcon color-font support is
    /// unreliable).
    /// </summary>
    private static IconElement? CreateMemberMenuIcon(
        WidgetGroupMemberPresentation member,
        bool isCurrent,
        bool hasEmojiPrefix)
    {
        if (isCurrent)
        {
            return new FontIcon { Glyph = "\uE73E" };
        }

        if (hasEmojiPrefix)
        {
            return null;
        }

        if (WidgetTitleIconImageSourceFactory.TryCreate(
                member.CustomTitleIconImagePath) is { } imageSource)
        {
            return new ImageIcon { Source = imageSource };
        }

        return new FontIcon { Glyph = member.Glyph };
    }

    private void AddGroupCommands(MenuFlyout flyout)
    {
        if (_presentation is null)
        {
            return;
        }

        var reorder = new MenuFlyoutSubItem
        {
            Text = T("Common.Move"),
            Icon = new FontIcon { Glyph = "\uE8AB" }
        };
        for (int index = 0; index < _presentation.Members.Count; index++)
        {
            WidgetGroupMemberPresentation member =
                _presentation.Members[index];
            var memberOrder = new MenuFlyoutSubItem
            {
                Text = member.Name,
                Icon = new FontIcon { Glyph = member.Glyph }
            };

            if (index > 0)
            {
                string previousId =
                    _presentation.Members[index - 1].WidgetId;
                var moveUp = new MenuFlyoutItem
                {
                    Text = T("Widget.Stack.MoveUp"),
                    Icon = new FontIcon { Glyph = "\uE74A" }
                };
                moveUp.Click += (_, _) =>
                    ReorderRequested?.Invoke(
                        this,
                        new WidgetGroupReorderEventArgs(
                            member.WidgetId,
                            previousId));
                memberOrder.Items.Add(moveUp);
            }

            if (index < _presentation.Members.Count - 1)
            {
                string nextId =
                    _presentation.Members[index + 1].WidgetId;
                var moveDown = new MenuFlyoutItem
                {
                    Text = T("Widget.Stack.MoveDown"),
                    Icon = new FontIcon { Glyph = "\uE74B" }
                };
                moveDown.Click += (_, _) =>
                    ReorderRequested?.Invoke(
                        this,
                        new WidgetGroupReorderEventArgs(
                            member.WidgetId,
                            nextId));
                memberOrder.Items.Add(moveDown);
            }

            reorder.Items.Add(memberOrder);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(reorder);

        string activeMemberId = _presentation.ActiveMemberId;
        var remove = new MenuFlyoutItem
        {
            Text = T("Widget.Group.RemoveCurrent"),
            Icon = new FontIcon { Glyph = "\uE7E8" }
        };
        WidgetDangerActionStyle.Apply(remove);
        remove.Click += (_, _) =>
            RemoveMemberRequested?.Invoke(
                this,
                new WidgetGroupMemberEventArgs(activeMemberId));
        flyout.Items.Add(remove);

        var dissolve = new MenuFlyoutItem
        {
            Text = T("Widget.Group.Dissolve"),
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        WidgetDangerActionStyle.Apply(dissolve);
        // Dissolving is not reversible; the click only arms the pending flag
        // and MembersFlyout_Closed routes through the compact confirmation
        // before the event leaves this control.
        dissolve.Click += (_, _) => dissolvePendingWhenClosed = true;
        flyout.Items.Add(dissolve);
    }

    private void MembersFlyout_Opened(object? sender, object e)
    {
        _pickerOpen = true;
        _isSelectorPressed = false;
        UpdateInteractionChrome();
        PickerOpened?.Invoke(this, EventArgs.Empty);
    }

    private void MembersFlyout_Closed(object? sender, object e)
    {
        _pickerOpen = false;
        _isSelectorPressed = false;
        _wheelAccumulator = 0;
        UpdateInteractionChrome();
        if (sender is MenuFlyout flyout)
        {
            flyout.Opened -= MembersFlyout_Opened;
            flyout.Closed -= MembersFlyout_Closed;
        }

        if (dissolvePendingWhenClosed)
        {
            // Hold the picker session across the flyout transition: the
            // confirmation below re-raises PickerClosed when it closes, so
            // releasing here would drop the interaction layer between the
            // two flyouts.
            dissolvePendingWhenClosed = false;
            if (DispatcherQueue.TryEnqueue(ShowDissolveConfirmation))
            {
                return;
            }
            // The enqueue failed (e.g. dispatcher shutdown); fall through to
            // the regular teardown so the session cannot leak.
        }

        _openFlyout = null;
        PickerClosed?.Invoke(this, EventArgs.Empty);
    }

    private void ShowDissolveConfirmation()
    {
        try
        {
            MenuFlyout confirmation =
                WidgetCompactConfirmationMenuBuilder.CreateDeleteConfirmation(
                    new WidgetCompactConfirmationOptions(
                        T("Settings.WidgetGroups.DissolveDialog.Title"),
                        T("Settings.WidgetGroups.DissolveDialog.Confirm"),
                        () =>
                        {
                            DissolveRequested?.Invoke(this, EventArgs.Empty);
                            return Task.CompletedTask;
                        })
                    {
                        Message = T("Settings.WidgetGroups.DissolveDialog.Description"),
                        MessageGlyph = "\uE946",
                        CancelText = T("Common.Cancel"),
                        CancelFirst = true
                    });
            // Same wiring as the members menu: the picker session stays open
            // until this confirmation closes.
            _openFlyout = confirmation;
            confirmation.Opened += MembersFlyout_Opened;
            confirmation.Closed += MembersFlyout_Closed;
            confirmation.ShowAt(_lastPickerAnchor!);
        }
        catch (Exception ex)
        {
            // ShowAt can throw after the picker session was held across the
            // flyout transition (e.g. a torn-down XamlRoot during window
            // closing); a failed show never raises Closed, so the session
            // must be released here.
            _openFlyout = null;
            _pickerOpen = false;
            _isSelectorPressed = false;
            _wheelAccumulator = 0;
            UpdateInteractionChrome();
            PickerClosed?.Invoke(this, EventArgs.Empty);
            App.Log($"[WidgetGroup] Dissolve confirmation show failed: {ex}");
        }
    }

    private void ClosePicker()
    {
        _openFlyout?.Hide();
        _openFlyout = null;
        _pickerOpen = false;
        _isSelectorPressed = false;
        UpdateInteractionChrome();
    }

    private void SelectorButton_Click(object sender, RoutedEventArgs e)
    {
        if (DateTimeOffset.UtcNow <= _suppressGroupTitleClickUntil)
        {
            return;
        }

        OpenPicker(SelectorButton);
    }

    private static IdentitySnapshot? ResolveActiveIdentity(
        WidgetGroupPresentation? presentation)
    {
        if (presentation is null || presentation.Members.Count == 0)
        {
            return null;
        }

        int activeIndex = FindMemberIndex(
            presentation.Members,
            presentation.ActiveMemberId);
        if (activeIndex < 0)
        {
            activeIndex = FindActiveFlagIndex(presentation.Members);
        }
        if (activeIndex < 0)
        {
            activeIndex = 0;
        }

        WidgetGroupMemberPresentation active =
            presentation.Members[activeIndex];
        return new IdentitySnapshot(
            active.WidgetId,
            active.Name,
            active.Glyph,
            active.IconKind,
            activeIndex,
            presentation.Members.Count,
            active.CustomTitleIconEmoji,
            active.CustomTitleIconImagePath);
    }

    private static int FindActiveFlagIndex(
        IReadOnlyList<WidgetGroupMemberPresentation> members)
    {
        for (int index = 0; index < members.Count; index++)
        {
            if (members[index].IsActive)
            {
                return index;
            }
        }

        return -1;
    }

    private static int FindMemberIndex(
        IReadOnlyList<WidgetGroupMemberPresentation> members,
        string widgetId)
    {
        for (int index = 0; index < members.Count; index++)
        {
            if (string.Equals(
                    members[index].WidgetId,
                    widgetId,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static void SetIdentity(
        WidgetTitleIcon icon,
        TextBlock title,
        IdentitySnapshot? identity)
    {
        icon.Glyph = identity?.Glyph ?? string.Empty;
        icon.IconKind = identity?.IconKind ??
            WidgetTitleIconKindNames.Default;
        icon.CustomEmoji = identity?.CustomTitleIconEmoji ?? string.Empty;
        icon.CustomImageSource = WidgetTitleIconImageSourceFactory.TryCreate(
            identity?.CustomTitleIconImagePath);
        icon.LabelText = identity?.Name ?? string.Empty;
        title.Text = identity?.Name ?? string.Empty;
    }

    private static string T(string key)
    {
        return App.Current?.LocalizationService.T(key) ??
               LocalizationService.DefaultText(key);
    }

    private sealed record IdentitySnapshot(
        string WidgetId,
        string Name,
        string Glyph,
        string IconKind,
        int Index,
        int Count,
        string CustomTitleIconEmoji = "",
        string? CustomTitleIconImagePath = null);
}
