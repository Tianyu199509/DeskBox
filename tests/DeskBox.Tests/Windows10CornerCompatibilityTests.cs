namespace DeskBox.Tests;

public sealed class Windows10CornerCompatibilityTests
{
    [Fact]
    public void EffectiveCornerPolicy_IsUsedByWindowCapsuleAndPopupSurfaces()
    {
        string widgetBounds = Read("src/DeskBox/Views/WidgetWindowBase.Bounds.cs");
        string widgetCollapse = Read("src/DeskBox/Views/WidgetWindowBase.Collapse.cs");
        string searchPopup = Read("src/DeskBox/Views/SearchPopupWindow.xaml.cs");
        string stackPopover = Read(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackPopover.cs");

        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            widgetBounds,
            StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            widgetCollapse,
            StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCompactMediaCornerMode",
            widgetCollapse,
            StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            searchPopup,
            StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            stackPopover,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EffectiveCornerPolicy_IsUsedByMusicWeatherAndGlanceInnerSurfaces()
    {
        string musicViewModel = Read("src/DeskBox/ViewModels/MusicWidgetViewModel.cs");
        string musicContent = Read(
            "src/DeskBox/Controls/WidgetContents/MusicWidgetContent.xaml.cs");
        string weatherViewModel = Read("src/DeskBox/ViewModels/WeatherWidgetViewModel.cs");
        string weatherContent = Read(
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml");
        string weatherCodeBehind = Read(
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml.cs");
        string weatherAot = Read(
            "src/DeskBox/ViewModels/WeatherViewModels.AotBindableProperties.cs");
        string glanceViewModel = Read("src/DeskBox/ViewModels/GlanceWidgetViewModel.cs");

        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            musicViewModel,
            StringComparison.Ordinal);
        Assert.Contains("ApplyAlbumArtCornerRadius", musicContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Math.Max(8, size * 0.12)", musicContent, StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            weatherViewModel,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "CornerRadius=\"{Binding WidgetCornerRadius}\"",
            weatherContent,
            StringComparison.Ordinal);
        Assert.Contains(
            "ApplyRichSkinCornerRadius",
            weatherCodeBehind,
            StringComparison.Ordinal);
        Assert.Contains("RichBackdrop.CornerRadius", weatherCodeBehind, StringComparison.Ordinal);
        Assert.Contains("LoadingOverlay.CornerRadius", weatherCodeBehind, StringComparison.Ordinal);
        Assert.Contains("nameof(WidgetCornerRadius)", weatherAot, StringComparison.Ordinal);
        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreference",
            glanceViewModel,
            StringComparison.Ordinal);
        Assert.Contains(
            "WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(preference)",
            musicViewModel,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "WidgetCornerPreferenceRound => 10",
            musicViewModel,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "WidgetCornerPreferenceSmall => 6",
            musicViewModel,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DeskBox.Services.SettingsService.WidgetCornerPreferenceSquare, 0.0)]
    [InlineData(DeskBox.Services.SettingsService.WidgetCornerPreferenceSmall, 4.0)]
    [InlineData(DeskBox.Services.SettingsService.WidgetCornerPreferenceRound, 8.0)]
    [InlineData(DeskBox.Services.SettingsService.WidgetCornerPreferenceLarge, 16.0)]
    public void AllFourCornerTiers_MatchExactlyAcrossShellMusicAndWeatherWithCoverTintAndRichSkin(
        string tier,
        double expectedRadius)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-corner-tiers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new DeskBox.Services.SettingsService(Path.Combine(tempDir, "settings.json"));
            settingsService.Settings.WidgetCornerPreference = tier;
            var localization = new DeskBox.Services.LocalizationService(settingsService);

            double shellOuter = DeskBox.Services.WidgetCompactBoundsCalculator.ResolveOuterCornerRadius(
                DeskBox.Services.WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
                    settingsService.Settings.WidgetCornerPreference));

            using var musicVm = new DeskBox.ViewModels.MusicWidgetViewModel(
                new DeskBox.Models.WidgetConfig { WidgetKind = DeskBox.Models.WidgetKind.Music },
                new DeskBox.Services.MusicSessionService(),
                localization,
                settingsService);
            using var weatherVm = new DeskBox.ViewModels.WeatherWidgetViewModel(
                new DeskBox.Models.WidgetConfig { WidgetKind = DeskBox.Models.WidgetKind.Weather },
                new DeskBox.Services.WeatherService(),
                localization,
                settingsService);

            Assert.Equal(expectedRadius, shellOuter);
            Assert.Equal(expectedRadius, musicVm.ArtworkBackdropCornerRadius.TopLeft);
            Assert.Equal(expectedRadius, weatherVm.WidgetCornerRadius.TopLeft);

            // Toggling Music cover color extraction ("根据封面取色") and Weather Rich/Standard
            // skins must keep exact outer corner radius alignment across all 4 tiers.
            settingsService.Settings.MusicUseArtworkBackdrop = false;
            musicVm.ApplyAppearance();
            Assert.False(musicVm.UseArtworkBackdrop);
            Assert.Equal(expectedRadius, musicVm.ArtworkBackdropCornerRadius.TopLeft);

            settingsService.Settings.MusicUseArtworkBackdrop = true;
            musicVm.ApplyAppearance();
            Assert.True(musicVm.UseArtworkBackdrop);
            Assert.Equal(expectedRadius, musicVm.ArtworkBackdropCornerRadius.TopLeft);

            settingsService.Settings.Weather.WeatherSkin = DeskBox.Services.SettingsService.WeatherSkinStandard;
            weatherVm.ApplyAppearance();
            Assert.False(weatherVm.UsesRichSkin);
            Assert.Equal(expectedRadius, weatherVm.WidgetCornerRadius.TopLeft);

            settingsService.Settings.Weather.WeatherSkin = DeskBox.Services.SettingsService.WeatherSkinRich;
            weatherVm.ApplyAppearance();
            Assert.True(weatherVm.UsesRichSkin);
            Assert.Equal(expectedRadius, weatherVm.WidgetCornerRadius.TopLeft);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Win10Compatibility_PreservesPersistedRequestedCornerPreference()
    {
        string compatibility = Read(
            "src/DeskBox/Services/WindowsCompatibilityService.cs");
        string settings = Read("src/DeskBox/Services/SettingsService.cs");

        Assert.Contains(
            "ResolveEffectiveWidgetCornerPreferenceForBuild",
            compatibility,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ResolveEffectiveWidgetCornerPreference",
            settings,
            StringComparison.Ordinal);
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));
}
