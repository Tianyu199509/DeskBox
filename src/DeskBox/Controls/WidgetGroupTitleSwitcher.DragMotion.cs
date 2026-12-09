using System.Diagnostics;
using System.Numerics;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Controls;

/// <summary>
/// Frame-driven motion for the tab strip's live reorder and tear-out.
/// <para>
/// Neighbor slides, the lifted tab and the connected arch are all advanced in
/// the same <see cref="CompositionTarget.Rendering"/> frame. Independent
/// Storyboards ran on the compositor while the arch Path was re-drawn on the UI
/// thread, so a selected tab that was pushed aside slid away from its own
/// highlight and the highlight "snapped" after the animation completed.
/// Retargeting continues from the last evaluated value instead of the
/// Storyboard's base value, so quick direction changes never jump back.
/// </para>
/// <para>
/// The lifted tab is a popup proxy: it leaves the strip (opaque plate, theme
/// shadow, no scaling), is not clipped by the strip's ScrollViewer while it is
/// pulled out, and cross-fades with the host's placement preview once the
/// pointer leaves the window.
/// </para>
/// </summary>
public sealed partial class WidgetGroupTitleSwitcher
{
    private const float LiftedTabShadowDepth = 16f;
    private const double TearOutFollowTimeConstantMs = 55;
    private const double DockFollowTimeConstantMs = 70;
    private const double DetachEnterWindowMarginDips = 2.0;
    private const double DetachReturnWindowInsetDips = 4.0;
    private const int LiftedProxyFadeMilliseconds = 120;
    private const int ConnectedArchFadeMilliseconds = 150;

    private readonly Stopwatch _motionClock = Stopwatch.StartNew();
    private readonly DragProxyMotion _dragProxyMotion = new();
    private bool _motionFramesHooked;
    private double _lastMotionFrameMs;

    private Popup? _dragProxyPopup;
    private Border? _dragProxy;
    private Grid? _dragProxyHeader;
    private WidgetTitleIcon? _dragProxyIcon;
    private TextBlock? _dragProxyTitle;
    private ScalarTransition? _dragProxyOpacityTransition;
    private Vector3Transition? _dragProxyTranslationTransition;
    private DispatcherQueueTimer? _dragProxyCloseTimer;

    private bool _connectedArchSuppressed;
    private Storyboard? _connectedArchFadeStoryboard;
    private string? _pendingTearOutMemberId;

    // =========================================================================
    // Frame loop
    // =========================================================================

    private double MotionNowMs => _motionClock.Elapsed.TotalMilliseconds;

    private void EnsureMotionFrames()
    {
        if (_motionFramesHooked)
        {
            return;
        }

        _motionFramesHooked = true;
        _lastMotionFrameMs = MotionNowMs;
        CompositionTarget.Rendering += OnTabMotionFrame;
    }

    private void StopMotionFrames()
    {
        if (!_motionFramesHooked)
        {
            return;
        }

        _motionFramesHooked = false;
        CompositionTarget.Rendering -= OnTabMotionFrame;
    }

    private void OnTabMotionFrame(object? sender, object e)
    {
        if (_liveReorderState is not null && Win32Helper.IsKeyDown((int)VirtualKey.Escape))
        {
            _tabDragCanceled = true;
            _ = CompleteLiveTabReorderAsync(canceled: true);
            return;
        }

        double now = MotionNowMs;
        double deltaMs = Math.Clamp(now - _lastMotionFrameMs, 0, 64);
        _lastMotionFrameMs = now;

        bool active = false;
        bool moved = false;
        foreach (GroupTab row in _tabs.Values)
        {
            TabSlideMotion slide = row.Slide;
            if (!slide.Active)
            {
                continue;
            }

            row.DragTranslateTransform.X = WidgetGroupTabMotion.Interpolate(
                slide.From,
                slide.To,
                now - slide.StartMs,
                slide.DurationMs,
                out bool completed);
            moved = true;
            if (completed)
            {
                slide.Active = false;
            }
            else
            {
                active = true;
            }
        }

        TaskCompletionSource<bool>? settled = null;
        if (_dragProxyMotion.Visible)
        {
            active |= AdvanceDragProxy(now, deltaMs, out settled);
        }

        if (moved)
        {
            UpdateConnectedTabContour();
        }

        if (!active)
        {
            StopMotionFrames();
        }

        settled?.TrySetResult(true);
    }

