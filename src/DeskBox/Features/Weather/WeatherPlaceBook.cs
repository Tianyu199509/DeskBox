using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>Shared saved places. Active selection lives in WidgetConfig.Metadata.</summary>
internal sealed class WeatherPlaceBook(SettingsService service)
{
    internal const string Automatic = "auto";
    internal const string SelectionKey = "Weather.Place";
    internal const int Limit = 10;
    private WeatherSettingsSlice Preferences => service.Settings.Weather;
    public IReadOnlyList<WeatherPlace> Items => Preferences.WeatherPlaces;
    public string DefaultId => Preferences.WeatherAutoLocation ? Automatic : Preferences.WeatherDefaultPlaceId;
    public WeatherPlace? Find(string? id) => Items.FirstOrDefault(p => p.Id == id);
    public string CurrentId(WidgetConfig config)
    {
        string? id = config.Metadata?.GetValueOrDefault(SelectionKey);
        if (id == Automatic || Find(id) is not null) return id!;
        return DefaultId;
    }

    internal static bool Valid(double lat, double lon) =>
        lat is >= -90 and <= 90 && lon is >= -180 and <= 180;

    public static string Name(WeatherPlace p, string language, bool alias = true)
    {
        if (alias && !string.IsNullOrWhiteSpace(p.Alias)) return p.Alias;
        string lang = WeatherService.NormalizeGeocodingLanguage(language);
        string name = lang == "zh" && !string.IsNullOrEmpty(p.NameZh) ? p.NameZh :
            p.Translations.GetValueOrDefault(lang) ?? (string.IsNullOrEmpty(p.NameEn) ? p.Name : p.NameEn);
        return LocalizationService.IsTraditionalChineseCulture(language) ? ChineseTextConverter.ToTraditional(name) : name;
    }

    public string? DefaultName(string language) =>
        Find(DefaultId) is { } saved ? Name(saved, language, alias: false) : null;

    public static bool Same(WeatherPlace p, WeatherCitySearchResult candidate)
    {
        if (p.GeoId > 0 && candidate.GeoId > 0) return p.GeoId == candidate.GeoId;
        if (p.Level.Length > 0 && candidate.Level.Length > 0 && p.Level != candidate.Level) return false;
        // A migrated city may have been selected from a different provider.
        // Keep the user's original coordinates when enriching the saved record.
        if (p.Level.Length == 0 && p.GeoId == 0 && candidate.Level == "city" &&
            (p.Name == candidate.NameZh || p.Name.Equals(candidate.NameEn, StringComparison.OrdinalIgnoreCase)) &&
            CitySearchService.HaversineDistance(p.Latitude, p.Longitude, candidate.Latitude, candidate.Longitude) < 2)
            return true;
        return Math.Abs(p.Latitude - candidate.Latitude) < 0.0001 &&
               Math.Abs(p.Longitude - candidate.Longitude) < 0.0001;
    }

    public WeatherPlace? Save(WeatherCitySearchResult result, bool makeDefault = false)
    {
        if (string.IsNullOrWhiteSpace(result.Name) || !Valid(result.Latitude, result.Longitude)) return null;
        var match = Items.FirstOrDefault(p => Same(p, result));
        if (match is null)
        {
            if (Items.Count >= Limit) return null;
            match = new WeatherPlace
            {
                GeoId = result.GeoId, Level = result.Level, Name = result.Name, Region = result.Admin1,
                Latitude = result.Latitude, Longitude = result.Longitude, Timezone = result.Timezone,
                Country = result.Country, CountryCode = result.CountryCode, NameZh = result.NameZh,
                NameEn = result.NameEn, Translations = new(result.Translations)
            };
            Preferences.WeatherPlaces = [.. Items, match];
        }
        else if (match.GeoId == 0 && result.GeoId > 0)
        {
            match.GeoId = result.GeoId;
            match.Level = result.Level;
            match.NameZh = result.NameZh;
            match.NameEn = result.NameEn;
            match.CountryCode = result.CountryCode;
            match.Timezone = result.Timezone;
            match.Translations = new(result.Translations);
            match.Country = result.Country;
            match.Region = result.Admin1;
        }
        else if (!makeDefault) return match;
        if (makeDefault) Project(Preferences, match, result.DisplayName);
        service.SaveDebounced();
        return match;
    }

