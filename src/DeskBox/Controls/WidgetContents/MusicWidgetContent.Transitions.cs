using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Controls.WidgetContents;

// One outgoing layer per visual. A new change immediately retires the old layer;
// no bitmap copies, per-frame XAML work or unbounded animation completion handlers.
internal sealed class MusicCrossfade
{
    private FrameworkElement? _outgoing;
    public void Clear()
    {
        if (_outgoing is not { } old) return;
        _outgoing = null;
        if (old.Parent is Panel panel) panel.Children.Remove(old);
    }

    public void Show(FrameworkElement target, FrameworkElement outgoing, int ms)
    {
        Clear();
        if (target.Parent is not Panel panel || !target.IsLoaded) return;
        int index = panel.Children.IndexOf(target);
        if (index < 0) return;
        outgoing.IsHitTestVisible = false;
        outgoing.Margin = target.Margin;
        Grid.SetRow(outgoing, Grid.GetRow(target));
        Grid.SetColumn(outgoing, Grid.GetColumn(target));
        panel.Children.Insert(index + 1, outgoing);
        _outgoing = outgoing;
        AnimateOpacity(outgoing, 1f, 0f, ms);
        _ = RetireAsync(outgoing, ms);
    }

    private async Task RetireAsync(FrameworkElement outgoing, int ms)
    {
        await Task.Delay(ms + 30);
        if (ReferenceEquals(_outgoing, outgoing)) Clear();
    }

    internal static void AnimateOpacity(FrameworkElement element, float from, float to, int ms)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        using var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, from);
        fade.InsertKeyFrame(1, to);
        fade.Duration = TimeSpan.FromMilliseconds(ms);
        visual.StopAnimation("Opacity");
        visual.Opacity = to;
        visual.StartAnimation("Opacity", fade);
    }
}

public sealed partial class MusicWidgetContent
{
    private readonly MusicCrossfade _coverFade = new();
    private readonly MusicCrossfade _backdropFade = new();
    private readonly MusicCrossfade _lyricFade = new();
    private ImageSource? _lastArtwork;
    private Color? _lastBackdrop;
    private string _lastInline = "";
    private TextBlock? _pulsingLyric;

    private void StopLyricPulse()
    {
        if (_pulsingLyric is not { } old) return;
        _pulsingLyric = null;
        var visual = ElementCompositionPreview.GetElementVisual(old);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1f;
    }

    private void UpdateLyricPulse()
    {
        var current = _isMinimalLayout ? MinimalLyricText : _isRecordLayout ? RecordLyricText :
            _isRecordHorizontalLayout ? RecordHorizontalLyricText : SubtitleTextBlock;
        if (ViewModel is not { IsPlaying: true, IsLyricRest: true } ||
            current?.IsLoaded != true || !CanTransition || IsLyricsOverlayActive)
        {
            StopLyricPulse();
            return;
        }
        if (ReferenceEquals(current, _pulsingLyric)) return;
        StopLyricPulse();
        _pulsingLyric = current;
        var visual = ElementCompositionPreview.GetElementVisual(current);
        using var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.InsertKeyFrame(0f, 0.94f);
        pulse.InsertKeyFrame(0.5f, 0.55f);
        pulse.InsertKeyFrame(1f, 0.94f);
        pulse.Duration = TimeSpan.FromSeconds(2.4);
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }

    private bool CanTransition => !_isDisposed && IsLoaded && _isHostWindowVisible && !_isHostCompactCollapsed &&
        !IsParkedForCompositorPressure && AreSystemAnimationsEnabled();

    private void ClearMusicTransitions()
    {
        _coverFade.Clear();
        _backdropFade.Clear();
        _lyricFade.Clear();
        StopLyricPulse();
        _lastArtwork = null;
        _lastInline = "";
        _lastBackdrop = null;
        RecordVinylDisc?.ClearCoverFade();
        RecordHorizontalVinylDisc?.ClearCoverFade();
    }