    private bool IsAnyTabSlideActive()
    {
        foreach (GroupTab row in _tabs.Values)
        {
            if (row.Slide.Active)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Slides a tab's horizontal offset to <paramref name="targetX"/> on the
    /// shared frame loop. Retargeting starts from the current on-screen value.
    /// </summary>
    private void SlideTabTo(GroupTab row, double targetX, int durationMs)
    {
        StopTabTranslateStoryboard(row);
        TabSlideMotion slide = row.Slide;
        if (durationMs <= 0 || !AreSystemAnimationsEnabled() || XamlRoot is null)
        {
            slide.Active = false;
            row.DragTranslateTransform.X = targetX;
            UpdateConnectedTabContour();
            return;
        }

        double current = row.DragTranslateTransform.X;
        if (slide.Active && Math.Abs(slide.To - targetX) < 0.01)
        {
            return;
        }

        if (!slide.Active && Math.Abs(current - targetX) < 0.25)
        {
            row.DragTranslateTransform.X = targetX;
            return;
        }

        slide.From = current;
        slide.To = targetX;
        slide.StartMs = MotionNowMs;
        slide.DurationMs = durationMs;
        slide.Active = true;
        EnsureMotionFrames();
    }

    // =========================================================================
    // Lifted tab proxy
    // =========================================================================

    private void EnsureDragProxy()
    {
        if (_dragProxyPopup is not null)
        {
            return;
        }

        _dragProxyIcon = new WidgetTitleIcon { IsHitTestVisible = false };
        _dragProxyTitle = new TextBlock
        {
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var header = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            MinHeight = 22,
            IsHitTestVisible = false
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_dragProxyTitle, 1);
        header.Children.Add(_dragProxyIcon);
        header.Children.Add(_dragProxyTitle);
        _dragProxyHeader = header;

        _dragProxyOpacityTransition = new ScalarTransition
        {
            Duration = TimeSpan.FromMilliseconds(LiftedProxyFadeMilliseconds)
        };
        _dragProxyTranslationTransition = new Vector3Transition
        {
            Duration = TimeSpan.FromMilliseconds(DropSettleDurationMilliseconds)
        };
        // No RenderTransform here: WinUI rejects the Opacity/Translation
        // facade transitions on an element that uses RenderTransform. The
        // proxy is positioned through the popup offsets instead.
        _dragProxy = new Border
        {
            Child = header,
            IsHitTestVisible = false,
            Shadow = new ThemeShadow()
        };
        _dragProxyPopup = new Popup
        {
            Child = _dragProxy,
            IsHitTestVisible = false,
            IsLightDismissEnabled = false
        };
    }

    /// <summary>
    /// Lifts <paramref name="row"/> off the strip: an identical, opaque proxy
    /// takes its place in the same frame and the real tab is hidden so its
    /// layout slot keeps driving neighbor positions.
    /// </summary>
    private bool TryLiftTab(GroupTab row, out Windows.Foundation.Point tabOriginInWindow)
    {
        try
        {
            return TryLiftTabCore(row, out tabOriginInWindow);
        }
        catch (Exception ex)
        {
            // A failed lift must never leave the tab hidden or the pointer
            // gesture stuck; the press falls back to its normal behavior.
            App.Log($"[WidgetGroup] Tab lift failed: {ex}");
            HideDragProxy();
            row.Tab.Opacity = 1;
            tabOriginInWindow = default;
            return false;
        }
    }

    private bool TryLiftTabCore(GroupTab row, out Windows.Foundation.Point tabOriginInWindow)
    {
        tabOriginInWindow = default;
        if (XamlRoot is null || row.Tab.ActualWidth <= 0 || row.Tab.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            Windows.Foundation.Rect tabBoundsInWindow = row.Tab
                .TransformToVisual(null)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, row.Tab.ActualWidth, row.Tab.ActualHeight));
            tabOriginInWindow = new Windows.Foundation.Point(tabBoundsInWindow.X, tabBoundsInWindow.Y);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        EnsureDragProxy();
        Border proxy = _dragProxy!;
        CancelDragProxyClose();

        _dragProxyIcon!.Glyph = row.Icon.Glyph;
        _dragProxyIcon.IconKind = row.Icon.IconKind;
        _dragProxyIcon.CustomEmoji = row.Icon.CustomEmoji;
        _dragProxyIcon.CustomImageSource = row.Icon.CustomImageSource;
        _dragProxyIcon.Mode = row.Icon.Mode;
        _dragProxyIcon.AccentColor = row.Icon.AccentColor;
        _dragProxyIcon.IconSize = row.Icon.IconSize;
        _dragProxyIcon.Visibility = row.Icon.Visibility;
        _dragProxyIcon.Margin = row.Icon.Margin;

        var (primary, _) = ResolveEffectiveTabColors();
        _dragProxyTitle!.Text = row.Title.Text;
        _dragProxyTitle.FontSize = row.Title.FontSize;
        _dragProxyTitle.MaxWidth = row.Title.MaxWidth;
        _dragProxyTitle.Visibility = row.Title.Visibility;
        _dragProxyTitle.Foreground = SharedBrushCache.GetOrCreate(primary);
        _dragProxyHeader!.HorizontalAlignment = row.Header.HorizontalAlignment;

        // The 1px stroke is taken out of the padding so the proxy's content
        // lands on exactly the same pixels as the tab it replaces.
        const double strokeThickness = 1;
        Thickness padding = row.Tab.Padding;
        proxy.Width = row.Tab.ActualWidth;
        proxy.Height = row.Tab.ActualHeight;
        proxy.Padding = new Thickness(
            Math.Max(0, padding.Left - strokeThickness),
            0,
            Math.Max(0, padding.Right - strokeThickness),
            0);
        proxy.BorderThickness = new Thickness(strokeThickness);
        proxy.CornerRadius = new CornerRadius(
            UsesEqualTabs ? 4 : ComputeTabsConcentricCornerRadius());
        var (fill, stroke) = ResolveLiftedTabColors(primary);
        proxy.Background = SharedBrushCache.GetOrCreate(fill);
        proxy.BorderBrush = SharedBrushCache.GetOrCreate(stroke);
        proxy.RequestedTheme = ActualTheme;
        proxy.FlowDirection = FlowDirection;

        // Appear in place without a fade, then grow the shadow.
        proxy.OpacityTransition = null;
        proxy.TranslationTransition = null;
        proxy.Opacity = 1;
        proxy.Translation = Vector3.Zero;

        DragProxyMotion motion = _dragProxyMotion;
        motion.Visible = true;
        motion.X = motion.TargetX = tabOriginInWindow.X;
        motion.Y = motion.TargetY = tabOriginInWindow.Y;
        motion.TauX = motion.TauY = 0;
        motion.CancelSettle();
        ApplyDragProxyPosition();

        Popup popup = _dragProxyPopup!;
        popup.XamlRoot = XamlRoot;
        popup.IsOpen = true;
        row.Tab.Opacity = 0;

        bool animate = AreSystemAnimationsEnabled();
        proxy.OpacityTransition = animate ? _dragProxyOpacityTransition : null;
        proxy.TranslationTransition = animate ? _dragProxyTranslationTransition : null;
        proxy.Translation = new Vector3(0, 0, _tabHighContrast ? 0 : LiftedTabShadowDepth);
        return true;
    }

    private (Color Fill, Color Stroke) ResolveLiftedTabColors(Color primary)
    {
        // Light text sits on a dark surface and vice versa; custom foregrounds
        // follow the same polarity the strip already uses for its text.
        double luminance = (0.2126 * primary.R) + (0.7152 * primary.G) + (0.0722 * primary.B);
        bool darkSurface = luminance >= 128;
        if (_tabHighContrast)
        {
            return (
                WindowsCompatibilityService.ResolveHighContrastBackgroundColor(darkSurface),
                Color.FromArgb(0xFF, primary.R, primary.G, primary.B));
        }

        Color fill = darkSurface
            ? Color.FromArgb(0xF5, 0x2C, 0x2C, 0x2C)
            : Color.FromArgb(0xF7, 0xF9, 0xF9, 0xF9);
        if (TryResolveHostBackgroundTint(out Color tint))
        {
            double amount = darkSurface ? 0.32 : 0.18;
            fill = Color.FromArgb(
                fill.A,
                LerpChannel(fill.R, tint.R, amount),
                LerpChannel(fill.G, tint.G, amount),
                LerpChannel(fill.B, tint.B, amount));
        }

        Color stroke = darkSurface
            ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
        return (fill, stroke);
    }

    private bool TryResolveHostBackgroundTint(out Color tint)
    {
        for (DependencyObject? current = this; current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is WidgetShell shell)
            {
                if (shell.CustomBackgroundColorHex is { } hex &&
                    AccentColorHelper.TryParseHex(hex, out tint))
                {
                    return true;
                }

                break;
            }
        }

        tint = default;
        return false;
    }

