using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class Win10FramePacingAndBackdropPolicyTests
{
    [Theory]
    [InlineData(60, 16.67)]
    [InlineData(120, 8.33)]
    [InlineData(144, 6.94)]
    [InlineData(165, 6.06)]
    [InlineData(240, 4.17)]
    [InlineData(360, 2.78)]
    [InlineData(500, 2.0)]
    [InlineData(30, 33.33)]
    [InlineData(24, 41.67)]
    [InlineData(0, 16.67)]
    [InlineData(-5, 16.67)]
    public void ResolveFrameTickInterval_MatchesNativeRefreshCadence(
        int refreshRateHz,
        double expectedMs)
    {
        TimeSpan interval = WidgetDisplayRefreshRatePolicy.ResolveFrameTickInterval(refreshRateHz);
        Assert.Equal(expectedMs, interval.TotalMilliseconds, precision: 2);
    }

    [Fact]
    public void ResolveFrameTickInterval_PreservesFractionalRefreshRate()
    {
        double refreshRate = WidgetDisplayRefreshRatePolicy.ResolveRationalRate(60000, 1001);
        TimeSpan interval = WidgetDisplayRefreshRatePolicy.ResolveFrameTickInterval(refreshRate);
        Assert.Equal(
            1001d / 60,
            interval.TotalMilliseconds,
            precision: 3);
    }

    [Theory]
    [InlineData(10.40, 6.94, false)]
    [InlineData(10.42, 6.94, true)]
    [InlineData(15, 10, false)]
    [InlineData(15.01, 10, true)]
    public void IsOverrun_RequiresMoreThanOneAndAHalfFrameBudgets(
        double intervalMs, double frameBudgetMs, bool expected)
    {
        Assert.Equal(expected, WidgetCompactAnimationFrameTracker.IsOverrun(intervalMs, frameBudgetMs));
    }

    [Fact]
    public void BackdropSimplification_KeepsFrostedGlassByDefault()
    {
        Assert.False(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            recentOverrunMask: 0,
            performanceMode: PerformanceSettingsPolicy.ModeBalanced));
    }

    [Fact]
    public void BackdropSimplification_ResourceSaverForcesTintOnlyAccent()
    {
        Assert.True(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            recentOverrunMask: 0,
            performanceMode: PerformanceSettingsPolicy.ModeResourceSaver));
    }

    [Fact]
    public void BackdropSimplification_RequiresSustainedRecentOverruns()
    {
        long twentyFourOverruns = (1L << 24) - 1;
        Assert.True(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            twentyFourOverruns,
            PerformanceSettingsPolicy.ModeBalanced));
        long twentyThreeOverruns = (1L << 23) - 1;
        Assert.False(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            twentyThreeOverruns,
            PerformanceSettingsPolicy.ModeBalanced));
    }

    [Theory]
    [InlineData(true, true, 0.5, Win32Helper.ACCENT_ENABLE_ACRYLICBLURBEHIND)]
    [InlineData(true, true, 0.005, Win32Helper.ACCENT_ENABLE_BLURBEHIND)]
    [InlineData(true, false, 0.5, Win32Helper.ACCENT_ENABLE_TRANSPARENTGRADIENT)]
    [InlineData(true, false, 0.005, Win32Helper.ACCENT_ENABLE_TRANSPARENTGRADIENT)]
    [InlineData(false, true, 0.0, Win32Helper.ACCENT_DISABLED)]
    [InlineData(false, true, 0.5, Win32Helper.ACCENT_ENABLE_GRADIENT)]
    public void ResolveAccentState_CoversInteractionSimplificationMatrix(
        bool enabled,
        bool blurEnabled,
        double opacity,
        int expectedState)
    {
        Assert.Equal(expectedState, Win32Helper.ResolveAccentState(enabled, blurEnabled, opacity));
    }

    [Fact]
    public void LegacyAccentSimplificationPolicy_RequiresSustainedOverrunsOrResourceSaver()
    {
        Assert.False(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            recentOverrunMask: 0,
            performanceMode: PerformanceSettingsPolicy.ModeBalanced));
        Assert.True(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            recentOverrunMask: 0,
            performanceMode: PerformanceSettingsPolicy.ModeResourceSaver));
        Assert.True(InteractionBackdropSimplificationPolicy.ShouldSimplify(
            recentOverrunMask: (1L << 24) - 1,
            performanceMode: PerformanceSettingsPolicy.ModeBalanced));
    }

    [Theory]
    [InlineData(0x1414u, 0x008Cu, 0u, true)]
    [InlineData(0x1414u, 0x5353u, 0u, true)]
    [InlineData(0x8086u, 0x9A49u, 0x2u, true)]
    [InlineData(0x8086u, 0x9A49u, 0u, false)]
    [InlineData(0x10DEu, 0x2684u, 0u, false)]
    [InlineData(0x1002u, 0x744Cu, 0u, false)]
    public void IsSoftwareOrSyntheticDxgiAdapter_IdentifiesWarpAndHyperVSyntheticWithoutHardwareFalsePositives(
        uint vendorId,
        uint deviceId,
        uint flags,
        bool expectedSoftware)
    {
        Assert.Equal(
            expectedSoftware,
            CustomWidgetNativeMetrics.IsSoftwareOrSyntheticDxgiAdapter(vendorId, deviceId, flags));
    }
}
