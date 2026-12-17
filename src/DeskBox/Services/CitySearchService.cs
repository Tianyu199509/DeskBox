using System.Reflection;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Pre-defined city entry loaded from the external cities.json data file.
/// </summary>
internal sealed class PredefinedCity
{
    [JsonPropertyName("zh")]
    public string Zh { get; set; } = string.Empty;

    [JsonPropertyName("en")]
    public string En { get; set; } = string.Empty;

    [JsonPropertyName("pinyin")]
    public string Pinyin { get; set; } = string.Empty;

    [JsonPropertyName("lat")]
    public double Lat { get; set; }

    [JsonPropertyName("lon")]
    public double Lon { get; set; }

    [JsonPropertyName("country_zh")]
    public string CountryZh { get; set; } = string.Empty;

    [JsonPropertyName("country_en")]
    public string CountryEn { get; set; } = string.Empty;

    [JsonPropertyName("admin1_zh")]
    public string Admin1Zh { get; set; } = string.Empty;

    [JsonPropertyName("admin1_en")]
    public string Admin1En { get; set; } = string.Empty;

    internal int GeoId;
    internal string CountryCode = "";
    internal string Zone = "";
    internal string Level = "city";
    internal string Parent = "";
    internal string ParentEn = "";
    internal string Initials = "";
    internal string[] Aliases = [];
    internal Dictionary<string, string> Names = [];

}

/// <summary>
/// Unified city search service that merges a local pre-defined city list
/// with dynamic results from the Open-Meteo geocoding API. Supports
/// location-based "nearby popular cities" by sorting the local list by
/// haversine distance to the user's coordinates.
/// </summary>
public sealed partial class CitySearchService : IDisposable
{
    private sealed class PreparedCityEntry(PredefinedCity city)
    {
        public PredefinedCity City { get; } = city;
        public string ZhNorm { get; } = NormalizeSearchText(city.Zh);
        public string EnNorm { get; } = NormalizeSearchText(city.En);
        public string PinyinNorm { get; } = NormalizeSearchText(city.Pinyin);
        public string CountryZhNorm { get; } = NormalizeSearchText(city.CountryZh);
        public string CountryEnNorm { get; } = NormalizeSearchText(city.CountryEn);
        public string Admin1ZhNorm { get; } = NormalizeSearchText(city.Admin1Zh);
        public string Admin1EnNorm { get; } = NormalizeSearchText(city.Admin1En);
        public string[] Aliases { get; } = city.Aliases.Concat(city.Names.Values)
            .Select(NormalizeSearchText).Distinct().ToArray();
        public string Parent { get; } = NormalizeSearchText(city.Parent);
        public string ParentEn { get; } = NormalizeSearchText(city.ParentEn);
        public string ShortName { get; } = RemoveSuffix(city.Zh);
        public string Province { get; } = RemoveSuffix(city.Admin1Zh);

    }

    private static readonly object s_instancesLock = new();
    private static readonly List<WeakReference<CitySearchService>> s_liveInstances = [];
    private static PreparedCityEntry[]? s_sharedPreparedCities;

    private static Stream? OpenCitiesDataStream()
    {
        string primaryPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Cities", "cities.json");
        if (File.Exists(primaryPath))
        {
            return new FileStream(primaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        string? directory = AppContext.BaseDirectory;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(directory); depth++)
        {
            string candidate = Path.Combine(directory, "Assets", "Cities", "cities.json");
            if (File.Exists(candidate))
            {
                return new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }

            string repoCandidate = Path.Combine(directory, "src", "DeskBox", "Assets", "Cities", "cities.json");
            if (File.Exists(repoCandidate))
            {
                return new FileStream(repoCandidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }

            directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));
        }

        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceStream("DeskBox.Assets.Cities.cities.json");
    }

    private static List<PredefinedCity> LoadPredefinedCities()
    {
        using Stream? stream = OpenCitiesDataStream();
        if (stream is null)
        {
            App.Log("[CitySearchService] cities.json not found");
            return [];
        }

        return JsonSerializer.Deserialize(
            stream,
            WeatherJsonContext.Default.PredefinedCityList) ?? [];
    }

    private static PreparedCityEntry[] BuildPreparedCities(IReadOnlyList<PredefinedCity> cities)
    {
        var entries = new PreparedCityEntry[cities.Count];
        for (int i = 0; i < cities.Count; i++)
        {
            entries[i] = new PreparedCityEntry(cities[i]);
        }

        return entries;
    }

    private static PreparedCityEntry[] GetOrLoadSharedPreparedCities()
    {
        PreparedCityEntry[]? shared = Volatile.Read(ref s_sharedPreparedCities);
        if (shared is not null)
        {
            return shared;
        }

        PreparedCityEntry[] built = BuildPreparedCities(LoadPredefinedCities());
        lock (s_instancesLock)
        {
            s_sharedPreparedCities ??= built;
            return s_sharedPreparedCities;
        }
    }

