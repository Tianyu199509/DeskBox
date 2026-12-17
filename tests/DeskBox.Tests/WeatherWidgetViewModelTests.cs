using DeskBox.Contracts;
using DeskBox.Features.Weather;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.Globalization;
using System.Xml.Linq;

namespace DeskBox.Tests;

public sealed class WeatherWidgetViewModelTests
{
    [Fact]
    public void WeatherTextBlocks_DoNotUseUnreadableFixedFontSizes()
    {
        XDocument document = XDocument.Load(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml"));

        XElement[] undersizedText = document.Descendants()
            .Where(element => element.Name.LocalName == "TextBlock")
            .Where(element =>
                double.TryParse(
                    (string?)element.Attribute("FontSize"),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double fontSize) &&
                fontSize < 12)
            .ToArray();

        Assert.Empty(undersizedText);
    }

    [Fact]
    public void HourlyTypography_UsesAotSafeTypedBindings()
    {
        XDocument document = XDocument.Load(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        XElement hourlyItems = document.Descendants()
            .Single(element =>
                element.Name.LocalName == "ItemsControl" &&
                (string?)element.Attribute(x + "Name") == "ExpandedHourlyItems");

        // When outer layout grids use x:Load, WinUI's XAML compiler emits a zero-initialized
        // FontSizeDeferredValue in DataTemplate x:Bind Connect() before DataContextChanged runs,
        // throwing E_INVALIDARG on TextBlock.FontSize = 0.0. Using {Binding ForecastHourTextSize}
        // backed by WeatherHourViewModel's GeneratedBindableCustomProperty avoids Connect(0.0)
        // while staying AOT-safe.
        Assert.Equal(
            2,
            hourlyItems.Descendants()
                .Count(element =>
                    (string?)element.Attribute("FontSize") ==
                    "{Binding ForecastHourTextSize}"));

        string aotBindableSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WeatherViewModels.AotBindableProperties.cs"));
        Assert.Contains("nameof(ForecastHourTextSize)", aotBindableSource, StringComparison.Ordinal);
        Assert.Contains("public sealed partial class WeatherHourViewModel", aotBindableSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(150, 104)]
    [InlineData(178, 134)]
    public void DetermineLayoutMode_KeepsSmallWidgetsInMini(double width, double contentHeight)
    {
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(width, contentHeight, "Mini");

        Assert.Equal("Mini", layout);
    }

    [Theory]
    [InlineData(190, 145)]
    [InlineData(200, 154)]
    public void DetermineLayoutMode_UsesCompactLayoutFromMediumWidgetSize(double width, double contentHeight)
    {
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(width, contentHeight, "Mini");

        Assert.Equal("Compact", layout);
    }

    [Fact]
    public void DetermineLayoutMode_UsesHysteresisNearMediumBoundary()
    {
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(184, 140, "Compact");

        Assert.Equal("Compact", layout);
    }

    [Fact]
    public void ResponsiveTransition_ExpandingPreselectsFinalLayoutAndIgnoresIntermediateSizes()
    {
        WeatherWidgetViewModel viewModel = CreateViewModel();

        viewModel.UpdateAvailableSize(150, 104);
        viewModel.BeginResponsiveLayoutTransition(320, 260, isCollapsing: false);
        viewModel.UpdateAvailableSize(190, 140);
        viewModel.UpdateAvailableSize(255, 180);

        Assert.Equal("Expanded", viewModel.LayoutMode);

        viewModel.CompleteResponsiveLayoutTransition(320, 260);
        Assert.Equal("Expanded", viewModel.LayoutMode);
    }

    [Fact]
    public void ResponsiveTransition_CollapsingKeepsExpandedLayoutUntilContentIsHidden()
    {
        WeatherWidgetViewModel viewModel = CreateViewModel();

        viewModel.UpdateAvailableSize(320, 260);
        viewModel.BeginResponsiveLayoutTransition(150, 104, isCollapsing: true);
        viewModel.UpdateAvailableSize(255, 180);
        viewModel.UpdateAvailableSize(190, 140);

        Assert.Equal("Expanded", viewModel.LayoutMode);

        viewModel.CompleteResponsiveLayoutTransition(150, 104);
        Assert.Equal("Mini", viewModel.LayoutMode);
    }

    [Theory]
    [InlineData(300, 260)]
    [InlineData(320, 260)]
    [InlineData(420, 360)]
    public void DetermineLayoutMode_UsesExpandedLayoutFromLargeWidgetSize(double width, double contentHeight)
    {
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(width, contentHeight, "Compact");

        Assert.Equal("Expanded", layout);
    }

    [Fact]
    public void DetermineLayoutMode_UsesHysteresisNearExpandedBoundary()
    {
        // Between the downgrade (280x240) and upgrade (300x260) thresholds an
        // already-Expanded widget stays Expanded, avoiding layout flicker.
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(290, 250, "Expanded");

        Assert.Equal("Expanded", layout);
    }

    [Fact]
    public void WeekForecastTemperatures_UseTheSameTextSizeAsDayLabels()
    {
        using WeatherWidgetViewModel viewModel = CreateViewModel();

        viewModel.UpdateAvailableSize(320, 260);

        Assert.Equal(viewModel.WeekDayLabelTextSize, viewModel.WeekTempMaxSize);
        Assert.Equal(viewModel.WeekDayLabelTextSize, viewModel.WeekTempMinSize);
    }

    [Theory]
    [InlineData(275, 250)]
    [InlineData(240, 235)]
    public void DetermineLayoutMode_DowngradesExpandedToCompactWhenShrunk(double width, double contentHeight)
    {
        string layout = WeatherWidgetViewModel.DetermineLayoutMode(width, contentHeight, "Expanded");

        Assert.Equal("Compact", layout);
    }

    [Theory]
    [InlineData(315, 184, "Wide", 0)]
    [InlineData(300, 235, "Wide", 0)]
    [InlineData(300, 260, "Expanded", 1)]
    [InlineData(315, 322, "Expanded", 3)]
    [InlineData(420, 400, "Expanded", 7)]
    public void Overview_FitsCompleteRows(double width, double height, string mode, int days)
    {
        using var vm = CreateViewModel();
        vm.UpdateAvailableSize(width, height);
        Assert.Equal(mode, vm.LayoutMode);
        Assert.Equal(days, vm.OverviewCapacity);
        Assert.Equal(36, vm.HeroIconSize);
        Assert.Equal(84, vm.ExpandedHourlyCardHeight);
        Assert.Equal(days == 0 ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible,
            vm.ViewSwitchVisibility);
    }

    [Fact]
    public void Wide_PresentsHoursAndPreservesThePreferredPage()
    {
        using var vm = CreateViewModel();
        vm.UpdateAvailableSize(315, 322);
        var size = vm.HeroTextSize;
        vm.SetViewMode(true);
        Assert.Equal(size, vm.HeroTextSize);
        Assert.Equal(36, vm.HeroIconSize);
        vm.UpdateAvailableSize(315, 184);
        Assert.True(vm.IsWeekView);
        Assert.Equal(5, Math.Floor((315 - 28) / vm.HourlyCardWidth));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.ForecastVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.WeekForecastVisibility);
        vm.UpdateAvailableSize(315, 322);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.WeekForecastVisibility);
        vm.ShowDetails();
        Assert.Equal(size, vm.HeroTextSize);
        Assert.Equal(36, vm.HeroIconSize);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.DaylightTrackVisibility);
    }

