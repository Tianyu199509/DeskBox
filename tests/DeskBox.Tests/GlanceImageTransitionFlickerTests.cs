using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for Glance image-switching flicker fixes:
/// 1. Z-ordered opaque-backing transitions (no 25% Source-Over midpoint dip in Fill mode).
/// 2. Committing final local property values before Storyboard.Stop() so HoldEnd clocks
///    never revert to pre-transition Opacity/RenderTransform values.
/// 3. Deferred outgoing-layer cleanup on non-animated switches so freshly opened
///    ImageBrush textures upload before the previous layer is cleared.
/// 4. Bounded parallel luminance/palette sync and smooth ColorAnimation transitions
///    plus non-redundant ViewModel property notifications.
/// 5. Double-buffered compact (capsule) background loading.
/// </summary>
public sealed class GlanceImageTransitionFlickerTests
{
    [Theory]
    [InlineData(@"C:\photos\sunset.jpg")]
    [InlineData(@"C:\photos\sunset.jpeg")]
    [InlineData(@"C:\photos\sunset.bmp")]
    public void TransitionPolicy_FillModeWithOpaqueFormat_KeepsOutgoingOpaqueWithoutFadeOut(string path)
    {
        GlanceBackgroundTransitionPlan plan = GlanceBackgroundTransitionPolicy.BuildPlan(
            GlanceTransitionSpeed.Standard,
            GlanceImageFitMode.Fill,
            path,
            incomingAnalysis: null);

        Assert.False(plan.AnimateOutgoingFadeOut);
        Assert.Equal(TimeSpan.FromMilliseconds(300), plan.Duration);
    }

    [Fact]
    public void TransitionPolicy_FillModeWithAnalyzedOpaquePng_KeepsOutgoingOpaqueWithoutFadeOut()
    {
        GlanceImageAnalysis opaquePng = CreateAnalysis(coverageValue: 255, hasPalette: true);

        GlanceBackgroundTransitionPlan plan = GlanceBackgroundTransitionPolicy.BuildPlan(
            GlanceTransitionSpeed.Fast,
            GlanceImageFitMode.Fill,
            @"C:\photos\wallpaper.png",
            opaquePng);

        Assert.False(plan.AnimateOutgoingFadeOut);
        Assert.Equal(TimeSpan.FromMilliseconds(170), plan.Duration);
    }

    [Fact]
    public void TransitionPolicy_FillModeWithTransparentImageOrUnanalyzedPng_FadesOutgoingSafely()
    {
        GlanceImageAnalysis transparentPng = CreateAnalysis(coverageValue: 180, hasPalette: true);
        GlanceImageAnalysis emptyAlphaPng = CreateAnalysis(coverageValue: 0, hasPalette: false);

        Assert.True(GlanceBackgroundTransitionPolicy.ShouldFadeOutgoing(
            GlanceImageFitMode.Fill,
            @"C:\photos\sticker.png",
            transparentPng));
        Assert.True(GlanceBackgroundTransitionPolicy.ShouldFadeOutgoing(
            GlanceImageFitMode.Fill,
            @"C:\photos\empty.png",
            emptyAlphaPng));
        Assert.True(GlanceBackgroundTransitionPolicy.ShouldFadeOutgoing(
            GlanceImageFitMode.Fill,
            @"C:\photos\unknown.png",
            incomingAnalysis: null));
        Assert.True(GlanceBackgroundTransitionPolicy.ShouldFadeOutgoing(
            GlanceImageFitMode.Fill,
            @"C:\photos\unknown.webp",
            incomingAnalysis: null));
    }

    [Fact]
    public void TransitionPolicy_FitMode_AlwaysFadesOutgoingToClearLetterboxEdges()
    {
        GlanceImageAnalysis opaqueJpg = CreateAnalysis(coverageValue: 255, hasPalette: true);

        GlanceBackgroundTransitionPlan plan = GlanceBackgroundTransitionPolicy.BuildPlan(
            GlanceTransitionSpeed.Relaxed,
            GlanceImageFitMode.Fit,
            @"C:\photos\portrait.jpg",
            opaqueJpg);

        Assert.True(plan.AnimateOutgoingFadeOut);
        Assert.Equal(TimeSpan.FromMilliseconds(520), plan.Duration);
    }

