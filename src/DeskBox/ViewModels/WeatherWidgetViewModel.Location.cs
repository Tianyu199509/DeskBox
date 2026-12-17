using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class WeatherWidgetViewModel
{
    private const string IpConsentKey = "Weather.AllowIpLocation";
    private string _locationSource = "Cache";
    private bool _locationUnavailable;
    private bool _relocateRequested;
    private string _lastWeatherSource = string.Empty;

    private bool _watchingNetwork;
    private DateTimeOffset _lastNetworkEvent;
    private DateTimeOffset _hiddenAt;
    private DateTimeOffset _nextTimerDue;

    private void ScheduleRefresh()
    {
        if (_refreshTimer is null || _isDisposed || !_isWindowRevealCompleted || _isRefreshing) return;
        var delay = _automaticRefreshNotBeforeUtc - DateTimeOffset.UtcNow;
        _refreshTimer.Stop();
        _refreshTimer.Interval = delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
        _nextTimerDue = DateTimeOffset.UtcNow + _refreshTimer.Interval;
        _refreshTimer.Start();
    }

    private void CheckForDelayedWake()
    {
        if (AutoLocate && _nextTimerDue != default &&
            DateTimeOffset.UtcNow - _nextTimerDue >= TimeSpan.FromHours(2))
        {
            _relocateRequested = true;
            _automaticRefreshNotBeforeUtc = default;
        }
    }

    private void StartNetworkWatch()
    {
        if (_dispatcherQueue is null || _watchingNetwork || _isDisposed) return;
        if (_hiddenAt != default && DateTimeOffset.UtcNow - _hiddenAt >= TimeSpan.FromHours(2) && AutoLocate)
        {
            _relocateRequested = true;
            _automaticRefreshNotBeforeUtc = default;
        }
        try
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += NetworkChanged;
            _watchingNetwork = true;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
    }

    private void StopNetworkWatch()
    {
        _hiddenAt = DateTimeOffset.UtcNow;
        if (!_watchingNetwork) return;
        _watchingNetwork = false;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= NetworkChanged;
    }

    private void NetworkChanged(object? sender, EventArgs args)
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (!_isWindowRevealCompleted || _isDisposed || _isRefreshing ||
                DateTimeOffset.UtcNow - _lastNetworkEvent < TimeSpan.FromSeconds(30)) return;
            _lastNetworkEvent = DateTimeOffset.UtcNow;
            _relocateRequested = AutoLocate;
            _automaticRefreshNotBeforeUtc = _lastNetworkEvent.AddSeconds(4);
            ScheduleRefresh();
        });
    }

    internal WeatherPlaceBook? Places { get; }
    internal LocalizationService Strings => _localizationService;
    internal string SelectedPlaceId => Places?.CurrentId(_config) ?? WeatherPlaceBook.Automatic;
    internal bool AutoLocate => SelectedPlaceId == WeatherPlaceBook.Automatic;
    internal bool FollowsDefault => _config.Metadata?.ContainsKey(WeatherPlaceBook.SelectionKey) != true;
    private WeatherPlace? ActivePlace => Places?.Find(SelectedPlaceId);
    private string PlaceName(WeatherPlace p) => WeatherPlaceBook.Name(p, Strings.CurrentCultureName);

    internal IEnumerable<(string Id, string Name, bool Selected)> PlaceOptions()
    {
        yield return (WeatherPlaceBook.Automatic, Strings.T("Weather.Places.Current"), !FollowsDefault && AutoLocate);
        if (Places is not null)
        {
            foreach (var p in Places.Items)
            {
                string label = PlaceName(p);
                if (p.Region.Length > 0) label += " · " + p.Region;
                yield return (p.Id, label, !FollowsDefault && SelectedPlaceId == p.Id);
            }
        }
        yield return ("", Strings.T("Weather.Places.Follow"), FollowsDefault);
    }

    internal void SelectPlace(string id)
    {
        if (_isDisposed || Places is null || _settingsService is null) return;
        _config.Metadata ??= [];
        if (id.Length == 0) _config.Metadata.Remove(WeatherPlaceBook.SelectionKey);
        else if (id == WeatherPlaceBook.Automatic || Places.Find(id) is not null)
            _config.Metadata[WeatherPlaceBook.SelectionKey] = id;
        else return;

        _settingsService.UpdateWidget(_config, notifySubscribers: false);
        OnSettingsChanged();
#if DESKBOX_STORE
        if (id == WeatherPlaceBook.Automatic && !WindowsLocationHelper.StoreLocationAllowed())
            RequestStoreRelocation();
#endif
    }

    private async Task ReloadPlaceAsync()
    {
        int version = Interlocked.Increment(ref _refreshRequestVersion);
        _relocateRequested = _refreshPending = _pendingForceRefresh = _pendingUserTriggeredRefresh = false;
        // Release the UI waiter immediately. Shared fetches may finish into their own cache.
        _activePlaceRequest?.Cancel();
        _consecutiveRefreshFailures = 0;
        ShowRefreshStatus = false;
        ClearLocation();
        UpdatePlaceName();
        await LoadCachedWeatherAsync();
        if (_isDisposed || version != _refreshRequestVersion || !_isWindowRevealCompleted) return;
        if (_isRefreshing) _refreshPending = true;
        else
        {
            ScheduleRefresh();
            await RefreshAsync();
        }
    }

    internal bool AllowIpLocation => _config.Metadata?.GetValueOrDefault(IpConsentKey) == "true";
    internal string Source => _settingsService?.Settings.Weather.WeatherDataSource ?? SettingsService.WeatherDataSourceMsn;

    internal void SetIpLocationConsent(bool enabled)
    {
        if (enabled == AllowIpLocation || _isDisposed) return;
        _config.Metadata ??= [];
        if (enabled) _config.Metadata[IpConsentKey] = "true";
        else _config.Metadata.Remove(IpConsentKey);
        _settingsService?.UpdateWidget(_config, notifySubscribers: false);
        if (!enabled && _locationSource == "IP") ClearLocation();
        if (AutoLocate && (!_locationInitialized || IsUsingFallbackLocation)) RequestRelocation();
    }

