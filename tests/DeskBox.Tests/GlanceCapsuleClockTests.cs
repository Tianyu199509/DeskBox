using DeskBox.Controls;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class GlanceCapsuleClockTests
{
    private static WidgetCompactPresentation Clock(string title) =>
        new(title, "Friday", "clock", "", UseStackedText: true, EnableMarquee: true,
            LiveStateKey: "glance-1|Friday|photo-a|auto", UseFullBleedBackground: true,
            FullBleedOverlayOpacity: .25, UseUniformFullBleedOverlay: true, IsClockCaption: true);

    [Fact]
    public void TimeOnlyUpdatesDoNotRestartLiveOrBackgroundAnimations()
    {
        var now = Clock("9:59:59");
        Assert.True(Clock("10:00:00").IsClockTickFrom(now));
        var next = Clock("10:00:01");
        Assert.False((next with { Summary = "Saturday" }).IsClockTickFrom(now));
        Assert.False((next with { LiveStateKey = "glance-2|Friday|photo-a|auto" }).IsClockTickFrom(now));
        Assert.False((next with { UseLightForeground = true }).IsClockTickFrom(now));
        Assert.False((next with { FullBleedOverlayOpacity = .55 }).IsClockTickFrom(now));
        Assert.False((next with { FullBleedBackgroundOpacity = .8 }).IsClockTickFrom(now));
        Assert.False((next with { UseFullBleedBackground = false }).IsClockTickFrom(now));
        Assert.False((next with { IsClockCaption = false }).IsClockTickFrom(now));
        Assert.False(next.IsClockTickFrom(now with { IsClockCaption = false }));
    }

    [Fact]
    public void FailedInitialFrameFallsBackOnceAndCanRetryAfterFileReplacement()
    {
        var state = new GlanceCompactBackgroundState();
        var first = state.BeginRequest("photo", 480, 1)!.Value;
        state.AttachStartedLoad(first, new object());
        Assert.True(state.OnFailed(first.Token));
        Assert.Null(state.ActiveImage);
        for (int i = 0; i < 60; i++) Assert.Null(state.BeginRequest("photo", 480, 1));
        var fixedFile = state.BeginRequest("photo", 480, 2)!.Value;
        object frame = new();
        state.AttachStartedLoad(fixedFile, frame);
        Assert.False(state.OnFailed(first.Token));
        Assert.Same(frame, state.ActiveImage);
        Assert.Null(state.BeginRequest("photo", 480, 2));
        state.Clear();
        Assert.False(state.OnFailed(fixedFile.Token));
        Assert.NotNull(state.BeginRequest("photo", 480, 2));
    }

    [Fact]
    public void ChangingDpiAndSwitchingWidgetsCannotPublishStaleFrames()
    {
        var state = new GlanceCompactBackgroundState();
        var first = state.BeginRequest("first", 320, 1)!.Value;
        object original = new();
        state.AttachStartedLoad(first, original);
        var resized = state.BeginRequest("first", 600, 1)!.Value;
        state.AttachStartedLoad(resized, new object());
        Assert.False(state.OnFailed(resized.Token));
        Assert.Same(original, state.ActiveImage);
        Assert.Null(state.BeginRequest("first", 600, 1));
        var next = state.BeginRequest("second", 600, 1)!.Value;
        state.AttachStartedLoad(next, new object());
        state.Clear();
        var rebound = state.BeginRequest("third", 600, 2)!.Value;
        object current = new();
        state.AttachStartedLoad(rebound, current);
        Assert.False(state.TryCompletePending(next.Token));
        Assert.False(state.OnFailed(next.Token));
        Assert.Same(current, state.ActiveImage);
    }

    [Fact]
    public void HostKeepsClockDigitsOutOfTheLiveKeyAndCommitsTheFinalOpacityBeforeAnimation()
    {
        string host = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"));
        int start = host.IndexOf("private WidgetCompactPresentation CreateGlanceCompactPresentation(", StringComparison.Ordinal);
        int key = host.IndexOf("LiveStateKey: string.Join(", start, StringComparison.Ordinal);
        string clock = host[key..host.IndexOf("UseLightForeground:", key, StringComparison.Ordinal)];
        Assert.Contains("viewModel.Config.Id", clock);
        Assert.DoesNotContain("viewModel.TimeText", clock);
        string shell = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/WidgetShell.xaml.cs"));
        string apply = shell[shell.IndexOf("private void ApplyCompactPresentationCore(", StringComparison.Ordinal)..
            shell.IndexOf("internal void ClearCompactBitmaps()", StringComparison.Ordinal)];
        int tick = apply.IndexOf("presentation.IsClockTickFrom(previous)", StringComparison.Ordinal);
        Assert.True(tick >= 0 && apply.IndexOf("return;", tick, StringComparison.Ordinal) <
            apply.IndexOf("ApplyFullBleedVisibility(useFullBleed)", StringComparison.Ordinal));
        string fade = shell[shell.IndexOf("private void ApplyFullBleedVisibility(bool visible)", StringComparison.Ordinal)..
            shell.IndexOf("private double ResolveFullBleedOverlayOpacity()", StringComparison.Ordinal)];
        int begin = fade.IndexOf("_compactFullBleedVisibilityStoryboard.Begin(", StringComparison.Ordinal);
        Assert.Contains("CompactFullBleedBackground.Opacity = targetBgOpacity", fade[..begin]);
        Assert.Contains("CompactFullBleedOverlay.Opacity = targetOverlayOpacity", fade[..begin]);
        Assert.Contains("From = fromBackground", fade[..begin]);
        Assert.Contains("From = fromOverlay", fade[..begin]);
        Assert.DoesNotContain("onCompleted:", fade);
    }
}
