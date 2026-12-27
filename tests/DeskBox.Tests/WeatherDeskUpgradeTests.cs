using System.Globalization;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class WeatherDeskUpgradeTests
{
    [Fact]
    public void StudioForecastUsesSevenConsecutiveDaysAndSupportsExpansionAcrossNewYear()
    {
        var today = new DateOnly(2026, 12, 26);
        var sample = WeatherCapabilityProvider.BuildPreviewWeather("zh-CN", today);
        Assert.Equal(7, sample.ForecastRecords.Count);
        Assert.Equal("2027-01-01", sample.ForecastRecords[^1].GetField("date"));
        Assert.Equal("06:28", sample.Sunrise);
        Assert.Equal("18:42", sample.Sunset);
        Assert.Equal(24, sample.HighTemperature);
        Assert.Equal(15, sample.LowTemperature);
        var days = sample.ForecastRecords.ToList();
        var compact = Project(sample, days, preview: true).Computed;
        Assert.Equal("true", compact["hasMoreDays"].GetString());
        Assert.Equal(5, compact["forecastRows"].GetArrayLength());
        var full = Project(sample, days, preview: true, fn: "toggleWeek").Computed;
        Assert.Equal(7, full["forecastRows"].GetArrayLength());
        Assert.Equal("24°", full["forecastRows"][6].GetProperty("highText").GetString());
    }

    [Fact]
    public void PartialObservationsKeepZerosAndNeverInventMissingMetricsOrDays()
    {
        var weather = new CustomWidgetWeatherSnapshot
        {
            HasData = true, City = "Wuhan", Status = "ok", UpdatedAtText = "—",
            Temperature = 0, ApparentTemperature = double.NaN, HighTemperature = double.NaN,
            LowTemperature = double.NaN, Humidity = 0, WindSpeedKmh = double.NaN,
            PrecipitationProbability = double.NaN, UvIndex = double.NaN, WeatherCode = -1
        };
        var result = Project(weather, [Day(1), Day(2)], "f").Computed;
        Assert.Equal("32°", result["tempHero"].GetString());
        Assert.Equal("0%", result["humidityValue"].GetString());
        Assert.Equal("—", result["precipValue"].GetString());
        Assert.Equal("—", result["windValue"].GetString());
        Assert.Equal("—", result["uvValue"].GetString());
        Assert.Equal("", result["rangeLabel"].GetString());
        Assert.Equal("", result["sunTimes"].GetString());
        Assert.Equal("", result["statusMeta"].GetString());
        Assert.Empty(result["skyShapes"].EnumerateArray());
        Assert.Equal("防寒保暖", result["adviceTag"].GetString());
        Assert.Equal(2, result["forecastRows"].GetArrayLength());
        Assert.Equal("false", result["forecastRows"][0].GetProperty("isToday").GetString());
        Assert.Equal("[]", result["forecastRows"][0].GetProperty("barJson").GetString());
    }

    [Fact]
    public void LiveFailureAndPreviewSampleAreDistinct()
    {
        var failed = new CustomWidgetWeatherSnapshot
        {
            City = "Missing", Status = "error", ErrorMessage = @"<error>C:\local\service.log</error>"
        };
        var empty = Project(failed, [Day(0)]).Computed;
        Assert.Equal("true", empty["hasError"].GetString());
        Assert.Equal("false", empty["showWeather"].GetString());
        Assert.Equal("—", empty["tempHero"].GetString());
        Assert.Empty(empty["forecastRows"].EnumerateArray());
        Assert.Empty(empty["skyShapes"].EnumerateArray());
        Assert.Equal("false", empty["hasMetrics"].GetString());
        Assert.DoesNotContain("service.log", empty["capsuleSummary"].GetString());
        Assert.False(string.IsNullOrEmpty(empty["errorMessage"].GetString()));

        var preview = Project(CustomWidgetWeatherSnapshot.Empty, [], preview: true).Computed;
        Assert.Equal("示例天气", preview["statusMeta"].GetString());
        Assert.Equal("false", preview["isLive"].GetString());
        Assert.Equal(5, preview["forecastRows"].GetArrayLength());
        var week = Project(CustomWidgetWeatherSnapshot.Empty, [], preview: true, fn: "toggleWeek").Computed;
        Assert.Equal(7, week["forecastRows"].GetArrayLength());
        var rain = Project(CustomWidgetWeatherSnapshot.Empty, [], preview: true, fn: "switchForecastMode").Computed;
        Assert.Equal("65%", rain["forecastRows"][3].GetProperty("rightValue").GetString());
    }

    [Fact]
    public void FailedRefreshKeepsSameCityWithCacheLabelAndNeverReusesAnUnrelatedAutoLocation()
    {
        var fresh = new CustomWidgetWeatherSnapshot
        {
            HasData = true, City = "Wuhan", Status = "ok", UpdatedAtText = "11:32",
            Temperature = 22, ForecastRecords = [Day(0)]
        };
        var failure = new CustomWidgetWeatherSnapshot { City = "Wuhan", Status = "error", ErrorMessage = "Offline" };
        var stale = WeatherCapabilityProvider.ResolveWeatherResult(fresh, failure, "Wuhan");
        var result = Project(stale, stale.ForecastRecords.ToList()).Computed;
        Assert.Equal("stale", stale.Status);
        Assert.Equal("缓存 · 11:32", result["statusMeta"].GetString());
        Assert.Equal("false", result["isLive"].GetString());
        Assert.Equal("false", result["hasAdvice"].GetString());
        Assert.Equal("22°", result["tempHero"].GetString());
        var move = failure with { City = "Tokyo" };
        Assert.Same(move, WeatherCapabilityProvider.ResolveWeatherResult(fresh, move, ""));
    }

    [Fact]
    public async Task ChangingCityClearsOldRowsAndIgnoresCompletionAfterNewerFetch()
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-weather-v2-");
        var slow = new TaskCompletionSource<List<WeatherGeocodingItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.WeatherDeskTemplateId, "zh-CN");
            var store = new CustomWidgetDataStore("weather-test", root.FullName);
            await store.WriteWorkspaceBundleAsync(bundle.ManifestJson, bundle.LogicJs, locales: bundle.Locales);
            var settings = new SettingsService(Path.Combine(root.FullName, "settings.json"));
            var localization = new LocalizationService(settings);
            using var service = new WeatherService(new WeatherCacheStore(Path.Combine(root.FullName, "cache.json")),
                (_, lat, _, _) => Task.FromResult<WeatherData?>(Fixture(lat)));
            int lookups = 0;
            var source = new CustomWidgetWeatherSource(service, settings)
            {
                SearchCityOverride = (query, _, _) =>
                {
                    Interlocked.Increment(ref lookups);
                    return query == "old-response" ? slow.Task : Task.FromResult(new List<WeatherGeocodingItem>());
                }
            };
            using var vm = new CustomWidgetViewModel(
                new WidgetConfig { Id = "weather-test", WidgetKind = WidgetKind.Custom },
                localization, store, isPreviewOnly: true, weatherSource: source, settingsService: settings)
            {
                IsUntrustedStagePreview = true
            };
            await vm.InitializeAsync();
            vm.IsUntrustedStagePreview = false;

            Task<bool> Fetch(string city)
            {
                vm.SettingsInternal["city"] = city;
                vm.BumpSettingsVersion();
                return vm.RefreshWeatherNowAsync(forceRefresh: true);
            }

            Assert.True(await Fetch("20,110"));
            Assert.Equal(7, vm.Collections["forecast"].Count);
            var pending = Fetch("old-response");
            Assert.Equal("loading", vm.WeatherSnapshot.Status);
            Assert.Empty(vm.Collections["forecast"]);
            Assert.False(await Fetch("old-response"));
            Assert.Equal(1, lookups);
            Assert.True(await Fetch("25,115"));
            Assert.Equal(25, vm.WeatherSnapshot.Temperature);
            slow.SetResult([]);
            Assert.False(await pending);
            Assert.Equal("25,115", vm.WeatherSnapshot.City);
            Assert.Equal("ok", vm.WeatherSnapshot.Status);
            Assert.Equal(7, vm.Collections["forecast"].Count);
            Assert.False(await Fetch("missing-location-00000"));
            Assert.Equal("error", vm.WeatherSnapshot.Status);
            Assert.Empty(vm.Collections["forecast"]);
        }
        finally
        {
            slow.TrySetResult([]);
            root.Delete(recursive: true);
        }
    }

    private static WeatherData Fixture(double temperature)
    {
        var now = DateTimeOffset.UtcNow;
        return new WeatherData
        {
            UtcOffsetSeconds = 0,
            Current = new WeatherCurrent { Temperature = temperature, WeatherCode = 1 },
            Daily = new WeatherDaily
            {
                Time = Enumerable.Range(0, 7).Select(i => now.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
                TemperatureMax = Enumerable.Repeat(28d, 7).ToList(),
                TemperatureMin = Enumerable.Repeat(14d, 7).ToList(),
                WeatherCode = Enumerable.Repeat(1, 7).ToList()
            },
            Hourly = new WeatherHourly
            {
                Time = Enumerable.Range(0, 24).Select(i => now.AddHours(i).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture)).ToList(),
                Temperature = Enumerable.Repeat(temperature, 24).ToList(),
                WeatherCode = Enumerable.Repeat(1, 24).ToList(),
                PrecipitationProbability = Enumerable.Repeat(20d, 24).ToList()
            }
        };
    }

    private static CustomWidgetRecord Day(int n) => new()
    {
        Id = $"day-{n}",
        Fields = { ["date"] = $"2026-12-{26 + n}", ["high"] = "—", ["low"] = "0", ["precip"] = "—" }
    };

    private static CustomWidgetScriptExecutionResult Project(CustomWidgetWeatherSnapshot weather,
        List<CustomWidgetRecord> forecast, string unit = "c", bool preview = false, string fn = "onInit")
    {
        var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.WeatherDeskTemplateId, "zh-CN");
        var script = CustomWidgetScriptEngine.Compile(bundle.LogicJs).Compiled!;
        var manifest = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!;
        var result = CustomWidgetScriptEngine.Execute(script, fn, new CustomWidgetScriptExecutionInput
        {
            IsPreview = preview,
            Weather = weather,
            ClockOverride = new DateTimeOffset(new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Local)),
            I18n = bundle.Locales!.Locales["zh-CN"], CultureName = "zh-CN",
            State = manifest.State, StateJson = manifest.StateJson,
            Collections = new Dictionary<string, List<CustomWidgetRecord>> { ["forecast"] = forecast },
            Settings = new Dictionary<string, string> { ["tempUnit"] = unit }
        });
        Assert.True(result.IsSuccess && result.Invoked, result.ErrorMessage);
        return result;
    }
}
