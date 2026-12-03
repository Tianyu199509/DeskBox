using System.Diagnostics;
using System.Numerics;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace DeskBox.Views;

internal readonly record struct WidgetDetachPreviewAppearance(
    string Caption,
    double CornerRadius,
    bool IsDark,
    Color AccentColor,
    Color? CustomBackgroundColor,
    double BorderThickness,
    Color BorderColor,
    string MemberTitle = "",
    string MemberGlyph = "\uE8A5",
    string MemberIconKind = WidgetTitleIconKindNames.Default,
    string MemberIconMode = WidgetTitleIconModeNames.Color,
    string MemberCustomEmoji = "",
    FlowDirection FlowDirection = FlowDirection.LeftToRight)
{
    public static WidgetDetachPreviewAppearance CreateDefault(
        string caption,
        double cornerRadius)
    {
        bool isDark = NeutralInteractionBrush.IsDarkTheme(null);
        Color accent = AccentColorHelper.DefaultAccentColor;
        Color tone = NeutralInteractionBrush.Line(null);
        return new WidgetDetachPreviewAppearance(
            caption,
            cornerRadius,
            isDark,
            accent,
            CustomBackgroundColor: null,
            BorderThickness: 1.0,
            BorderColor: Color.FromArgb(0x68, tone.R, tone.G, tone.B));
    }
}

/// <summary>
/// A click-through, non-activating placement silhouette used while a member is
/// dragged out of a widget group. Draws a lightweight translucent landing frame
/// with a simulated member header strip and a centered 8 DIP Fluent flyout chip,
/// avoiding live Mica/Acrylic backdrop controllers so cross-thread native
/// positioning stays silky-smooth while OLE or pointer capture drives the drag.
/// </summary>
internal sealed class WidgetDetachPlacementPreviewWindow : IDisposable
{
    private const byte TrackingOpacity = 255;
    private const byte CommittedOpacity = 255;
    private const int SurfaceRevealMilliseconds = 150;
    private const int SurfaceExitMilliseconds = 150;
    private const double MorphExpandDurationMilliseconds = 210.0;
    private const double MorphCollapseDurationMilliseconds = 165.0;
    private const float SurfaceHiddenScale = 0.96f;

    private readonly object _mailboxGate = new();
    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hWnd;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Grid _surfaceRoot;
    private readonly ScalarTransition _surfaceOpacityTransition;
    private readonly Vector3Transition _surfaceScaleTransition;
    private readonly Border _surfaceBorder;
    private readonly RowDefinition _headerRowDefinition;
    private readonly Grid _headerRow;
    private readonly Border _headerDivider;
    private readonly WidgetTitleIcon _memberIcon;
    private readonly TextBlock _memberTitleTextBlock;
    private readonly Border _badgeBorder;
    private readonly FontIcon _badgeIcon;
    private readonly TextBlock _captionTextBlock;
    private readonly SolidTintSystemBackdrop _transparentBackdrop;
    private readonly Stopwatch _morphClock = Stopwatch.StartNew();
    private RectInt32 _lastBounds;
    private RectInt32 _pendingBounds;
    private bool _pendingVisible;
    private bool _hasPendingUpdate;
    private bool _drainQueued;
    private byte _opacity = TrackingOpacity;
    private bool _hasBounds;
    private bool _visible;
    private bool _isExitFadeActive;
    private bool _closed;
    private int _visibilityGeneration;
    private DispatcherQueueTimer? _exitTimer;

    private Color _expandedBasePlate;
    private byte _expandedSurfaceAlpha = 0xC8;
    private byte _capsuleSurfaceAlpha = 0xF5;
    private byte _expandedHeaderAlpha = 0x48;
    private double _expandedCornerRadius = 16.0;
    private bool _hasMemberTitle;

    private bool _morphModeActive;
    private bool _morphRenderingHooked;
    private double _morphProgress;
    private double _morphFrom;
    private double _morphTarget;
    private double _morphStartMs;
    private double _morphDurationMs;
    private RectInt32 _morphExpandedBounds;
    private RectInt32 _morphCapsuleBounds;
    private double _morphCapsuleCornerRadius;
    private double _morphDpiScale = 1.0;
    private SizeInt32 _morphEnvelopeSize;
    private Action? _onCollapsedToCapsule;

