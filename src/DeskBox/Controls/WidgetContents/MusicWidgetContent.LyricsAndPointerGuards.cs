using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Lyrics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class MusicWidgetContent
{
    private bool _isInlineVolumePointerActive;
    private bool _volumeRefreshAfterDrag;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _inlineVolumeHoverDismissTimer;
    private PointerEventHandler? _inlineVolumePointerEndedHandler;
    private KeyEventHandler? _rootPreviewKeyDownHandler;

    private void AttachMusicPointerAndEscapeGuards()
    {
        _inlineVolumePointerEndedHandler ??= InlineVolumePanel_PointerEndedHandled;
        _rootPreviewKeyDownHandler ??= RootGrid_PreviewKeyDown;
        RootGrid.AddHandler(UIElement.PreviewKeyDownEvent, _rootPreviewKeyDownHandler, handledEventsToo: true);
        RootGrid.PointerEntered += RootGrid_PointerEnteredGuard;
        RootGrid.PointerExited += RootGrid_PointerExitedGuard;
        LostFocus += MusicWidgetContent_LostFocusGuard;
    }

    private void DetachMusicPointerAndEscapeGuards()
    {
        StopInlineVolumeHoverDismissTimer();
        if (_rootPreviewKeyDownHandler is not null)
        {
            RootGrid.RemoveHandler(UIElement.PreviewKeyDownEvent, _rootPreviewKeyDownHandler);
        }

        RootGrid.PointerEntered -= RootGrid_PointerEnteredGuard;
        RootGrid.PointerExited -= RootGrid_PointerExitedGuard;
        LostFocus -= MusicWidgetContent_LostFocusGuard;
    }

    private void AttachInlineVolumePointerReleaseGuards()
    {
        if (InlineVolumePanel is null || _inlineVolumePointerEndedHandler is null)
        {
            return;
        }

        DetachInlineVolumePointerReleaseGuards();
        InlineVolumePanel.AddHandler(UIElement.PointerReleasedEvent, _inlineVolumePointerEndedHandler, handledEventsToo: true);
        InlineVolumePanel.AddHandler(UIElement.PointerCanceledEvent, _inlineVolumePointerEndedHandler, handledEventsToo: true);
        InlineVolumePanel.AddHandler(UIElement.PointerCaptureLostEvent, _inlineVolumePointerEndedHandler, handledEventsToo: true);
    }

    private void DetachInlineVolumePointerReleaseGuards()
    {
        if (InlineVolumePanel is null || _inlineVolumePointerEndedHandler is null)
        {
            return;
        }

        InlineVolumePanel.RemoveHandler(UIElement.PointerReleasedEvent, _inlineVolumePointerEndedHandler);
        InlineVolumePanel.RemoveHandler(UIElement.PointerCanceledEvent, _inlineVolumePointerEndedHandler);
        InlineVolumePanel.RemoveHandler(UIElement.PointerCaptureLostEvent, _inlineVolumePointerEndedHandler);
    }

    private void ActivateOwnerForInlineVolumeKeyboardFocus(bool ensureControlFocus)
    {
        if (_isDisposed)
        {
            return;
        }

        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(
            this,
            "music-inline-volume",
            expectTextInput: false);
        if (!ensureControlFocus)
        {
            return;
        }

        Control? focusTarget =
            InlineSessionVolumeSlider?.Visibility == Visibility.Visible
                ? InlineSessionVolumeSlider
                : InlineSystemVolumeSlider?.Visibility == Visibility.Visible
                    ? InlineSystemVolumeSlider
                    : _volumeAnchorButton;
        DeskBox.Helpers.TransientInputFocusGuard.EnsureControlFocusIfOutsideScope(this, focusTarget);
    }

    private void InlineVolumePanel_PointerEndedHandled(object sender, PointerRoutedEventArgs e)
    {
        if (!Win32Helper.IsAnyMouseButtonDown())
        {
            _isInlineVolumePointerActive = false;
            if (_volumeRefreshAfterDrag)
            {
                _volumeRefreshAfterDrag = false;
                _ = DispatcherQueue.TryEnqueue(() => _ = RefreshInlineVolumeForActiveSourceAsync());
            }
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsLyricsOverlayActive && e.Key == VirtualKey.Escape)
        {
            ViewModel?.CloseLyricsView();
            e.Handled = true;
            return;
        }
        if (IsLyricsOverlayActive && e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End)
            BeginLyricsBrowsing();
        if (e.Key == VirtualKey.Escape && _isInlineVolumeOpen)
        {
            HideInlineVolumePanelIfLoaded();
            e.Handled = true;
        }
    }

    private void RootGrid_PointerEnteredGuard(object sender, PointerRoutedEventArgs e)
    {
        StopInlineVolumeHoverDismissTimer();
    }

    private void RootGrid_PointerExitedGuard(object sender, PointerRoutedEventArgs e)
    {
        if (!_isInlineVolumeOpen || _isDisposed)
        {
            return;
        }

        if (_isInlineVolumePointerActive && Win32Helper.IsAnyMouseButtonDown())
        {
            return;
        }

        _isInlineVolumePointerActive = false;
        StartInlineVolumeHoverDismissTimer();
    }

    private void MusicWidgetContent_LostFocusGuard(object sender, RoutedEventArgs e)
    {
        if (!_isInlineVolumeOpen || _isDisposed)
        {
            return;
        }

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_isDisposed || !_isInlineVolumeOpen)
            {
                return;
            }

            if (_isInlineVolumePointerActive && Win32Helper.IsAnyMouseButtonDown())
            {
                return;
            }

            if (XamlRoot is { } root &&
                FocusManager.GetFocusedElement(root) is DependencyObject focused &&
                IsDescendantOfElement(focused, InlineVolumePanel))
            {
                return;
            }

            if (!DeskBox.Views.WidgetWindowBase.IsOwnerWindowKeyboardFocused(this))
            {
                HideInlineVolumePanelIfLoaded();
            }
        });
    }

    private static bool IsDescendantOfElement(DependencyObject? candidate, DependencyObject? ancestor)
    {
        if (candidate is null || ancestor is null)
        {
            return false;
        }

        for (DependencyObject? cur = candidate; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void StartInlineVolumeHoverDismissTimer()
    {
        if (DispatcherQueue is not { } dq)
        {
            return;
        }

        if (_inlineVolumeHoverDismissTimer is null)
        {
            _inlineVolumeHoverDismissTimer = dq.CreateTimer();
            _inlineVolumeHoverDismissTimer.Interval = TimeSpan.FromMilliseconds(550);
            _inlineVolumeHoverDismissTimer.IsRepeating = false;
            _inlineVolumeHoverDismissTimer.Tick += (_, _) =>
            {
                if (!_isDisposed &&
                    _isInlineVolumeOpen &&
                    !(_isInlineVolumePointerActive && Win32Helper.IsAnyMouseButtonDown()))
                {
                    HideInlineVolumePanelIfLoaded();
                }
            };
        }

        _inlineVolumeHoverDismissTimer.Stop();
        _inlineVolumeHoverDismissTimer.Start();
    }

    private void StopInlineVolumeHoverDismissTimer()
    {
        _inlineVolumeHoverDismissTimer?.Stop();
    }

    private void ProgressHost_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isProgressDragging)
        {
            return;
        }

        _isProgressDragging = false;
        _activeProgressDragHost = null;
        ViewModel?.CancelSeek();
        UpdateProgressVisuals();
    }

    private void LyricsListView_ContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem container)
        {
            return;
        }

        ApplyLyricContainerStyle(container, args.ItemIndex, ViewModel?.ActiveLyricIndex ?? -1);
    }

    private void UpdateLyricsItemHighlighting()
    {
        if (LyricsListView is null || LyricsOverlayPanel?.Visibility != Visibility.Visible)
        {
            return;
        }

        EnsureLyricsScrollViewerAttached();
        int activeIndex = ViewModel?.ActiveLyricIndex ?? -1;
        var (first, last) = RealizedLyricRange();
        for (int i = first; i <= last; i++)
        {
            if (LyricsListView.ContainerFromIndex(i) is ListViewItem container)
            {
                ApplyLyricContainerStyle(container, i, activeIndex);
            }
        }
    }

    private void ApplyLyricContainerStyle(ListViewItem container, int itemIndex, int activeIndex)
    {
        bool isActive = itemIndex == activeIndex;
        double baseOpacity = LyricOpacity(itemIndex, activeIndex);
        container.Opacity = baseOpacity * ComputeViewportEdgeFactor(container, _lyricsScrollViewer);

        Grid? rootGrid = container.ContentTemplateRoot as Grid ?? FindDescendantGrid(container);
        if (rootGrid is null)
        {
            return;
        }

        double inactivePrimarySize = Math.Clamp((ViewModel?.TextSize ?? 14.0) + 1.0, 14.5, 17.5);
        double activePrimarySize = inactivePrimarySize + 3.5;
        double inactiveSecondarySize = Math.Max(12.0, inactivePrimarySize - 2.0);
        double activeSecondarySize = inactiveSecondarySize + 1.5;

        foreach (UIElement child in rootGrid.Children)
        {
            if (child is StackPanel panel && panel.Children.Count > 0)
            {
                if (panel.Children[0] is TextBlock primary)
                {
                    primary.FontWeight = isActive
                        ? FontWeights.SemiBold
                        : FontWeights.Normal;
                    primary.FontSize = isActive ? activePrimarySize : inactivePrimarySize;
                }

                if (panel.Children.Count > 1 && panel.Children[1] is TextBlock secondary)
                {
                    secondary.FontWeight = FontWeights.Normal;
                    secondary.FontSize = isActive ? activeSecondarySize : inactiveSecondarySize;
                    secondary.Opacity = isActive ? 0.94 : 0.82;
                    secondary.Visibility = string.IsNullOrWhiteSpace(secondary.Text)
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                }
            }
        }
    }

    private static Grid? FindDescendantGrid(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Grid grid)
            {
                return grid;
            }

            Grid? nested = FindDescendantGrid(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void ScrollActiveLyricIntoView()
    {
        if (LyricsListView is null ||
            LyricsOverlayPanel?.Visibility != Visibility.Visible ||
            ViewModel is null)
        {
            return;
        }

        if (_browsingLyrics)
        {
            UpdateLyricsItemHighlighting();
            return;
        }
        int activeIdx = ViewModel.ActiveLyricIndex;
        if (activeIdx < 0 || activeIdx >= ViewModel.LyricLines.Count)
        {
            UpdateLyricsItemHighlighting();
            return;
        }

        LrcLine activeLine = ViewModel.LyricLines[activeIdx];
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed || _browsingLyrics || LyricsListView is null || LyricsOverlayPanel?.Visibility != Visibility.Visible ||
                ViewModel?.ActiveLyricIndex != activeIdx || activeIdx >= ViewModel.LyricLines.Count ||
                !ReferenceEquals(activeLine, ViewModel.LyricLines[activeIdx])) return;

            ScrollViewer? scrollViewer = EnsureLyricsScrollViewerAttached();
            if (scrollViewer is not null && scrollViewer.ViewportHeight > 0)
            {
                double verticalPad = Math.Max(36, Math.Round(scrollViewer.ViewportHeight * 0.40));
                if (Math.Abs(LyricsListView.Padding.Top - verticalPad) > 1.5)
                {
                    LyricsListView.Padding = new Thickness(18, verticalPad, 18, verticalPad);
                }
            }

            ListViewItem? realizedContainer = LyricsListView.ContainerFromIndex(activeIdx) as ListViewItem;
            if (realizedContainer is null)
            {
                LyricsListView.ScrollIntoView(activeLine, ScrollIntoViewAlignment.Leading);
                LyricsListView.UpdateLayout();
                realizedContainer = LyricsListView.ContainerFromIndex(activeIdx) as ListViewItem;
            }

            if (scrollViewer is not null && realizedContainer is not null && scrollViewer.ViewportHeight > 0)
            {
                double currentY = realizedContainer.TransformToVisual(scrollViewer)
                    .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double desiredY = Math.Max(8, (scrollViewer.ViewportHeight - realizedContainer.ActualHeight) * 0.50);
                double targetOffset = Math.Clamp(
                    scrollViewer.VerticalOffset + (currentY - desiredY),
                    0,
                    scrollViewer.ScrollableHeight);
                _ = scrollViewer.ChangeView(
                    horizontalOffset: null,
                    verticalOffset: targetOffset,
                    zoomFactor: null,
                    disableAnimation: !AreSystemAnimationsEnabled());
            }
            else
            {
                LyricsListView.ScrollIntoView(activeLine, ScrollIntoViewAlignment.Leading);
            }

            UpdateLyricsItemHighlighting();
        });
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            ScrollViewer? nested = FindDescendantScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
