using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls;

public enum FileItemSurfaceMode
{
    Icon,
    List
}

public sealed class FileItemSurfaceVisualStateChangedEventArgs(
    FileItemSurfaceVisualState state) : EventArgs
{
    public FileItemSurfaceVisualState State { get; } = state;
}

public sealed partial class FileItemSurface : UserControl, INotifyPropertyChanged
{
    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.Register(
            nameof(Mode),
            typeof(FileItemSurfaceMode),
            typeof(FileItemSurface),
            new PropertyMetadata(FileItemSurfaceMode.Icon, OnPresentationPropertyChanged));

    public static readonly DependencyProperty LayoutContextProperty =
        DependencyProperty.Register(
            nameof(LayoutContext),
            typeof(WidgetViewModel),
            typeof(FileItemSurface),
            new PropertyMetadata(null, OnPresentationPropertyChanged));

    public static readonly DependencyProperty UseStackChildIndentProperty =
        DependencyProperty.Register(
            nameof(UseStackChildIndent),
            typeof(bool),
            typeof(FileItemSurface),
            new PropertyMetadata(false, OnPresentationPropertyChanged));

    public static readonly DependencyProperty ListItemTextMaxWidthProperty =
        DependencyProperty.Register(
            nameof(ListItemTextMaxWidth),
            typeof(double),
            typeof(FileItemSurface),
            new PropertyMetadata(double.PositiveInfinity));

    private FileItemSurfaceVisualState _visualState = FileItemSurfaceVisualState.Normal;
    private FileItemPointerFeedback _pointerFeedback;
    private FileTransferPathState _transferState = FileTransferPathState.None;
    private string _transferStatusText = string.Empty;
    private bool _isOpening;
    private string _openingStatusText = string.Empty;
    private ToolTip? _lazyToolTip;
    private TextBlock? _activityToolTipText;
    private TextBlock? _pathToolTipText;
    private readonly PointerEventHandler _surfaceBorderPointerMovedHandler;
    private bool _isPointerMovedHandlerAttached;
    private bool _usingOpenCursor;

    public FileItemSurface()
    {
        InitializeComponent();
        ApplyLayoutMetrics();
        DataContextChanged += FileItemSurface_DataContextChanged;
        _surfaceBorderPointerMovedHandler = new PointerEventHandler(SurfaceBorder_PointerMoved);
        AttachPointerMovedHandler();
    }

    private void AttachPointerMovedHandler()
    {
        if (_isPointerMovedHandlerAttached)
        {
            return;
        }

        // PointerEntered alone is not a reliable recovery signal during
        // initial layout or container reuse. Observe movement even when a
        // child handles it, without consuming input or taking pointer capture.
        SurfaceBorder.AddHandler(
            UIElement.PointerMovedEvent,
            _surfaceBorderPointerMovedHandler,
            handledEventsToo: true);
        _isPointerMovedHandlerAttached = true;
    }

    private void DetachPointerMovedHandler()
    {
        if (!_isPointerMovedHandlerAttached)
        {
            return;
        }

        SurfaceBorder.RemoveHandler(
            UIElement.PointerMovedEvent,
            _surfaceBorderPointerMovedHandler);
        _isPointerMovedHandlerAttached = false;
    }