#if DESKBOX_STORE
    internal async void RequestStoreRelocation()
    {
        if (_isDisposed || !AutoLocate) return;
        if (!await WindowsLocationHelper.RequestStoreLocationFromUserAsync())
        {
            if (!_isDisposed)
                ShellLaunchService.FireAndForgetOpenPath("ms-settings:privacy-location");
            return;
        }
        RequestRelocation();
    }
#endif

    internal void RequestRelocation()
    {
        if (_isDisposed || !AutoLocate) return;
        _relocateRequested = true;
        _locationRetryNotBeforeUtc = default;
        _ = RefreshAsync(userTriggered: true, forceRefresh: true);
    }

    private void ClearLocation()
    {
        _locationInitialized = false;
        _locationResolvedAtUtc = default;
        _locationRetryNotBeforeUtc = default;
        _automaticRefreshNotBeforeUtc = default;
        _locationName = string.Empty;
        _weatherData = null;
        _forecastClock?.Stop();
        HasData = false;
        DailyForecast.Clear();
        HourlyForecast.Clear();
        _cachedDailyForecastItemsSource = [];
        _cachedHourlyForecastItemsSource = [];
        OnPropertyChanged(nameof(DailyForecastItemsSource));
        OnPropertyChanged(nameof(HourlyForecastItemsSource));
        LocationDisplay = string.Empty;
        CurrentTemperatureText = "--°";
        CurrentDescription = string.Empty;
        CurrentWeatherCode = WeatherCodeMapper.UnknownCode;
        CurrentIcon = CreateIcon(WeatherCodeMapper.UnknownCode, true);
    }

    private void SetLocation(double lat, double lon, string name, string source, DateTimeOffset when)
    {
        if (_locationInitialized && !WeatherCacheStore.IsSameLocation(_latitude, _longitude, lat, lon))
            ClearLocation();
        _latitude = lat;
        _longitude = lon;
        _locationName = name;
        _locationSource = source;
        _locationResolvedAtUtc = when;
        _locationInitialized = true;
        _locationUnavailable = false;
        IsUsingFallbackLocation = source == "IP";
        OnPropertyChanged(nameof(ErrorBody));
        OnPropertyChanged(nameof(LocationFallbackTooltip));
        OnPropertyChanged(nameof(LocationSourceText));
    }

    private async Task LoadCachedWeatherAsync()
    {
        int version = _refreshRequestVersion;
        WeatherCacheState state = await _weatherService.LoadCacheStateAsync();
        if (_isDisposed || version != _refreshRequestVersion || _hasData) return;

        WeatherSettingsSlice? preferences = _settingsService?.Settings.Weather;
        if (AutoLocate)
        {
            // A custom widget may have fetched an unrelated city most recently.
            if (state.LastLocation is not { IsValid: true } fix || (fix.Source == "IP" && !AllowIpLocation)) return;
            SetLocation(fix.Latitude, fix.Longitude, fix.Name, fix.Source, fix.ResolvedAtUtc);
        }
        else if (ActivePlace is { } place)
        {
            SetLocation(place.Latitude, place.Longitude, PlaceName(place), "Manual", DateTimeOffset.UtcNow);
        }
        else if (preferences is not null && (preferences.WeatherLatitude != 0 || preferences.WeatherLongitude != 0))
        {
            SetLocation(preferences.WeatherLatitude, preferences.WeatherLongitude, preferences.WeatherCityName,
                "Manual", DateTimeOffset.UtcNow);
        }
        else return;

        var entry = state.Find(Source, _latitude, _longitude);
        if (entry is null) return;
        var now = DateTimeOffset.UtcNow;
        var interval = GetConfiguredRefreshInterval();
        bool stale = entry.NeedsRefresh(now, interval);
        _weatherData = entry.Snapshot(_locationName, stale);
        ApplyWeatherData(_weatherData);
        HasData = true;
        _automaticRefreshNotBeforeUtc = stale || (AutoLocate &&
            now - _locationResolvedAtUtc >= WeatherRefreshBackoffPolicy.LocationReuseDuration)
            ? DateTimeOffset.MinValue : entry.FetchedAtUtc + interval;
        App.Log($"[WeatherWidget] Restored cached forecast stale={stale}");
    }

    private async Task<bool> EnsureLocationAsync(int version, bool relocate, bool weatherOnly)
    {
        if (weatherOnly && _locationInitialized) return true;
        var now = DateTimeOffset.UtcNow;
        WeatherSettingsSlice? preferences = _settingsService?.Settings.Weather;
        if (ActivePlace is { } place)
        {
            SetLocation(place.Latitude, place.Longitude, PlaceName(place), "Manual", now);
            return true;
        }
        if (!AutoLocate && preferences is not null)
        {
            if (preferences.WeatherLatitude != 0 || preferences.WeatherLongitude != 0)
            {
                SetLocation(preferences.WeatherLatitude, preferences.WeatherLongitude, preferences.WeatherCityName, "Manual", now);
                return true;
            }
            if (string.IsNullOrWhiteSpace(preferences.WeatherCityName)) return false;
            var city = await _weatherService.ResolveCityAsync(preferences.WeatherCityName, _localizationService.CurrentCultureName);
            if (_isDisposed || version != _refreshRequestVersion || city is null) return false;
            SetLocation(city.Latitude, city.Longitude, city.DisplayName, "Manual", now);
            return true;
        }

        if (!relocate)
        {
            if (now < _locationRetryNotBeforeUtc) return _locationInitialized;
            if (_locationInitialized && !IsUsingFallbackLocation &&
                now - _locationResolvedAtUtc < WeatherRefreshBackoffPolicy.LocationReuseDuration) return true;
        }

        var fix = await WindowsLocationHelper.GetWindowsFixAsync(_localizationService, relocate);
        if (_isDisposed || version != _refreshRequestVersion) return false;
        if (fix is { } position)
        {
            SetLocation(position.Lat, position.Lon, position.Name, "Windows", position.SampledAtUtc);
            _locationRetryNotBeforeUtc = default;
            await _weatherService.SaveResolvedLocationAsync(_latitude, _longitude, _locationName,
                _locationResolvedAtUtc, _locationSource, position.AccuracyMeters);
            return true;
        }

        // Never replace a trusted system fix with a VPN exit city.
        if (AllowIpLocation && (!_locationInitialized || _locationSource == "IP"))
        {
            var ip = await WindowsLocationHelper.GetIpLocationAsync(_localizationService);
            if (_isDisposed || version != _refreshRequestVersion) return false;
            if (ip is { } coarse)
            {
                SetLocation(coarse.Lat, coarse.Lon, coarse.Name, "IP", now);
                _locationRetryNotBeforeUtc = now + WeatherRefreshBackoffPolicy.LocationFailureDelay;
                await _weatherService.SaveResolvedLocationAsync(_latitude, _longitude, _locationName, now, "IP");
                return true;
            }
        }

        if (_locationInitialized)
        {
            _locationRetryNotBeforeUtc = now + WeatherRefreshBackoffPolicy.LocationFailureDelay;
            if (_locationSource != "IP") _locationSource = "Cache";
            IsUsingFallbackLocation = true;
            OnPropertyChanged(nameof(LocationFallbackTooltip));
            OnPropertyChanged(nameof(LocationSourceText));
        }
        return _locationInitialized;
    }

    public string LocationSourceText => _locationSource == "Windows" ? "Windows" : _localizationService.T(_locationSource switch
    {
        "Manual" => "Settings.Weather.LocationMode.Manual",
        "IP" => "Weather.Location.IP",
        _ => "Weather.Location.Cache"
    });
    public string CitySettingsLabel => _localizationService.T("Weather.Places.Switch");
    public string LocationLabel => _localizationService.T("Settings.Weather.LocationMode.Title");
    public string SourceLabel => _localizationService.T("Settings.Weather.DataSource.Title");
    public string UpdatedLabel => _localizationService.T("Weather.Updated");
    public string ObservedLabel => _localizationService.T("Weather.Observed");
    public string SourceText { get; private set; } = "—";
    public string UpdatedText { get; private set; } = "—";
    public string ObservedText { get; private set; } = "—";

    private void UpdateProvenance(WeatherData data)
    {
        static string Name(string key) => key == SettingsService.WeatherDataSourceOpenMeteo ? "Open-Meteo" : "MSN";
        SourceText = string.IsNullOrEmpty(data.ActualSource) ? "—" : Name(data.ActualSource);
        if (data.SupplementalSources.Count > 0) SourceText += " + " + Name(data.SupplementalSources.Values.First());
        UpdatedText = data.FetchedAtUtc == default ? "—" :
            data.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        ObservedText = DateTimeOffset.TryParse(data.Current?.Time, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var observed)
            ? observed.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "—";
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(UpdatedText));
        OnPropertyChanged(nameof(ObservedText));
    }
}
