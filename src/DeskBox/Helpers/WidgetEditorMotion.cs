using System.Numerics;
using System.Runtime.CompilerServices;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace DeskBox.Helpers;

/// <summary>
/// Entry feedback for the two desktop editors. Only animate the incoming surface,
/// after the state change. Never wait for an outgoing visual to finish or delay focus.
/// </summary>
internal static class WidgetEditorMotion
{
    private sealed class Animated { }
    private static readonly ConditionalWeakTable<UIElement, Animated> s_animated = new();

    internal static void Reveal(UIElement? element) => Play(element, 0, -4, 120, 0.72f);

    internal static float Navigate(UIElement? element, bool forward)
    {
        float direction = element is FrameworkElement { FlowDirection: FlowDirection.RightToLeft } ? -1 : 1;
        float offset = direction * (forward ? 10 : -8);
        return Play(element, offset, 0, 150, 0.74f) ? offset : 0;
    }

    internal static void Added(UIElement? element) => Play(element, 0, -3, 130, 0.70f);

    // Recycled containers and drafts reopened during a running animation must
    // never inherit a previous offset. Do not create visuals for untouched rows.
    internal static void Reset(UIElement? element)
    {
        if (element is null || !s_animated.Remove(element)) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 1f;
            element.Translation = Vector3.Zero;
        }
        catch (Exception error)
        {
            App.LogVerbose($"[WidgetEditorMotion] Detached element: {error.HResult:X8}");
        }
    }

    private static bool Play(UIElement? element, float x, float y, int milliseconds, float initialOpacity)
    {
        Reset(element);
        if (element is null || element.Visibility != Visibility.Visible ||
            !WindowsCompatibilityService.ShouldAnimate) return false;

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(x, y, 0));
            slide.InsertKeyFrame(1f, Vector3.Zero, ease);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, initialOpacity);
            fade.InsertKeyFrame(1f, 1f, ease);
            slide.Duration = fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
            s_animated.Add(element, new Animated());
            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
            return true;
        }
        catch (Exception error)
        {
            Reset(element);
            App.LogVerbose($"[WidgetEditorMotion] Entrance skipped: {error.HResult:X8}");
            return false;
        }
    }
}
