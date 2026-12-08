using DeskBox.Contracts;
using Microsoft.UI.Xaml;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class MusicWidgetContent : IWidgetFullBleedCornerContent
{
    private CornerRadius? _hostContentCornerRadius;
    private bool _hostRoundsTopCorners = true;
    private bool _lastReportedOpaqueCornerFill;

    public event Action? OuterCornerFillOpacityChanged;

    /// <summary>
    /// Only MinimalLayout paints a 100% opaque surface across all 4 corners.
    /// ArtworkBackdrop ("根据封面取色") is a translucent 35%→12.5%→0% glaze over
    /// MaterialBackdropSurface, so the shell backdrop must stay un-inset behind it.
    /// </summary>
    public bool HasOpaqueOuterCornerFill =>
        _isMinimalLayout && !IsLyricsOverlayActive;

    public void ApplyHostContentCornerRadius(CornerRadius contentCornerRadius)
    {
        _hostContentCornerRadius = contentCornerRadius;
        if (contentCornerRadius.BottomLeft > 0 || contentCornerRadius.BottomRight > 0)
        {
            _hostRoundsTopCorners = contentCornerRadius.TopLeft > 0 || contentCornerRadius.TopRight > 0;
        }

        ApplyAlbumArtCornerRadius();
    }

    private CornerRadius ResolveEffectiveCardCornerRadius()
    {
        double vmOuter = ViewModel is { } viewModel
            ? Math.Max(0, viewModel.ArtworkBackdropCornerRadius.TopLeft)
            : 8;
        if (_hostContentCornerRadius is not { } hostRadius)
        {
            return new CornerRadius(vmOuter);
        }

        if (Math.Abs(hostRadius.BottomLeft - vmOuter) < 0.01)
        {
            return hostRadius;
        }

        double top = _hostRoundsTopCorners ? vmOuter : 0;
        return new CornerRadius(top, top, vmOuter, vmOuter);
    }

    private void NotifyOuterCornerFillOpacityIfChanged()
    {
        bool current = HasOpaqueOuterCornerFill;
        if (_lastReportedOpaqueCornerFill == current)
        {
            return;
        }

        _lastReportedOpaqueCornerFill = current;
        OuterCornerFillOpacityChanged?.Invoke();
    }
}
