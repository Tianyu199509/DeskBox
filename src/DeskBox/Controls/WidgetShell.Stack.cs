using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private WidgetStackWheel? _stackWheel;
    private bool _stackFileDrag;
    private bool _stackMergePreview;
    private bool _stackHover;
    private bool _stackFocus;
    private bool _stackPointerInside;
    private bool _stackVisible;
    private Thickness _stackMargin;
    private WidgetStackLayout _stackLayout;
    private DispatcherTimer? _stackExitTimer;
    internal double StackReservedWidth => _stackMargin.Left + _stackMargin.Right;
    internal double StackWheelHalfHeight => _stackLayout.Height / 2 + 12;
    private bool StackOutside => StackReservedWidth > 0;
    private bool StackAtStart => (_groupPresentation?.StackOptions.Left == true) !=
        (ShellLayout.FlowDirection == FlowDirection.RightToLeft);

    internal void SetStackHostInset(Thickness margin)
    {
        if (_stackMargin.Equals(margin)) return;
        _stackMargin = margin;
        ApplyStackLayout();
    }

    internal Func<bool>? StackInputBlocked { get; set; }

    internal bool IsStackVisible => _groupPresentation is { IsDotStack: true, Members.Count: > 1 } &&
        !_isCollapsed && !_isCompactTransitionActive && !_isCompactRenderWarmupActive &&
        TitleEditorContent is null;

    private bool StackBusy => _stackMergePreview || _stackFileDrag || _isShellDragActive || _isGroupDragSourceShrunk ||
        _isDragHandlePressed || StackInputBlocked?.Invoke() == true;

    private void InitializeStackNavigation()
    {
        ShellLayout.SizeChanged += (_, _) =>
        {
            if (IsStackVisible) ApplyStackLayout();
        };
        ShellLayout.PointerEntered += (_, _) => SetStackPointerInside(true);
        ShellLayout.PointerExited += (_, _) => SetStackPointerInside(false);
        ShellLayout.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(StackPointerMoved), true);
        ShellLayout.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(StackPointerWheelChanged), true);
        Unloaded += (_, _) =>
        {
            _stackExitTimer?.Stop();
            _stackWheel = null;
            _stackHover = _stackFocus = _stackPointerInside = _stackFileDrag = false;
        };
    }

    private void ResetStackPointerState()
    {
        _stackExitTimer?.Stop();
        _stackWheel = null;
        if (!_stackVisible) return;
        _stackPointerInside = _stackHover = _stackFocus = false;
        ApplyStackLayout();
    }

    private void SetStackPointerInside(bool inside)
    {
        _stackPointerInside = inside;
        if (IsStackVisible && StackRail is not null)
        {
            if (!inside) ScheduleStackExit();
            UpdateStackColors();
        }
    }

    private void BindStackMembers(WidgetGroupPresentation? presentation)
    {
        if (_groupPresentation?.GroupId != presentation?.GroupId ||
            _groupPresentation?.NavigationStyle != presentation?.NavigationStyle ||
            _groupPresentation?.StackOptions != presentation?.StackOptions)
        {
            _stackWheel = null;
        }

        if (presentation is not { IsDotStack: true } group)
        {
            StackButtons?.Children.Clear();
            return;
        }

        if (StackRail is null)
        {
            _ = FindName(nameof(StackRail));
        }

        // Keep focus and pointer targeting stable across in-place member switches.
        while (StackButtons.Children.Count > group.Members.Count)
        {
            StackButtons.Children.RemoveAt(StackButtons.Children.Count - 1);
        }

        for (int i = 0; i < group.Members.Count; i++)
        {
            if (i == StackButtons.Children.Count)
            {
                var button = new Button
                {
                    MinWidth = 0, MinHeight = 0,
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = SharedBrushCache.GetOrCreate(Colors.Transparent),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(3),
                    Content = new Border { CornerRadius = new CornerRadius(5), IsHitTestVisible = false }
                };
                button.Click += StackMemberClicked;
                StackButtons.Children.Add(button);
            }

            var member = group.Members[i];
            var target = (Button)StackButtons.Children[i];
            target.Tag = member.WidgetId;
            AutomationProperties.SetName(target, member.Name);
            AutomationProperties.SetPositionInSet(target, i + 1);
            AutomationProperties.SetSizeOfSet(target, group.Members.Count);
            ToolTipService.SetToolTip(target, member.Name);
        }
    }

    private void ApplyStackLayout()
    {
        if (!IsStackVisible || StackRail is null)
        {
            if (_stackVisible)
            {
                _stackVisible = _stackHover = _stackFocus = false;
                _stackWheel = null;
                _stackExitTimer?.Stop();
                ShellRoot.Margin = new Thickness(0);
                if (StackRail is not null) StackRail.Visibility = Visibility.Collapsed;
            }

            return;
        }

        _stackVisible = true;
        var group = _groupPresentation!;
        bool expanded = _stackHover || _stackFocus;
        int activeIndex = 0;
        for (int i = 0; i < group.Members.Count; i++)
        {
            if (group.Members[i].WidgetId == group.ActiveMemberId)
            {
                activeIndex = i;
                break;
            }
        }

        var range = WidgetStackLayout.VisibleRange(ShellLayout.ActualHeight, group.Members.Count, activeIndex);
        // The file scrollbar is transient. Use its preference rather than its
        // instantaneous opacity so the indicator never jumps on mouse entry.
        bool scrollBarSide = !StackAtStart && group.Members[activeIndex].WidgetKind switch
        {
            WidgetKind.File => group.FileScrollBarEnabled,
            WidgetKind.Glance or WidgetKind.SystemMonitor or WidgetKind.Search => false,
            _ => true
        };
        var layout = _stackLayout = WidgetStackLayout.Measure(ShellLayout.ActualWidth,
            ShellLayout.ActualHeight, range.Count, StackOutside, scrollBarSide);
        ShellRoot.Margin = _stackMargin;
        StackRail.Visibility = Visibility.Visible;
        StackRail.HorizontalAlignment = StackAtStart ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        StackRail.Width = WidgetStackLayout.ScrimWidth;
        double inset = layout.Center - WidgetStackLayout.ScrimWidth / 2;
        StackRail.Margin = StackAtStart ? new Thickness(inset, 0, 0, 0) : new Thickness(0, 0, inset, 0);
        StackRail.Height = layout.Height;
        StackScrim.CornerRadius = new CornerRadius(WidgetStackLayout.ScrimRadius);
        // Only actual dots are clickable inside the card. The rest of the
        // scrim is paint, so content clicks and drag starts pass through it.
        StackRail.Background = StackOutside ? SharedBrushCache.GetOrCreate(Colors.Transparent) : null;
        StackButtons.Width = StackOutside ? WidgetStackLayout.ScrimWidth : WidgetStackLayout.ButtonWidth;
        if (SystemAnimationsEnabled())
        {
            StackScrim.OpacityTransition ??= new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) };
        }
        else
        {
            StackScrim.OpacityTransition = null;
        }
        StackScrim.Opacity = expanded ? 1 : 0;
        for (int i = 0; i < StackButtons.Children.Count; i++)
        {
            var button = (Button)StackButtons.Children[i];
            button.Visibility = i >= range.First && i < range.First + range.Count
                ? Visibility.Visible : Visibility.Collapsed;
            button.Height = layout.Pitch;
            var dot = (Border)button.Content;
            dot.Width = dot.Height = Math.Min(layout.Pitch, WidgetStackLayout.DotDiameter);
            if (StackScrim.OpacityTransition is not null)
            {
                dot.OpacityTransition ??= new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) };
            }
            else
            {
                dot.OpacityTransition = null;
            }
        }

        UpdateStackColors();
    }

    private void UpdateStackColors()
    {
        if (StackRail is null || !_stackVisible || _groupPresentation is not { } group)
        {
            return;
        }

        bool engaged = _stackHover || _stackFocus;
        StackRail.Opacity = engaged || _stackPointerInside ? 1 :
            group.StackOptions.AutoHide == true ? 0 : .84;
        Color color = _hasPendingGroupTitleForeground ? _groupTitlePrimaryColor : Colors.White;
        bool light = color.R * .299 + color.G * .587 + color.B * .114 > 145;
        var opposite = light ? Colors.Black : Colors.White;
        opposite.A = _groupTitleHighContrast ? (byte)255 : (byte)114;
        var contrast = SharedBrushCache.GetOrCreate(opposite);
        StackScrim.Background = contrast;
        foreach (Button button in StackButtons.Children)
        {
            var dot = (Border)button.Content;
            dot.Background = SharedBrushCache.GetOrCreate(color);
            dot.Opacity = Equals(button.Tag, group.ActiveMemberId) ? 1 :
                engaged ? .58 : _stackPointerInside ? .52 : .46;
        }
    }

    private bool OverStack(Point point, bool expanded)
    {
        if (!_stackVisible || point.X < 0 || point.X >= ShellLayout.ActualWidth ||
            point.Y < WidgetStackLayout.ResizeInset ||
            point.Y >= ShellLayout.ActualHeight - WidgetStackLayout.ResizeInset) return false;
        double fromEdge = StackAtStart ? point.X : ShellLayout.ActualWidth - point.X;
        return _stackLayout.ContainsWheel(fromEdge, point.Y - ShellLayout.ActualHeight / 2,
            StackOutside, expanded);
    }

    private void StackPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_stackVisible) return;
        var pointer = e.GetCurrentPoint(ShellLayout);
        if (pointer.IsInContact || !OverStack(pointer.Position, _stackHover))
        {
            ScheduleStackExit();
            return;
        }
        _stackExitTimer?.Stop();
        if (!_stackHover && !StackBusy)
        {
            _stackHover = true;
            ApplyStackLayout();
        }
    }

    private void ScheduleStackExit()
    {
        if (!_stackHover || _stackExitTimer?.IsEnabled == true) return;
        if (_stackExitTimer is null)
        {
            _stackExitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _stackExitTimer.Tick += (_, _) =>
            {
                _stackExitTimer.Stop();
                _stackHover = false;
                ApplyStackLayout();
            };
        }
        _stackExitTimer.Start();
    }

    private void StackRail_GotFocus(object sender, RoutedEventArgs e)
    {
        _stackFocus = e.OriginalSource is Control { FocusState: FocusState.Keyboard };
        ApplyStackLayout();
    }

    private void StackRail_LostFocus(object sender, RoutedEventArgs e)
    {
        _stackFocus = false;
        ApplyStackLayout();
    }

    private void StackRail_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (!IsStackVisible || StackBusy) return;
        e.Handled = true;
        OpenGroupPicker(StackRail);
    }

    private void StackMemberClicked(object sender, RoutedEventArgs e)
    {
        if (!IsStackVisible || StackBusy || sender is not Button { Tag: string id }) return;
        GroupMemberInvoked?.Invoke(this, new WidgetGroupMemberEventArgs(id));
    }

    private bool IsStackSource(DependencyObject? source)
    {
        if (!IsStackVisible || StackRail is null) return false;
        for (var node = source; node is not null && node != ShellLayout; node = VisualTreeHelper.GetParent(node))
        {
            if (node == StackRail) return true;
        }

        return false;
    }

    private bool CanSwitchOverContent(DependencyObject? source)
    {
        if (_groupPresentation is not { StackOptions.SmartWheel: true } group ||
            group.Members.FirstOrDefault(m => m.WidgetId == group.ActiveMemberId) is not { } active ||
            !WidgetStackWheel.SupportsSmartWheel(active.WidgetKind))
        {
            return false;
        }

        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node == ShellContentPresenter) return true;
            if (node is ScrollViewer or ScrollBar or RangeBase or ButtonBase or TextBox or
                ComboBox or RichEditBox or GlanceWidgetContent { ViewModel.IsCalendarLayout: true })
            {
                return false;
            }
        }

        return false;
    }

    internal bool HandleNativeStackWheel(FrameworkElement root, Point point, int delta, bool modified)
    {
        if (StackRail is not { Visibility: Visibility.Visible, IsLoaded: true } ||
            _groupPresentation is not { WheelSwitchEnabled: true } group) return false;

        var local = root.TransformToVisual(ShellLayout).TransformPoint(point);
        bool onRail = OverStack(local, _stackHover);
        var wheel = _stackWheel ??= new WidgetStackWheel();
        wheel.Observe(Environment.TickCount64, onRail, group.ActiveMemberId);
        if (modified || StackBusy || Win32Helper.IsKeyPressed(VirtualKey.Menu))
        {
            wheel.Block();
            return false;
        }

        // Only the explicit rail consumes WM_MOUSEWHEEL here. Smart content
        // switching always waits for the routed event so controls get first use.
        if (!onRail) return wheel.OwnsRemainder;
        QueueStackStep(wheel, delta);
        return true;
    }

    private void StackPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!IsStackVisible || _groupPresentation is not { WheelSwitchEnabled: true } group) return;
        var props = e.GetCurrentPoint(ShellLayout).Properties;
        if (props.IsHorizontalMouseWheel || props.MouseWheelDelta == 0) return;
        var source = e.OriginalSource as DependencyObject;
        bool rail = IsStackSource(source) || OverStack(e.GetCurrentPoint(ShellLayout).Position, _stackHover);
        var wheel = _stackWheel ??= new WidgetStackWheel();
        wheel.Observe(Environment.TickCount64, rail, group.ActiveMemberId);
        if (e.Handled || StackBusy || props.IsLeftButtonPressed || props.IsRightButtonPressed ||
            props.IsMiddleButtonPressed || e.KeyModifiers != VirtualKeyModifiers.None ||
            Win32Helper.IsKeyPressed(VirtualKey.Menu) || (!rail && !CanSwitchOverContent(source)))
        {
            wheel.Block();
            return;
        }

        QueueStackStep(wheel, props.MouseWheelDelta);
        e.Handled = true;
    }

    private void QueueStackStep(WidgetStackWheel wheel, double delta)
    {
        int step = wheel.Consume(delta);
        if (step == 0) return;
        var member = _groupPresentation?.ActiveMemberId;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && IsStackVisible && !StackBusy && wheel == _stackWheel &&
                _groupPresentation is { WheelSwitchEnabled: true } group && group.ActiveMemberId == member)
            {
                GroupTitleSwitcher?.StepFromNavigationWheel(step);
            }
        });
    }
}
