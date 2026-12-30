using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class TodoCardSurfaceTests
{
    [Theory]
    [InlineData(true, WidgetForegroundSettings.ModeDark)]
    [InlineData(false, WidgetForegroundSettings.ModeLight)]
    public void ForegroundOverrideKeepsTaskTextReadableAgainstEitherDesktop(bool dark, string mode)
    {
        var palette = WidgetWindowBase.ResolveForegroundPalette(mode, default,
            dark ? ElementTheme.Dark : ElementTheme.Light, false);
        Color card = TodoCardSurface.Resolve(NativeCard(dark), palette.Primary, palette.OverlaySurface, dark, false);
        Assert.InRange(card.A, (byte)1, (byte)254);
        foreach (var desktop in new[] { Gray(0), Gray(255) })
        {
            Color visible = AccentColorHelper.BlendOpaqueRgb(desktop, card, card.A / 255d);
            Assert.True(WidgetWindowBase.ComputeContrastRatio(palette.Primary, visible) >= 4.5);
            Color completed = AccentColorHelper.BlendOpaqueRgb(visible, palette.Primary, .62);
            Assert.True(WidgetWindowBase.ComputeContrastRatio(completed, visible) >= 3);
            Color hover = AccentColorHelper.BlendOpaqueRgb(visible, dark ? Gray(255) : Gray(0), .06);
            Assert.True(WidgetWindowBase.ComputeContrastRatio(palette.Primary, hover) >= 4.5);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FollowsThemeAndHighContrastWithoutReplacingTitleOrTabColors(bool dark)
    {
        var palette = WidgetWindowBase.ResolveForegroundPalette(WidgetForegroundSettings.ModeFollowTheme,
            default, dark ? ElementTheme.Dark : ElementTheme.Light, false);
        var card = NativeCard(dark);
        Assert.Equal(card, TodoCardSurface.Resolve(card, palette.Primary, palette.OverlaySurface, dark, false));
        Color system = Color.FromArgb(255, 21, 35, 71);
        Assert.Equal(system, TodoCardSurface.Resolve(card, palette.Primary, system, dark, true));
    }

    [Fact]
    public void CustomColorsChooseAnAdequateNeutralSurface()
    {
        foreach (byte value in new byte[] { 0, 24, 78, 111, 119, 128, 153, 188, 220, 255 })
        {
            Color foreground = Gray(value);
            bool useDark = WidgetWindowBase.ShouldUseDarkOverlaySurface(foreground);
            var plate = useDark ? WidgetWindowBase.DarkOverlaySurfaceColor : WidgetWindowBase.LightOverlaySurfaceColor;
            var result = TodoCardSurface.Resolve(NativeCard(!useDark), foreground, plate, !useDark, false);
            Color actual = AccentColorHelper.BlendOpaqueRgb(useDark ? Gray(255) : Gray(0), result, result.A / 255d);
            Assert.True(WidgetWindowBase.ComputeContrastRatio(foreground, actual) >= 4.5);
        }
    }

    private static Color NativeCard(bool dark) => Color.FromArgb(dark ? (byte)13 : (byte)179, 255, 255, 255);
    private static Color Gray(byte value) => Color.FromArgb(255, value, value, value);
}
