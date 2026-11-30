using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Features.Appearance;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Performance;

namespace DeskBox.Tests;

public sealed class Issue677ResourceSaverAndCompositorPressureTests
{
    [Theory]
    // Light Acrylic desktop (< 6 windows) in ResourceSaver: never parks continuous animations.
    [InlineData("ResourceSaver", WidgetMaterialKinds.AcrylicBase, 5, 5, 170, false, false, false)]
    // Boundary == 6 Acrylic windows in ResourceSaver: parks unfocused decorative animations after hover grace.
    [InlineData("ResourceSaver", WidgetMaterialKinds.AcrylicBase, 6, 6, 60, false, true, true)]
    // Issue #677 exact profile: 21 AcrylicBase windows on 170Hz in ResourceSaver while user works elsewhere.
    [InlineData("ResourceSaver", WidgetMaterialKinds.AcrylicBase, 21, 21, 170, false, true, true)]
    // DeskBox itself is foreground: high pressure is recognized, but decorative animations do not park.
    [InlineData("ResourceSaver", WidgetMaterialKinds.AcrylicBase, 21, 21, 170, true, true, false)]
    // Mica with 11 windows at 170Hz (below 12-window boundary): stays continuously animated.
    [InlineData("ResourceSaver", WidgetMaterialKinds.Mica, 11, 0, 170, false, false, false)]
    // Mica with 12 windows at 99Hz (below 100Hz high-refresh boundary): stays continuously animated.
    [InlineData("ResourceSaver", WidgetMaterialKinds.Mica, 12, 0, 99, false, false, false)]
    // Mica with 12 windows at 100Hz (both boundaries met): engages high-pressure unfocused parking.
    [InlineData("ResourceSaver", WidgetMaterialKinds.Mica, 12, 0, 100, false, true, true)]
    // Balanced mode with 21 AcrylicBase windows at 170Hz: user opted into full continuous visuals.
    [InlineData("Balanced", WidgetMaterialKinds.AcrylicBase, 21, 21, 170, false, false, false)]
    // Custom mode does not silently override explicit per-animation toggles.
    [InlineData("Custom", WidgetMaterialKinds.AcrylicBase, 21, 21, 170, false, false, false)]
    public void CompositorPressurePolicy_Evaluate_AppliesResourceSaverWindowAndRefreshRateBoundaries(
        string performanceMode,
        string materialType,
        int visibleWindows,
        int acrylicWindows,
        int refreshHz,
        bool isDeskBoxForeground,
        bool expectedHighPressure,
        bool expectedShouldParkUnfocused)
    {
        CompositorPressureEvaluation result = CompositorPressurePolicy.Evaluate(
            new CompositorPressureInput(
                PerformanceMode: performanceMode,
                MaterialType: materialType,
                BackgroundMode: WidgetBackgroundModeKinds.Material,
                VisibleIndependentWindowCount: visibleWindows,
                VisibleAcrylicWindowCount: acrylicWindows,
                MaxDisplayRefreshRateHz: refreshHz,
                IsDeskBoxForeground: isDeskBoxForeground,
                SupportsMica: true));

        Assert.Equal(expectedHighPressure, result.IsHighCompositorPressure);
        Assert.Equal(expectedShouldParkUnfocused, result.ShouldParkUnfocusedDecorativeAnimations);
        Assert.Equal(3000, CompositorPressurePolicy.IdleHoverParkDelayMilliseconds);
    }

    [Fact]
    public void CompositorPressurePolicy_MultiWindowAcrylicAdvisory_RespectsThresholdsImageModeAndWin10Fallback()
    {
        // Below 8-window threshold -> no advisory.
        Assert.False(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.AcrylicBase,
            WidgetBackgroundModeKinds.Material,
            visibleIndependentWindowCount: 7,
            supportsMica: true));

