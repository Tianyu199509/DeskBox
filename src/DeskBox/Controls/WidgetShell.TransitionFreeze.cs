using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private bool _isTransitionCollapsedChromeLayoutFrozen;

    private void FreezeCollapsedChromeForTransition(
        WidgetCompactExpansionAnchor expansionAnchor,
        double stableWindowWidth)
    {
        if (CollapsedChromeLayer is not { Visibility: Visibility.Visible } collapsedLayer)
        {
            return;
        }

        double targetCompactWidth = collapsedLayer.ActualWidth > 1
            ? collapsedLayer.ActualWidth
            : (double.IsFinite(stableWindowWidth) && stableWindowWidth > 1 ? stableWindowWidth : double.NaN);
        if (!double.IsFinite(targetCompactWidth) || targetCompactWidth <= 1)
        {
            return;
        }

        bool alignRight = expansionAnchor is
            WidgetCompactExpansionAnchor.RightTop or
            WidgetCompactExpansionAnchor.RightBottom;
        bool effectiveAlignRight = FlowDirection == FlowDirection.RightToLeft
            ? !alignRight
            : alignRight;
        collapsedLayer.Width = targetCompactWidth;
        collapsedLayer.HorizontalAlignment = effectiveAlignRight
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;
        _isTransitionCollapsedChromeLayoutFrozen = true;
    }

    private void RestoreCollapsedChromeAfterTransition()
    {
        if (!_isTransitionCollapsedChromeLayoutFrozen)
        {
            RefreshCompactViewportClips();
            return;
        }

        if (CollapsedChromeLayer is { } collapsedLayer)
        {
            collapsedLayer.Width = double.NaN;
            collapsedLayer.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        _isTransitionCollapsedChromeLayoutFrozen = false;
        RefreshCompactViewportClips();
    }

    private void RefreshCompactViewportClips()
    {
        if (CompactTextRollViewport is { ActualWidth: > 0, ActualHeight: > 0 } rollViewport)
        {
            UpdateElementRectangleClip(
                rollViewport,
                new Windows.Foundation.Size(rollViewport.ActualWidth, rollViewport.ActualHeight));
        }

        if (CompactIdentityDimLayer is { ActualWidth: > 0, ActualHeight: > 0 } dimLayer)
        {
            UpdateElementRectangleClip(
                dimLayer,
                new Windows.Foundation.Size(dimLayer.ActualWidth, dimLayer.ActualHeight));
        }
    }

    private bool ShouldSkipCompactViewportClipDuringTransition(
        FrameworkElement viewport,
        SizeChangedEventArgs e) =>
        _isTransitionCollapsedChromeLayoutFrozen &&
        viewport.Clip is RectangleGeometry &&
        e.PreviousSize.Width > 0 &&
        Math.Abs(e.PreviousSize.Height - e.NewSize.Height) < 0.5;
}