    public static void ReleaseIdleCache(bool force = false)
    {
        _ = force;
        lock (s_instancesLock)
        {
            s_sharedPreparedCities = null;
            s_searchIndex = null;
            for (int i = s_liveInstances.Count - 1; i >= 0; i--)
            {
                if (!s_liveInstances[i].TryGetTarget(out CitySearchService? instance) || instance._isDisposed)
                {
                    s_liveInstances.RemoveAt(i);
                    continue;
                }

                Volatile.Write(ref instance._cachedCities, null);
            }
        }
    }

    private readonly WeatherService _weatherService;
    private PreparedCityEntry[]? _cachedCities;
    private volatile bool _isDisposed;

    public CitySearchService()
    {
        _weatherService = new WeatherService();
        lock (s_instancesLock)
        {
            for (int i = s_liveInstances.Count - 1; i >= 0; i--)
            {
                if (!s_liveInstances[i].TryGetTarget(out CitySearchService? existing) || existing._isDisposed)
                {
                    s_liveInstances.RemoveAt(i);
                }
            }

            s_liveInstances.Add(new WeakReference<CitySearchService>(this));
        }
    }

    internal bool HasCachedCitiesForTesting => Volatile.Read(ref _cachedCities) is not null;

    private PreparedCityEntry[] GetOrLoadPreparedCities()
    {
        if (_isDisposed)
        {
            return [];
        }

        PreparedCityEntry[]? cached = Volatile.Read(ref _cachedCities);
        if (cached is not null)
        {
            return cached;
        }

        PreparedCityEntry[] loaded = GetOrLoadSharedPreparedCities();
        if (!_isDisposed)
        {
            Volatile.Write(ref _cachedCities, loaded);
        }

        return loaded;
    }

    /// <summary>
    /// P2-1: Reverse-geocode coordinates to the nearest known city name
    /// from the local database. Returns null if no city is within maxDistanceKm.
    /// Used to normalize IP-location city names to match the local database.
    /// </summary>
    public static string? GetNearestCityName(
        double lat, double lon, string language = "zh", double maxDistanceKm = 80)
    {
        bool useChinese = IsChineseLanguage(language);
        bool useTraditional = LocalizationService.IsTraditionalChineseCulture(language);
        PredefinedCity? best = null;
        double bestDist = double.MaxValue;

        PreparedCityEntry[] prepared = GetOrLoadSharedPreparedCities();
        for (int i = 0; i < prepared.Length; i++)
        {
            PredefinedCity c = prepared[i].City;
            double d = HaversineDistance(lat, lon, c.Lat, c.Lon);
            if (d < bestDist)
            {
                bestDist = d;
                best = c;
            }
        }

        if (best is null || bestDist > maxDistanceKm)
        {
            return null;
        }

        if (!useChinese)
        {
            return best.En;
        }

        return LocalizeChineseText(best.Zh, useTraditional);
    }

    /// <summary>
    /// Search cities by query string.
    /// Returns merged results from the local pre-defined list (instant)
    /// and the Open-Meteo geocoding API (broader coverage).
    /// Results are deduplicated by coordinate proximity.
    /// Text relevance and trusted local matches are always ranked before
    /// optional proximity, which is used only as a tie-breaker.
    /// </summary>
    public async Task<List<WeatherCitySearchResult>> SearchAsync(
        string query,
        string language = "zh",
        double? userLat = null,
        double? userLon = null,
        CancellationToken cancellationToken = default) =>
        (await SearchDetailedAsync(query, language, userLat, userLon, cancellationToken)).Items;

