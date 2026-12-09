using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class GlanceAdaptiveTextColorTests
{
    [Fact]
    public void ExtractLuminanceGrid_DistinguishesBrightTopAndDarkBottom()
    {
        const int width = 16;
        const int height = 16;
        byte[] pixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            byte channel = y < height / 2 ? (byte)245 : (byte)16;
            for (int x = 0; x < width; x++)
            {
                int index = ((y * width) + x) * 4;
                pixels[index] = channel;
                pixels[index + 1] = channel;
                pixels[index + 2] = channel;
                pixels[index + 3] = 255;
            }
        }

        (byte[] luminanceGrid, byte[] brightRatioGrid) =
            GlanceImagePaletteService.ExtractLuminanceGrid(pixels, width, height);

        Assert.Equal(64, luminanceGrid.Length);
        Assert.Equal(64, brightRatioGrid.Length);
        Assert.True(luminanceGrid[0] > 220);
        Assert.Equal(255, brightRatioGrid[0]);
        Assert.True(luminanceGrid[(7 * 8) + 0] < 10);
        Assert.Equal(0, brightRatioGrid[(7 * 8) + 0]);
    }

    [Fact]
    public void ResolveAppearance_PhotoClockBottomLeftSamplesLowerLeftRoiNotBrightSky()
    {
        GlanceImageAnalysis skyOverForest = CreateSplitVerticalAnalysis(
            topLuminance: 245,
            topBrightRatio: 255,
            bottomLuminance: 18,
            bottomBrightRatio: 0);

        GlanceResolvedTextAppearance bottomLeft = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            skyOverForest,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.BottomLeft,
            isCompactCalendar: false,
            viewportWidth: 360,
            viewportHeight: 260,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);

        Assert.True(bottomLeft.UseOverride);
        Assert.Equal(GlanceTextPolarity.LightText, bottomLeft.Polarity);
        Assert.False(bottomLeft.UseLightScrim);

        GlanceResolvedTextAppearance expandedCalendar = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            skyOverForest,
            GlanceStyle.MonthCalendar,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 360,
            viewportHeight: 360,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);

        Assert.True(expandedCalendar.UseOverride);
        Assert.Equal(GlanceTextPolarity.DarkText, expandedCalendar.Polarity);
        Assert.True(expandedCalendar.UseLightScrim);
    }

    [Fact]
    public void MapViewportRegionToImageUv_RespectsImageFocusCropInFillMode()
    {
        // Wide panoramic 4:1 image inside 1:1 viewport: visible horizontal slice is 25% wide.
        var centerRect = new GlanceNormalizedRect(0.2, 0.2, 0.8, 0.8);

        GlanceNormalizedRect leftFocused = GlanceAdaptiveTextColorPolicy.MapViewportRegionToImageUv(
            centerRect,
            viewportWidth: 200,
            viewportHeight: 200,
            sourceWidth: 800,
            sourceHeight: 200,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Left);
        GlanceNormalizedRect rightFocused = GlanceAdaptiveTextColorPolicy.MapViewportRegionToImageUv(
            centerRect,
            viewportWidth: 200,
            viewportHeight: 200,
            sourceWidth: 800,
            sourceHeight: 200,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Right);

        Assert.InRange(leftFocused.Left, 0.049, 0.051);
        Assert.InRange(leftFocused.Right, 0.199, 0.201);
        Assert.InRange(rightFocused.Left, 0.799, 0.801);
        Assert.InRange(rightFocused.Right, 0.949, 0.951);

        // Verify left-bright / right-dark wide photo flips polarity when focus changes.
        GlanceImageAnalysis leftBrightRightDark = CreateSplitHorizontalAnalysis(
            leftLuminance: 245,
            leftBrightRatio: 255,
            rightLuminance: 12,
            rightBrightRatio: 0);

        GlanceResolvedTextAppearance leftResult = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            leftBrightRightDark,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 200,
            viewportHeight: 200,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Left,
            imageOpacity: 1.0);

        GlanceResolvedTextAppearance rightResult = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            leftBrightRightDark,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 200,
            viewportHeight: 200,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Right,
            imageOpacity: 1.0);

        Assert.Equal(GlanceTextPolarity.DarkText, leftResult.Polarity);
        Assert.Equal(GlanceTextPolarity.LightText, rightResult.Polarity);
    }

    [Fact]
    public void ResolveAppearance_CompositesImageOpacityWithHostThemeBackdrop()
    {
        GlanceImageAnalysis darkPhoto = CreateUniformAnalysis(luminance: 10, brightRatio: 0);

        GlanceResolvedTextAppearance opaqueOnLightHost = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            darkPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);

        GlanceResolvedTextAppearance veryTransparentOnLightHost = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            darkPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 0.15);

        Assert.Equal(GlanceTextPolarity.LightText, opaqueOnLightHost.Polarity);
        Assert.Equal(GlanceTextPolarity.DarkText, veryTransparentOnLightHost.Polarity);
    }

    [Fact]
    public void ResolvePolarity_AppliesHysteresisInMidtoneBoundary()
    {
        GlanceTextPolarity enteringFromLight = GlanceAdaptiveTextColorPolicy.ResolvePolarity(
            effectiveLuminance: 0.33,
            brightPixelRatio: 0.45,
            previousPolarity: GlanceTextPolarity.LightText);
        GlanceTextPolarity stayingFromDark = GlanceAdaptiveTextColorPolicy.ResolvePolarity(
            effectiveLuminance: 0.33,
            brightPixelRatio: 0.45,
            previousPolarity: GlanceTextPolarity.DarkText);

        Assert.Equal(GlanceTextPolarity.LightText, enteringFromLight);
        Assert.Equal(GlanceTextPolarity.DarkText, stayingFromDark);
    }

    [Fact]
    public void ResolveAppearance_RespectsModesHighContrastAndFallbacks()
    {
        GlanceImageAnalysis brightPhoto = CreateUniformAnalysis(luminance: 245, brightRatio: 255);

        GlanceResolvedTextAppearance highContrast = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Light,
            isHighContrast: true,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);
        Assert.False(highContrast.UseOverride);

        GlanceResolvedTextAppearance followWidget = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.FollowWidget,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            brightPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);
        Assert.False(followWidget.UseOverride);

        GlanceResolvedTextAppearance noVisibleImage = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: false,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            brightPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);
        Assert.False(noVisibleImage.UseOverride);

        GlanceResolvedTextAppearance shellOverride = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: true,
            isHostDarkTheme: false,
            brightPhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);
        Assert.False(shellOverride.UseOverride);

        GlanceResolvedTextAppearance explicitDark = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Dark,
            isHighContrast: false,
            hasVisibleImage: false,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            analysis: null,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 320,
            viewportHeight: 240,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0);
        Assert.True(explicitDark.UseOverride);
        Assert.Equal(GlanceTextPolarity.DarkText, explicitDark.Polarity);
        Assert.True(explicitDark.UseLightScrim);

        bool? compactBright = GlanceAdaptiveTextColorPolicy.ResolveCompactUseLightForeground(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightPhoto,
            imageOpacity: 1.0);
        Assert.Equal(false, compactBright);

        bool? compactFollowWidget = GlanceAdaptiveTextColorPolicy.ResolveCompactUseLightForeground(
            GlanceTextColorMode.FollowWidget,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightPhoto,
            imageOpacity: 1.0);
        Assert.Null(compactFollowWidget);
    }

    [Fact]
    public void AdaptiveTextColor_WiringKeepsCalendarCardsIsolatedAndSyncsOnTransition()
    {
        string glanceXaml = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/GlanceWidgetContent.xaml"));
        string glanceCodeBehind = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/GlanceWidgetContent.xaml.cs"));
        string settingsXaml = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/SettingsSections/GlanceWidgetSettingsSection.xaml"));
        string settingsCodeBehind = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/SettingsSections/GlanceWidgetSettingsSection.xaml.cs"));
        string searchCatalog = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/SettingsSearchCatalog.cs"));

        Assert.Contains("x:Key=\"GlancePhotoPrimaryTextBrush\"", glanceXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"GlancePhotoSecondaryTextBrush\"", glanceXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"HostForegroundProbe\"", glanceXaml, StringComparison.Ordinal);
        Assert.Contains("GlanceAdaptiveTextColorPolicy.ResolveAppearance", glanceCodeBehind, StringComparison.Ordinal);
        Assert.Contains("_displayedBackgroundPath = path;", glanceCodeBehind, StringComparison.Ordinal);
        Assert.Contains("TextColorComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Glance.TextColor.Title", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Glance.TextColor.Adaptive", settingsCodeBehind, StringComparison.Ordinal);
        Assert.Contains("Glance.TextColor.FollowWidget", settingsCodeBehind, StringComparison.Ordinal);
        Assert.Contains("Glance.TextColor.Title", searchCatalog, StringComparison.Ordinal);
    }

    private static GlanceImageAnalysis CreateUniformAnalysis(byte luminance, byte brightRatio)
    {
        byte[] lum = Enumerable.Repeat(luminance, 64).ToArray();
        byte[] bright = Enumerable.Repeat(brightRatio, 64).ToArray();
        return new GlanceImageAnalysis(
            new GlanceImagePalette(
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80),
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80)),
            lum,
            bright,
            8,
            8,
            1920,
            1080);
    }

    private static GlanceImageAnalysis CreateSplitVerticalAnalysis(
        byte topLuminance,
        byte topBrightRatio,
        byte bottomLuminance,
        byte bottomBrightRatio)
    {
        byte[] lum = new byte[64];
        byte[] bright = new byte[64];
        for (int y = 0; y < 8; y++)
        {
            bool isTop = y < 4;
            for (int x = 0; x < 8; x++)
            {
                int index = (y * 8) + x;
                lum[index] = isTop ? topLuminance : bottomLuminance;
                bright[index] = isTop ? topBrightRatio : bottomBrightRatio;
            }
        }

        return new GlanceImageAnalysis(
            new GlanceImagePalette(
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80),
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80)),
            lum,
            bright,
            8,
            8,
            1920,
            1080);
    }

    private static GlanceImageAnalysis CreateSplitHorizontalAnalysis(
        byte leftLuminance,
        byte leftBrightRatio,
        byte rightLuminance,
        byte rightBrightRatio)
    {
        byte[] lum = new byte[64];
        byte[] bright = new byte[64];
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                bool isLeft = x < 4;
                int index = (y * 8) + x;
                lum[index] = isLeft ? leftLuminance : rightLuminance;
                bright[index] = isLeft ? leftBrightRatio : rightBrightRatio;
            }
        }

        return new GlanceImageAnalysis(
            new GlanceImagePalette(
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80),
                Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80)),
            lum,
            bright,
            8,
            8,
            800,
            200);
    }

    [Fact]
    public void ExtractLuminanceGrid_SmallImageBelow8x8_PopulatesAllCellsWithoutBlackHoles()
    {
        byte[] pixels = new byte[4 * 4 * 4];
        for (int i = 0; i < 4 * 4; i++)
        {
            pixels[(i * 4) + 0] = 250;
            pixels[(i * 4) + 1] = 250;
            pixels[(i * 4) + 2] = 250;
            pixels[(i * 4) + 3] = 255;
        }

        (byte[] lum, byte[] bright, byte[] cov) =
            GlanceImagePaletteService.ExtractLuminanceGridWithCoverage(pixels, 4, 4, 8, 8);

        Assert.Equal(64, lum.Length);
        Assert.All(lum, static v => Assert.True(v >= 230));
        Assert.All(bright, static v => Assert.Equal(255, v));
        Assert.All(cov, static v => Assert.Equal(255, v));
    }

    [Fact]
    public void SampleEffectiveLuminance_FitModeLetterboxBar_FallsBackToHostBackdrop()
    {
        GlanceImageAnalysis wideDarkPhoto = CreateSplitVerticalAnalysis(
            topLuminance: 10,
            topBrightRatio: 0,
            bottomLuminance: 10,
            bottomBrightRatio: 0);
        IReadOnlyList<GlanceWeightedRegion> topBand = [new(new GlanceNormalizedRect(0.05, 0.02, 0.95, 0.16), 1.0)];

        (double lum, double bright) = GlanceAdaptiveTextColorPolicy.SampleEffectiveLuminance(
            wideDarkPhoto,
            topBand,
            viewportWidth: 400,
            viewportHeight: 400,
            fit: GlanceImageFitMode.Fit,
            focus: GlanceImageFocus.Center,
            imageOpacity: 1.0,
            isHostDarkTheme: false);

        Assert.True(lum >= 0.65);
        Assert.Equal(1.0, bright, 3);
    }

    [Fact]
    public void SampleEffectiveLuminance_ZeroCoverage_UsesHostBackdrop()
    {
        byte[] zeros = new byte[64];
        var transparentAnalysis = new GlanceImageAnalysis(
            new GlanceImagePalette(
                Windows.UI.Color.FromArgb(0xFF, 0, 0, 0),
                Windows.UI.Color.FromArgb(0xFF, 0, 0, 0)),
            zeros,
            zeros,
            8,
            8,
            400,
            400,
            CoverageGrid: zeros,
            HasPalette: false);

        GlanceResolvedTextAppearance lightHost = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: false,
            analysis: transparentAnalysis,
            effectiveStyle: GlanceStyle.MonthCalendar,
            alignment: GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 400,
            viewportHeight: 300,
            imageFit: GlanceImageFitMode.Fill,
            imageFocus: GlanceImageFocus.Center,
            imageOpacity: 1.0);

        Assert.Equal(GlanceTextPolarity.DarkText, lightHost.Polarity);
    }

    [Theory]
    [InlineData("FollowTheme", "FollowTheme", false)]
    [InlineData("Dark", "FollowTheme", false)]
    [InlineData("Custom", null, true)]
    [InlineData("FollowTheme", "Light", true)]
    [InlineData("FollowTheme", "Dark", true)]
    [InlineData("FollowTheme", "Custom", true)]
    public void AdaptiveMode_UsesEffectiveForegroundRatherThanPresenceOfSavedKey(
        string globalMode, string? widgetMode, bool fixedColor)
    {
        var config = new WidgetConfig { Id = "photo", WidgetKind = WidgetKind.Glance };
        var settings = new AppSettings { WidgetForegroundMode = globalMode };
        WidgetForegroundSettings.SetModeOverride(config, widgetMode);
        bool hasFixedColor = WidgetForegroundSettings.HasExplicitNonDefaultForeground(config, settings);
        Assert.Equal(fixedColor, hasFixedColor);
        foreach (byte level in new byte[] { 16, 225 })
        {
            var result = GlanceAdaptiveTextColorPolicy.ResolveAppearance(GlanceTextColorMode.Adaptive,
                false, true, false, true, CreateUniformAnalysis(level, level), GlanceStyle.PhotoClock,
                GlancePhotoClockAlignment.Center, false, 253, 196, GlanceImageFitMode.Fill,
                GlanceImageFocus.Center, 1, null, hasFixedColor);
            Assert.Equal(!fixedColor, result.UseOverride);
            if (!fixedColor)
                Assert.Equal(level == 16 ? GlanceTextPolarity.LightText : GlanceTextPolarity.DarkText, result.Polarity);
        }
    }

    [Fact]
    public void ResolveAppearance_RespectsExplicitNonDefaultWidgetForeground_WhenAdaptive()
    {
        GlanceImageAnalysis brightWhitePhoto = CreateUniformAnalysis(luminance: 245, brightRatio: 255);
        WidgetConfig config = new()
        {
            Id = "glance-explicit-fg",
            WidgetKind = WidgetKind.Glance
        };
        var settings = new AppSettings();
        Assert.False(WidgetForegroundSettings.HasExplicitNonDefaultForeground(config, settings));

        WidgetForegroundSettings.SetModeOverride(config, WidgetForegroundSettings.ModeCustom);
        Assert.True(WidgetForegroundSettings.HasExplicitNonDefaultForeground(config, settings));

        GlanceResolvedTextAppearance expanded = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightWhitePhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 360,
            viewportHeight: 260,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0,
            previousPolarity: null,
            hasExplicitWidgetForeground: true);
        Assert.False(expanded.UseOverride);

        bool? compact = GlanceAdaptiveTextColorPolicy.ResolveCompactUseLightForeground(
            GlanceTextColorMode.Adaptive,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightWhitePhoto,
            imageOpacity: 1.0,
            hasExplicitWidgetForeground: true);
        Assert.Null(compact);

        // Explicit Glance Light/Dark choice remains honored directly.
        GlanceResolvedTextAppearance explicitDark = GlanceAdaptiveTextColorPolicy.ResolveAppearance(
            GlanceTextColorMode.Dark,
            isHighContrast: false,
            hasVisibleImage: true,
            hasShellCustomBackground: false,
            isHostDarkTheme: true,
            brightWhitePhoto,
            GlanceStyle.PhotoClock,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: false,
            viewportWidth: 360,
            viewportHeight: 260,
            GlanceImageFitMode.Fill,
            GlanceImageFocus.Center,
            imageOpacity: 1.0,
            previousPolarity: null,
            hasExplicitWidgetForeground: true);
        Assert.True(explicitDark.UseOverride);
        Assert.Equal(GlanceTextPolarity.DarkText, explicitDark.Polarity);
    }
}