    public WidgetDetachPlacementPreviewWindow(
        WidgetDetachPreviewAppearance appearance)
    {
        double surfaceRadius = Math.Clamp(appearance.CornerRadius, 0, 32);
        var innerLayout = new Grid();
        _headerRowDefinition = new RowDefinition { Height = new GridLength(38) };
        innerLayout.RowDefinitions.Add(_headerRowDefinition);
        innerLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _memberIcon = new WidgetTitleIcon
        {
            IconSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        _memberTitleTextBlock = new TextBlock
        {
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        WidgetTextShadow.SetCast(_memberTitleTextBlock, false);

        var headerIdentity = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(14, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        headerIdentity.Children.Add(_memberIcon);
        headerIdentity.Children.Add(_memberTitleTextBlock);

        _headerDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Bottom
        };

        _headerRow = new Grid();
        _headerRow.Children.Add(headerIdentity);
        _headerRow.Children.Add(_headerDivider);
        Grid.SetRow(_headerRow, 0);

        _badgeIcon = new FontIcon
        {
            Glyph = "\uE8A7",
            Width = 16,
            Height = 16,
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _captionTextBlock = new TextBlock
        {
            Text = appearance.Caption,
            MaxWidth = 240,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        WidgetTextShadow.SetCast(_captionTextBlock, false);
        var badgeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        badgeRow.Children.Add(_badgeIcon);
        badgeRow.Children.Add(_captionTextBlock);

        _badgeBorder = new Border
        {
            MinHeight = 34,
            Margin = new Thickness(12),
            Padding = new Thickness(12, 7, 14, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = badgeRow
        };
        Grid.SetRow(_badgeBorder, 1);

        innerLayout.Children.Add(_headerRow);
        innerLayout.Children.Add(_badgeBorder);

        _surfaceBorder = new Border
        {
            CornerRadius = new CornerRadius(surfaceRadius),
            IsHitTestVisible = false,
            Child = innerLayout
        };

        var root = new Grid();
        root.Children.Add(_surfaceBorder);
        // The silhouette fades and settles in/out (composition-driven implicit
        // transitions) so it cross-fades with the lifted tab when the pointer
        // leaves the group window, and with the real widget after a commit.
        _surfaceOpacityTransition = new ScalarTransition
        {
            Duration = TimeSpan.FromMilliseconds(SurfaceRevealMilliseconds)
        };
        _surfaceScaleTransition = new Vector3Transition
        {
            Duration = TimeSpan.FromMilliseconds(SurfaceRevealMilliseconds + 30)
        };
        root.Opacity = 0;
        root.Scale = new Vector3(SurfaceHiddenScale, SurfaceHiddenScale, 1);
        root.SizeChanged += (_, args) => root.CenterPoint = new Vector3(
            (float)(args.NewSize.Width / 2),
            (float)(args.NewSize.Height / 2),
            0);
        _surfaceRoot = root;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _window = new Window
        {
            Title = "DeskBox Detach Preview",
            Content = root
        };

        _hWnd = WindowNative.GetWindowHandle(_window);
        Microsoft.UI.WindowId windowId =
            Win32Interop.GetWindowIdFromWindow(_hWnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        WindowShellState.TryHideFromSwitchers(_appWindow);
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);

        int extendedStyle = Win32Helper.GetWindowLong(
            _hWnd,
            Win32Helper.GWL_EXSTYLE);
        // WS_EX_LAYERED is deliberately excluded: mixing LWA_ALPHA with
        // EnableTransparentWindowHost + SolidTintSystemBackdrop(Transparent)
        // breaks DWM per-pixel alpha on Win10 and renders black rectangular
        // corners outside rounded XAML borders. Opacity is applied on
        // _surfaceBorder, and mouse passthrough uses WS_EX_TRANSPARENT across
        // the window tree (matching DesktopToastHudInterop).
        extendedStyle |= Win32Helper.WS_EX_TOOLWINDOW |
                         Win32Helper.WS_EX_NOACTIVATE |
                         Win32Helper.WS_EX_TRANSPARENT |
                         Win32Helper.WS_EX_TOPMOST;
        extendedStyle &= ~Win32Helper.WS_EX_LAYERED;
        _ = Win32Helper.SetWindowLongPtr(
            _hWnd,
            Win32Helper.GWL_EXSTYLE,
            new IntPtr(extendedStyle));
        int style = Win32Helper.GetWindowLong(_hWnd, Win32Helper.GWL_STYLE);
        style &= ~(Win32Helper.WS_CAPTION |
                   Win32Helper.WS_BORDER |
                   Win32Helper.WS_DLGFRAME |
                   Win32Helper.WS_THICKFRAME);
        _ = Win32Helper.SetWindowLong(_hWnd, Win32Helper.GWL_STYLE, style);
        _ = Win32Helper.SetWindowPos(
            _hWnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            Win32Helper.SWP_NOMOVE |
            Win32Helper.SWP_NOSIZE |
            Win32Helper.SWP_NOZORDER |
            Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_FRAMECHANGED);
        DesktopToastHudInterop.SetWindowTreeMousePassthrough(_hWnd, passthrough: true);
        _surfaceBorder.Opacity = TrackingOpacity / 255.0;
        Win32Helper.DisableWindowFrameShadow(_hWnd);
        Win32Helper.EnableTransparentWindowHost(_hWnd);
        _transparentBackdrop = new SolidTintSystemBackdrop(Colors.Transparent);
        _window.SystemBackdrop = _transparentBackdrop;
        ApplyAppearanceOnUiThread(appearance);
    }

    public void BeginTracking(WidgetDetachPreviewAppearance appearance)
    {
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _hasPendingUpdate = false;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            BeginTrackingOnUiThread(appearance);
            return;
        }

        _ = _dispatcherQueue.TryEnqueue(() => BeginTrackingOnUiThread(appearance));
    }

    public void UpdateMorph(
        RectInt32 expandedBounds,
        RectInt32 capsuleBounds,
        double capsuleCornerRadius,
        double dpiScale,
        bool expanded,
        Action? onCollapsedToCapsule = null)
    {
        if (!_dispatcherQueue.HasThreadAccess)
        {
            _ = _dispatcherQueue.TryEnqueue(() => UpdateMorph(
                expandedBounds,
                capsuleBounds,
                capsuleCornerRadius,
                dpiScale,
                expanded,
                onCollapsedToCapsule));
            return;
        }

        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _hasPendingUpdate = false;
        }

        RectInt32 normalizedExpanded = NormalizeBounds(expandedBounds);
        RectInt32 normalizedCapsule = NormalizeBounds(capsuleBounds);
        double safeDpi = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;

        if (!_morphModeActive && !expanded)
        {
            onCollapsedToCapsule?.Invoke();
            return;
        }

        _morphExpandedBounds = normalizedExpanded;
        _morphCapsuleBounds = normalizedCapsule;
        _morphCapsuleCornerRadius = Math.Clamp(capsuleCornerRadius, 0, 32);
        _morphDpiScale = safeDpi;
        _onCollapsedToCapsule = expanded ? null : onCollapsedToCapsule;

        bool animate = WindowsCompatibilityService.ShouldAnimate;
        double nowMs = _morphClock.Elapsed.TotalMilliseconds;
        double targetProgress = expanded ? 1.0 : 0.0;

        if (!_morphModeActive)
        {
            StopExitTimer();
            lock (_mailboxGate)
            {
                _visible = true;
                _isExitFadeActive = false;
                _visibilityGeneration++;
            }

            _surfaceRoot.OpacityTransition = null;
            _surfaceRoot.ScaleTransition = null;
            _surfaceRoot.Opacity = 1;
            _surfaceRoot.Scale = Vector3.One;
            SetOpacityOnUiThread(TrackingOpacity);

            _morphModeActive = true;
            _morphEnvelopeSize = default;
            _morphFrom = 0.0;
            _morphProgress = animate ? 0.0 : 1.0;
            _morphTarget = targetProgress;
            _morphStartMs = nowMs;
            _morphDurationMs = animate ? MorphExpandDurationMilliseconds : 0.0;

            EnsureMorphWindowShownAtInitialBounds();
            ApplyMorphFrame(_morphProgress);
            if (animate)
            {
                HookMorphRendering();
            }

            return;
        }

        if (Math.Abs(_morphTarget - targetProgress) > 0.001)
        {
            _morphFrom = _morphProgress;
            _morphTarget = targetProgress;
            _morphStartMs = nowMs;
            if (!animate)
            {
                _morphDurationMs = 0.0;
                _morphProgress = targetProgress;
            }
            else
            {
                _morphDurationMs = expanded
                    ? Math.Max(70.0, MorphExpandDurationMilliseconds * (1.0 - _morphProgress))
                    : Math.Max(60.0, MorphCollapseDurationMilliseconds * _morphProgress);
                HookMorphRendering();
            }
        }

        ApplyMorphFrame(_morphProgress);
        if (!expanded && _morphProgress <= 0.001)
        {
            FinishMorphCollapseToCapsule();
        }
    }

    private void EnsureMorphWindowShownAtInitialBounds()
    {
        int envW = Math.Max(_morphExpandedBounds.Width, _morphCapsuleBounds.Width);
        int envH = Math.Max(_morphExpandedBounds.Height, _morphCapsuleBounds.Height);
        _morphEnvelopeSize = new SizeInt32(envW, envH);
        _lastBounds = new RectInt32(_morphCapsuleBounds.X, _morphCapsuleBounds.Y, envW, envH);
        _hasBounds = true;

        _ = Win32Helper.SetWindowPos(
            _hWnd,
            Win32Helper.HWND_TOPMOST,
            _morphCapsuleBounds.X,
            _morphCapsuleBounds.Y,
            envW,
            envH,
            Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_SHOWWINDOW);
        DesktopToastHudInterop.SetWindowTreeMousePassthrough(_hWnd, passthrough: true);
    }

    private void HookMorphRendering()
    {
        if (_morphRenderingHooked)
        {
            return;
        }

        _morphRenderingHooked = true;
        CompositionTarget.Rendering += OnMorphRenderingFrame;
    }

    private void UnhookMorphRendering()
    {
        if (!_morphRenderingHooked)
        {
            return;
        }

        _morphRenderingHooked = false;
        CompositionTarget.Rendering -= OnMorphRenderingFrame;
    }

    private void OnMorphRenderingFrame(object? sender, object e)
    {
        bool closed;
        lock (_mailboxGate)
        {
            closed = _closed;
        }

        if (closed || !_morphModeActive)
        {
            UnhookMorphRendering();
            return;
        }

        double nowMs = _morphClock.Elapsed.TotalMilliseconds;
        double elapsed = nowMs - _morphStartMs;
        double next = WidgetGroupTabMotion.Interpolate(
            _morphFrom,
            _morphTarget,
            elapsed,
            _morphDurationMs,
            out bool completed);
        _morphProgress = Math.Clamp(next, 0.0, 1.0);
        ApplyMorphFrame(_morphProgress);

        if (!completed)
        {
            return;
        }

        UnhookMorphRendering();
        if (_morphTarget <= 0.001)
        {
            FinishMorphCollapseToCapsule();
        }
    }

    private void ApplyMorphFrame(double t)
    {
        double clampedT = Math.Clamp(t, 0.0, 1.0);
        double invScale = 1.0 / _morphDpiScale;

        double curX = WidgetGroupTabMotion.Lerp(_morphCapsuleBounds.X, _morphExpandedBounds.X, clampedT);
        double curY = WidgetGroupTabMotion.Lerp(_morphCapsuleBounds.Y, _morphExpandedBounds.Y, clampedT);
        double curPhysicalW = WidgetGroupTabMotion.Lerp(_morphCapsuleBounds.Width, _morphExpandedBounds.Width, clampedT);
        double curPhysicalH = WidgetGroupTabMotion.Lerp(_morphCapsuleBounds.Height, _morphExpandedBounds.Height, clampedT);

        int reqEnvW = Math.Max(_morphExpandedBounds.Width, _morphCapsuleBounds.Width);
        int reqEnvH = Math.Max(_morphExpandedBounds.Height, _morphCapsuleBounds.Height);
        int hwndX = (int)Math.Round(curX);
        int hwndY = (int)Math.Round(curY);
        bool sizeChanged = _morphEnvelopeSize.Width != reqEnvW || _morphEnvelopeSize.Height != reqEnvH;
        if (sizeChanged)
        {
            _morphEnvelopeSize = new SizeInt32(reqEnvW, reqEnvH);
        }

        uint swpFlags = Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOZORDER;
        if (!sizeChanged)
        {
            swpFlags |= Win32Helper.SWP_NOSIZE;
        }

        if (!_hasBounds || _lastBounds.X != hwndX || _lastBounds.Y != hwndY || sizeChanged)
        {
            _lastBounds = new RectInt32(hwndX, hwndY, reqEnvW, reqEnvH);
            _hasBounds = true;
            _ = Win32Helper.SetWindowPos(
                _hWnd,
                IntPtr.Zero,
                hwndX,
                hwndY,
                reqEnvW,
                reqEnvH,
                swpFlags);
        }

        double logicalW = Math.Max(1.0, curPhysicalW * invScale);
        double logicalH = Math.Max(1.0, curPhysicalH * invScale);
        double cornerRadius = Math.Max(0.0, WidgetGroupTabMotion.Lerp(_morphCapsuleCornerRadius, _expandedCornerRadius, clampedT));

        _surfaceBorder.HorizontalAlignment = HorizontalAlignment.Left;
        _surfaceBorder.VerticalAlignment = VerticalAlignment.Top;
        _surfaceBorder.Width = logicalW;
        _surfaceBorder.Height = logicalH;
        _surfaceBorder.CornerRadius = new CornerRadius(cornerRadius);

        byte surfaceAlpha = LerpChannel(_capsuleSurfaceAlpha, _expandedSurfaceAlpha, clampedT);
        _surfaceBorder.Background = SharedBrushCache.GetOrCreate(
            Color.FromArgb(surfaceAlpha, _expandedBasePlate.R, _expandedBasePlate.G, _expandedBasePlate.B));

        double capsuleLogicalH = Math.Clamp(_morphCapsuleBounds.Height * invScale, 24.0, 38.0);
        double headerH = Math.Min(logicalH, WidgetGroupTabMotion.Lerp(capsuleLogicalH, 38.0, clampedT));
        _headerRowDefinition.Height = new GridLength(Math.Max(1.0, headerH));

        byte headerAlpha = LerpChannel(0, _expandedHeaderAlpha, Math.Clamp((clampedT - 0.15) / 0.55, 0.0, 1.0));
        _headerRow.Background = headerAlpha == 0
            ? SharedBrushCache.GetOrCreate(Colors.Transparent)
            : SharedBrushCache.GetOrCreate(
                Color.FromArgb(headerAlpha, _expandedBasePlate.R, _expandedBasePlate.G, _expandedBasePlate.B));

        _headerDivider.Opacity = _hasMemberTitle
            ? Math.Clamp((clampedT - 0.22) / 0.45, 0.0, 1.0)
            : 0.0;

        bool showBadge = clampedT >= 0.28 && logicalH >= 96.0 && logicalW >= 120.0;
        _badgeBorder.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
        _badgeBorder.Opacity = showBadge
            ? Math.Clamp((clampedT - 0.28) / 0.50, 0.0, 1.0)
            : 0.0;
    }

    private void FinishMorphCollapseToCapsule()
    {
        UnhookMorphRendering();
        _morphModeActive = false;
        _morphProgress = 0.0;
        _morphTarget = 0.0;
        _morphFrom = 0.0;

        Action? callback = _onCollapsedToCapsule;
        _onCollapsedToCapsule = null;

        lock (_mailboxGate)
        {
            _visible = false;
            _isExitFadeActive = false;
            _visibilityGeneration++;
        }

        _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
        ResetSurfaceToStretchLayout();
        callback?.Invoke();
    }

    private void ResetSurfaceToStretchLayout()
    {
        _surfaceBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        _surfaceBorder.VerticalAlignment = VerticalAlignment.Stretch;
        _surfaceBorder.Width = double.NaN;
        _surfaceBorder.Height = double.NaN;
        _surfaceBorder.CornerRadius = new CornerRadius(_expandedCornerRadius);
        _surfaceBorder.Background = SharedBrushCache.GetOrCreate(
            Color.FromArgb(_expandedSurfaceAlpha, _expandedBasePlate.R, _expandedBasePlate.G, _expandedBasePlate.B));
        _headerRowDefinition.Height = new GridLength(38);
        _headerRow.Background = SharedBrushCache.GetOrCreate(
            Color.FromArgb(_expandedHeaderAlpha, _expandedBasePlate.R, _expandedBasePlate.G, _expandedBasePlate.B));
        _headerDivider.Opacity = 1.0;
        _badgeBorder.Visibility = Visibility.Visible;
        _badgeBorder.Opacity = 1.0;
    }

    public void Update(RectInt32 bounds, bool visible)
    {
        RectInt32 normalized = NormalizeBounds(bounds);
        bool enqueueDrain;
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _pendingBounds = normalized;
            _pendingVisible = visible;
            _hasPendingUpdate = true;
            enqueueDrain = !_drainQueued;
            if (enqueueDrain)
            {
                _drainQueued = true;
            }
        }

        if (enqueueDrain && !_dispatcherQueue.TryEnqueue(DrainPendingUpdate))
        {
            lock (_mailboxGate)
            {
                _drainQueued = false;
            }
        }
    }

    public void MarkCommitted(RectInt32 bounds)
    {
        RectInt32 normalized = NormalizeBounds(bounds);
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _hasPendingUpdate = false;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            MarkCommittedOnUiThread(normalized);
            return;
        }

        _ = _dispatcherQueue.TryEnqueue(() => MarkCommittedOnUiThread(normalized));
    }

    internal bool IsVisible
    {
        get
        {
            lock (_mailboxGate)
            {
                return !_closed && (_visible || _isExitFadeActive);
            }
        }
    }

    public void Hide()
    {
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _hasPendingUpdate = false;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            HideNoLock();
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(HideNoLock))
        {
            _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
        }
    }