    private static byte LerpChannel(byte from, byte to, double amount) =>
        (byte)Math.Clamp((int)Math.Round(from + ((to - from) * amount)), 0, 255);

    private void ApplyDragProxyPosition()
    {
        if (_dragProxyPopup is null)
        {
            return;
        }

        _dragProxyPopup.HorizontalOffset = _dragProxyMotion.X;
        _dragProxyPopup.VerticalOffset = _dragProxyMotion.Y;
    }

    /// <summary>
    /// Moves the proxy toward a window-space target. A zero time constant
    /// tracks the pointer 1:1; a positive one eases (pull-out / dock-back).
    /// </summary>
    private void SetDragProxyTarget(double x, double y, double tauX, double tauY)
    {
        DragProxyMotion motion = _dragProxyMotion;
        if (!motion.Visible)
        {
            return;
        }

        motion.CancelSettle();
        bool animate = AreSystemAnimationsEnabled();
        motion.TargetX = x;
        motion.TargetY = y;
        motion.TauX = animate ? tauX : 0;
        motion.TauY = animate ? tauY : 0;
        if (motion.TauX <= 0)
        {
            motion.X = x;
        }
        if (motion.TauY <= 0)
        {
            motion.Y = y;
        }

        ApplyDragProxyPosition();
        if (motion.X != x || motion.Y != y)
        {
            EnsureMotionFrames();
        }
    }

