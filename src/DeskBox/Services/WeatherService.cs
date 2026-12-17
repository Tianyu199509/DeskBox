using System.Net;
using System.Net.Http;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Fetches weather data from multiple data sources with automatic fallback.
/// Supported sources: MSN Weather (default), Open-Meteo.
/// City geocoding always uses Open-Meteo (MSN has no geocoding endpoint).
/// </summary>
public sealed class WeatherService : IDisposable
{
    // ── Open-Meteo constants ──
    private const string OpenMeteoForecastUrl = "https://api.open-meteo.com/v1/forecast";
    private const string GeocodingBaseUrl = "https://geocoding-api.open-meteo.com/v1/search";

    // ── MSN Weather constants ──
    private const string MsnWeatherUrl = "https://api.msn.com/weather/overview";
    private const string MsnApiKey = "UhJ4G66OjyLbn9mXARgajXLiLw6V75sHnfpU60aJBB";

    private static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromMinutes(30);

    private static readonly HttpClient s_httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    private readonly WeatherCacheStore _cacheStore;
    private readonly Func<string, double, double, CancellationToken, Task<WeatherData?>> _fetch =
        FetchFromSourceAsync;
    private bool _isDisposed;
#if DESKBOX_NATIVE_AOT
    private readonly Func<double, double, string, WeatherData>? _aotWeatherDataFactory;
#endif

    internal WeatherService(WeatherCacheStore cacheStore,
        Func<string, double, double, CancellationToken, Task<WeatherData?>> fetch) : this(cacheStore)
    {
        _fetch = fetch;
    }

    public WeatherService()
        : this(WeatherCacheStore.Current)
    {
    }

    internal WeatherService(WeatherCacheStore cacheStore)
    {
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
    }

#if DESKBOX_NATIVE_AOT
    internal WeatherService(Func<double, double, string, WeatherData> weatherDataFactory)
        : this(WeatherCacheStore.Current)
    {
        _aotWeatherDataFactory = weatherDataFactory ??
            throw new ArgumentNullException(nameof(weatherDataFactory));
    }
#endif

    /// <summary>
    /// Search for a city by name and return matching results.
    /// Always uses Open-Meteo geocoding (MSN has no geocoding endpoint).
    /// </summary>
    public async Task<List<WeatherGeocodingItem>> SearchCityAsync(
        string query,
        string language = "zh",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        try
        {
            return await SearchCityCheckedAsync(query, language, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log($"[WeatherService] SearchCityAsync failed: {ex.GetType().Name}");
            return [];
        }
    }

    internal async Task<List<WeatherGeocodingItem>> SearchCityCheckedAsync(
        string query, string language, CancellationToken cancellationToken)
    {
        string apiLanguage = NormalizeGeocodingLanguage(language);
        string url = $"{GeocodingBaseUrl}?name={Uri.EscapeDataString(query)}&count=10&language={apiLanguage}&format=json";
        await using Stream stream = await s_httpClient.GetStreamAsync(url, cancellationToken).ConfigureAwait(false);
        var result = await DeserializeGeocodingResponseAsync(stream, cancellationToken).ConfigureAwait(false);
        return result?.Results ?? [];
    }

    /// <summary>
    /// Fetch weather data for the given coordinates.
    /// Uses caching to avoid excessive API calls.
    /// Respects the user's preferred data source setting, with automatic fallback.
    /// </summary>
    public async Task<WeatherData?> GetWeatherAsync(
        double latitude,
        double longitude,
        string locationName = "",
        bool forceRefresh = false,
        TimeSpan? cacheDuration = null,
        string? dataSource = null,
        CancellationToken cancellationToken = default)
    {
#if DESKBOX_NATIVE_AOT
        if (_aotWeatherDataFactory is not null)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(WeatherService));
            }
            WeatherData fixture = _aotWeatherDataFactory(
                latitude,
                longitude,
                locationName);
            fixture.LocationName = locationName;
            fixture.IsStale = false;
            fixture.IsFallback = false;
            return fixture;
        }
