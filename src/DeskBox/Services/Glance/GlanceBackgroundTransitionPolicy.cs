using DeskBox.Models;

namespace DeskBox.Services;

internal readonly record struct GlanceBackgroundTransitionPlan(
    TimeSpan Duration,
    bool AnimateIncomingFadeIn,
    bool AnimateOutgoingFadeOut);

/// <summary>
/// Pure policy for Glance background image transitions.
///
/// In Fill mode with opaque photos (the common case), fading both layers
/// simultaneously with Source-Over compositing causes a 25% midpoint alpha dip
/// (p + (1 - p)^2 = 0.75 at p = 0.5) that exposes the underlying widget
/// backdrop as a visible flash. Keeping the outgoing layer opaque at ZIndex 0
/// while only fading the ZIndex-1 incoming layer 0 -> 1 keeps total opacity at
/// 1.0 throughout the transition.
///
/// When Fit mode (letterboxing) or image transparency can leave parts of the
/// outgoing layer uncovered, outgoing fades out with an EaseIn curve while
/// incoming fades in with EaseOut, keeping overlap opacity >= ~96.5% while
/// smoothly clearing non-overlapping edges.
/// </summary>
internal static class GlanceBackgroundTransitionPolicy
{
    internal const byte OpaqueCoverageThreshold = 250;

    /// <summary>
    /// Bounded head-start to let the parallel 40x40 luminance/palette analysis
    /// finish before starting a photo transition so adaptive scrim/text colors
    /// crossfade in lockstep with the photo instead of snapping afterward.
    /// </summary>
    internal static readonly TimeSpan AnalysisSyncBudget = TimeSpan.FromMilliseconds(80);

    public static TimeSpan ResolveDuration(GlanceTransitionSpeed speed) =>
        TimeSpan.FromMilliseconds(speed switch
        {
            GlanceTransitionSpeed.Fast => 170,
            GlanceTransitionSpeed.Relaxed => 520,
            _ => 300
        });

    public static GlanceBackgroundTransitionPlan BuildPlan(
        GlanceTransitionSpeed speed,
        GlanceImageFitMode imageFit,
        string? incomingPath,
        GlanceImageAnalysis? incomingAnalysis,
        bool incomingOnTop = true)
    {
        bool fadeBoth = ShouldFadeOutgoing(imageFit, incomingPath, incomingAnalysis);
        return new GlanceBackgroundTransitionPlan(
            ResolveDuration(speed),
            AnimateIncomingFadeIn: incomingOnTop || fadeBoth,
            AnimateOutgoingFadeOut: !incomingOnTop || fadeBoth);
    }

    public static bool ShouldFadeOutgoing(
        GlanceImageFitMode imageFit,
        string? incomingPath,
        GlanceImageAnalysis? incomingAnalysis)
    {
        if (imageFit == GlanceImageFitMode.Fit)
        {
            return true;
        }

        return MayContainTransparency(incomingPath, incomingAnalysis);
    }

    public static bool MayContainTransparency(
        string? path,
        GlanceImageAnalysis? analysis)
    {
        if (analysis is not null)
        {
            if (!analysis.HasPalette)
            {
                return true;
            }

            if (analysis.CoverageGrid is { Length: > 0 } coverage)
            {
                for (int i = 0; i < coverage.Length; i++)
                {
                    if (coverage[i] < OpaqueCoverageThreshold)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string extension = Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Number of CompositionTarget.Rendering ticks to keep the outgoing layer
    /// behind the newly visible incoming layer on non-animated switches so the
    /// freshly opened ImageBrush uploads its GPU surface before outgoing is dropped.
    /// </summary>
    public static int GetDeferredCleanupRenderFrames(GlanceImageFitMode imageFit) =>
        imageFit == GlanceImageFitMode.Fit ? 1 : 2;
}