    public event EventHandler<FileItemSurfaceVisualStateChangedEventArgs>? VisualStateChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public FileItemSurfaceMode Mode
    {
        get => (FileItemSurfaceMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public WidgetViewModel? LayoutContext
    {
        get => (WidgetViewModel?)GetValue(LayoutContextProperty);
        set => SetValue(LayoutContextProperty, value);
    }

    public bool UseStackChildIndent
    {
        get => (bool)GetValue(UseStackChildIndentProperty);
        set => SetValue(UseStackChildIndentProperty, value);
    }

    public double ListItemTextMaxWidth
    {
        get => (double)GetValue(ListItemTextMaxWidthProperty);
        set => SetValue(ListItemTextMaxWidthProperty, value);
    }

    private readonly record struct Presentation(
        FileItemSurfaceMode Mode, FrameworkElement Root, FrameworkElement Icon,
        TextBlock Label, FrameworkElement? TextHost);

    private Presentation? _presentation;
    private bool _presentationBound;
    private Thickness _appliedMargin;
    private Thickness _appliedPadding;

    public HorizontalAlignment SurfaceHorizontalAlignment =>
        // Both layouts stretch so the interactive surface - hover, selection,
        // drop feedback - covers the full row in list mode (Explorer-style
        // full-row select) and the full tile in icon mode. The list content
        // itself stays left-aligned inside the stretched border.
        HorizontalAlignment.Stretch;

    internal bool IsListMode => Mode == FileItemSurfaceMode.List;

    internal Image? DragArtwork => _presentation?.Icon is Grid { Children.Count: > 0 } host
        ? host.Children[0] as Image : null;

    /// <summary>Edge slack so the zone stays clickable on thin rows.</summary>
    private const double PrimaryContentZoneInflation = 4;

    /// <summary>
    /// Whether a point in this surface's coordinates lands on the list row's
    /// primary content — the icon plus the name/detail block. Explorer
    /// semantics: only this zone right-clicks into the item's menu; the
    /// stretched remainder of the row is blank surface for the content-area
    /// menu. Missing zone elements (template drift) fall back to the
    /// legacy whole-row behavior instead of eating clicks.
    /// </summary>
    internal bool IsPointWithinListPrimaryContent(
        Windows.Foundation.Point point) => NativePrimaryZone()?.Contains(point) ?? true;

    internal Windows.Foundation.Rect? NativePrimaryZone()
    {
        // Details columns belong to the file. Plain list rows retain Explorer's
        // background hit zone to the right of the name.
        if (LayoutContext?.DisplayMode == ExplorerView.Details)
        {
            return null;
        }
        if (_presentation is not { Mode: FileItemSurfaceMode.List, Icon: { } iconHost, TextHost: { } textHost })
        {
            return null;
        }

        return FileItemSelectionGeometry.BuildPrimaryContentZone(
                BoundsRelativeToRoot(iconHost),
                BoundsRelativeToRoot(textHost),
                PrimaryContentZoneInflation);

        Windows.Foundation.Rect BoundsRelativeToRoot(FrameworkElement element) =>
            element.TransformToVisual(this)
                .TransformBounds(new Windows.Foundation.Rect(
                    0,
                    0,
                    element.ActualWidth,
                    element.ActualHeight));
    }

    public double SurfaceMaxWidth => double.PositiveInfinity;

    public Thickness SurfaceMargin
    {
        get
        {
            if (Mode == FileItemSurfaceMode.Icon)
            {
                // Match the Windows desktop selection footprint: occupy the
                // full icon column while retaining a narrow visual gutter.
                // Height remains content-driven so hidden, one-line, and
                // two-line labels keep their natural vertical spacing.
                return new Thickness(1, 0, 1, 0);
            }

            if (LayoutContext is null)
            {
                return new Thickness(0);
            }

            Thickness margin = LayoutContext.ListItemMargin;
            return UseStackChildIndent &&
                DataContext is WidgetItem { IsStackChild: true }
                ? new Thickness(
                    margin.Left + 18,
                    margin.Top,
                    margin.Right,
                    margin.Bottom)
                : margin;
        }
    }

    public Thickness SurfacePadding =>
        LayoutContext is null
            ? new Thickness(0)
            : Mode == FileItemSurfaceMode.List
                ? LayoutContext.ListItemPadding
                : LayoutContext.IconTilePadding;

    public FileItemSurfaceVisualState VisualState => _visualState;

    public FileTransferPathState TransferState => _transferState;

    public bool IsTransferActive => _transferState.IsActive;

    public Visibility TransferBadgeVisibility =>
        IsTransferActive ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TransferStatusVisibility =>
        string.IsNullOrWhiteSpace(_transferStatusText)
            ? Visibility.Collapsed
            : Visibility.Visible;

    public string TransferStatusText => _transferStatusText;

    /// <summary>
    /// Whether Windows Shell is currently handling an open request for this
    /// item. It shares the existing compact activity badge with transfers so
    /// opening a file does not add another visual tree per item.
    /// </summary>
    public bool IsOpening => _isOpening;

    public bool IsActivityActive => IsTransferActive || IsOpening;

    public Visibility ActivityBadgeVisibility =>
        IsActivityActive ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ActivityStatusVisibility =>
        string.IsNullOrWhiteSpace(ActivityStatusText)
            ? Visibility.Collapsed
            : Visibility.Visible;

    public string ActivityStatusText =>
        IsTransferActive ? _transferStatusText : _openingStatusText;

    // PathTooltipVisibility is derived from LayoutContext.ShowFileItemPathTooltips.
    public Visibility PathTooltipVisibility =>
        LayoutContext?.ShowFileItemPathTooltips == true
            ? Visibility.Visible
            : Visibility.Collapsed;

    public bool ToolTipEnabled =>
        ActivityStatusVisibility == Visibility.Visible ||
        PathTooltipVisibility == Visibility.Visible;

    public Border InteractiveBorder => SurfaceBorder;

    /// <summary>
    /// The icon glyph host of the active layout. Application-shortcut launch
    /// hit-testing scopes to this element, so only the icon - not the label
    /// or the tile padding around it - claims a launch drop.
    /// </summary>
    internal FrameworkElement? IconHitTestElement => _presentation?.Icon;

    public TextBlock ItemNameText => EnsurePresentation().Label;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        EnsurePresentation();
        return base.MeasureOverride(availableSize);
    }

    // Only one subtree is ever attached. ProcessBindings binds layout
    // properties to the owner, leaving the inherited file DataContext intact.
    // This also works on AOT when a nested root x:Load isn't materialized.
    private Presentation EnsurePresentation()
    {
        if (_presentation is { } current)
        {
            if (current.Mode == Mode)
            {
                if (!_presentationBound) BindPresentation(current.Root);
                return current;
            }
            SuspendPresentation();
            SurfaceBorder.Child = null;
            _presentation = null;
        }

        bool list = Mode == FileItemSurfaceMode.List;
        var template = (DataTemplate)Resources[list ? "ListItemLayoutTemplate" : "IconItemLayoutTemplate"];
        var root = (FrameworkElement)template.LoadContent();
        var next = new Presentation(Mode, root,
            (FrameworkElement)root.FindName(list ? "ListItemIconHost" : "IconItemIconHost"),
            (TextBlock)root.FindName(list ? "ListItemNameText" : "IconItemNameText"),
            list ? (FrameworkElement)root.FindName("ListItemTextHost") : null);
        _presentation = next;
        BindPresentation(root);
        SurfaceBorder.Child = root;
        return next;
    }

    private void BindPresentation(FrameworkElement root)
    {
        var bindings = Microsoft.UI.Xaml.Markup.XamlBindingHelper.GetDataTemplateComponent(root)
            ?? throw new InvalidOperationException("Missing file presentation bindings");
        _presentationBound = true;
        bindings.ProcessBindings(this, 0, 0, out _);
    }

    // LoadContent creates an inner template outside WinUI's item recycler.
    // Pair its generated callbacks and LayoutContext subscription explicitly.
    // Keep the subtree for the next realization.
    private void SuspendPresentation()
    {
        if (!_presentationBound || _presentation is not { } current) return;
        _presentationBound = false;
        Microsoft.UI.Xaml.Markup.XamlBindingHelper.GetDataTemplateComponent(current.Root)?.Recycle();
    }

    private void ApplyLayoutMetrics()
    {
        // The border already stretches and has no MaxWidth constraint.
        // Avoid invalidating measure when only the file identity changed.
        var margin = SurfaceMargin;
        var padding = SurfacePadding;
        if (!_appliedMargin.Equals(margin)) SurfaceBorder.Margin = _appliedMargin = margin;
        if (!_appliedPadding.Equals(padding)) SurfaceBorder.Padding = _appliedPadding = padding;
    }

    private void SyncSurfaceToolTip(bool materializeIfNeeded)
    {
        if (!ToolTipEnabled)
        {
            ClearAttachedSurfaceToolTip();
            return;
        }

        if (_lazyToolTip is null)
        {
            if (!materializeIfNeeded)
            {
                return;
            }

            _activityToolTipText = new TextBlock
            {
                FontWeight = FontWeights.SemiBold
            };
            _pathToolTipText = new TextBlock
            {
                MaxWidth = 360,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.Wrap
            };
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(_activityToolTipText);
            panel.Children.Add(_pathToolTipText);
            _lazyToolTip = new ToolTip
            {
                Content = panel
            };
        }

        string fullPath = (DataContext as WidgetItem)?.FullPath ?? string.Empty;
        _activityToolTipText!.Text = ActivityStatusText;
        _activityToolTipText.Visibility = ActivityStatusVisibility;
        _pathToolTipText!.Text = fullPath;
        _pathToolTipText.Visibility = string.IsNullOrWhiteSpace(fullPath)
            ? Visibility.Collapsed
            : PathTooltipVisibility;

        bool hasVisibleContent =
            _activityToolTipText.Visibility == Visibility.Visible ||
            _pathToolTipText.Visibility == Visibility.Visible;
        _lazyToolTip.IsEnabled = hasVisibleContent;
        ToolTipService.SetToolTip(
            SurfaceBorder,
            hasVisibleContent ? _lazyToolTip : null);
    }

    private void ClearAttachedSurfaceToolTip()
    {
        if (_lazyToolTip is null) return;
        _lazyToolTip.IsEnabled = false;
        ToolTipService.SetToolTip(SurfaceBorder, null);
        _pathToolTipText!.Text = string.Empty;
        _activityToolTipText!.Text = string.Empty;
    }

    private void FileIcon_ImageFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image { DataContext: WidgetItem item, Source: { } failed } image ||
            !ReferenceEquals(item.Icon, failed) || LayoutContext is not { } viewModel) return;