#endif

        if (_isDisposed)
        {
            throw new ObjectDisposedException(nameof(WeatherService));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string source = dataSource ?? GetCurrentDataSource();
        var ttl = cacheDuration ?? DefaultCacheDuration;
        var state = await LoadCacheStateAsync().ConfigureAwait(false);
        var cached = state.Find(source, latitude, longitude);
        if (!forceRefresh && cached is not null && !cached.NeedsRefresh(DateTimeOffset.UtcNow, ttl))
        {
            return cached.Snapshot(locationName, stale: false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entry = await _cacheStore.FetchOnceAsync(WeatherCacheStore.Key(source, latitude, longitude),
            () => FetchForecastAsync(source, latitude, longitude, locationName, cached), cancellationToken)
            .ConfigureAwait(false);
        return entry?.Snapshot(locationName, stale: false) ?? cached?.Snapshot(locationName, stale: true);
    }

    private async Task<WeatherCachedForecast?> FetchForecastAsync(string source, double latitude,
        double longitude, string locationName, WeatherCachedForecast? previous)
    {
        var stopwatch = Stopwatch.StartNew();
        var primary = await _fetch(source, latitude, longitude, CancellationToken.None).ConfigureAwait(false);
        string alternateName = source == SettingsService.WeatherDataSourceMsn
            ? SettingsService.WeatherDataSourceOpenMeteo : SettingsService.WeatherDataSourceMsn;
        WeatherData? alternate = null;
        WeatherForecastQuality.IncludeCurrentHour(primary, DateTimeOffset.UtcNow);
        if (WeatherForecastQuality.NeedsSupplement(primary, DateTimeOffset.UtcNow))
        {
            alternate = await _fetch(alternateName, latitude, longitude, CancellationToken.None).ConfigureAwait(false);
            WeatherForecastQuality.IncludeCurrentHour(alternate, DateTimeOffset.UtcNow);
        }
        var now = DateTimeOffset.UtcNow;
        bool primaryValid = WeatherForecastQuality.HasObservation(primary);
        var data = WeatherForecastQuality.Combine(primary, alternate, alternateName, now);
        // A response without forecast rows should not erase a usable same-city
        // snapshot when both providers have failed to return a forecast.
        if (data is null || (data.Daily is null && data.Hourly is not { Time.Count: > 1 } &&
            previous?.Data?.Daily is { Time.Count: > 0 }))
        {
            App.Log("[WeatherService] No usable weather response, retaining cached forecast");
            return null;
        }

        var forecast = new WeatherCachedForecast
        {
            Latitude = latitude, Longitude = longitude, LocationName = locationName,
            RequestedSource = source, ActualSource = primaryValid ? source : alternateName,
            FetchedAtUtc = now, Data = data
        };
        await _cacheStore.SaveForecastAsync(forecast).ConfigureAwait(false);
        App.Log($"[WeatherService] Fetch succeeded source={forecast.ActualSource} " +
            $"fallback={!primaryValid} supplemented={data.SupplementalSources.Count} elapsedMs={stopwatch.ElapsedMilliseconds}");
        return forecast;
    }

    internal Task<WeatherCacheState> LoadCacheStateAsync()
    {
#if DESKBOX_NATIVE_AOT
        if (_aotWeatherDataFactory is not null)
        {
            return Task.FromResult(new WeatherCacheState());
        }
#endif

        return _cacheStore.LoadAsync();
    }

    internal Task<bool> SaveResolvedLocationAsync(
        double latitude,
        double longitude,
        string name,
        DateTimeOffset resolvedAtUtc, string source = "Windows", double? accuracyMeters = null)
    {
        return _cacheStore.SaveLocationAsync(new WeatherCachedLocation
        {
            Latitude = latitude,
            Longitude = longitude,
            Name = name,
            Source = source, AccuracyMeters = accuracyMeters, ResolvedAtUtc = resolvedAtUtc
        });
    }

    /// <summary>
    /// Try to resolve a city name to coordinates via geocoding.
    /// Returns null if not found.
    /// </summary>
    public async Task<WeatherGeocodingItem?> ResolveCityAsync(string cityName, string language = "zh")
    {
        var local = await Task.Run(() => CitySearchService.LocalSuggestions(cityName, language));
        var results = await SearchCityAsync(cityName, language);
        var match = CitySearchService.UniqueExact(CitySearchService.Merge(cityName, language, local, results));
        return match is null ? null : new WeatherGeocodingItem
        {
            Id = match.GeoId, Name = match.Name, Latitude = match.Latitude, Longitude = match.Longitude,
            Country = match.Country, Admin1 = match.Admin1, Timezone = match.Timezone, CountryCode = match.CountryCode
        };
    }

    internal static string NormalizeGeocodingLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "en";
        }

        if (language.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            // Open-Meteo currently returns English for zh-TW/zh-Hant, while
            // zh returns Chinese. Traditional glyph conversion is applied by
            // CitySearchService after the response is received.
            return "zh";
        }

        try
        {
            return CultureInfo.GetCultureInfo(language).TwoLetterISOLanguageName.ToLowerInvariant();
        }
        catch
        {
            int separator = language.IndexOfAny(['-', '_']);
            return (separator > 0 ? language[..separator] : language).ToLowerInvariant();
        }
    }

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<WeatherGeocodingResult> GeocodingTypeInfo =>
        WeatherJsonContext.Default.GeocodingResult;

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<WeatherData> OpenMeteoTypeInfo =>
        WeatherJsonContext.Default.OpenMeteoWeather;

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<MsnWeatherResponse> MsnTypeInfo =>
        WeatherJsonContext.Default.MsnWeather;

    internal static ValueTask<WeatherGeocodingResult?> DeserializeGeocodingResponseAsync(
        Stream stream,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.DeserializeAsync(stream, GeocodingTypeInfo, cancellationToken);

    internal static WeatherGeocodingResult? DeserializeGeocodingResponse(string json) =>
        JsonSerializer.Deserialize(json, GeocodingTypeInfo);

    internal static ValueTask<WeatherData?> DeserializeOpenMeteoResponseAsync(
        Stream stream,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.DeserializeAsync(stream, OpenMeteoTypeInfo, cancellationToken);

    internal static WeatherData? DeserializeOpenMeteoResponse(string json) =>
        JsonSerializer.Deserialize(json, OpenMeteoTypeInfo);

    internal static ValueTask<MsnWeatherResponse?> DeserializeMsnResponseAsync(
        Stream stream,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.DeserializeAsync(stream, MsnTypeInfo, cancellationToken);

    internal static MsnWeatherResponse? DeserializeMsnResponse(string json) =>
        JsonSerializer.Deserialize(json, MsnTypeInfo);

    internal static ValueTask<WeatherCacheState?> DeserializeCacheStateAsync(
        Stream stream,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.DeserializeAsync(stream, WeatherJsonContext.Default.CacheState, cancellationToken);

    internal static WeatherCacheState? DeserializeCacheState(string json) =>
        JsonSerializer.Deserialize(json, WeatherJsonContext.Default.CacheState);

    internal static Task SerializeCacheStateAsync(
        Stream stream,
        WeatherCacheState state,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.SerializeAsync(stream, state, WeatherJsonContext.Default.CacheState, cancellationToken);

    private static string GetCurrentDataSource()
    {
        try
        {
            return App.Current?.Services?.SettingsService is { } svc
                ? svc.Settings.Weather.WeatherDataSource
                : SettingsService.WeatherDataSourceMsn;
        }
        catch
        {
            return SettingsService.WeatherDataSourceMsn;
        }
    }

    // A provider throttle applies across widgets, including forced refreshes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> s_throttledUntil = new();

    private static async Task<HttpResponseMessage?> RequestForecastAsync(string url, string provider, CancellationToken token)
    {
        if (s_throttledUntil.TryGetValue(provider, out var until) && until > DateTimeOffset.UtcNow)
            return null;
        var response = await s_httpClient.GetAsync(url, token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var now = DateTimeOffset.UtcNow;
                var retry = response.Headers.RetryAfter;
                var next = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(2));
                if (next > now) s_throttledUntil.AddOrUpdate(provider, next, (_, old) => old > next ? old : next);
            }
            App.Log($"[WeatherService] {provider} HTTP {(int)response.StatusCode}");
            return null;
        }
    }

    // ── Source dispatch ──

    private static async Task<WeatherData?> FetchFromSourceAsync(
        string source,
        double lat,
        double lon,
        CancellationToken cancellationToken)
    {
        try
        {
            return source == SettingsService.WeatherDataSourceMsn
                ? await FetchMsnWeatherAsync(lat, lon, cancellationToken)
                : await FetchOpenMeteoWeatherAsync(lat, lon, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log($"[WeatherService] FetchFromSourceAsync({source}) failed: {ex.GetType().Name}");
            return null;
        }
    }

    // ── Open-Meteo ──

    private static async Task<WeatherData?> FetchOpenMeteoWeatherAsync(
        double lat,
        double lon,
        CancellationToken cancellationToken)
    {
        string url = BuildOpenMeteoForecastUrl(lat, lon);
        using var response = await RequestForecastAsync(url, SettingsService.WeatherDataSourceOpenMeteo, cancellationToken).ConfigureAwait(false);
        if (response is null) return null;
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await DeserializeOpenMeteoResponseAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildOpenMeteoForecastUrl(double lat, double lon)
    {
        return $"{OpenMeteoForecastUrl}" +
               $"?latitude={lat.ToString("F4", CultureInfo.InvariantCulture)}" +
               $"&longitude={lon.ToString("F4", CultureInfo.InvariantCulture)}" +
               "&current=temperature_2m,relative_humidity_2m,apparent_temperature,weather_code,wind_speed_10m,wind_direction_10m,pressure_msl,is_day" +
               "&hourly=temperature_2m,precipitation_probability,weather_code,is_day" +
               "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max,sunrise,sunset,uv_index_max" +
               "&timezone=auto" +
               "&forecast_days=7" +
               "&wind_speed_unit=kmh" +
               "&temperature_unit=celsius" +
               "&precipitation_unit=mm";
    }

    // ── MSN Weather ──

    private static async Task<WeatherData?> FetchMsnWeatherAsync(
        double lat,
        double lon,
        CancellationToken cancellationToken)
    {
        string url = $"{MsnWeatherUrl}?apikey={MsnApiKey}" +
                     $"&lat={lat.ToString("F4", CultureInfo.InvariantCulture)}" +
                     $"&lon={lon.ToString("F4", CultureInfo.InvariantCulture)}&units=C";
        using var response = await RequestForecastAsync(url, SettingsService.WeatherDataSourceMsn, cancellationToken).ConfigureAwait(false);
        if (response is null) return null;
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var msnResponse = await DeserializeMsnResponseAsync(stream, cancellationToken).ConfigureAwait(false);

        var msnWeather = msnResponse?.Value?.FirstOrDefault()?.Responses?.FirstOrDefault()?.Weather?.FirstOrDefault();
        if (msnWeather is null)
        {
            App.Log("[WeatherService] MSN response structure unexpected: no weather data found");
            return null;
        }

        return ConvertMsnToWeatherData(msnWeather, lat, lon);
    }

    /// <summary>
    /// Converts MSN Weather API response to the unified WeatherData model
    /// used by the rest of the application.
    /// </summary>
    internal static WeatherData ConvertMsnToWeatherData(MsnWeatherBody msn, double lat, double lon)
    {
        var current = msn.Current;
        int currentWmo = current is not null
            ? WeatherCodeMapper.MsnDescriptionOrIconToWmoCode(current.Cap, current.Icon, current.PvdrCap, current.Symbol)
            : 0;

        var data = new WeatherData
        {
            Latitude = lat,
            Longitude = lon,
            Timezone = string.Empty, // MSN doesn't return IANA timezone; UtcOffsetSeconds carries city offset
            Current = current is not null
                ? new WeatherCurrent
                {
                    Time = current.Created,
                    Temperature = current.Temp,
                    Humidity = current.Rh,
                    ApparentTemperature = current.Feels,
                    WeatherCode = currentWmo,
                    WindSpeed = current.WindSpd,
                    WindDirection = current.WindDir,
                    Pressure = current.Baro,
                    IsDay = current.IsDay ? 1 : 0
                }
                : null,
        };

        if (current is not null)
        {
            data.MsnConditions["current"] = new(current.Cap, current.PvdrCap, current.Symbol, current.Icon);
        }

        // Convert daily forecast
        var forecastDays = msn.Forecast?.Days;
        if (forecastDays is { Count: > 0 })
        {
            var daily = new WeatherDaily();
            foreach (var day in forecastDays)
            {
                if (day.Daily is null) continue;

                // Parse date from "valid" field (ISO 8601)
                string dateStr = string.Empty;
                if (!string.IsNullOrEmpty(day.Daily.Valid) &&
                    DateTimeOffset.TryParse(
                        day.Daily.Valid,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var dt))
                {
                    dateStr = dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                }

                if (dateStr.Length == 0) continue;
                daily.Time.Add(dateStr);
                var period = day.Daily.Day ?? day.Daily.Night;
                var sample = new WeatherConditionSample(day.Daily.PvdrCap, period?.Cap ?? string.Empty,
                    period?.Symbol ?? string.Empty, period?.Icon ?? 0);
                data.MsnConditions[dateStr] = sample;
                int dayWmo = WeatherCodeMapper.MsnDescriptionOrIconToWmoCode(
                    sample.Caption, sample.Icon, sample.Alternate, sample.Symbol);
                daily.WeatherCode.Add(dayWmo);
                daily.TemperatureMax.Add(day.Daily.TempHi);
                daily.TemperatureMin.Add(day.Daily.TempLo);

                // Precipitation probability: take max of day and night
                double precipMax = double.MaxNumber(
                    day.Daily.Day?.Precip ?? double.NaN,
                    day.Daily.Night?.Precip ?? double.NaN);
                daily.PrecipitationProbabilityMax.Add(precipMax);

                // UV
                daily.UvIndexMax.Add(day.Daily.Uv);

                // Sunrise/sunset from almanac
                string sunrise = string.Empty;
                string sunset = string.Empty;
                if (day.Almanac is not null)
                {
                    if (DateTimeOffset.TryParse(
                            day.Almanac.Sunrise,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None,
                            out var sr))
                    {
                        sunrise = sr.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (DateTimeOffset.TryParse(
                            day.Almanac.Sunset,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None,
                            out var ss))
                    {
                        sunset = ss.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                daily.Sunrise.Add(sunrise);
                daily.Sunset.Add(sunset);
            }

            if (daily.Time.Count > 0)
            {
                data.Daily = daily;
            }
        }

        // MSN may omit the current day's hourly rows late in the day while still
        // returning complete rows for following days. Merge all available days
        // so the Today view never becomes empty around midnight.
        var forecastHours = forecastDays?
            .Where(day => day.Hourly is { Count: > 0 })
            .SelectMany(day => day.Hourly!)
            .GroupBy(hour => hour.Valid, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(hour =>
                DateTimeOffset.TryParse(
                    hour.Valid,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var parsed)
                    ? parsed
                    : DateTimeOffset.MaxValue)
            .ToList();
        if (forecastHours is { Count: > 0 })
        {
            var hourly = new WeatherHourly();
            foreach (var h in forecastHours)
            {
                // Parse time from "valid" field
                if (DateTimeOffset.TryParse(
                        h.Valid,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var ht))
                {
                    hourly.Time.Add(ht.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture));
                    if (data.UtcOffsetSeconds is null &&
                        TryExtractExplicitUtcOffsetSeconds(h.Valid, out int hourOffset))
                    {
                        data.UtcOffsetSeconds = hourOffset;
                    }
                }
                else
                {
                    continue;
                }

                hourly.Temperature.Add(h.Temp);
                hourly.PrecipitationProbability.Add(h.Precip);

                data.MsnConditions[hourly.Time[^1]] = new(h.Cap, h.PvdrCap, h.Symbol, h.Icon);
                int hourWmo = WeatherCodeMapper.MsnDescriptionOrIconToWmoCode(h.Cap, h.Icon, h.PvdrCap, h.Symbol);
                hourly.WeatherCode.Add(hourWmo);
            }

            if (hourly.Time.Count > 0)
            {
                data.Hourly = hourly;
            }
        }

        if (data.UtcOffsetSeconds is null && forecastDays is { Count: > 0 })
        {
            foreach (var day in forecastDays)
            {
                if (TryExtractExplicitUtcOffsetSeconds(day.Daily?.Valid, out int dayOffset) ||
                    TryExtractExplicitUtcOffsetSeconds(day.Almanac?.Sunrise, out dayOffset) ||
                    TryExtractExplicitUtcOffsetSeconds(day.Almanac?.Sunset, out dayOffset))
                {
                    data.UtcOffsetSeconds = dayOffset;
                    break;
                }
            }
        }

        if (data.UtcOffsetSeconds is null &&
            TryExtractExplicitUtcOffsetSeconds(current?.Created, out int currentOffset, allowZuluZeroOffset: false))
        {
            data.UtcOffsetSeconds = currentOffset;
        }

        return data;
    }

    private static bool TryExtractExplicitUtcOffsetSeconds(
        string? isoTimestamp,
        out int offsetSeconds,
        bool allowZuluZeroOffset = true)
    {
        offsetSeconds = 0;
        if (string.IsNullOrWhiteSpace(isoTimestamp))
        {
            return false;
        }

        int tIndex = isoTimestamp.IndexOf('T');
        if (tIndex < 0 || tIndex + 1 >= isoTimestamp.Length)
        {
            return false;
        }

        ReadOnlySpan<char> timePart = isoTimestamp.AsSpan(tIndex + 1);
        bool isZulu = timePart[^1] is 'Z' or 'z';
        if (isZulu && !allowZuluZeroOffset)
        {
            return false;
        }

        bool hasExplicitOffset =
            isZulu ||
            timePart.IndexOf('+') >= 0 ||
            timePart.IndexOf('-') >= 0;
        if (!hasExplicitOffset)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                isoTimestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTimeOffset parsed))
        {
            return false;
        }

        offsetSeconds = (int)Math.Round(parsed.Offset.TotalSeconds);
        return true;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        // Do not dispose the shared static HttpClient.
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true,
    Converters = [typeof(WeatherNumberConverter), typeof(WeatherIntegerConverter)])]
[JsonSerializable(typeof(List<PredefinedCity>), TypeInfoPropertyName = "PredefinedCityList")]
[JsonSerializable(typeof(WeatherGeocodingResult), TypeInfoPropertyName = "GeocodingResult")]
[JsonSerializable(typeof(WeatherData), TypeInfoPropertyName = "OpenMeteoWeather")]
[JsonSerializable(typeof(MsnWeatherResponse), TypeInfoPropertyName = "MsnWeather")]
[JsonSerializable(typeof(WeatherCacheState), TypeInfoPropertyName = "CacheState")]
internal sealed partial class WeatherJsonContext : JsonSerializerContext
{
}