    /// <summary>Eases the proxy into its landing slot.</summary>
    private Task<bool> SettleDragProxyAsync(double x, double y, int durationMs)
    {
        DragProxyMotion motion = _dragProxyMotion;
        motion.CancelSettle();
        if (!motion.Visible || durationMs <= 0 || !AreSystemAnimationsEnabled() || XamlRoot is null)
        {
            motion.X = motion.TargetX = x;
            motion.Y = motion.TargetY = y;
            ApplyDragProxyPosition();
            return Task.FromResult(true);
        }

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        motion.Settling = true;
        motion.SettleFromX = motion.X;
        motion.SettleFromY = motion.Y;
        motion.SettleToX = x;
        motion.SettleToY = y;
        motion.SettleStartMs = MotionNowMs;
        motion.SettleDurationMs = durationMs;
        motion.SettleCompletion = completion;
        EnsureMotionFrames();
        return completion.Task;
    }

    private bool AdvanceDragProxy(double now, double deltaMs, out TaskCompletionSource<bool>? settled)
    {
        settled = null;
        DragProxyMotion motion = _dragProxyMotion;
        if (motion.Settling)
        {
            double elapsed = now - motion.SettleStartMs;
            motion.X = WidgetGroupTabMotion.Interpolate(
                motion.SettleFromX, motion.SettleToX, elapsed, motion.SettleDurationMs, out bool completed);
            motion.Y = WidgetGroupTabMotion.Interpolate(
                motion.SettleFromY, motion.SettleToY, elapsed, motion.SettleDurationMs, out _);
            ApplyDragProxyPosition();
            if (!completed)
            {
                return true;
            }

            motion.Settling = false;
            motion.TargetX = motion.X;
            motion.TargetY = motion.Y;
            settled = motion.SettleCompletion;
            motion.SettleCompletion = null;
            return false;
        }

        motion.X = WidgetGroupTabMotion.Follow(motion.X, motion.TargetX, deltaMs, motion.TauX);
        motion.Y = WidgetGroupTabMotion.Follow(motion.Y, motion.TargetY, deltaMs, motion.TauY);
        ApplyDragProxyPosition();
        return motion.X != motion.TargetX || motion.Y != motion.TargetY;
    }

    private void SetDragProxyFaded(bool faded)
    {
        if (_dragProxy is not null)
        {
            _dragProxy.Opacity = faded ? 0 : 1;
        }
    }

    private void SetDragProxyMorphHidden(bool hidden)
    {
        if (_dragProxy is null)
        {
            return;
        }

        _dragProxy.OpacityTransition = null;
        _dragProxy.Opacity = hidden ? 0 : 1;
        if (!hidden && AreSystemAnimationsEnabled())
        {
            _dragProxy.OpacityTransition = _dragProxyOpacityTransition;
        }
    }

    private void DropDragProxyShadow()
    {
        if (_dragProxy is not null)
        {
            _dragProxy.Translation = Vector3.Zero;
        }
    }

