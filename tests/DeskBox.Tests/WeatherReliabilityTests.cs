using System.Globalization;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class WeatherReliabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
    private WeatherCacheStore Store() => new(Path.Combine(_root, "weather-cache.json"));

    [Theory]
    [InlineData("Light rain and snow", 75, "d4110", WeatherCodeMapper.RainSnow)]
    [InlineData("Light rain and snow", 76, "n4110", WeatherCodeMapper.RainSnow)]
    [InlineData("Light rain and snow showers", 76, "n3110", WeatherCodeMapper.RainSnowShowers)]
    [InlineData("Light rain showers", 19, "d3100", 80)]
    [InlineData("Light snow showers", 20, "d3120", 85)]
    [InlineData("  Light   RAIN ", 19, "", 61)]
    [InlineData("雨夹雪", 0, "", WeatherCodeMapper.RainSnow)]
    [InlineData("Freezing rain", 0, "", 66)]
    [InlineData("Clear", 28, "", 0)]
    [InlineData("Heavy thunderstorm", 0, "", 97)]
    [InlineData("", 29, "", 1)]
    [InlineData("new term", 76, "n3110", WeatherCodeMapper.RainSnowShowers)]
    [InlineData("new term", 125, "", -1)]
    public void Msn_UsesSpecificPhenomenon(string description, int icon, string symbol, int expected)
    {
        Assert.Equal(expected, WeatherCodeMapper.MsnDescriptionOrIconToWmoCode(description, icon, null, symbol));
    }

    [Fact]
    public void MissingConditions_AreNeverPresentedAsClear()
    {
        foreach (var style in Contracts.WeatherOptionKinds.IconStyleValues)
        {
            foreach (bool day in new[] { false, true })
            {
                Assert.EndsWith("/unknown.svg", WeatherCodeMapper.GetIconUri(999, day, style).AbsolutePath);
                Assert.EndsWith("/sleet.svg", WeatherCodeMapper.GetIconUri(WeatherCodeMapper.RainSnow, day, style).AbsolutePath);
                Assert.EndsWith("/thunderstorms.svg", WeatherCodeMapper.GetIconUri(97, day, style).AbsolutePath);
                Assert.NotEqual(WeatherCodeMapper.GetGlyph(0, day), WeatherCodeMapper.GetGlyph(-1, day));
            }
        }
        Assert.Equal("未知", CustomWidgetWeatherSource.FormatWmoCondition(-1, true, "zh-CN"));
        Assert.Equal("雨夹雪", CustomWidgetWeatherSource.FormatWmoCondition(WeatherCodeMapper.RainSnow, true, "zh-CN"));
        Assert.Equal("米雪", CustomWidgetWeatherSource.FormatWmoCondition(77, true, "zh-CN"));
        Assert.Equal(-1, new WeatherCurrent().WeatherCode);
    }

    [Fact]
    public void Sources_UseAlternativeLabelsAndRetainEvidence()
    {
        var result = WeatherService.ConvertMsnToWeatherData(new MsnWeatherBody
        {
            Current = new MsnWeatherCurrent { Temp = 2, PvdrCap = "Light rain and snow" },
            Forecast = new MsnWeatherForecast { Days =
            [
                new MsnForecastDay
                {
                    Daily = new MsnDailySummary { Valid = "2026-12-13T00:00:00+08:00",
                        Day = new MsnDayNightPeriod { Cap = "Light rain showers", Icon = 19 } },
                    Hourly = [new MsnForecastHour { Valid = "2026-12-13T11:00:00+08:00", Symbol = "n3110", Icon = 76 }]
                }
            ] }
        }, 30, 114);
        Assert.Equal(WeatherCodeMapper.RainSnow, result.Current!.WeatherCode);
        Assert.Equal(80, Assert.Single(result.Daily!.WeatherCode));
        Assert.Equal(WeatherCodeMapper.RainSnowShowers, Assert.Single(result.Hourly!.WeatherCode));
        Assert.Equal("n3110", result.MsnConditions["2026-12-13T11:00"].Symbol);
        Assert.True(double.IsNaN(result.Hourly.Temperature.Single()));
    }

    [Fact]
    public void Normalize_NullSamplesDoNotShiftOtherHours()
    {
        var data = WeatherService.DeserializeOpenMeteoResponse(
            """{"hourly":{"time":["2026-12-13T10:00","2026-12-13T11:00"],"temperature_2m":[null,0],"weather_code":[null,0]}}""");
        Assert.True(double.IsNaN(data!.Hourly!.Temperature[0]));
        Assert.Equal(0, data.Hourly.Temperature[1]);
        Assert.Equal([-1, 0], data.Hourly.WeatherCode);
    }

    [Fact]
    public void PartialFallback_AlignsByLocalHourAndReplacesWholeRow()
    {
        var now = DateTimeOffset.UtcNow;
        var primary = Forecast(now, 3);
        var other = Forecast(now, 71);
        var date = primary.Daily!.Time[2];
        primary.Daily.WeatherCode[2] = -1;
        primary.Hourly!.WeatherCode[4] = -1;
        var slot = primary.Hourly.Time[4];
        other.Hourly!.Time.Insert(0, now.AddHours(-1).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture));
        other.Hourly.WeatherCode.Insert(0, 45);
        other.Hourly.Temperature.Insert(0, 5);
        other.Hourly.PrecipitationProbability.Insert(0, 0);
        other.Hourly.Temperature[5] = -7;
        other.Hourly.PrecipitationProbability[5] = 83;
        Assert.True(WeatherForecastQuality.NeedsSupplement(primary, now));
        var result = WeatherForecastQuality.Combine(primary, other, "OpenMeteo", now)!;
        Assert.False(WeatherForecastQuality.NeedsSupplement(result, now));
        Assert.Equal(71, result.Daily!.WeatherCode[2]);
        Assert.Equal(3, result.Daily.WeatherCode[1]);
        Assert.Equal(-7, result.Hourly!.Temperature[4]);
        Assert.Equal(83, result.Hourly.PrecipitationProbability[4]);
        Assert.Equal("OpenMeteo", result.SupplementalSources[slot]);
        Assert.Equal("OpenMeteo", result.SupplementalSources[date]);
        Assert.Equal(2, result.SupplementalSources.Count);
    }

    [Fact]
    public async Task Fallback_IsBoundedAndCacheIsSeparatedByCityAndSource()
    {
        var store = Store();
        int requests = 0;
        using var service = new WeatherService(store, (source, lat, lon, _) =>
        {
            requests++;
            var response = Forecast(DateTimeOffset.UtcNow, 0);
            if (source == "MSN") response.Current = null;
            return Task.FromResult<WeatherData?>(response);
        });
        var a = await service.GetWeatherAsync(30, 114, "Wuhan", dataSource: "MSN");
        Assert.Equal(2, requests);
        Assert.True(a!.IsFallback);
        Assert.Equal("OpenMeteo", a.ActualSource);
        await service.GetWeatherAsync(31, 121, "Shanghai", dataSource: "OpenMeteo");
        await service.GetWeatherAsync(30, 114, "Wuhan", dataSource: "OpenMeteo");
        var cached = await service.GetWeatherAsync(30, 114, "Wuhan", dataSource: "MSN");
        Assert.Equal(4, requests);
        Assert.True(cached!.IsFallback);
        Assert.Equal(a.FetchedAtUtc, cached.FetchedAtUtc);
        Assert.Equal("Wuhan", cached.LocationName);
        Assert.Null((await store.LoadAsync()).LastLocation);
    }

    [Fact]
    public async Task SharedFetch_CancellationOfOneWaiterDoesNotCancelOther()
    {
        var store = Store();
        int requests = 0;
        var ready = new TaskCompletionSource<WeatherData?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WeatherData?> Fetch(string source, double lat, double lon, CancellationToken token)
        {
            Interlocked.Increment(ref requests);
            return ready.Task;
        }
        using var a = new WeatherService(store, Fetch);
        using var b = new WeatherService(store, Fetch);
        using var cancel = new CancellationTokenSource();
        var one = a.GetWeatherAsync(30, 114, "Wuhan", dataSource: "MSN", cancellationToken: cancel.Token);
        var two = b.GetWeatherAsync(30, 114, "武汉", dataSource: "MSN");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        ready.SetResult(Forecast(DateTimeOffset.UtcNow, 3));
        var response = await two;
        Assert.Equal(1, requests);
        Assert.Equal("武汉", response!.LocationName);
    }

    [Fact]
    public async Task AutoLocation_DoesNotUseLastCustomCityAndIpIsOptIn()
    {
        var store = Store();
        using var service = new WeatherService(store, (_, _, _, _) => Task.FromResult<WeatherData?>(Forecast(DateTimeOffset.UtcNow, 0)));
        await service.GetWeatherAsync(31, 121, "Shanghai", dataSource: "MSN");
        using var vm = new WeatherWidgetViewModel(new WidgetConfig(), service, TestServices.CreateLocalizationService());
        await vm.InitializeAsync();
        Assert.False(vm.HasData);
        Assert.False(vm.AllowIpLocation);
    }

    [Fact]
    public void Daylight_UsesCitySunTimesAndHonorsExplicitDaylight()
    {
        var daily = new WeatherDaily
        {
            Time = ["2026-12-13"], Sunrise = ["2026-12-13T07:10"], Sunset = ["2026-12-13T17:22"]
        };
        Assert.False(WeatherWidgetViewModel.IsDaytimeHour("2026-12-13T06:30", daily));
        Assert.True(WeatherWidgetViewModel.IsDaytimeHour("2026-12-13T07:10", daily));
        Assert.False(WeatherWidgetViewModel.IsDaytimeHour("2026-12-13T17:22", daily));
        Assert.True(WeatherWidgetViewModel.IsDaytimeHour("2026-12-13T18:30", daily, 1));
    }

    [Fact]
    public void MissingFirstHour_UsesCurrentObservationWithoutInventingPrecipitation()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 40, 0, TimeSpan.Zero);
        var data = Forecast(now.AddHours(1), 3);
        data.Current!.Time = "2026-12-13T08:36:00Z";
        data.Current.WeatherCode = 2;
        Assert.True(WeatherForecastQuality.NeedsSupplement(data, now));
        WeatherForecastQuality.IncludeCurrentHour(data, now);
        Assert.False(WeatherForecastQuality.NeedsSupplement(data, now));
        Assert.Equal(2, data.Hourly!.WeatherCode[0]);
        Assert.Equal(3, data.Hourly.Temperature[0]);
        Assert.True(double.IsNaN(data.Hourly.PrecipitationProbability[0]));
        Assert.Equal(3, data.Hourly.WeatherCode[1]);
    }

    [Fact]
    public async Task FailedRefresh_UsesOnlyTheMatchingStaleEntry()
    {
        var store = Store();
        var cached = new WeatherCachedForecast
        {
            Latitude = 30, Longitude = 114, LocationName = "Wuhan",
            FetchedAtUtc = DateTimeOffset.UtcNow.AddHours(-5), Data = Forecast(DateTimeOffset.UtcNow, 71)
        };
        Assert.True(await store.SaveForecastAsync(cached));
        int requests = 0;
        using var service = new WeatherService(store, (_, _, _, _) =>
        {
            requests++;
            return Task.FromResult<WeatherData?>(new WeatherData { Current = new WeatherCurrent() });
        });
        var result = await service.GetWeatherAsync(30, 114, "武汉", dataSource: "MSN");
        Assert.True(result!.IsStale);
        Assert.Equal(2, requests);
        Assert.Equal(71, result.Current!.WeatherCode);
        Assert.Equal(cached.FetchedAtUtc, result.FetchedAtUtc);
        Assert.Null(await service.GetWeatherAsync(31, 121, "Shanghai", dataSource: "MSN"));
        Assert.Null(await service.GetWeatherAsync(30, 114, "武汉", dataSource: "OpenMeteo"));
        Assert.Equal(6, requests);
        Assert.Equal(cached.FetchedAtUtc, (await store.LoadAsync()).LastForecast!.FetchedAtUtc);
    }

    [Fact]
    public async Task LegacyCache_KeepsTemperatureAndForcesReparseDespiteFreshTimestamp()
    {
        var store = Store();
        var now = DateTimeOffset.UtcNow;
        var entry = new WeatherCachedForecast
        {
            Latitude = 30, Longitude = 114, LocationName = "Wuhan",
            FetchedAtUtc = now, Data = Forecast(now, 45)
        };
        Directory.CreateDirectory(_root);
        await using (var stream = File.Create(store.StorePath))
            await WeatherService.SerializeCacheStateAsync(stream, new WeatherCacheState { LastForecast = entry });
        var legacy = (await store.LoadAsync()).LastForecast!;
        Assert.True(legacy.NeedsRefresh(now, TimeSpan.FromHours(1)));
        Assert.Equal(-1, legacy.Data!.Current!.WeatherCode);
        Assert.Equal(3, legacy.Data.Current.Temperature);
        int requests = 0;
        using var service = new WeatherService(store, (_, _, _, _) =>
        {
            requests++;
            return Task.FromResult<WeatherData?>(Forecast(now, WeatherCodeMapper.RainSnow));
        });
        var updated = await service.GetWeatherAsync(30, 114, "武汉", dataSource: "MSN");
        Assert.Equal(WeatherCodeMapper.RainSnow, updated!.Current!.WeatherCode);
        Assert.False(updated.IsStale);
        await service.GetWeatherAsync(30, 114, "武汉", dataSource: "MSN");
        Assert.Equal(1, requests);
    }

    [Fact]
    public void Rollover_PreservesDateAlignmentAndSkipsYesterday()
    {
        var first = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);
        var data = Forecast(first, 3);
        data.Daily!.WeatherCode[1] = 85;
        data.Daily.TemperatureMin[1] = -5;
        var next = WeatherForecastQuality.FromDate(data.Daily, first.AddMinutes(2).Date);
        Assert.Equal("2026-12-14", next!.Time[0]);
        Assert.Equal(85, next.WeatherCode[0]);
        Assert.Equal(-5, next.TemperatureMin[0]);
        Assert.Equal(6, next.Time.Count);
    }

    [Fact]
    public async Task MultipleGaps_TriggerOneBackupAndPreserveItsProvenanceOnDisk()
    {
        var store = Store();
        int calls = 0;
        using var service = new WeatherService(store, (provider, _, _, _) =>
        {
            calls++;
            var data = Forecast(DateTimeOffset.UtcNow, provider == "MSN" ? -1 : 85);
            return Task.FromResult<WeatherData?>(data);
        });
        var combined = await service.GetWeatherAsync(30, 114, "Wuhan", dataSource: "MSN");
        Assert.Equal(2, calls);
        Assert.Equal(85, combined!.Current!.WeatherCode);
        var saved = (await store.LoadAsync()).LastForecast!.Data!;
        Assert.Equal("OpenMeteo", saved.SupplementalSources["current"]);
        Assert.Equal(32, saved.SupplementalSources.Count);
        Assert.All(saved.Hourly!.WeatherCode, code => Assert.Equal(85, code));
    }

    [Fact]
    public void NegativeFraction_RoundsToUnsignedZeroInEveryForecast()
    {
        var data = Forecast(DateTimeOffset.UtcNow, 71);
        data.Current!.Temperature = -0.3;
        data.Daily!.TemperatureMax[0] = -0.2;
        data.Daily.TemperatureMin[0] = -3;
        data.Hourly!.Temperature[0] = -0.4;
        using var vm = new WeatherWidgetViewModel(new WidgetConfig(), new WeatherService(Store()),
            TestServices.CreateLocalizationService());
        vm.ApplyWeatherData(data);
        Assert.Equal("0°", vm.HeroTemperature);
        Assert.Equal("0°", vm.DailyForecast[0].TempMaxText);
        Assert.Equal("0°", vm.HourlyForecast[0].TemperatureText);
        Assert.Equal("0", CustomWidgetWeatherSource.BuildSnapshotFromWeatherData(data, "test").ResolveToken("temp", "en-US"));
    }

    private static WeatherData Forecast(DateTimeOffset now, int code) => new()
    {
        UtcOffsetSeconds = 0,
        Current = new WeatherCurrent { Temperature = 3, WeatherCode = code },
        Daily = new WeatherDaily
        {
            Time = Enumerable.Range(0, 7).Select(i => now.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
            TemperatureMax = Enumerable.Repeat(5d, 7).ToList(),
            TemperatureMin = Enumerable.Repeat(2d, 7).ToList(),
            WeatherCode = Enumerable.Repeat(code, 7).ToList()
        },
        Hourly = new WeatherHourly
        {
            Time = Enumerable.Range(0, 24).Select(i => now.AddHours(i).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture)).ToList(),
            Temperature = Enumerable.Repeat(4d, 24).ToList(),
            WeatherCode = Enumerable.Repeat(code, 24).ToList(),
            PrecipitationProbability = Enumerable.Repeat(20d, 24).ToList()
        }
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
