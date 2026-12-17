using System.Net;
using System.Text.Json;
using Windows.Devices.Geolocation;

namespace DeskBox.Helpers;

/// <summary>
/// Uses the Windows Geolocation API (Windows.Devices.Geolocation.Geolocator)
/// to get the current device location.
/// IP lookup is separate and only used when explicitly enabled.
/// Returns null if all methods fail, allowing the caller to guide the user
/// to manually select a city.
/// </summary>
public static class WindowsLocationHelper
{
    private const string IpSbEndpointUrl = "https://api.ip.sb/geoip";
    private const string IpApiCoEndpointUrl = "https://ipapi.co/json/";

    internal readonly record struct LocationFix(double Lat, double Lon, string Name,
        DateTimeOffset SampledAtUtc, double AccuracyMeters);
    internal static readonly TimeSpan SuccessfulResultReuseDuration =
        Services.WeatherRefreshBackoffPolicy.LocationReuseDuration;
    internal static readonly TimeSpan FailedResultReuseDuration = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan DefaultProviderTimeout = TimeSpan.FromSeconds(4);
    private static readonly object s_locationGate = new();
    private static readonly HttpClient s_httpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DeskBox/1.0");
        return client;
    }
    private static Task<LocationFix?>? s_inFlightLocationTask;
    private static LocationFix? s_cachedLocation;
    private static DateTimeOffset s_lastFailureAtUtc;

    public static async Task<(double Lat, double Lon, string Name)?> GetLocationAsync(
        Services.LocalizationService? localizationService = null, bool forceRefresh = false)
    {
        var fix = await GetWindowsFixAsync(localizationService, forceRefresh).ConfigureAwait(false);
        return fix is { } value ? (value.Lat, value.Lon, value.Name) : null;
    }

#if DESKBOX_STORE
    // Only explicit actions from an active DeskBox window may show the Windows prompt.
    // Startup, timers, previews and custom widgets can only reuse an existing grant.
    internal static bool StoreLocationAllowed()
    {
        try
        {
            return Windows.Security.Authorization.AppCapabilityAccess.AppCapability
                .Create("location").CheckAccess() ==
                Windows.Security.Authorization.AppCapabilityAccess.AppCapabilityAccessStatus.Allowed;
        }
        catch (Exception) { return false; }
    }

    internal static async Task<bool> RequestStoreLocationFromUserAsync()
    {
        try
        {
            if (App.UiDispatcherQueue?.HasThreadAccess != true) return false;
            var foreground = Platform.Win32Helper.GetForegroundWindow();
            Platform.Win32Helper.GetWindowThreadProcessId(foreground, out var pid);
            if (foreground == IntPtr.Zero || pid != Environment.ProcessId) return false;
            var status = await RequestAccessWithTimeoutAsync(
                static () => Geolocator.RequestAccessAsync().AsTask(), TimeSpan.FromSeconds(45));
            if (status != GeolocationAccessStatus.Allowed) return false;
            lock (s_locationGate) s_lastFailureAtUtc = default;
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[WindowsLocation] Access request failed: {ex.GetType().Name}");
            return false;
        }
    }