    [Fact]
    public void TransitionPolicy_DeferredCleanupFrames_MatchesFitMode()
    {
        Assert.Equal(2, GlanceBackgroundTransitionPolicy.GetDeferredCleanupRenderFrames(GlanceImageFitMode.Fill));
        Assert.Equal(1, GlanceBackgroundTransitionPolicy.GetDeferredCleanupRenderFrames(GlanceImageFitMode.Fit));
    }

    [Fact]
    public void CompactBackgroundState_FirstLoadPromotesImmediately_ThenDoubleBuffersSwitches()
    {
        var state = new GlanceCompactBackgroundState();
        var firstBitmap = new object();
        var secondBitmap = new object();

        GlanceCompactBackgroundRequest? first = state.BeginRequest(@"C:\photos\a.jpg", 480);
        Assert.NotNull(first);
        Assert.True(first!.Value.IsInitialImmediateLoad);
        state.AttachStartedLoad(first.Value, firstBitmap);
        Assert.Same(firstBitmap, state.ActiveImage);
        Assert.False(state.HasPending);

        // Same path and width is a no-op.
        Assert.Null(state.BeginRequest(@"C:\photos\a.jpg", 480));

        // Switching to a new photo keeps the previous decoded image active until opened.
        GlanceCompactBackgroundRequest? second = state.BeginRequest(@"C:\photos\b.jpg", 480);
        Assert.NotNull(second);
        Assert.False(second!.Value.IsInitialImmediateLoad);
        state.AttachStartedLoad(second.Value, secondBitmap);
        Assert.Same(firstBitmap, state.ActiveImage);
        Assert.True(state.HasPending);

        // Duplicate request while decoding is deduplicated.
        Assert.Null(state.BeginRequest(@"C:\photos\b.jpg", 480));

        // Completing promotes the replacement.
        Assert.True(state.TryCompletePending(second.Value.Token));
        Assert.Same(secondBitmap, state.ActiveImage);
        Assert.Equal(@"C:\photos\b.jpg", state.ActivePath);
        Assert.False(state.HasPending);
    }