    private void QueueArtworkTransition()
    {
        var previous = _lastArtwork;
        _lastArtwork = ViewModel?.ThumbnailImage;
        if (ReferenceEquals(previous, _lastArtwork)) return;
        _coverFade.Clear();
        if (!CanTransition || _lastArtwork is null) return;
        Border? target = IsLyricsOverlayActive ? LyricsOverlayBackdropImage :
            _isMinimalLayout ? MinimalArtworkImage : AlbumArtworkImage;
        if (target is null || !target.IsLoaded) return;
        if (previous is null)
        {
            if (!IsLyricsOverlayActive) MusicCrossfade.AnimateOpacity(target, 0f, 1f, 350);
            return;
        }
        _coverFade.Show(target, new Border
        {
            CornerRadius = target.CornerRadius,
            Background = new ImageBrush { ImageSource = previous, Stretch = Stretch.UniformToFill, Opacity = target.Opacity }
        }, 350);
    }

    private void TransitionBackdrop()
    {
        Color? previous = _lastBackdrop;
        _lastBackdrop = ViewModel?.ArtworkBackdropStartColor;
        if (previous is not Color color || _lastBackdrop == previous || !CanTransition ||
            ArtworkBackdrop.Visibility != Visibility.Visible) return;
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = color });
        brush.GradientStops.Add(new GradientStop { Offset = 0.48, Color = Color.FromArgb(0x20, color.R, color.G, color.B) });
        brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Color.FromArgb(0, color.R, color.G, color.B) });
        _backdropFade.Show(ArtworkBackdrop, new Border { Background = brush, CornerRadius = ArtworkBackdrop.CornerRadius }, 600);
    }

    private void TransitionText()
    {
        if (!CanTransition || IsLyricsOverlayActive || ViewModel?.HasPlayableMedia != true) return;
        void Enter(Grid? host)
        {
            if (host?.IsLoaded != true) return;
            MusicCrossfade.AnimateOpacity(host, 0f, 1f, 200);
            ElementCompositionPreview.SetIsTranslationEnabled(host, true);
            var visual = ElementCompositionPreview.GetElementVisual(host);
            using var shift = visual.Compositor.CreateVector3KeyFrameAnimation();
            shift.InsertKeyFrame(0, new Vector3(0, 4, 0));
            shift.InsertKeyFrame(1, Vector3.Zero);
            shift.Duration = TimeSpan.FromMilliseconds(200);
            visual.StartAnimation("Translation", shift);
        }
        if (_isMinimalLayout) Enter(MinimalTitleMarqueeHost);
        else if (_isRecordLayout) { Enter(RecordTitleMarqueeHost); Enter(RecordArtistMarqueeHost); }
        else if (_isRecordHorizontalLayout) { Enter(RecordHorizontalTitleMarqueeHost); Enter(RecordHorizontalArtistMarqueeHost); }
        else { Enter(TitleMarqueeHost); Enter(ControlsArtistMarqueeHost); }
    }

    private void TransitionLyric()
    {
        string previous = _lastInline;
        _lastInline = ViewModel?.InlineLyricText ?? "";
        if (previous == _lastInline || !CanTransition || IsLyricsOverlayActive) return;
        StopLyricPulse();
        var current = _isMinimalLayout ? MinimalLyricText : _isRecordLayout ? RecordLyricText :
            _isRecordHorizontalLayout ? RecordHorizontalLyricText : SubtitleTextBlock;
        if (current?.IsLoaded != true || current.Parent is not Grid host) return;
        if (previous.Length > 0)
            _lyricFade.Show(current, new TextBlock
            {
                Text = previous, TextAlignment = current.TextAlignment, Foreground = current.Foreground,
                FontSize = current.FontSize, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            }, 130);
        if (_lastInline.Length > 0) MusicCrossfade.AnimateOpacity(current, 0f, 1f, 250);
        if (current.Visibility == Visibility.Collapsed)
        {
            foreach (var child in host.Children)
                if (child is Grid marquee) MusicCrossfade.AnimateOpacity(marquee, 0f, 1f, 250);
        }
        UpdateLyricPulse();
    }
}
