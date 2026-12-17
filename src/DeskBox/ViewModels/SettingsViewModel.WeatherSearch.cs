using System.Threading;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    private CancellationTokenSource? _citySearchCts;
    private CitySearchService? _citySearchService;
    private double? _cachedLocationLat;
    private double? _cachedLocationLon;
    private bool _locationInitialized;

    /// <summary>
    /// Answers the weather editor's user location-mode edits: a switch back
    /// to automatic location re-runs the Windows location lookup and pushes
    /// the status line into the editor (batch 48 host linkage).
    /// </summary>
    private void OnWeatherAutoLocationUserChanged(bool value)
    {
        if (value)
        {
            _ = RefreshWeatherLocationStatusAsync();
        }
    }

    /// <summary>
    /// Runs the auto-location lookup and pushes the status line into the
    /// weather editor. The lookup itself (the Windows location helper) is a
    /// host service the editor must not reference.
    /// </summary>
    internal async Task RefreshWeatherLocationStatusAsync()
    {
        if (_weatherSettings.SelectedLocationMode != WeatherOptionKinds.LocationModeAuto)
        {
            _weatherSettings.SetLocationStatus(string.Empty);
            return;
        }

        _weatherSettings.SetLocationStatus(
            _localizationService.T("Settings.Weather.AutoLocation.Locating"));
        try
        {
#if DESKBOX_STORE
            if (!await WindowsLocationHelper.RequestStoreLocationFromUserAsync())
            {
                _weatherSettings.SetLocationStatus(_localizationService.T("Settings.Weather.AutoLocation.Failed"));
                return;
            }
#endif
            var result = await WindowsLocationHelper.GetLocationAsync(_localizationService);
            if (result is not null)
            {
                _weatherSettings.SetLocationStatus(_localizationService.Format(
                    "Settings.Weather.AutoLocation.LocatedAt", result.Value.Name));
            }
            else
            {
                _weatherSettings.SetLocationStatus(
                    _localizationService.T("Settings.Weather.AutoLocation.Failed"));
            }
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsViewModel] Location status refresh failed: {ex.GetType().Name}");
            _weatherSettings.SetLocationStatus(
                _localizationService.T("Settings.Weather.AutoLocation.Failed"));
        }
    }

    private string? _completedWeatherQuery;

    internal void CancelWeatherCitySearch(bool clear = true)
    {
        _citySearchCts?.Cancel();
        _completedWeatherQuery = null;
        if (clear) _weatherSettings.ClearCitySuggestions();
    }

    internal void SubmitWeatherCity(string query, WeatherCitySearchResult? chosen)
    {
        if (chosen is null && _completedWeatherQuery != query) return;
        var candidates = _weatherSettings.CitySuggestionItems.OfType<WeatherCitySearchResult>();
        var selected = chosen ?? CitySearchService.UniqueExact(candidates);
        if (selected is null || !candidates.Contains(selected)) return;
        CancelWeatherCitySearch();
        _weatherSettings.SelectCity(selected);
    }

    internal async Task UpdateWeatherCitySuggestionsAsync(string query)
    {
        CancelWeatherCitySearch();
        var search = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _citySearchCts = search;
        var ct = search.Token;
        try
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                await PopulateWeatherNearbyCitiesAsync(ct);
                return;
            }
            _citySearchService ??= new CitySearchService();
            var results = await _citySearchService.SuggestAsync(query, _localizationService.CurrentCultureName,
                new WeatherPlaceBook(_settingsService), rows => _weatherSettings.SetCitySuggestions(rows, false),
                ct, _cachedLocationLat, _cachedLocationLon);
            ct.ThrowIfCancellationRequested();
            _completedWeatherQuery = query;
            _weatherSettings.SetCitySuggestions(results.Items,
                results.Items.Count == 0 && CitySearchService.CanSearch(query), results.Offline);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.Log($"[SettingsViewModel] City search failed: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_citySearchCts, search)) _citySearchCts = null;
            search.Dispose();
        }
    }

    /// <summary>
    /// Lazily populates nearby popular cities the first time the Weather settings
    /// section is opened, avoiding unnecessary GPS / Geo-IP requests on every
    /// SettingsHost cold start.
    /// </summary>
    internal Task EnsureWeatherNearbyCitiesInitializedAsync() =>
        _locationInitialized || _citySearchCts is not null || _completedWeatherQuery is not null
            ? Task.CompletedTask
            : UpdateWeatherCitySuggestionsAsync(string.Empty);

    /// <summary>
    /// Populates the editor's suggestions with nearby popular cities based
    /// on user location. Falls back to global popular cities if location is
    /// unavailable.
    /// </summary>
    private async Task PopulateWeatherNearbyCitiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken = cancellationToken.CanBeCanceled ? cancellationToken : _lifetimeCts.Token;
        try
        {
            _citySearchService ??= new CitySearchService();
            var language = _localizationService.CurrentCultureName;

            // Try to get user location (cached after first call)
            if (!_locationInitialized && !_weatherSettings.IsManualLocationSelected)
            {
                var locResult = await WindowsLocationHelper.GetLocationAsync(_localizationService);
                cancellationToken.ThrowIfCancellationRequested();
                if (locResult is not null)
                {
                    _cachedLocationLat = locResult.Value.Lat;
                    _cachedLocationLon = locResult.Value.Lon;
                }
                _locationInitialized = true;
            }

            var cities = _citySearchService.GetNearbyPopularCities(
                _cachedLocationLat, _cachedLocationLon, language, maxCount: 8);
            cancellationToken.ThrowIfCancellationRequested();

            if (!cancellationToken.IsCancellationRequested)
            {
                _weatherSettings.SetCitySuggestions(cities, hasNoResults: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsViewModel] Failed to populate nearby cities: {ex.GetType().Name}");
        }
    }
}