    [Fact]
    public void CompactBackgroundState_FlippingBackFailureAndClear_HandleStaleTokensSafely()
    {
        var state = new GlanceCompactBackgroundState();
        var firstBitmap = new object();
        var secondBitmap = new object();
        var thirdBitmap = new object();

        GlanceCompactBackgroundRequest first = state.BeginRequest(@"C:\photos\a.jpg", 480)!.Value;
        state.AttachStartedLoad(first, firstBitmap);

        // Start switching to B, then flip back to A before B finishes.
        GlanceCompactBackgroundRequest second = state.BeginRequest(@"C:\photos\b.jpg", 480)!.Value;
        state.AttachStartedLoad(second, secondBitmap);
        Assert.Null(state.BeginRequest(@"C:\photos\a.jpg", 480));
        Assert.False(state.HasPending);
        Assert.False(state.TryCompletePending(second.Token));
        Assert.Same(firstBitmap, state.ActiveImage);

        // Failed pending decode preserves the active frame.
        GlanceCompactBackgroundRequest third = state.BeginRequest(@"C:\photos\c.jpg", 480)!.Value;
        state.AttachStartedLoad(third, thirdBitmap);
        state.OnFailed(third.Token);
        Assert.False(state.HasPending);
        Assert.Same(firstBitmap, state.ActiveImage);
        Assert.False(state.TryCompletePending(third.Token));

        // Clear invalidates any in-flight pending decode.
        GlanceCompactBackgroundRequest fourth = state.BeginRequest(@"C:\photos\d.jpg", 480)!.Value;
        state.AttachStartedLoad(fourth, thirdBitmap);
        state.Clear();
        Assert.Null(state.ActiveImage);
        Assert.False(state.HasPending);
        Assert.False(state.TryCompletePending(fourth.Token));
    }

    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, true)]
    public void FixedPhotoSlots_KeepAnOpaqueBackingInBothDirections(
        bool incomingOnTop, bool fit, bool fadeIncoming, bool fadeOutgoing)
    {
        var plan = GlanceBackgroundTransitionPolicy.BuildPlan(GlanceTransitionSpeed.Relaxed,
            fit ? GlanceImageFitMode.Fit : GlanceImageFitMode.Fill, "photo.jpg", null, incomingOnTop);
        Assert.Equal(fadeIncoming, plan.AnimateIncomingFadeIn);
        Assert.Equal(fadeOutgoing, plan.AnimateOutgoingFadeOut);
    }

    [Fact]
    public void PhotoSlots_KeepPaintOrderAndClipWhenOutgoingFrameRetires()
    {
        var xaml = System.Xml.Linq.XDocument.Load(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/GlanceWidgetContent.xaml"));
        var name = System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var layer = xaml.Descendants().Single(n => (string?)n.Attribute(name) == "BackgroundImageLayer");
        Assert.Equal(new[] { "PhotoSlotA", "PhotoSlotB" }, layer.Elements().Select(e => (string?)e.Attribute(name)));
        Assert.All(layer.Elements(), slot => Assert.Equal("0", (string?)slot.Attribute("Opacity")));
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/GlanceWidgetContent.xaml.cs"));
        string transition = source[source.IndexOf("private void RunTransition(", StringComparison.Ordinal)..
            source.IndexOf("private void ApplyBackgroundBrushOptions(", StringComparison.Ordinal)];
        Assert.DoesNotContain("SetZIndex", transition);
        Assert.DoesNotContain("Clip =", transition);
        Assert.Contains("ScheduleDeferredOutgoingCleanup(outgoing, renderFrames: 1);", transition);
        Assert.Contains("CompositionScopedBatch", transition);
        Assert.Contains("GlanceBackgroundTransitionPolicy.BuildPlan(", transition);
        Assert.Contains("if (plan.AnimateIncomingFadeIn)", transition);
        Assert.Contains("if (plan.AnimateOutgoingFadeOut)", transition);
        Assert.Contains("front.StartAnimation(\"Translation\", motion);", transition);
        Assert.Contains("front.StartAnimation(\"Scale\", motion);", transition);
        Assert.DoesNotContain("new Storyboard()", source);
        Assert.Contains("TryWarmImageAnalysisWithinBudgetAsync(", source);
        Assert.Contains("LerpColor(", source);
        Assert.Contains("CompositionTarget.Rendering += handler;", source);
    }

    [Fact]
    public void GlanceAdapterAndViewModel_WireDoubleBufferedCompactSwitchAndDeduplicatedFlags()
    {
        string adapter = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/GlanceWidgetContentAdapter.cs"));
        string viewModel = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/GlanceWidgetViewModel.cs"));

        Assert.Contains("GlanceCompactBackgroundState", adapter, StringComparison.Ordinal);
        Assert.Contains("TryCompletePending(request.Token)", adapter, StringComparison.Ordinal);
        Assert.Contains("ViewModel.NotifyCompactBackgroundReady();", adapter, StringComparison.Ordinal);

        Assert.Contains("internal void NotifyCompactBackgroundReady()", viewModel, StringComparison.Ordinal);
        Assert.Contains("if (oldHasVisibleCurrentImage != HasVisibleCurrentImage)", viewModel, StringComparison.Ordinal);
        Assert.Contains("if (oldShowNonCalendarImageReadability != ShowNonCalendarImageReadability)", viewModel, StringComparison.Ordinal);
    }

    private static GlanceImageAnalysis CreateAnalysis(byte coverageValue, bool hasPalette)
    {
        byte[] lum = Enumerable.Repeat((byte)128, 64).ToArray();
        byte[] bright = Enumerable.Repeat((byte)0, 64).ToArray();
        byte[] cov = Enumerable.Repeat(coverageValue, 64).ToArray();
        return new GlanceImageAnalysis(
            new GlanceImagePalette(
                Windows.UI.Color.FromArgb(0xFF, 0x40, 0x60, 0x80),
                Windows.UI.Color.FromArgb(0xFF, 0x20, 0x30, 0x40)),
            lum,
            bright,
            8,
            8,
            1920,
            1080,
            CoverageGrid: cov,
            HasPalette: hasPalette);
    }
}