        // Do not change a binding while WinUI is applying its source. The row may
        // already have been recycled by the time the dispatcher reaches us.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(image.DataContext, item) && ReferenceEquals(item.Icon, failed) &&
                ReferenceEquals(LayoutContext, viewModel)) viewModel.OnFileIconFailed(item);
        });
    }

    internal void SetTransferState(
        FileTransferPathState state,
        string? statusText)
    {
        string normalizedStatus = statusText ?? string.Empty;
        if (_transferState == state &&
            string.Equals(
                _transferStatusText,
                normalizedStatus,
                StringComparison.Ordinal))
        {
            return;
        }

        _transferState = state;
        _transferStatusText = normalizedStatus;
        OnPropertyChanged(nameof(TransferState));
        OnPropertyChanged(nameof(IsTransferActive));
        OnPropertyChanged(nameof(TransferBadgeVisibility));
        OnPropertyChanged(nameof(TransferStatusVisibility));
        OnPropertyChanged(nameof(TransferStatusText));
        UpdateActivityPresentation();
    }

    internal void SetOpeningState(
        bool isOpening,
        string? statusText)
    {
        string normalizedStatus = statusText ?? string.Empty;
        if (_isOpening == isOpening &&
            string.Equals(
                _openingStatusText,
                normalizedStatus,
                StringComparison.Ordinal))
        {
            return;
        }

        _isOpening = isOpening;
        _openingStatusText = normalizedStatus;
        OnPropertyChanged(nameof(IsOpening));
        UpdateActivityPresentation();
    }

    internal void ClearPointerFeedbackForHandoff() =>
        SetVisualState(_pointerFeedback.OnInputHandedOff());

    private void UpdateActivityPresentation()
    {
        AutomationProperties.SetItemStatus(
            SurfaceBorder,
            ActivityStatusText);
        OnPropertyChanged(nameof(IsActivityActive));
        OnPropertyChanged(nameof(ActivityBadgeVisibility));
        OnPropertyChanged(nameof(ActivityStatusVisibility));
        OnPropertyChanged(nameof(ActivityStatusText));
        OnPropertyChanged(nameof(ToolTipEnabled));
        SyncSurfaceToolTip(materializeIfNeeded: false);
    }

    public static Border? TryGetInteractiveBorder(object? source)
    {
        return source switch
        {
            FileItemSurface surface => surface.InteractiveBorder,
            Border border => border,
            _ => null
        };
    }

    public static FileItemSurface? FindOwner(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is FileItemSurface surface)
            {
                return surface;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static void OnPresentationPropertyChanged(
        DependencyObject sender,
        DependencyPropertyChangedEventArgs args)
    {
        if (sender is FileItemSurface surface)
        {
            if (args.Property == ModeProperty && surface._presentation is not null)
                surface.EnsurePresentation();
            surface.NotifyPresentationChanged();
        }
    }

    internal static bool ShouldNotifyPresentationForLayoutProperty(string? propertyName) =>
        string.IsNullOrEmpty(propertyName) ||
        propertyName is nameof(WidgetViewModel.ListItemMargin)
            or nameof(WidgetViewModel.ListItemPadding)
            or nameof(WidgetViewModel.IconTilePadding)
            or nameof(WidgetViewModel.ShowFileItemPathTooltips);

    internal void RefreshLayoutMetrics() => NotifyPresentationChanged();

    private void FileItemSurface_DataContextChanged(
        FrameworkElement sender,
        DataContextChangedEventArgs args)
    {
        // ListView virtualization can reuse a loaded surface for a different
        // item without raising Loaded again. Reset pointer state and ask the
        // host to reapply all item-dependent styling, especially cut opacity.
        _pointerFeedback.ResetForReuse();
        SetOpenCursor(false);
        _visualState = FileItemSurfaceVisualState.Normal;
        SetOpeningState(false, string.Empty);
        SetTransferState(FileTransferPathState.None, string.Empty);
        ClearAttachedSurfaceToolTip();
        // Initial styling belongs to ItemSurface_Loaded. Only a live
        // recycled row needs its state reapplied before a second Loaded.
        if (IsLoaded)
        {
            VisualStateChanged?.Invoke(
                this,
                new FileItemSurfaceVisualStateChangedEventArgs(_visualState));
            OnPropertyChanged(nameof(VisualState));
        }
        if (IsListMode) ApplyLayoutMetrics();
    }

    private void NotifyPresentationChanged()
    {
        ApplyLayoutMetrics();
        OnPropertyChanged(nameof(PathTooltipVisibility));
        OnPropertyChanged(nameof(ToolTipEnabled));
        SyncSurfaceToolTip(materializeIfNeeded: false);
    }

    private void SurfaceBorder_Loaded(object sender, RoutedEventArgs e)
    {
        if (!SurfaceBorder.IsLoaded)
        {
            return;
        }

        EnsurePresentation();
        AttachPointerMovedHandler();
        ClearAttachedSurfaceToolTip();
        _pointerFeedback.ResetForReuse();
        SetVisualState(FileItemSurfaceVisualState.Normal);
    }

    private void SurfaceBorder_Unloaded(object sender, RoutedEventArgs e)
    {
        if (SurfaceBorder.IsLoaded)
        {
            return;
        }

        PrepareForContainerDetach();
    }

    internal void PrepareForContainerDetach()
    {
        SuspendPresentation();
        DetachPointerMovedHandler();
        ClearAttachedSurfaceToolTip();
        SetOpeningState(false, string.Empty);
        _pointerFeedback.ResetForReuse();
        SetVisualState(FileItemSurfaceVisualState.Normal);
    }

    internal void SetNativeHover(bool value)
    {
        if (value) SyncSurfaceToolTip(materializeIfNeeded: true);
        SetVisualState(value ? _pointerFeedback.OnPointerEntered() : FileItemSurfaceVisualState.Normal);
    }

    private void SurfaceBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SyncSurfaceToolTip(materializeIfNeeded: true);
        ObservePointerPosition(e);
        SetVisualState(_pointerFeedback.OnPointerEntered());
        UpdateOpenCursor(e);
    }

    private void SurfaceBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        SetVisualState(FileItemSurfaceVisualState.Normal);
    }

    private void SurfaceBorder_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(SurfaceBorder);
        if (point.Position.X < 0 || point.Position.Y < 0 ||
            point.Position.X > SurfaceBorder.ActualWidth ||
            point.Position.Y > SurfaceBorder.ActualHeight)
        {
            return;
        }

        SetVisualState(_pointerFeedback.OnPointerMoved(
            _visualState,
            point.IsInContact,
            point.Position.X,
            point.Position.Y));
        UpdateOpenCursor(e);
    }

    private void UpdateOpenCursor(PointerRoutedEventArgs e)
    {
        if (LayoutContext?.OpensFilesWithSingleClick != true || _visualState != FileItemSurfaceVisualState.Hover ||
            DataContext is not WidgetItem or WidgetStackItem || IsActivityActive)
        {
            SetOpenCursor(false);
            return;
        }
        var point = e.GetCurrentPoint(this);
        const Windows.System.VirtualKeyModifiers select =
            Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift;
        SetOpenCursor(FileItemPointerFeedback.ShowsOpenCursor(true,
            !IsListMode || IsPointWithinListPrimaryContent(point.Position),
            (e.KeyModifiers & select) != 0, point.IsInContact));
    }

    private void SetOpenCursor(bool enabled)
    {
        if (enabled == _usingOpenCursor) return;
        UiElementCursorHelper.SetCursor(SurfaceBorder, enabled
            ? Microsoft.UI.Input.InputSystemCursorShape.Hand : Microsoft.UI.Input.InputSystemCursorShape.Arrow);
        _usingOpenCursor = enabled;
    }

    private void SurfaceBorder_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ObservePointerPosition(e);
        SetVisualState(_pointerFeedback.OnPointerPressed());
    }

    private void SurfaceBorder_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        Windows.Foundation.Point point = ObservePointerPosition(e);
        bool inside =
            point.X >= 0 &&
            point.Y >= 0 &&
            point.X <= SurfaceBorder.ActualWidth &&
            point.Y <= SurfaceBorder.ActualHeight;
        SetVisualState(_pointerFeedback.OnPointerReleased(inside));
        UpdateOpenCursor(e);
    }

    private void SurfaceBorder_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        SetVisualState(FileItemSurfaceVisualState.Normal);
    }

    private Windows.Foundation.Point ObservePointerPosition(PointerRoutedEventArgs e)
    {
        Windows.Foundation.Point point = e.GetCurrentPoint(SurfaceBorder).Position;
        _pointerFeedback.RecordPointerPosition(point.X, point.Y);
        return point;
    }

    private void SetVisualState(FileItemSurfaceVisualState state)
    {
        if (state != FileItemSurfaceVisualState.Hover) SetOpenCursor(false);
        if (_visualState == state)
        {
            return;
        }

        _visualState = state;
        VisualStateChanged?.Invoke(
            this,
            new FileItemSurfaceVisualStateChangedEventArgs(state));
        OnPropertyChanged(nameof(VisualState));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