    public void Dispose()
    {
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _hasPendingUpdate = false;
            _visibilityGeneration++;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            DisposeOnUiThread();
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(DisposeOnUiThread))
        {
            _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
        }
    }

    private void BeginTrackingOnUiThread(WidgetDetachPreviewAppearance appearance)
    {
        UnhookMorphRendering();
        _morphModeActive = false;
        _morphProgress = 0.0;
        _morphTarget = 0.0;
        _morphFrom = 0.0;
        _onCollapsedToCapsule = null;

        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            _hasPendingUpdate = false;
            _visibilityGeneration++;
            _visible = false;
            _isExitFadeActive = false;
        }

        StopExitTimer();
        _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
        _surfaceRoot.OpacityTransition = null;
        _surfaceRoot.ScaleTransition = null;
        _surfaceRoot.Opacity = 0;
        _surfaceRoot.Scale = new Vector3(SurfaceHiddenScale, SurfaceHiddenScale, 1);
        ApplyAppearanceOnUiThread(appearance);
        ResetSurfaceToStretchLayout();
        SetOpacityOnUiThread(TrackingOpacity);
        _hasBounds = false;
    }

    private void DrainPendingUpdate()
    {
        RectInt32 bounds;
        bool visible;
        lock (_mailboxGate)
        {
            _drainQueued = false;
            if (_closed || !_hasPendingUpdate)
            {
                return;
            }

            bounds = _pendingBounds;
            visible = _pendingVisible;
            _hasPendingUpdate = false;
        }

        if (!visible)
        {
            _lastBounds = bounds;
            _hasBounds = true;
            HideNoLock();
            return;
        }

        MoveAndShowNoLock(bounds);
    }

    private void MarkCommittedOnUiThread(RectInt32 bounds)
    {
        bool closed;
        lock (_mailboxGate)
        {
            closed = _closed;
        }

        if (closed)
        {
            return;
        }

        UnhookMorphRendering();
        bool wasMorphing = _morphModeActive;
        _morphModeActive = false;
        _onCollapsedToCapsule = null;
        if (wasMorphing)
        {
            ResetSurfaceToStretchLayout();
        }

        SetOpacityOnUiThread(CommittedOpacity);
        MoveAndShowNoLock(bounds);
        if (wasMorphing && _lastBounds.Width > 0 && _lastBounds.Height > 0)
        {
            _ = Win32Helper.SetWindowPos(
                _hWnd,
                IntPtr.Zero,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                Win32Helper.SWP_NOACTIVATE |
                Win32Helper.SWP_NOZORDER);
        }
    }

    private void DisposeOnUiThread()
    {
        UnhookMorphRendering();
        _morphModeActive = false;
        _onCollapsedToCapsule = null;
        lock (_mailboxGate)
        {
            _visible = false;
            _isExitFadeActive = false;
        }

        _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
        StopExitTimer();
        _window.SystemBackdrop = null;
        _transparentBackdrop.Dispose();
        Win32Helper.DisableTransparentWindowHost(_hWnd);
        _window.Close();
    }

    private void MoveAndShowNoLock(RectInt32 bounds)
    {
        bool boundsChanged = !_hasBounds || !AreEqual(_lastBounds, bounds);
        _lastBounds = bounds;
        _hasBounds = true;

        bool wasVisible;
        int generation;
        lock (_mailboxGate)
        {
            if (_closed)
            {
                return;
            }

            wasVisible = _visible;
            if (!wasVisible)
            {
                _visible = true;
                _isExitFadeActive = false;
                generation = ++_visibilityGeneration;
            }
            else
            {
                generation = _visibilityGeneration;
            }
        }

        if (!wasVisible)
        {
            _ = Win32Helper.SetWindowPos(
                _hWnd,
                Win32Helper.HWND_TOPMOST,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                Win32Helper.SWP_NOACTIVATE |
                Win32Helper.SWP_SHOWWINDOW);
            DesktopToastHudInterop.SetWindowTreeMousePassthrough(_hWnd, passthrough: true);
            ApplySurfaceTransitionOnUiThread(visible: true, generation);
            return;
        }

        if (!boundsChanged)
        {
            return;
        }

        // WS_EX_TOPMOST is established on the hidden -> visible transition.
        // Tracking frames only move the silhouette; they must not rebuild the
        // global Z-order or issue another show request on every poll.
        _ = Win32Helper.SetWindowPos(
            _hWnd,
            IntPtr.Zero,
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            Win32Helper.SWP_NOACTIVATE |
            Win32Helper.SWP_NOZORDER);
    }

    private void HideNoLock()
    {
        UnhookMorphRendering();
        _morphModeActive = false;
        _onCollapsedToCapsule = null;
        ResetSurfaceToStretchLayout();

        int generation;
        lock (_mailboxGate)
        {
            if (_closed || (!_visible && !_isExitFadeActive))
            {
                return;
            }

            if (!_visible)
            {
                return;
            }

            // The window stays shown while the surface fades out; the HWND is
            // hidden once the exit transition has finished (unless re-shown).
            _visible = false;
            _isExitFadeActive = true;
            generation = ++_visibilityGeneration;
        }

        ApplySurfaceTransitionOnUiThread(visible: false, generation);
    }

    private void ApplySurfaceTransitionOnUiThread(bool visible, int generation)
    {
        bool animate = WindowsCompatibilityService.ShouldAnimate;
        lock (_mailboxGate)
        {
            if (_closed || generation != _visibilityGeneration)
            {
                return;
            }
        }

        StopExitTimer();
        _surfaceRoot.OpacityTransition = animate ? _surfaceOpacityTransition : null;
        _surfaceRoot.ScaleTransition = animate ? _surfaceScaleTransition : null;
        _surfaceRoot.Opacity = visible ? 1 : 0;
        float scale = visible ? 1f : SurfaceHiddenScale;
        _surfaceRoot.Scale = new Vector3(scale, scale, 1);
        if (visible)
        {
            lock (_mailboxGate)
            {
                _isExitFadeActive = false;
            }

            return;
        }

        if (!animate)
        {
            lock (_mailboxGate)
            {
                _isExitFadeActive = false;
            }

            _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
            return;
        }

        DispatcherQueueTimer timer = _dispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(SurfaceExitMilliseconds + 20);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) =>
        {
            if (!ReferenceEquals(sender, _exitTimer))
            {
                return;
            }

            _exitTimer = null;
            sender.Stop();
            bool shouldHide;
            lock (_mailboxGate)
            {
                _isExitFadeActive = false;
                shouldHide = !_closed && !_visible && generation == _visibilityGeneration;
            }

            if (shouldHide)
            {
                _ = Win32Helper.ShowWindow(_hWnd, Win32Helper.SW_HIDE);
            }
        };
        _exitTimer = timer;
        timer.Start();
    }

    private void StopExitTimer()
    {
        DispatcherQueueTimer? timer = _exitTimer;
        _exitTimer = null;
        timer?.Stop();
        lock (_mailboxGate)
        {
            _isExitFadeActive = false;
        }
    }

    private void SetOpacityOnUiThread(byte opacity)
    {
        if (_opacity == opacity)
        {
            return;
        }

        _surfaceBorder.Opacity = opacity / 255.0;
        _opacity = opacity;
    }

    private void ApplyAppearanceOnUiThread(WidgetDetachPreviewAppearance appearance)
    {
        Color tone = ResolveNeutralTone();
        double surfaceRadius = Math.Clamp(appearance.CornerRadius, 0, 32);
        Win32Helper.SetWindowTheme(_hWnd, appearance.IsDark);
        _surfaceRoot.FlowDirection = appearance.FlowDirection;
        if (_window.Content is FrameworkElement rootElement)
        {
            rootElement.FlowDirection = appearance.FlowDirection;
            rootElement.RequestedTheme = appearance.IsDark
                ? ElementTheme.Dark
                : ElementTheme.Light;
        }

        bool highContrast = WindowsCompatibilityService.IsHighContrast;
        Color hcBg = highContrast
            ? WindowsCompatibilityService.ResolveHighContrastBackgroundColor(appearance.IsDark)
            : default;
        Color hcFg = highContrast
            ? WindowsCompatibilityService.ResolveHighContrastForegroundColor(appearance.IsDark)
            : default;

        // Solid translucent landing frame (~80% alpha) so the detached widget
        // preview reads as a crisp card rather than an overly faint ghost.
        Color basePlate = highContrast
            ? hcBg
            : appearance.CustomBackgroundColor ??
              (appearance.IsDark
                  ? Color.FromArgb(0xFF, 28, 30, 36)
                  : Color.FromArgb(0xFF, 246, 248, 252));
        byte surfaceAlpha = highContrast
            ? (byte)0xF0
            : appearance.IsDark ? (byte)0xC8 : (byte)0xD4;
        byte headerAlpha = highContrast
            ? (byte)0xFF
            : appearance.IsDark ? (byte)0x48 : (byte)0x32;
        _expandedBasePlate = basePlate;
        _expandedSurfaceAlpha = surfaceAlpha;
        _capsuleSurfaceAlpha = highContrast
            ? (byte)0xF0
            : appearance.IsDark ? (byte)0xF5 : (byte)0xF7;
        _expandedHeaderAlpha = headerAlpha;
        _expandedCornerRadius = surfaceRadius;

        _surfaceBorder.Background = SharedBrushCache.GetOrCreate(
            Color.FromArgb(surfaceAlpha, basePlate.R, basePlate.G, basePlate.B));

        _headerRow.Background = SharedBrushCache.GetOrCreate(
            Color.FromArgb(
                headerAlpha,
                basePlate.R,
                basePlate.G,
                basePlate.B));
        _headerDivider.Background = SharedBrushCache.GetOrCreate(
            highContrast
                ? Color.FromArgb(0xFF, hcFg.R, hcFg.G, hcFg.B)
                : Color.FromArgb(appearance.IsDark ? (byte)0x40 : (byte)0x2E, tone.R, tone.G, tone.B));

        bool hasMemberTitle = !string.IsNullOrWhiteSpace(appearance.MemberTitle);
        _hasMemberTitle = hasMemberTitle;
        _headerRow.Visibility = hasMemberTitle ? Visibility.Visible : Visibility.Collapsed;
        if (hasMemberTitle)
        {
            _memberTitleTextBlock.Text = appearance.MemberTitle;
            _memberIcon.LabelText = appearance.MemberTitle;
            _memberIcon.Glyph = string.IsNullOrWhiteSpace(appearance.MemberGlyph)
                ? "\uE8A5"
                : appearance.MemberGlyph;
            _memberIcon.IconKind = string.IsNullOrWhiteSpace(appearance.MemberIconKind)
                ? WidgetTitleIconKindNames.Default
                : appearance.MemberIconKind;
            _memberIcon.Mode = string.IsNullOrWhiteSpace(appearance.MemberIconMode)
                ? WidgetTitleIconModeNames.Color
                : appearance.MemberIconMode;
            _memberIcon.AccentColor = appearance.AccentColor;
            _memberIcon.CustomEmoji = appearance.MemberCustomEmoji ?? string.Empty;
        }

        Color primaryText = highContrast
            ? Color.FromArgb(0xFF, hcFg.R, hcFg.G, hcFg.B)
            : appearance.IsDark
                ? Colors.White
                : Color.FromArgb(0xE4, 0, 0, 0);
        SolidColorBrush textBrush = SharedBrushCache.GetOrCreate(primaryText);
        _memberTitleTextBlock.Foreground = textBrush;
        _captionTextBlock.Text = appearance.Caption;
        _captionTextBlock.Foreground = textBrush;
        _badgeIcon.Foreground = textBrush;

        double resolvedBorderThickness = highContrast
            ? 2.0
            : appearance.BorderThickness > 0 && appearance.BorderColor.A > 0
                ? Math.Max(1.0, appearance.BorderThickness)
                : 1.0;
        Color resolvedBorderColor = highContrast
            ? Color.FromArgb(0xFF, hcFg.R, hcFg.G, hcFg.B)
            : appearance.BorderThickness > 0 && appearance.BorderColor.A > 0
                ? Color.FromArgb(
                    Math.Max(appearance.BorderColor.A, appearance.IsDark ? (byte)0x96 : (byte)0x78),
                    appearance.BorderColor.R,
                    appearance.BorderColor.G,
                    appearance.BorderColor.B)
                : Color.FromArgb(
                    appearance.IsDark ? (byte)0x88 : (byte)0x6E,
                    tone.R,
                    tone.G,
                    tone.B);

        _surfaceBorder.BorderBrush = SharedBrushCache.GetOrCreate(resolvedBorderColor);
        _surfaceBorder.BorderThickness = new Thickness(resolvedBorderThickness);
        _surfaceBorder.CornerRadius = new CornerRadius(surfaceRadius);

        Color flyoutBase = highContrast
            ? hcBg
            : appearance.IsDark
                ? Color.FromArgb(0xF0, 44, 44, 44)
                : Color.FromArgb(0xF4, 249, 249, 249);
        if (!highContrast && appearance.CustomBackgroundColor is { } customTint)
        {
            flyoutBase = Color.FromArgb(
                flyoutBase.A,
                LerpChannel(flyoutBase.R, customTint.R, 0.16),
                LerpChannel(flyoutBase.G, customTint.G, 0.16),
                LerpChannel(flyoutBase.B, customTint.B, 0.16));
        }

        Color flyoutStroke = highContrast
            ? Color.FromArgb(0xFF, hcFg.R, hcFg.G, hcFg.B)
            : appearance.IsDark
                ? Color.FromArgb(0x1D, 255, 255, 255)
                : Color.FromArgb(0x14, 0, 0, 0);

        _badgeBorder.Background = SharedBrushCache.GetOrCreate(flyoutBase);
        _badgeBorder.BorderBrush = SharedBrushCache.GetOrCreate(flyoutStroke);
    }

    private static byte LerpChannel(byte from, byte to, double amount) =>
        (byte)Math.Clamp((int)Math.Round(from + ((to - from) * amount)), 0, 255);

    private static RectInt32 NormalizeBounds(RectInt32 bounds)
    {
        return new RectInt32(
            bounds.X,
            bounds.Y,
            Math.Max(1, bounds.Width),
            Math.Max(1, bounds.Height));
    }

    private static bool AreEqual(RectInt32 left, RectInt32 right)
    {
        return left.X == right.X &&
               left.Y == right.Y &&
               left.Width == right.Width &&
               left.Height == right.Height;
    }

    private static Color ResolveNeutralTone() =>
        NeutralInteractionBrush.Line(null);
}