    /// <summary>
    /// Cross-fades the proxy out over the re-shown tab, then closes it.
    /// </summary>
    private void FadeOutAndCloseDragProxy()
    {
        if (_dragProxyPopup is null || !_dragProxyMotion.Visible)
        {
            return;
        }

        _dragProxyMotion.CancelSettle();
        if (!AreSystemAnimationsEnabled() || _dragProxy is null)
        {
            HideDragProxy();
            return;
        }

        _dragProxy.Opacity = 0;
        CancelDragProxyClose();
        DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(LiftedProxyFadeMilliseconds + 20);
        timer.IsRepeating = false;
        timer.Tick += DragProxyCloseTimer_Tick;
        _dragProxyCloseTimer = timer;
        timer.Start();
    }

    private void DragProxyCloseTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _dragProxyCloseTimer))
        {
            return;
        }

        HideDragProxy();
    }

    private void CancelDragProxyClose()
    {
        if (_dragProxyCloseTimer is { } timer)
        {
            _dragProxyCloseTimer = null;
            timer.Stop();
            timer.Tick -= DragProxyCloseTimer_Tick;
        }
    }

    private void HideDragProxy()
    {
        CancelDragProxyClose();
        DragProxyMotion motion = _dragProxyMotion;
        motion.Visible = false;
        motion.CancelSettle();
        if (_dragProxyPopup is { IsOpen: true } popup)
        {
            popup.IsOpen = false;
        }
    }

    private Windows.Foundation.Point TransformToWindow(UIElement element, Windows.Foundation.Point point)
    {
        try
        {
            return element.TransformToVisual(null).TransformPoint(point);
        }
        catch (InvalidOperationException)
        {
            return point;
        }
    }

    /// <summary>
    /// Resolves whether the pointer has crossed outside any of the four window
    /// edges (with hysteresis when returning inside), so tab reorder stays
    /// docked inside the window and morphs smoothly once outside.
    /// </summary>
    private bool ResolvePointerBeyondWindow(
        Windows.Foundation.Point pointInWindow,
        bool currentlyDetached)
    {
        if (XamlRoot is not { } root)
        {
            return false;
        }

        Windows.Foundation.Size size = root.Size;
        return WidgetGroupTabMotion.ResolveWindowDetachState(
            currentlyDetached,
            pointInWindow.X,
            pointInWindow.Y,
            size.Width,
            size.Height,
            DetachEnterWindowMarginDips,
            DetachReturnWindowInsetDips);
    }

    // =========================================================================
    // Connected arch re-attachment
    // =========================================================================

    private bool IsSelectedTabLifted() =>
        _selectedTabId is { } selectedId &&
        ((_liveReorderState is { } live &&
          string.Equals(live.DraggedMemberId, selectedId, StringComparison.Ordinal)) ||
         string.Equals(_pendingTearOutMemberId, selectedId, StringComparison.Ordinal));

    private void NoteConnectedArchDrawn(bool drewConnectedArch, bool suppressedByLift)
    {
        if (drewConnectedArch)
        {
            if (_connectedArchSuppressed)
            {
                _connectedArchSuppressed = false;
                FadeInConnectedArch();
            }
        }
        else if (suppressedByLift)
        {
            _connectedArchSuppressed = true;
        }
    }

    private void FadeInConnectedArch()
    {
        StopAndClearStoryboard(ref _connectedArchFadeStoryboard);
        if (ConnectedTabFillPath is null || !AreSystemAnimationsEnabled() || XamlRoot is null)
        {
            if (ConnectedTabFillPath is not null)
            {
                ConnectedTabFillPath.Opacity = 1;
            }
            return;
        }

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(ConnectedArchFadeMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, ConnectedTabFillPath);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        _connectedArchFadeStoryboard = storyboard;
        storyboard.Begin();
    }

    // =========================================================================
    // Tear-out commit
    // =========================================================================

    /// <summary>
    /// The pointer was released outside the window: the host turns the member
    /// into a standalone widget. The strip keeps the gap closed and the tab
    /// hidden until the host answers, then resolves in one layout pass so the
    /// remaining tabs never jump back and forth.
    /// </summary>
    private async Task CommitTearOutDetachAsync(LiveTabReorderState state)
    {
        string memberId = state.DraggedMemberId;
        _liveReorderState = null;
        _reorderTargetMemberId = null;
        _pendingTearOutMemberId = memberId;
        HideDragProxy();

        bool detached = false;
        try
        {
            var request = new WidgetGroupMemberEventArgs(memberId)
            {
                IsTabsLiveDrag = true
            };
            if (DetachMemberRequested is { } handler)
            {
                handler(this, request);
                if (state.DetachDragStartedRaised)
                {
                    state.DetachDragStartedRaised = false;
                    DetachDragCompleted?.Invoke(this, new WidgetGroupMemberEventArgs(memberId)
                    {
                        IsTabsLiveDrag = true
                    });
                }

                detached = await request.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        catch (TimeoutException)
        {
            App.Log($"[WidgetGroup] Tab tear-out detach timed out member={memberId}");
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetGroup] Tab tear-out detach failed member={memberId}: {ex}");
        }
        finally
        {
            _draggingMemberId = null;
            if (state.DetachDragStartedRaised)
            {
                state.DetachDragStartedRaised = false;
                DetachDragCompleted?.Invoke(this, new WidgetGroupMemberEventArgs(memberId));
            }
        }

        if (_visualHandlersReleased || !string.Equals(_pendingTearOutMemberId, memberId, StringComparison.Ordinal))
        {
            // ClearTabs (presentation dropped) or ReleaseVisualHandlers already reset the strip.
            return;
        }

        _pendingTearOutMemberId = null;
        bool memberStillPresent = _presentation?.Members.Any(member =>
            string.Equals(member.WidgetId, memberId, StringComparison.Ordinal)) == true;
        if (detached || !memberStillPresent || !_tabs.TryGetValue(memberId, out GroupTab? row))
        {
            SynchronizeTabs();
            TabsView.UpdateLayout();
            UpdateConnectedTabContour();
            return;
        }

        // The host kept the member (canceled or failed): open the gap again and
        // fade the tab back into its own slot.
        foreach (GroupTab tab in _tabs.Values)
        {
            SlideTabTo(tab, 0, NeighborSlideDurationMilliseconds);
        }
        FadeInTab(row);
        if (AreSystemAnimationsEnabled() && XamlRoot is not null)
        {
            await Task.Delay(NeighborSlideDurationMilliseconds + 20);
        }
        if (!_visualHandlersReleased && !IsTabInteractionBusy)
        {
            SynchronizeTabs();
        }
    }

    private void FadeInTab(GroupTab row)
    {
        if (!AreSystemAnimationsEnabled() || XamlRoot is null)
        {
            row.Tab.Opacity = 1;
            return;
        }

        var fade = new DoubleAnimation
        {
            From = row.Tab.Opacity,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(LiftedProxyFadeMilliseconds + 40),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, row.Tab);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) => row.Tab.Opacity = 1;
        row.Tab.Opacity = 1;
        storyboard.Begin();
    }

    private void ResetDragMotion()
    {
        HideDragProxy();
        StopAndClearStoryboard(ref _connectedArchFadeStoryboard);
        foreach (GroupTab row in _tabs.Values)
        {
            row.Slide.Active = false;
        }
        StopMotionFrames();
    }

    private void DisposeDragProxy()
    {
        HideDragProxy();
        if (_dragProxyPopup is { } popup)
        {
            popup.Child = null;
            popup.XamlRoot = null;
            _dragProxyPopup = null;
        }

        _dragProxy = null;
        _dragProxyHeader = null;
        _dragProxyIcon = null;
        _dragProxyTitle = null;
        _dragProxyOpacityTransition = null;
        _dragProxyTranslationTransition = null;
    }

    private sealed class TabSlideMotion
    {
        public double From { get; set; }
        public double To { get; set; }
        public double StartMs { get; set; }
        public double DurationMs { get; set; }
        public bool Active { get; set; }
    }

    private sealed class DragProxyMotion
    {
        public bool Visible { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public double TauX { get; set; }
        public double TauY { get; set; }
        public bool Settling { get; set; }
        public double SettleFromX { get; set; }
        public double SettleFromY { get; set; }
        public double SettleToX { get; set; }
        public double SettleToY { get; set; }
        public double SettleStartMs { get; set; }
        public double SettleDurationMs { get; set; }
        public TaskCompletionSource<bool>? SettleCompletion { get; set; }

        public void CancelSettle()
        {
            Settling = false;
            TaskCompletionSource<bool>? completion = SettleCompletion;
            SettleCompletion = null;
            completion?.TrySetResult(false);
        }
    }
}
