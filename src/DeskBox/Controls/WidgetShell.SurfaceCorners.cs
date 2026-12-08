using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    private IWidgetFullBleedCornerContent? TryGetCornerSurfaceContent()
    {
        if (_hostedContent is IWidgetFullBleedCornerContent directCornerContent)
        {
            return directCornerContent;
        }

        if (_hostedContent is not null and not WidgetContentAdapterBase &&
            _hostedContent.View is IWidgetFullBleedCornerContent viewCornerContent)
        {
            return viewCornerContent;
        }

        return null;
    }

    private void OnHostedCornerFillOpacityChanged()
    {
        SyncMaterialBackdropCornerRadius();
    }

    private CornerRadius ResolveEffectiveContentCornerRadius()
    {
        double clamped = Math.Max(0, _currentOuterSurfaceCornerRadius);
        return IsOverlayChromeMode
            ? new CornerRadius(clamped)
            : new CornerRadius(0, 0, clamped, clamped);
    }

    private bool ShouldClipContentHostGeometry()
    {
        if (_currentOuterSurfaceCornerRadius <= 0)
        {
            return false;
        }

        // During a horizontal group-member slide or snapshot preview, keep the
        // viewport corner clip active so translating cards stay inside the frame.
        if (OutgoingContentPresenter.Content is not null || _isContentSnapshotTransitionActive)
        {
            return true;
        }

        return TryGetCornerSurfaceContent() is not { OwnsAntiAliasedCornerSurfaces: true };
    }

    private bool HasOpaqueOuterCornerSurface()
    {
        if (_currentOuterSurfaceCornerRadius <= 0)
        {
            return false;
        }

        if (CustomBackgroundColorLayer.Visibility == Visibility.Visible &&
            CustomBackgroundColorLayer.Background is SolidColorBrush fillBrush &&
            fillBrush.Color.A >= 245)
        {
            return true;
        }

        if (CustomBackgroundImageSurface.Visibility == Visibility.Visible ||
            CustomBackgroundPanoramaHost?.Visibility == Visibility.Visible)
        {
            return true;
        }

        if (ShellOutlineBorder.BorderThickness.Left >= 1.0 &&
            ShellOutlineBorder.BorderBrush is SolidColorBrush strokeBrush &&
            strokeBrush.Color.A >= 245)
        {
            return true;
        }

        if (_isCollapsed && !_isCompactTransitionActive)
        {
            if (_compactPresentation is
                {
                    BackgroundColorStart.A: >= 245,
                    BackgroundColorEnd.A: >= 245
                })
            {
                return true;
            }

            if (_compactPresentation is { UseFullBleedBackground: true, Thumbnail: not null } &&
                ResolveFullBleedBackgroundOpacity() >= 0.98)
            {
                return true;
            }

            return false;
        }

        // Opaque content inside Row 1 only covers all 4 outer corners when the
        // shell uses Overlay/Hidden chrome (Row 0 height = 0). In Standard or
        // Compact chrome, Row 0's title bar still relies on MaterialBackdropSurface.
        return IsOverlayChromeMode &&
            !_isCollapsed &&
            TryGetCornerSurfaceContent() is { HasOpaqueOuterCornerFill: true };
    }
}