    internal async Task<(List<WeatherCitySearchResult> Items, bool Offline)> SearchDetailedAsync(
        string query, string language, double? userLat, double? userLon, CancellationToken cancellationToken,
        List<WeatherCitySearchResult>? initial = null)
    {
        if (!CanSearch(query) || cancellationToken.IsCancellationRequested) return ([], false);
        var local = initial ?? LocalSuggestions(query, language, userLat, userLon);
        string request = Simplify(query.Normalize(NormalizationForm.FormKC)).Trim();
        if (request.Length < 2 || local.Any(r => r.ExactMatch && r.Level == "district" &&
            NormalizeSearchText(request).Length > NormalizeSearchText(r.NameZh).Length))
            return (local, false);

        try
        {
            var remote = await _weatherService.SearchCityCheckedAsync(request, language, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return ([], false);
            return (Merge(query, language, local, remote), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ([], false);
        }
        catch (Exception ex)
        {
            App.Log($"[CitySearchService] Geocoding unavailable: {ex.GetType().Name}");
            return (local, true);
        }
    }

    /// <summary>
    /// Get nearby popular cities sorted by haversine distance to the given coordinates.
    /// Falls back to a general global list if no coordinates are provided.
    /// </summary>
    public List<WeatherCitySearchResult> GetNearbyPopularCities(
        double? lat = null,
        double? lon = null,
        string language = "zh",
        int maxCount = 8)
    {
        bool isEn = !IsChineseLanguage(language);
        bool useTraditional = LocalizationService.IsTraditionalChineseCulture(language);

        IEnumerable<PreparedCityEntry> cities = GetOrLoadPreparedCities();

        if (lat.HasValue && lon.HasValue)
        {
            cities = cities
                .OrderBy(c => HaversineDistance(lat.Value, lon.Value, c.City.Lat, c.City.Lon));
        }

        return cities
            .Take(maxCount)
            .Select(c => ToSearchResult(c.City, isEn, useTraditional))
            .ToList();
    }

    /// <summary>
    /// Get a curated global popular cities list (used as fallback when location
    /// is not available).
    /// </summary>
    public List<WeatherCitySearchResult> GetGlobalPopularCities(
        string language = "zh",
        int maxCount = 8)
    {
        bool isEn = !IsChineseLanguage(language);
        bool useTraditional = LocalizationService.IsTraditionalChineseCulture(language);

        PreparedCityEntry[] predefined = GetOrLoadPreparedCities();
        // Pick a spread of globally representative cities
        var indices = new[] { 0, 1, 2, 3, 4, 39, 53, 59, 78, 99, 113, 122, 139, 145, 153 };

        return indices
            .Where(i => i < predefined.Length)
            .Take(maxCount)
            .Select(i => ToSearchResult(predefined[i].City, isEn, useTraditional))
            .ToList();
    }

    // ─── Private helpers ───

    internal static List<WeatherCitySearchResult> SearchLocal(
        string query, bool isEn, bool useTraditional = false) =>
        LocalSuggestions(query, isEn ? "en" : useTraditional ? "zh-TW" : "zh-CN");

    internal static bool MatchesPinyinInitials(string pinyin, string initials)
    {
        if (string.IsNullOrWhiteSpace(pinyin) || string.IsNullOrWhiteSpace(initials))
        {
            return false;
        }

        string normalizedPinyin = NormalizeSearchText(pinyin);
        string normalizedInitials = NormalizeSearchText(initials);
        return MatchesPreNormalizedPinyinInitials(normalizedPinyin, normalizedInitials);
    }

    private static bool MatchesPreNormalizedPinyinInitials(string normalizedPinyin, string normalizedInitials)
    {
        if (normalizedPinyin.Length == 0 || normalizedInitials.Length == 0)
        {
            return false;
        }

        if (MatchesPinyinInitialsNormalized(normalizedPinyin, normalizedInitials))
        {
            return true;
        }

        string? alias = GetStandardPinyinAlias(normalizedPinyin);
        return alias is not null && MatchesPinyinInitialsNormalized(alias, normalizedInitials);
    }

    private static bool MatchesPinyinInitialsNormalized(string pinyin, string initials)
    {
        if (initials.Length > pinyin.Length)
        {
            return false;
        }

        if (pinyin.StartsWith(initials, StringComparison.Ordinal))
        {
            return true;
        }

        if (initials.Length is >= 2 and <= 6)
        {
            return MatchesSyllableInitials(pinyin.AsSpan(), initials.AsSpan());
        }

        return false;
    }

    private static string? GetStandardPinyinAlias(string normalizedPinyin) =>
        normalizedPinyin switch
        {
            "harbin" => "haerbin",
            "qiqihar" => "qiqihaer",
            "urumqi" => "wulumuqi",
            "hohhot" => "huhehaote",
            _ => null
        };

    private static bool MatchesSyllableInitials(ReadOnlySpan<char> pinyin, ReadOnlySpan<char> initials)
    {
        if (initials.IsEmpty)
        {
            return pinyin.IsEmpty;
        }

        if (pinyin.Length < initials.Length || pinyin[0] != initials[0])
        {
            return false;
        }

        if (initials.Length == 1)
        {
            return IsPlausiblePinyinSyllable(pinyin);
        }

        int maxSyllableLen = Math.Min(6, pinyin.Length - (initials.Length - 1));
        for (int len = 1; len <= maxSyllableLen; len++)
        {
            if (IsPlausiblePinyinSyllable(pinyin[..len]) &&
                MatchesSyllableInitials(pinyin[len..], initials[1..]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPlausiblePinyinSyllable(ReadOnlySpan<char> part)
    {
        if (part.IsEmpty || part.Length > 6)
        {
            return false;
        }

        int idx = 0;
        if (part.Length >= 2 &&
            (part[0] is 'z' or 'c' or 's') &&
            part[1] == 'h')
        {
            idx = 2;
        }
        else if (!IsPinyinVowel(part[0]))
        {
            idx = 1;
        }

        int vowelCount = 0;
        while (idx < part.Length && IsPinyinVowel(part[idx]))
        {
            vowelCount++;
            idx++;
        }

        if (vowelCount is < 1 or > 3)
        {
            return false;
        }

        ReadOnlySpan<char> coda = part[idx..];
        return coda.IsEmpty ||
               coda.SequenceEqual("n") ||
               coda.SequenceEqual("ng") ||
               coda.SequenceEqual("r");
    }

    private static bool IsPinyinVowel(char c) =>
        c is 'a' or 'e' or 'i' or 'o' or 'u' or 'v';

    /// <summary>
    /// Fold Latin accents, full-width characters and separators, preserving non-Latin vowel marks.
    /// </summary>
    internal static string NormalizeSearchText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        if (IsAlreadyNormalizedFastPath(value))
        {
            return value;
        }

        string decomposed = value.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(decomposed.Length);
        bool latin = false;
        foreach (char character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                if (!latin) builder.Append(character);
                continue;
            }
            if (!char.IsLetterOrDigit(character)) continue;
            latin = character is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '\u00C0' and <= '\u024F');
            builder.Append(character == '\u0131' ? 'i' : char.ToLowerInvariant(character));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool IsAlreadyNormalizedFastPath(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            bool ok = (ch >= 'a' && ch <= 'z') ||
                      (ch >= '0' && ch <= '9') ||
                      (ch >= '\u4e00' && ch <= '\u9fff');
            if (!ok)
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool IsValidCoordinate(double latitude, double longitude)
    {
        return double.IsFinite(latitude) &&
               double.IsFinite(longitude) &&
               latitude is >= -90 and <= 90 &&
               longitude is >= -180 and <= 180;
    }

    private static WeatherCitySearchResult ToSearchResult(
        PredefinedCity c,
        bool isEn,
        bool useTraditional, string? language = null)
    {
        string name = isEn ? c.Names.GetValueOrDefault(language ?? "") ?? c.En : LocalizeChineseText(c.Zh, useTraditional);
        string admin1 = isEn ? c.Admin1En : LocalizeChineseText(c.Admin1Zh, useTraditional);
        string parent = isEn ? c.ParentEn : LocalizeChineseText(c.Parent, useTraditional);
        if (parent.Length > 0 && parent != admin1) admin1 = $"{parent}, {admin1}";
        string country = isEn ? c.CountryEn : LocalizeChineseText(c.CountryZh, useTraditional);

        return new WeatherCitySearchResult
        {
            Name = name,
            DisplayName = BuildDisplayNameFromParts(name, admin1, country),
            NameZh = c.Zh, NameEn = c.En, GeoId = c.GeoId, Level = c.Level,
            CountryCode = c.CountryCode, Timezone = c.Zone, Translations = c.Names,
            Latitude = c.Lat,
            Longitude = c.Lon,
            Country = country,
            Admin1 = admin1
        };
    }

    private static string BuildDisplayNameFromParts(string name, string admin1, string country)
    {
        var parts = new List<string> { name };
        if (!string.IsNullOrEmpty(admin1) && admin1 != name) parts.Add(admin1);
        if (!string.IsNullOrEmpty(country)) parts.Add(country);
        return string.Join(", ", parts);
    }

    private static bool IsChineseLanguage(string? language) =>
        !string.IsNullOrWhiteSpace(language) &&
        language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    private static string LocalizeChineseText(string? value, bool useTraditional) =>
        useTraditional
            ? ChineseTextConverter.ToTraditional(value)
            : value ?? string.Empty;

    /// <summary>
    /// Calculate the great-circle distance between two points in kilometers.
    /// </summary>
    internal static double HaversineDistance(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371; // Earth radius in km
        var dLat = ToRadians(lat2 - lat1);
        var dLon = ToRadians(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return R * c;
    }

    private static double ToRadians(double degrees) => degrees * Math.PI / 180.0;

    public void Dispose()
    {
        _isDisposed = true;
        Volatile.Write(ref _cachedCities, null);
        lock (s_instancesLock)
        {
            bool anyRemainingCached = false;
            for (int i = s_liveInstances.Count - 1; i >= 0; i--)
            {
                if (!s_liveInstances[i].TryGetTarget(out CitySearchService? instance) ||
                    ReferenceEquals(instance, this) ||
                    instance._isDisposed)
                {
                    s_liveInstances.RemoveAt(i);
                    continue;
                }

                if (Volatile.Read(ref instance._cachedCities) is not null)
                {
                    anyRemainingCached = true;
                }
            }

            if (!anyRemainingCached)
            {
                s_sharedPreparedCities = null;
            s_searchIndex = null;
            }
        }

        _weatherService.Dispose();
    }
}