    public void SetDefault(string id)
    {
        if (id == Automatic) Preferences.WeatherAutoLocation = true;
        else if (Find(id) is { } place) Project(Preferences, place, place.Name);
        else return;
        service.SaveDebounced();
    }

    private static void Project(WeatherSettingsSlice target, WeatherPlace place, string display)
    {
        target.WeatherDefaultPlaceId = place.Id;
        target.WeatherAutoLocation = false;
        target.WeatherCityName = display;
        target.WeatherLatitude = place.Latitude;
        target.WeatherLongitude = place.Longitude;
    }

    public void Rename(string id, string alias)
    {
        if (Find(id) is not { } p) return;
        p.Alias = alias.ReplaceLineEndings(" ").Trim();
        service.SaveDebounced();
    }

    public void Move(string id, int delta)
    {
        var list = Preferences.WeatherPlaces.ToList();
        int index = list.FindIndex(p => p.Id == id);
        int next = index + delta;
        if (index < 0 || next < 0 || next >= list.Count) return;
        (list[next], list[index]) = (list[index], list[next]);
        Preferences.WeatherPlaces = list;
        service.SaveDebounced();
    }

    public void Remove(string id)
    {
        if (Find(id) is not { } p) return;
        Preferences.WeatherPlaces = Items.Where(item => item.Id != id).ToList();
        if (Preferences.WeatherDefaultPlaceId == id)
        {
            Preferences.WeatherDefaultPlaceId = string.Empty;
            Preferences.WeatherCityName = string.Empty;
            Preferences.WeatherLatitude = Preferences.WeatherLongitude = 0;
            Preferences.WeatherAutoLocation = true;
        }
        service.SaveDebounced();
    }

    internal static bool Normalize(WeatherSettingsSlice prefs)
    {
        bool changed = prefs.WeatherPlaces is null || prefs.WeatherDefaultPlaceId is null;
        prefs.WeatherPlaces ??= [];
        prefs.WeatherDefaultPlaceId ??= string.Empty;
        var valid = new List<WeatherPlace>();
        foreach (var p in prefs.WeatherPlaces)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Name) || !Valid(p.Latitude, p.Longitude) ||
                valid.Count == Limit || valid.Any(q => q.Id == p.Id || (p.GeoId > 0 && q.GeoId == p.GeoId)))
            {
                changed = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(p.Id) || p.Id == Automatic)
            {
                p.Id = Guid.NewGuid().ToString("N");
                changed = true;
            }
            p.CountryCode ??= string.Empty;
            p.NameEn ??= string.Empty;
            p.NameZh ??= string.Empty;
            p.Timezone ??= string.Empty;
            p.Region ??= string.Empty;
            p.Country ??= string.Empty;
            p.Alias ??= string.Empty;
            p.Level ??= string.Empty;
            p.Translations ??= [];
            valid.Add(p);
        }
        prefs.WeatherPlaces = valid;
        // Legacy scalar fields are retained for custom widgets and older backups.
        if (!string.IsNullOrWhiteSpace(prefs.WeatherCityName) &&
            (prefs.WeatherLatitude != 0 || prefs.WeatherLongitude != 0) &&
            Valid(prefs.WeatherLatitude, prefs.WeatherLongitude))
        {
            var entry = valid.FirstOrDefault(p => p.Latitude == prefs.WeatherLatitude &&
                p.Longitude == prefs.WeatherLongitude);
            if (entry is null && valid.Count < Limit)
            {
                var parts = prefs.WeatherCityName.Replace('，', ',').Split(',', StringSplitOptions.TrimEntries);
                entry = new WeatherPlace
                {
                    Name = parts[0], Region = string.Join(", ", parts.Skip(1)),
                    Latitude = prefs.WeatherLatitude, Longitude = prefs.WeatherLongitude
                };
                valid.Add(entry);
                changed = true;
            }
            if (entry is not null && prefs.WeatherDefaultPlaceId != entry.Id)
            {
                prefs.WeatherDefaultPlaceId = entry.Id;
                changed = true;
            }
        }
        return changed;
    }
}