    [Fact]
    public void Overview_UsesTomorrowUntilTheFullWeekFitsAndClearsOldData()
    {
        using var vm = CreateViewModel();
        vm.UpdateAvailableSize(315, 322);
        var data = new WeatherData
        {
            Current = new WeatherCurrent { Temperature = 7 },
            Daily = new WeatherDaily
            {
                Time = Enumerable.Range(0, 7).Select(i => DateTime.Today.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
                TemperatureMin = [4,2,0,-2,-3,-1,-1],
                TemperatureMax = [7,4,3,0,0,0,1],
                WeatherCode = [63,61,0,61,45,3,0]
            },
            Hourly = new WeatherHourly
            {
                Time = ["2026-12-12T12:00"], PrecipitationProbability = [91], Temperature = [6], WeatherCode = [63]
            }
        };
        vm.ApplyWeatherData(data);
        Assert.Equal("7°", vm.HeroTemperature);
        Assert.Contains("4°", vm.TodayRange);
        Assert.Equal("6°", vm.HourlyForecast[0].TemperatureText);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.ExpandedHourlyPrecipVisibility);
        Assert.Equal(3, vm.OverviewCapacity);
        Assert.Equal(6, vm.OverviewDays.Length);
        Assert.Same(vm.DailyForecast[6], vm.OverviewDays[^1]);
        Assert.Same(vm.DailyForecast[1], vm.OverviewDays[0]);
        vm.UpdateAvailableSize(420, 400);
        Assert.Equal(7, vm.OverviewDays.Length);
        Assert.Same(vm.DailyForecast[0], vm.OverviewDays[0]);
        data.Daily = null;
        data.Hourly = null;
        vm.ApplyWeatherData(data);
        Assert.Empty(vm.OverviewDays);
        Assert.Empty(vm.TodayRange);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ExpandedHourlyPrecipVisibility);
    }

    [Fact]
    public void UpdateAvailableSize_DoesNotNotifyWhenResponsiveValuesAreUnchanged()
    {
        WeatherWidgetViewModel viewModel = CreateViewModel();
        viewModel.UpdateAvailableSize(420, 380);

        List<string?> changedProperties = [];
        viewModel.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        viewModel.UpdateAvailableSize(421, 381);

        Assert.Empty(changedProperties);
    }

    [Fact]
    public void UpdateAvailableSize_NotifiesOnlyHeightDerivedValuesThatActuallyChange()
    {
        WeatherWidgetViewModel viewModel = CreateViewModel();
        viewModel.UpdateAvailableSize(320, 360);

        List<string?> changedProperties = [];
        viewModel.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        viewModel.UpdateAvailableSize(320, 340);

        Assert.DoesNotContain(nameof(WeatherWidgetViewModel.DaylightTrackVisibility), changedProperties);
        Assert.DoesNotContain(nameof(WeatherWidgetViewModel.ExpandedHourlyPrecipVisibility), changedProperties);
        Assert.DoesNotContain(nameof(WeatherWidgetViewModel.ExpandedHourlyCardHeight), changedProperties);
        Assert.Contains(nameof(WeatherWidgetViewModel.OverviewDayHeight), changedProperties);
    }

    [Fact]
    public void Details_KeepsWindAndHumidityWithoutSecondaryMetrics()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.WeatherShowSunrise = false;
            settings.Settings.WeatherShowUvIndex = false;
            settings.Settings.WeatherShowPressure = false;

            using var viewModel = new WeatherWidgetViewModel(
                CreateConfig(),
                new WeatherService(),
                TestServices.CreateLocalizationService(),
                settings);

            viewModel.UpdateAvailableSize(320, 300);

            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Visible,
                viewModel.PrimaryMetricsVisibility);
            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Collapsed,
                viewModel.UvIndexVisibility);
            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Collapsed,
                viewModel.SunriseVisibility);
            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Visible,
                viewModel.DetailsTabVisibility);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Details_TabHidesWhenAllMetricsAreDisabled()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.WeatherShowHumidity = false;
            settings.Settings.WeatherShowWind = false;
            settings.Settings.WeatherShowPrecipitation = false;
            settings.Settings.WeatherShowSunrise = false;
            settings.Settings.WeatherShowUvIndex = false;
            settings.Settings.WeatherShowPressure = false;

            using var viewModel = new WeatherWidgetViewModel(
                CreateConfig(),
                new WeatherService(),
                TestServices.CreateLocalizationService(),
                settings);

            viewModel.UpdateAvailableSize(320, 300);

            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Collapsed,
                viewModel.PrimaryMetricsVisibility);
            Assert.Equal(
                Microsoft.UI.Xaml.Visibility.Collapsed,
                viewModel.DetailsTabVisibility);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(10, 9, 10, 11, 28)]
    [InlineData(11.5, 10.5, 11.5, 12.5, 29.5)]
    [InlineData(16, 15, 16, 17, 32)]
    public void Typography_UsesAppearanceTextSizeAsTheBaseline(
        double appearanceTextSize,
        double expectedCaption,
        double expectedBody,
        double expectedTitle,
        double expectedExpandedTemperature)
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.TextSize = appearanceTextSize;
            using var viewModel = new WeatherWidgetViewModel(
                CreateConfig(),
                new WeatherService(),
                TestServices.CreateLocalizationService(),
                settings);

            viewModel.ApplyAppearance();
            // TemperatureTextSize is layout-dependent; use a comfortably
            // expanded surface so this contract verifies the expanded weather
            // presentation shown in the user report rather than the compact
            // constructor fallback size.
            viewModel.UpdateAvailableSize(420, 360);

            Assert.Equal(appearanceTextSize, viewModel.TextSize);
            Assert.Equal(expectedCaption, viewModel.CaptionTextSize);
            Assert.Equal(expectedBody, viewModel.BodyTextSize);
            Assert.Equal(expectedTitle, viewModel.TitleTextSize);
            Assert.Equal(
                expectedExpandedTemperature,
                viewModel.TemperatureTextSize);
            Assert.Equal(
                viewModel.BodyTextSize,
                viewModel.ForecastHourTextSize);
            Assert.Equal(
                viewModel.TitleTextSize,
                viewModel.ForecastTempTextSize);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void SystemTextScale_DowngradesLayoutBeforeTypographyCanBeClipped()
    {
        using WeatherWidgetViewModel viewModel = CreateViewModel();
        viewModel.UpdateAvailableSize(320, 260);
        Assert.Equal("Expanded", viewModel.LayoutMode);

        viewModel.UpdateSystemTextScaleFactor(2.25);

        Assert.Equal("Compact", viewModel.LayoutMode);
        Assert.True(viewModel.ExpandedHourlyCardHeight > 88);

        viewModel.UpdateAvailableSize(150, 104);
        Assert.Equal("Mini", viewModel.LayoutMode);
        Assert.Equal(
            Microsoft.UI.Xaml.Visibility.Collapsed,
            viewModel.MiniHeaderVisibility);
    }

    [Fact]
    public void CompactLayout_HidesSecondaryMetricsWhenHeightIsTight()
    {
        using WeatherWidgetViewModel viewModel = CreateViewModel();

        viewModel.UpdateAvailableSize(200, 154);
        Assert.Equal("Compact", viewModel.LayoutMode);
        Assert.Equal(
            Microsoft.UI.Xaml.Visibility.Collapsed,
            viewModel.PrimaryMetricsVisibility);

        viewModel.UpdateAvailableSize(220, 180);
        Assert.Equal(
            Microsoft.UI.Xaml.Visibility.Visible,
            viewModel.PrimaryMetricsVisibility);
    }

    [Fact]
    public void ViewMode_UsesPersistedWidgetOverride()
    {
        var config = CreateConfig();
        config.Metadata[DeskBox.Services.WeatherWidgetViewModeSettings.MetadataKey] =
            DeskBox.Services.WeatherWidgetViewModeSettings.WeekValue;

        using var viewModel = CreateViewModel(config);

        Assert.True(viewModel.IsWeekView);
    }

    [Fact]
    public void ViewModeChange_IsStoredInWidgetMetadata()
    {
        var config = CreateConfig();
        using (var viewModel = CreateViewModel(config))
        {
            viewModel.SetViewMode(useWeekView: true);
        }

        using var restored = CreateViewModel(config);
        Assert.True(restored.IsWeekView);
        Assert.Equal(
            DeskBox.Services.WeatherWidgetViewModeSettings.WeekValue,
            config.Metadata[
                DeskBox.Services.WeatherWidgetViewModeSettings.MetadataKey]);
    }

    [Fact]
    public async Task ExplicitViewSelection_IsPersistedWhenItMatchesTheGlobalDefault()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var config = CreateConfig();
            var settings = new DeskBox.Services.SettingsService(root);
            settings.Settings.WeatherDefaultView =
                DeskBox.Services.SettingsService.WeatherDefaultViewWeek;
            settings.UpdateWidget(config, notifySubscribers: false);

            using (var viewModel = new WeatherWidgetViewModel(
                       config,
                       new DeskBox.Services.WeatherService(),
                       TestServices.CreateLocalizationService(),
                       settings))
            {
                Assert.True(viewModel.IsWeekView);
                Assert.DoesNotContain(
                    DeskBox.Services.WeatherWidgetViewModeSettings.MetadataKey,
                    config.Metadata);

                viewModel.SetViewMode(useWeekView: true);
            }

            Assert.Equal(
                DeskBox.Services.WeatherWidgetViewModeSettings.WeekValue,
                config.Metadata[
                    DeskBox.Services.WeatherWidgetViewModeSettings.MetadataKey]);
            Assert.True(await settings.FlushPendingSaveAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ViewModeChange_SurvivesSettingsReload()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new DeskBox.Services.SettingsService(root);
            var config = CreateConfig();
            settings.UpdateWidget(config, notifySubscribers: false);
            using (var viewModel = new WeatherWidgetViewModel(
                       config,
                       new DeskBox.Services.WeatherService(),
                       TestServices.CreateLocalizationService(),
                       settings))
            {
                viewModel.SetViewMode(useWeekView: true);
            }

            Assert.True(await settings.FlushPendingSaveAsync());

            var reloaded = new DeskBox.Services.SettingsService(root);
            await reloaded.LoadAsync();
            DeskBox.Models.WidgetConfig restoredConfig = Assert.Single(
                reloaded.Settings.Widgets,
                widget => widget.Id == config.Id);
            using var restored = new WeatherWidgetViewModel(
                restoredConfig,
                new DeskBox.Services.WeatherService(),
                TestServices.CreateLocalizationService(),
                reloaded);

            Assert.True(restored.IsWeekView);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Details_DoesNotOverwritePreferredForecast(bool weekly)
    {
        var config = CreateConfig();
        using var model = CreateViewModel(config);
        model.SetViewMode(weekly);
        model.ShowDetails();
        Assert.True(model.IsDetailsView);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, model.ForecastVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, model.WeekForecastVisibility);
        using var restored = CreateViewModel(config);
        Assert.Equal(weekly, restored.IsWeekView);
        Assert.False(restored.IsDetailsView);
        model.SetViewMode(weekly);
        Assert.False(model.IsDetailsView);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible,
            weekly ? model.WeekForecastVisibility : model.ForecastVisibility);
    }

    [Fact]
    public void Header_ShowsOnlyTheRangeAndKeepsRainAdviceInTheTooltip()
    {
        using var vm = CreateViewModel();
        var data = new WeatherData
        {
            UtcOffsetSeconds = 0,
            Current = new WeatherCurrent { WeatherCode = 63, Temperature = 6 },
            Daily = new WeatherDaily
            {
                Time = [DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)],
                TemperatureMin = [3], TemperatureMax = [7], WeatherCode = [63]
            },
            Hourly = new WeatherHourly
            {
                Time = [DateTime.UtcNow.AddHours(2).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture)],
                PrecipitationProbability = [87], WeatherCode = [63], Temperature = [5]
            }
        };

        vm.ApplyWeatherData(data);
        Assert.Equal("3° – 7°", vm.ConditionsSubtitle);
        Assert.Contains(vm.TodayRange, vm.ConditionsTooltip);
        Assert.Contains("87%", vm.ConditionsTooltip);
        Assert.Contains("umbrella", vm.ConditionsTooltip);

        data.IsStale = true;
        vm.ApplyWeatherData(data);
        Assert.Equal(vm.OutlookText, vm.ConditionsSubtitle);
        Assert.DoesNotContain("87%", vm.ConditionsTooltip);
        Assert.DoesNotContain("7°", vm.ConditionsTooltip);
    }

    [Fact]
    public void Header_HandlesFreezingEqualAndMissingTemperatures()
    {
        using var vm = CreateViewModel();
        var data = new WeatherData
        {
            Current = new WeatherCurrent(),
            Daily = new WeatherDaily
            {
                Time = [DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)],
                TemperatureMin = [-4], TemperatureMax = [-1], WeatherCode = [71]
            }
        };

        vm.ApplyWeatherData(data);
        Assert.Equal("-4° – -1°", vm.ConditionsSubtitle);
        Assert.DoesNotContain(Environment.NewLine, vm.ConditionsTooltip);
        data.Daily.TemperatureMin[0] = -1;
        vm.ApplyWeatherData(data);
        Assert.Equal("-1°", vm.ConditionsSubtitle);
        data.Daily.TemperatureMin.Clear();
        vm.ApplyWeatherData(data);
        Assert.Empty(vm.ConditionsSubtitle);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ConditionsSubtitleVisibility);
    }

    [Fact]
    public void HourlyPrecipitation_ShowsZeroAndDistinguishesUnavailableValuesAfterRefresh()
    {
        using var model = CreateViewModel();
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var hourly = new WeatherHourly
        {
            Time = Enumerable.Range(0, 5)
                .Select(i => start.AddHours(i).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture)).ToList(),
            WeatherCode = [3, 3, 3, 3, 3],
            Temperature = [4, 2, 2, 2, 2],
            PrecipitationProbability = [0, 11, 10, 12, 13]
        };
        var data = new WeatherData
        {
            Current = new WeatherCurrent { Temperature = 3, WeatherCode = 3 },
            UtcOffsetSeconds = 0, Hourly = hourly
        };
        model.ApplyWeatherData(data);
        Assert.Equal(["0%", "11%", "10%", "12%", "13%"],
            model.HourlyForecast.Select(hour => hour.PrecipitationText));

        hourly.PrecipitationProbability = [double.NaN, 0, 100, 101];
        model.ApplyWeatherData(data);
        Assert.Equal(["—", "0%", "100%", "—", "—"],
            model.HourlyForecast.Select(hour => hour.PrecipitationText));
    }

    [Fact]
    public void Outlook_UsesFutureCityTimeAndIgnoresStaleAndMissingSamples()
    {
        using var model = CreateViewModel();
        var now = new DateTimeOffset(2026, 12, 12, 23, 20, 0, TimeSpan.FromHours(8));
        var data = new WeatherData
        {
            Hourly = new WeatherHourly
            {
                Time = ["2026-12-12T23:00", "2026-12-13T00:00", "2026-12-13T01:00", "2026-12-13T06:00"],
                WeatherCode = [65, 73, 61, 65],
                PrecipitationProbability = [99, 90, 78, 100]
            }
        };
        string text = model.BuildOutlook(data, now, out bool isRange);
        Assert.False(isRange);
        Assert.Contains("umbrella", text);
        Assert.Contains("1:00", text);
        Assert.Contains("78%", text);
        data.IsStale = true;
        Assert.DoesNotContain("78%", model.BuildOutlook(data, now, out _));
        data.IsStale = false;
        data.Hourly.PrecipitationProbability[2] = 20;
        Assert.Empty(model.BuildOutlook(data, now, out _));
        data.Hourly.PrecipitationProbability.Clear();
        Assert.Empty(model.BuildOutlook(data, now, out _));
    }

    [Fact]
    public void Outlook_PrioritizesCoolingAndUsesTheConfiguredUnit()
    {
        using var model = CreateViewModel();
        var now = new DateTimeOffset(2026, 12, 12, 10, 20, 0, TimeSpan.FromHours(8));
        var data = new WeatherData
        {
            Current = new WeatherCurrent { IsDay = 1 },
            Daily = new WeatherDaily
            {
                Time = ["2026-12-12", "2026-12-13"],
                TemperatureMin = [6, 3],
                TemperatureMax = [16, 8],
                UvIndexMax = [7]
            }
        };
        Assert.Contains("8°C", model.BuildOutlook(data, now, out _));
        data.Daily.TemperatureMax[1] = 15;
        Assert.Contains("UV", model.BuildOutlook(data, now, out _));
        Assert.Contains("16°C", model.BuildOutlook(data, now.AddHours(8), out _));
        Assert.Empty(model.BuildOutlook(data, now.AddDays(1), out _));
    }

    [Theory]
    [InlineData("Mini")]
    [InlineData("Compact")]
    [InlineData("Wide")]
    [InlineData("Expanded")]
    public void ManualLayout_SurvivesResizingAndReopeningWithoutChangingThePage(string requested)
    {
        var config = CreateConfig();
        using var vm = CreateViewModel(config);
        vm.UpdateAvailableSize(315, 322);
        vm.SetViewMode(true);
        vm.SetPreferredLayout(requested);
        Assert.Equal(requested, vm.LayoutMode);
        vm.UpdateAvailableSize(150, 104);
        Assert.Equal("Mini", vm.LayoutMode);
        using var restored = CreateViewModel(config);
        restored.UpdateAvailableSize(315, 322);
        Assert.Equal(requested, restored.LayoutMode);
        Assert.True(restored.IsWeekView);
        restored.SetPreferredLayout("Auto");
        Assert.DoesNotContain("Weather.Layout", config.Metadata);
        Assert.Equal("Expanded", restored.LayoutMode);
        restored.UpdateAvailableSize(315, 184);
        Assert.Equal("Wide", restored.LayoutMode);
    }

    [Fact]
    public void CurrentHour_UsesCityDateAndHourAndRejectsAdjacentSlots()
    {
        var cityNow = new DateTimeOffset(2026, 12, 13, 0, 43, 0, TimeSpan.FromHours(8));
        Assert.True(WeatherWidgetViewModel.MatchesForecastHour("2026-12-13T00:00", cityNow));
        Assert.False(WeatherWidgetViewModel.MatchesForecastHour("2026-12-12T00:00", cityNow));
        Assert.False(WeatherWidgetViewModel.MatchesForecastHour("2026-12-13T01:00", cityNow));
        Assert.False(WeatherWidgetViewModel.MatchesForecastHour("invalid", cityNow));
    }

    [Fact]
    public async Task SkinMenu_UsesSamePreferenceAndNotifiesWeatherWidget()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(root);
            settings.Settings.Weather.WeatherSkin = WeatherOptionKinds.SkinStandard;
            var preferences = new FeatureWidgetsSettingsCoordinator(settings);
            var editor = new WeatherSettingsViewModel(
                preferences, key => key, (key, _) => key, error => throw error);
            var config = CreateConfig();
            WeatherWidgetViewModeSettings.WriteLayout(config, "Wide");
            WeatherWidgetViewModeSettings.SetWeekView(config, true);
            using var vm = new WeatherWidgetViewModel(config, new WeatherService(),
                TestServices.CreateLocalizationService(), settings);
            using var other = new WeatherWidgetViewModel(CreateConfig(), new WeatherService(),
                TestServices.CreateLocalizationService(), settings);
            int notifications = 0;
            settings.SettingsChanged += () => notifications++;

            var choices = WeatherWidgetContextMenuBuilder.GetSkinOptions(preferences);
            Assert.Equal("Weather.Skin.Standard", Assert.Single(choices, option => option.IsChecked).Label);
            var rich = Assert.Single(choices, option => option.Label == "Weather.Skin.Rich");
            rich.Select();
            rich.Select();
            Assert.Equal(1, notifications);
            Assert.True(vm.UsesRichSkin);
            Assert.True(other.UsesRichSkin);
            Assert.Equal("Wide", vm.PreferredLayout);
            Assert.True(vm.IsWeekView);
            editor.Refresh();
            Assert.Equal(WeatherOptionKinds.SkinRich, editor.SelectedSkin);
            Assert.True(await settings.FlushPendingSaveAsync());

            var restored = new SettingsService(root);
            await restored.LoadAsync();
            var reopened = WeatherWidgetContextMenuBuilder.GetSkinOptions(
                new FeatureWidgetsSettingsCoordinator(restored));
            Assert.Equal("Weather.Skin.Rich", Assert.Single(reopened, option => option.IsChecked).Label);

            editor.SelectedSkin = WeatherOptionKinds.SkinStandard;
            Assert.False(vm.UsesRichSkin);
            Assert.False(other.UsesRichSkin);
            var updated = WeatherWidgetContextMenuBuilder.GetSkinOptions(preferences);
            Assert.Equal("Weather.Skin.Standard", Assert.Single(updated, option => option.IsChecked).Label);
            Assert.True(await settings.FlushPendingSaveAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static WeatherWidgetViewModel CreateViewModel()
    {
        return CreateViewModel(CreateConfig());
    }

    private static WeatherWidgetViewModel CreateViewModel(
        DeskBox.Models.WidgetConfig config)
    {
        return new WeatherWidgetViewModel(
            config,
            new DeskBox.Services.WeatherService(),
            TestServices.CreateLocalizationService());
    }

    private static DeskBox.Models.WidgetConfig CreateConfig()
    {
        return new DeskBox.Models.WidgetConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "Weather",
            WidgetKind = DeskBox.Models.WidgetKind.Weather
        };
    }
}