        // At 8-window boundary with AcrylicBase -> advisory active.
        Assert.True(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.AcrylicBase,
            WidgetBackgroundModeKinds.Material,
            visibleIndependentWindowCount: 8,
            supportsMica: true));

        // Image background modes bypass real-time Acrylic backdrop -> no advisory.
        Assert.False(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.AcrylicBase,
            WidgetBackgroundModeKinds.UnifiedImage,
            visibleIndependentWindowCount: 21,
            supportsMica: true));
        Assert.False(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.AcrylicBase,
            WidgetBackgroundModeKinds.Panorama,
            visibleIndependentWindowCount: 21,
            supportsMica: true));

        // Win11 Mica does not trigger Acrylic advisory; Win10 persisted Mica degrades to Acrylic and recommends Solid.
        Assert.False(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.Mica,
            WidgetBackgroundModeKinds.Material,
            visibleIndependentWindowCount: 21,
            supportsMica: true));
        Assert.True(CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            WidgetMaterialKinds.Mica,
            WidgetBackgroundModeKinds.Material,
            visibleIndependentWindowCount: 21,
            supportsMica: false));

        CompositorPressureEvaluation win11Eval = CompositorPressurePolicy.Evaluate(
            new CompositorPressureInput(
                "ResourceSaver",
                WidgetMaterialKinds.Acrylic,
                WidgetBackgroundModeKinds.Material,
                VisibleIndependentWindowCount: 10,
                VisibleAcrylicWindowCount: 10,
                MaxDisplayRefreshRateHz: 144,
                IsDeskBoxForeground: false,
                SupportsMica: true));
        Assert.True(win11Eval.RecommendMicaAlternative);

        CompositorPressureEvaluation win10Eval = CompositorPressurePolicy.Evaluate(
            new CompositorPressureInput(
                "ResourceSaver",
                WidgetMaterialKinds.Acrylic,
                WidgetBackgroundModeKinds.Material,
                VisibleIndependentWindowCount: 10,
                VisibleAcrylicWindowCount: 10,
                MaxDisplayRefreshRateHz: 144,
                IsDeskBoxForeground: false,
                SupportsMica: false));
        Assert.False(win10Eval.RecommendMicaAlternative);
    }

    [Fact]
    public void AppearanceSettingsViewModel_MultiWindowAcrylicAdvisory_BranchesWin11VsWin10AndUpdatesLive()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settingsService = new SettingsService(tempRoot);
            settingsService.MutateGraphUnderLock(() =>
            {
                settingsService.Settings.WidgetShell.WidgetMaterialType = WidgetMaterialKinds.AcrylicBase;
                settingsService.Settings.WidgetShell.WidgetBackgroundMode = WidgetBackgroundModeKinds.Material;
            });

            var coordinator = new AppearanceSettingsCoordinator(settingsService);
            var vm = new AppearanceSettingsViewModel(coordinator, key => $"loc:{key}");

            // Win11 with 21 independent AcrylicBase windows: shows Win11 Mica/grouping message.
            vm.UpdateHostEnvironment(
                windows10Compatibility: false,
                supportsNativeCorners: true,
                supportedMaterialKinds:
                [
                    WidgetMaterialKinds.Acrylic,
                    WidgetMaterialKinds.AcrylicBase,
                    WidgetMaterialKinds.Mica,
                    WidgetMaterialKinds.MicaAlt,
                    WidgetMaterialKinds.Solid
                ],
                visibleIndependentWindowCount: 21);

            Assert.True(vm.ShowMultiWindowAcrylicAdvisory);
            Assert.Equal("loc:Display.Material.MultiWindowAcrylic.Title", vm.MultiWindowAcrylicAdvisoryTitle);
            Assert.Equal("loc:Display.Material.MultiWindowAcrylic.Win11Body", vm.MultiWindowAcrylicAdvisoryMessage);

            // Switching to Mica on Win11 dismisses the advisory immediately.
            vm.MaterialType = WidgetMaterialKinds.Mica;
            Assert.False(vm.ShowMultiWindowAcrylicAdvisory);

            // Switching back to Acrylic on Win10 shows the Win10 Solid/grouping message (no Mica mention).
            vm.MaterialType = WidgetMaterialKinds.Acrylic;
            vm.UpdateHostEnvironment(
                windows10Compatibility: true,
                supportsNativeCorners: false,
                supportedMaterialKinds:
                [
                    WidgetMaterialKinds.Acrylic,
                    WidgetMaterialKinds.AcrylicBase,
                    WidgetMaterialKinds.Solid
                ],
                visibleIndependentWindowCount: 12);

            Assert.True(vm.ShowMultiWindowAcrylicAdvisory);
            Assert.Equal("loc:Display.Material.MultiWindowAcrylic.Win10Body", vm.MultiWindowAcrylicAdvisoryMessage);

            vm.MaterialType = WidgetMaterialKinds.Solid;
            Assert.False(vm.ShowMultiWindowAcrylicAdvisory);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void CompositorPressureCoordinator_NotifiesSubscribersOnlyWhenStateChanges()
    {
        CompositorPressureEvaluation original = CompositorPressureCoordinator.Current;
        int notifications = 0;
        void Handler() => notifications++;
        CompositorPressureCoordinator.StateChanged += Handler;
        try
        {
            var next = new CompositorPressureEvaluation(
                IsHighCompositorPressure: true,
                ShouldParkUnfocusedDecorativeAnimations: true,
                ShouldShowMultiWindowAcrylicAdvisory: true,
                RecommendMicaAlternative: true,
                VisibleIndependentWindowCount: 21,
                VisibleAcrylicWindowCount: 21,
                MaxDisplayRefreshRateHz: 170);

            Assert.True(CompositorPressureCoordinator.Update(next));
            Assert.Equal(1, notifications);
            Assert.Equal(next, CompositorPressureCoordinator.Current);

            // Identical snapshot must be a no-op with zero redundant notifications.
            Assert.False(CompositorPressureCoordinator.Update(next));
            Assert.Equal(1, notifications);
        }
        finally
        {
            CompositorPressureCoordinator.StateChanged -= Handler;
            CompositorPressureCoordinator.Update(original);
        }
    }

    [Fact]
    public void MusicSpectrumAutoFallback_UsesZeroLayoutSymmetricWaveUnderResourceSaverAndPreservesExplicitAurora()
    {
        Assert.Equal(
            SettingsService.MusicSpectrumStyleSymmetricWave,
            MusicWidgetContent.ResolveStandardControlsAutoSpectrumFallback(
                PerformanceSettingsPolicy.ModeResourceSaver));
        Assert.Equal(
            SettingsService.MusicSpectrumStyleAuroraSilk,
            MusicWidgetContent.ResolveStandardControlsAutoSpectrumFallback(
                PerformanceSettingsPolicy.ModeBalanced));
        Assert.Equal(
            SettingsService.MusicSpectrumStyleAuroraSilk,
            MusicWidgetContent.ResolveStandardControlsAutoSpectrumFallback(
                PerformanceSettingsPolicy.ModeCustom));

        // Explicit AuroraSilk selection still wins even when ResourceSaver auto-fallback is SymmetricWave.
        Assert.True(MusicWidgetContent.TryResolveSpectrumMode(
            MusicSpectrumStyles.AuroraSilk,
            MusicWidgetContent.ResolveStandardControlsAutoSpectrumFallback(
                PerformanceSettingsPolicy.ModeResourceSaver),
            out MusicSpectrumMode explicitMode));
        Assert.Equal(MusicSpectrumMode.AuroraSilk, explicitMode);
    }

    [Fact]
    public void DeepReclaimCooldownRetryDelay_SleepsAcrossRemainingCooldownInsteadOfFiveSecondWakeLoop()
    {
        TimeSpan remaining = TimeSpan.FromSeconds(87.4);
        TimeSpan delay = App.ResolveDeepReclaimCooldownRetryDelay(
            remaining,
            backoffAttempt: 1,
            baseRetryDelaySeconds: 5,
            maxRetryDelaySeconds: 60);

        Assert.Equal(remaining + TimeSpan.FromMilliseconds(250), delay);

        TimeSpan fallbackBackoff = App.ResolveDeepReclaimCooldownRetryDelay(
            TimeSpan.Zero,
            backoffAttempt: 2,
            baseRetryDelaySeconds: 5,
            maxRetryDelaySeconds: 60);
        Assert.Equal(TimeSpan.FromSeconds(10), fallbackBackoff);
    }

    [Fact]
    public void Issue677EngineContracts_EnforceDemandDrivenLayoutShadowExclusionBackgroundHooksAndSilenceSleep()
    {
        string renderWindow = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.RenderWindow.cs"));
        Assert.Contains("SyncRenderWindowLayoutTracking();", renderWindow, StringComparison.Ordinal);
        Assert.Contains("scrollViewer.ExtentHeight > scrollViewer.ViewportHeight", renderWindow, StringComparison.Ordinal);

        string textShadow = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Helpers/WidgetTextShadow.cs"));
        Assert.Contains("!attachment.IsPlacementExcluded &&", textShadow, StringComparison.Ordinal);
        Assert.Contains("attachment.IsPlacementExcluded = true;", textShadow, StringComparison.Ordinal);

        string occlusion = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/MonitorOcclusionTracker.cs"));
        Assert.Contains("\"DeskBox.MonitorOcclusionHook\"", occlusion, StringComparison.Ordinal);
        Assert.Contains("public void SetPaused(bool paused)", occlusion, StringComparison.Ordinal);

        string interaction = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.WindowInteraction.cs"));
        int occStart = interaction.IndexOf("internal void SuspendContentForMonitorOcclusion()", StringComparison.Ordinal);
        int occEnd = interaction.IndexOf("private void UpdatePersistedVisibility(", occStart, StringComparison.Ordinal);
        Assert.True(occStart >= 0 && occEnd > occStart);
        string occBlock = interaction[occStart..occEnd];
        Assert.Contains("WidgetShellControl.SuspendVisualActivity();", occBlock, StringComparison.Ordinal);
        Assert.Contains("WidgetShellControl.ResumeVisualActivity();", occBlock, StringComparison.Ordinal);

        string quickCapture = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.InlineComposer.cs"));
        Assert.Contains("ViewModel.Items.Count > 0", quickCapture, StringComparison.Ordinal);

        string spectrum = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/MusicSpectrumControl.cs"));
        Assert.Contains("SustainedSilenceSleepSeconds", spectrum, StringComparison.Ordinal);
        Assert.Contains("SilenceProbeIntervalMs", spectrum, StringComparison.Ordinal);
        Assert.Contains("MusicSpectrumService.Shared.IsMatchedSessionSilent", spectrum, StringComparison.Ordinal);
    }
}