#endif

    internal static Task<LocationFix?> GetWindowsFixAsync(
        Services.LocalizationService? localizationService, bool forceRefresh)
    {
#if DESKBOX_STORE
        if (!StoreLocationAllowed()) return Task.FromResult<LocationFix?>(null);
#endif
        lock (s_locationGate)
        {
            if (s_inFlightLocationTask is not null) return s_inFlightLocationTask;
            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh && now - s_lastFailureAtUtc <= FailedResultReuseDuration)
                return Task.FromResult<LocationFix?>(null);
            if (!forceRefresh && s_cachedLocation is { } cached &&
                now - cached.SampledAtUtc <= SuccessfulResultReuseDuration)
                return Task.FromResult<LocationFix?>(cached);

            var completion = new TaskCompletionSource<LocationFix?>(TaskCreationOptions.RunContinuationsAsynchronously);
            s_inFlightLocationTask = completion.Task;
            _ = ResolveAndCacheLocationAsync(localizationService, forceRefresh, completion);
            return completion.Task;
        }
    }

    private static async Task ResolveAndCacheLocationAsync(Services.LocalizationService? strings,
        bool forceRefresh, TaskCompletionSource<LocationFix?> completion)
    {
        LocationFix? result = null;
        try
        {
            result = await ResolveLocationAsync(strings, forceRefresh).ConfigureAwait(false);
        }
        finally
        {
            lock (s_locationGate)
            {
                s_cachedLocation = result;
                s_lastFailureAtUtc = result is null ? DateTimeOffset.UtcNow : default;
                s_inFlightLocationTask = null;
            }
            completion.TrySetResult(result);
        }
    }

    internal static Task<(double Lat, double Lon, string Name)?> GetIpLocationAsync(
        Services.LocalizationService strings) => ResolveIpLocationCoreAsync(s_httpClient, strings);

    private static readonly TimeSpan GeolocationAccessTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GeopositionHardTimeout = TimeSpan.FromSeconds(12);

    internal static async Task<GeolocationAccessStatus?> RequestAccessWithTimeoutAsync(
        Func<Task<GeolocationAccessStatus>> requestAccess,
        TimeSpan? timeout = null)
    {
        TimeSpan effectiveTimeout = timeout ?? GeolocationAccessTimeout;
        Task<GeolocationAccessStatus> accessTask = requestAccess();
        using var delayCts = new CancellationTokenSource();
        Task delayTask = Task.Delay(effectiveTimeout, delayCts.Token);
        Task completed = await Task.WhenAny(accessTask, delayTask).ConfigureAwait(false);
        if (!ReferenceEquals(completed, accessTask))
        {
            // Observe any late exception so a hung WinRT consent/lfsvc task
            // never surfaces as an unobserved TaskException.
            _ = accessTask.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }

        delayCts.Cancel();
        return await accessTask.ConfigureAwait(false);
    }

    private static async Task<Geoposition?> GetGeopositionWithTimeoutAsync(
        Func<Task<Geoposition>> getPosition,
        TimeSpan? timeout = null)
    {
        TimeSpan effectiveTimeout = timeout ?? GeopositionHardTimeout;
        Task<Geoposition> positionTask = getPosition();
        using var delayCts = new CancellationTokenSource();
        Task delayTask = Task.Delay(effectiveTimeout, delayCts.Token);
        Task completed = await Task.WhenAny(positionTask, delayTask).ConfigureAwait(false);
        if (!ReferenceEquals(completed, positionTask))
        {
            _ = positionTask.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }

        delayCts.Cancel();
        return await positionTask.ConfigureAwait(false);
    }

    private static async Task<LocationFix?> ResolveLocationAsync(
        Services.LocalizationService? localizationService, bool forceRefresh)
    {
        // 1. Try Windows Geolocation API (requires user permission). Guard
        // RequestAccessAsync with a bounded timeout so a hung Win10 lfsvc or
        // CoreWindow-less Store consent call cannot poison s_inFlightLocationTask
        // and block HTTPS IP geolocation fallback for the rest of the session.
        try
        {
#if DESKBOX_STORE
            var accessStatus = StoreLocationAllowed() ? GeolocationAccessStatus.Allowed : GeolocationAccessStatus.Denied;
#else
            GeolocationAccessStatus? accessStatus = await RequestAccessWithTimeoutAsync(
                static () => Geolocator.RequestAccessAsync().AsTask()).ConfigureAwait(false);
#endif
            if (accessStatus == GeolocationAccessStatus.Allowed)
            {
                var geolocator = new Geolocator
                {
                    DesiredAccuracy = PositionAccuracy.High,
                    DesiredAccuracyInMeters = 1000
                };

                Geoposition? position = await GetGeopositionWithTimeoutAsync(
                    () => geolocator.GetGeopositionAsync(
                        maximumAge: forceRefresh ? TimeSpan.Zero : TimeSpan.FromMinutes(10),
                        timeout: TimeSpan.FromSeconds(10)).AsTask()).ConfigureAwait(false);

                if (position is not null)
                {
                    double lat = position.Coordinate.Point.Position.Latitude;
                    double lon = position.Coordinate.Point.Position.Longitude;

                    if (IsValidCoordinate(lat, lon))
                    {
                        string name = NormalizeLocationName(
                            lat,
                            lon,
                            GetFallbackCurrentLocationName(localizationService),
                            localizationService);

                        double accuracy = position.Coordinate.Accuracy;
                        App.Log($"[WindowsLocation] Windows fix precision={(accuracy <= 1000 ? "local" : "coarse")}");
                        return new LocationFix(lat, lon, name, position.Coordinate.Timestamp.ToUniversalTime(), accuracy);
                    }
                }

                App.Log("[WindowsLocation] Windows position unavailable");
            }
            else
            {
                App.Log($"[WindowsLocation] Access not allowed: {accessStatus}");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WindowsLocation] Windows positioning failed: {ex.GetType().Name}");
        }

        return null;
    }

    /// <summary>
    /// Queries HTTPS IP geolocation providers sequentially so normal lookups
    /// contact only one third-party service and never fall back to cleartext HTTP.
    /// </summary>
    internal static async Task<(double Lat, double Lon, string Name)?> ResolveIpLocationCoreAsync(
        HttpClient httpClient,
        Services.LocalizationService? localizationService = null,
        TimeSpan? providerTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        TimeSpan timeout = providerTimeout ?? DefaultProviderTimeout;

        var primary = await TryIpSbAsync(
            httpClient,
            localizationService,
            timeout,
            cancellationToken).ConfigureAwait(false);
        if (primary is not null)
        {
            return primary;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var secondary = await TryIpApiCoAsync(
            httpClient,
            localizationService,
            timeout,
            cancellationToken).ConfigureAwait(false);
        if (secondary is not null)
        {
            return secondary;
        }

        App.Log("[WindowsLocation] All HTTPS IP location sources failed");
        return null;
    }

    /// <summary>
    /// ip.sb — lightweight HTTPS primary source, works well globally and in China.
    /// </summary>
    private static Task<(double Lat, double Lon, string Name)?> TryIpSbAsync(
        HttpClient httpClient,
        Services.LocalizationService? localizationService,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        TryJsonGeoIpProviderAsync(
            httpClient,
            providerName: "ip.sb",
            requestUrl: IpSbEndpointUrl,
            localizationService,
            timeout,
            cancellationToken,
            checkErrorProperty: false);

    /// <summary>
    /// ipapi.co — HTTPS fallback source.
    /// </summary>
    private static Task<(double Lat, double Lon, string Name)?> TryIpApiCoAsync(
        HttpClient httpClient,
        Services.LocalizationService? localizationService,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        TryJsonGeoIpProviderAsync(
            httpClient,
            providerName: "ipapi.co",
            requestUrl: IpApiCoEndpointUrl,
            localizationService,
            timeout,
            cancellationToken,
            checkErrorProperty: true);

    private static async Task<(double Lat, double Lon, string Name)?> TryJsonGeoIpProviderAsync(
        HttpClient httpClient,
        string providerName,
        string requestUrl,
        Services.LocalizationService? localizationService,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool checkErrorProperty)
    {
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(timeout);

        try
        {
            await using Stream stream = await httpClient.GetStreamAsync(
                requestUrl,
                requestCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: requestCts.Token).ConfigureAwait(false);
            var root = doc.RootElement;

            if (checkErrorProperty &&
                root.TryGetProperty("error", out var errorElem) &&
                errorElem.ValueKind == JsonValueKind.True)
            {
                App.Log($"[WindowsLocation] {providerName} returned error payload");
                return null;
            }

            if (root.TryGetProperty("latitude", out var latElem) &&
                root.TryGetProperty("longitude", out var lonElem) &&
                latElem.TryGetDouble(out double lat) &&
                lonElem.TryGetDouble(out double lon) &&
                IsValidCoordinate(lat, lon))
            {
                string? rawCity = TryGetNonEmptyString(root, "city")
                    ?? TryGetNonEmptyString(root, "region");
                string cityName = NormalizeLocationName(lat, lon, rawCity, localizationService);
                App.Log($"[WindowsLocation] {providerName} returned a coarse location");
                return (lat, lon, cityName);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            App.Log($"[WindowsLocation] {providerName} failed: {ex.GetType().Name}");
        }

        return null;
    }

    internal static string NormalizeLocationName(
        double lat,
        double lon,
        string? rawName,
        Services.LocalizationService? localizationService)
    {
        string language = localizationService?.CurrentCultureName
            ?? System.Globalization.CultureInfo.CurrentUICulture.Name;

        try
        {
            string? nearest = Services.CitySearchService.GetNearestCityName(lat, lon, language, maxDistanceKm: 35);
            if (!string.IsNullOrWhiteSpace(nearest))
            {
                return nearest;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WindowsLocation] NormalizeLocationName lookup failed: {ex.GetType().Name}");
        }

        if (!string.IsNullOrWhiteSpace(rawName))
        {
            return rawName.Trim();
        }

        return GetFallbackCurrentLocationName(localizationService);
    }

    private static string GetFallbackCurrentLocationName(
        Services.LocalizationService? localizationService)
    {
        bool isEnglish = localizationService?.IsEnglish ?? false;
        return isEnglish
            ? "Current Location"
            : localizationService?.T("Weather.CurrentLocation") ?? "Current Location";
    }

    private static bool IsValidCoordinate(double lat, double lon) =>
        double.IsFinite(lat) &&
        double.IsFinite(lon) &&
        lat is >= -90.0 and <= 90.0 &&
        lon is >= -180.0 and <= 180.0;

    private static string? TryGetNonEmptyString(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out JsonElement elem) &&
            elem.ValueKind == JsonValueKind.String)
        {
            string? value = elem.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
