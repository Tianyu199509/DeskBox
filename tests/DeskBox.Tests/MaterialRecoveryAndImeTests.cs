using DeskBox.Contracts;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Composition.SystemBackdrops;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class MaterialRecoveryAndImeTests
{
    [Theory]
    [InlineData(true, true, true, SystemBackdropState.Active, false)]
    [InlineData(false, true, true, SystemBackdropState.Active, true)]
    [InlineData(true, true, false, SystemBackdropState.Active, true)]
    [InlineData(true, true, true, SystemBackdropState.Fallback, true)]
    [InlineData(true, true, true, SystemBackdropState.HighContrast, false)]
    [InlineData(true, true, false, null, true)]
    [InlineData(true, false, false, null, false)]
    public void VerifyUsesControllerAndBrushInsteadOfAttachmentAlone(
        bool host, bool required, bool brush, SystemBackdropState? state, bool expected) =>
        Assert.Equal(expected, WidgetWindowBase.ShouldRepairGlass(host, required, brush, state));

    [Theory]
    [InlineData(null, true, false, WidgetMaterialKinds.Acrylic, false)]
    [InlineData(false, true, false, WidgetMaterialKinds.Acrylic, true)]
    [InlineData(true, false, false, WidgetMaterialKinds.AcrylicBase, true)]
    [InlineData(true, true, false, WidgetMaterialKinds.Acrylic, false)]
    [InlineData(false, true, false, WidgetMaterialKinds.Mica, true)]
    [InlineData(false, true, false, WidgetMaterialKinds.LiquidGlass, true)]
    [InlineData(true, false, false, WidgetMaterialKinds.LiquidGlass, true)]
    [InlineData(true, true, true, WidgetMaterialKinds.MicaAlt, true)]
    [InlineData(true, false, false, WidgetMaterialKinds.Solid, false)]
    public void SystemEffectsTransitionsAlsoRecoverAcrylic(
        bool? previous, bool current, bool exitedSaver, string material, bool expected)
    {
        Assert.Equal(expected, MaterialCapabilityAdvisor.ShouldRefreshGlass(previous, current,
            exitedSaver, material, WidgetBackgroundModeKinds.Material));
        Assert.False(MaterialCapabilityAdvisor.ShouldRefreshGlass(previous, current,
            exitedSaver, material, WidgetBackgroundModeKinds.Panorama));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public void OnlyFocusedImeDefersDesktopRepairAndNeverWinD(
        bool composing, bool focused, bool promoted, bool expected) =>
        Assert.Equal(expected, WidgetManager.ShouldDeferImeLayer(composing, focused, promoted));

    [Theory]
    [InlineData("ime-settled", false, true, false)]
    [InlineData("widget-message", false, true, false)]
    [InlineData("foreground", true, false, false)]
    [InlineData("widget-message", true, true, true)]
    public void DeferredShellSettlementRunsExactlyOnceOnFirstEligibleObservation(
        string signal, bool composing, bool focused, bool promoted)
    {
        var signals = new WidgetManager.DeferredDesktopSignals();
        Assert.Null(signals.Observe("recheck", defer: true));
        Assert.Null(signals.Observe("shell-settled", defer: true));
        Assert.Null(signals.Observe("widget-message", defer: true));
        Assert.Null(signals.Observe("recheck", defer: true));
        Assert.Null(signals.Observe("ime-settled", defer: true));
        Assert.Equal("shell-settled", signals.Observe(signal,
            WidgetManager.ShouldDeferImeLayer(composing, focused, promoted)));
        Assert.Equal("foreground", signals.Observe("foreground", defer: false));
    }

    [Theory]
    [InlineData("widget-message", "ime-settled")]
    [InlineData("recheck", "recheck")]
    public void TypingAloneDoesNotSynthesizeAShellSettlement(string signal, string expected)
    {
        var signals = new WidgetManager.DeferredDesktopSignals();
        Assert.Null(signals.Observe(signal, defer: true));
        Assert.Equal(expected, signals.Observe("ime-settled", defer: false));
    }

    [Fact]
    public void AutomaticForegroundProtectsDarkAndLightPlatesButPreservesUserChoice()
    {
        var black = Color.FromArgb(255, 0, 0, 0);
        var white = Color.FromArgb(255, 255, 255, 255);
        const string automatic = WidgetForegroundSettings.ModeFollowTheme;
        Assert.Equal(WidgetForegroundSettings.ModeLight,
            WidgetWindowBase.ResolveReadableMode(automatic, false, false, black));
        Assert.Equal(WidgetForegroundSettings.ModeDark,
            WidgetWindowBase.ResolveReadableMode(automatic, true, false, white));
        Assert.Equal(automatic, WidgetWindowBase.ResolveReadableMode(automatic, true, false, black));
        Assert.Equal(automatic, WidgetWindowBase.ResolveReadableMode(automatic, false, true, black));
        foreach (string explicitMode in new[] { WidgetForegroundSettings.ModeLight,
            WidgetForegroundSettings.ModeDark, WidgetForegroundSettings.ModeCustom })
        {
            Assert.Equal(explicitMode,
                WidgetWindowBase.ResolveReadableMode(explicitMode, false, false, black));
            Assert.Equal(explicitMode,
                WidgetWindowBase.ResolveReadableMode(explicitMode, true, false, white));
        }
    }
}
