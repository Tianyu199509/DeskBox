using System.Globalization;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class CitySearchService
{
    // Only search loads the larger place index. Ordinary GPS name lookup
    // continues to use the small list of cities, never a district centroid.
    private static PreparedCityEntry[]? s_searchIndex;
    private static PreparedCityEntry[] SearchIndex()
    {
        if (Volatile.Read(ref s_searchIndex) is { } ready) return ready;
        var cities = LoadPredefinedCities().DistinctBy(c => (c.Zh, c.En, c.Admin1Zh, c.CountryZh)).ToList();
        var byName = cities.GroupBy(c => (c.Zh, c.En)).ToDictionary(g => g.Key, g => g.First());
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Cities", "places.tsv");
        if (File.Exists(path))
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    var f = line.Split('\t');
                    if (f.Length < 7 || !int.TryParse(f[3], out var id)) continue;
                    PredefinedCity city;
                    if (f[0] == "L")
                    {
                        if (!byName.TryGetValue((f[1], f[2]), out var original)) continue;
                        city = original;
                    }
                    else
                    {
                        if (f.Length < 14 ||
                            !double.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                            !double.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
                            !IsValidCoordinate(lat, lon)) continue;
                        city = new PredefinedCity
                        {
                            Zh = f[1], En = f[2], Lat = lat, Lon = lon, Pinyin = f[11],
                            Level = f[0] == "D" ? "district" : "city",
                            CountryZh = f[0] == "G" ? f[12] : "中国",
                            CountryEn = f[0] == "G" ? f[13] : "China",
                            Admin1Zh = f[0] == "G" ? "" : f[12],
                            Admin1En = f[0] == "G" ? "" : f[13],
                            Parent = f.ElementAtOrDefault(14) ?? "", ParentEn = f.ElementAtOrDefault(15) ?? ""
                        };
                        cities.Add(city);
                    }
                    city.GeoId = id;
                    city.CountryCode = f[4];
                    city.Zone = f[5];
                    city.Initials = f[6];
                    foreach (var entry in (f.ElementAtOrDefault(7) ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pair = entry.Split('=', 2);
                        if (pair.Length == 2) city.Names[pair[0]] = pair[1];
                    }
                    if (f.Length > 8) city.Aliases = f[8].Split('|', StringSplitOptions.RemoveEmptyEntries);
                }
            }
            catch (IOException ex) { App.Log($"[CitySearch] Optional index unavailable: {ex.GetType().Name}"); }
        }
        var built = BuildPreparedCities(cities);
        return Interlocked.CompareExchange(ref s_searchIndex, built, null) ?? built;
    }

    internal static bool CanSearch(string? input) => !string.IsNullOrWhiteSpace(input) &&
        input.Length <= 150 && NormalizeSearchText(input) is { Length: > 0 } key &&
        (key.Length > 1 || key.Any(ch => ch is >= '\u4e00' and <= '\u9fff'));

    private static string Simplify(string text) => text.Any(ch => ch is >= '\u4e00' and <= '\u9fff')
        ? ChineseTextConverter.ToSimplified(text) : text;

    private static string RemoveSuffix(string name) => name.Length > 2 &&
        name[^1] is '市' or '省' or '区' or '县' ? name[..^1] : name;

    internal static List<WeatherCitySearchResult> LocalSuggestions(string query, string language,
        double? userLat = null, double? userLon = null)
    {
        if (!CanSearch(query)) return [];
        var parts = query.Normalize(System.Text.NormalizationForm.FormKC).Split(',', 2, StringSplitOptions.TrimEntries);
        string key = NormalizeSearchText(Simplify(parts[0]));
        if (key.Length == 0) return [];
        string region = parts.Length > 1 ? NormalizeSearchText(Simplify(parts[1])) : "";
        bool chinese = IsChineseLanguage(language);
        bool traditional = LocalizationService.IsTraditionalChineseCulture(language);
        string lang = WeatherService.NormalizeGeocodingLanguage(language);
        var matches = new List<(PreparedCityEntry City, int Score, double Distance)>();
        foreach (var c in SearchIndex())
        {
            if (region.Length > 0 && region != c.Admin1ZhNorm && region != c.Province &&
                region != c.Admin1EnNorm && region != c.Parent && region != c.ParentEn &&
                region != c.CountryZhNorm && region != c.CountryEnNorm &&
                !region.Equals(c.City.CountryCode, StringComparison.OrdinalIgnoreCase)) continue;
            int score = Score(c, key);
            if (score == 0) continue;
            double distance = userLat is { } lat && userLon is { } lon
                ? HaversineDistance(lat, lon, c.City.Lat, c.City.Lon) : 0;
            matches.Add((c, score, distance));
        }

        return matches.OrderByDescending(m => m.Score).ThenBy(m => m.Distance)
            .Take(10).Select(m =>
            {
                var result = ToSearchResult(m.City.City, !chinese, traditional, lang);
                result.ExactMatch = m.Score >= 800;
                result.SearchScore = m.Score;
                return result;
            }).ToList();
    }

    private static int Score(PreparedCityEntry c, string key)
    {
        bool district = c.City.Level == "district";
        if (key == c.ZhNorm || key == c.EnNorm || key == c.PinyinNorm || key == c.ShortName ||
            (!district && key.EndsWith('市') && key.AsSpan(0, key.Length - 1).SequenceEqual(c.ZhNorm)))
            return district ? 850 : 900;
        if (key.Length >= 4 && (key.EndsWith(c.ZhNorm, StringComparison.Ordinal) ||
            key.EndsWith(c.ShortName, StringComparison.Ordinal)))
        {
            string prefix = key[..^(key.EndsWith(c.ZhNorm, StringComparison.Ordinal) ? c.ZhNorm.Length : c.ShortName.Length)];
            prefix = prefix.Replace("省", "").Replace("市", "");
            if (prefix.Length > 0 && (prefix == c.Parent || prefix == c.Province ||
                (c.Parent.Length > 0 && prefix == c.Province + c.Parent))) return 940;
        }
        if (c.Aliases.Contains(key, StringComparer.Ordinal)) return district ? 820 : 870;
        if (c.City.Initials == key) return district ? 510 : 710;
        if (c.ZhNorm.StartsWith(key, StringComparison.Ordinal) || c.EnNorm.StartsWith(key, StringComparison.Ordinal) ||
            c.PinyinNorm.StartsWith(key, StringComparison.Ordinal)) return district ? 385 : 480;
        if (!district && c.PinyinNorm.Length > 0 && key.Length >= 2 && key.All(char.IsAsciiLetter) &&
            MatchesPreNormalizedPinyinInitials(c.PinyinNorm, key)) return 350;
        if (c.ZhNorm.Contains(key, StringComparison.Ordinal) || c.EnNorm.Contains(key, StringComparison.Ordinal)
            || c.PinyinNorm.Contains(key, StringComparison.Ordinal)) return district ? 160 : 240;
        if (!district && (c.Admin1ZhNorm.Contains(key, StringComparison.Ordinal) ||
            c.Admin1EnNorm.Contains(key, StringComparison.Ordinal) || c.CountryZhNorm.Contains(key, StringComparison.Ordinal) ||
            c.CountryEnNorm.Contains(key, StringComparison.Ordinal))) return 70;
        return 0;
    }

    internal static List<WeatherCitySearchResult> Merge(string query, string language,
        List<WeatherCitySearchResult> local, List<WeatherGeocodingItem> remote)
    {
        bool traditional = LocalizationService.IsTraditionalChineseCulture(language);
        string lang = WeatherService.NormalizeGeocodingLanguage(language);
        string key = NormalizeSearchText(Simplify(query.Normalize(System.Text.NormalizationForm.FormKC).Split(',')[0]));
        var results = new List<WeatherCitySearchResult>(local);
        int rank = 0;
        foreach (var item in remote)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || !IsValidCoordinate(item.Latitude, item.Longitude)) continue;
            var candidate = new WeatherCitySearchResult
            {
                Name = LocalizeChineseText(item.Name, traditional),
                Admin1 = LocalizeChineseText(item.Admin1, traditional),
                Country = LocalizeChineseText(item.Country, traditional),
                GeoId = item.Id, Timezone = item.Timezone ?? "", CountryCode = item.CountryCode ?? "",
                Latitude = item.Latitude, Longitude = item.Longitude,
                Population = item.Population, Level = item.FeatureCode == "ADM3" ? "district" : "city"
            };
            candidate.DisplayName = BuildDisplayNameFromParts(candidate.Name, candidate.Admin1, candidate.Country);
            if (results.Any(r => SamePlace(r, candidate))) continue;
            candidate.Translations[lang] = candidate.Name;
            if (lang == "zh") candidate.NameZh = Simplify(candidate.Name);
            if (lang == "en") candidate.NameEn = candidate.Name;
            candidate.ExactMatch = NormalizeSearchText(Simplify(candidate.Name)) == key;
            // Keep an alias hit that the provider translated for the UI. A translated
            // capital must not drop behind unrelated villages named like the query.
            int place = item.FeatureCode switch
            {
                "PPLC" or "PPLA" => 100, "PPLA2" or "PPLA3" or "ADM3" => 60,
                "PPL" => 15, _ => 0
            };
            candidate.SearchScore = 540 + place + (candidate.ExactMatch ? 60 : 0) +
                (item.Population > 100000 ? 45 : 0) - 6 * rank++;
            results.Add(candidate);
        }
        return results.OrderByDescending(r => r.SearchScore).Take(10).ToList();
    }

    internal static WeatherCitySearchResult? UniqueExact(IEnumerable<WeatherCitySearchResult> rows)
    {
        WeatherCitySearchResult? chosen = null;
        foreach (var row in rows.Where(r => r.ExactMatch))
        {
            if (chosen is not null) return null;
            chosen = row;
        }
        return chosen;
    }

    // Both editors share the same debounce, privacy and local-first rules.
    internal async Task<(List<WeatherCitySearchResult> Items, bool Offline)> SuggestAsync(
        string query, string language, WeatherPlaceBook places, Action<List<WeatherCitySearchResult>> preview,
        CancellationToken ct, double? latitude = null, double? longitude = null)
    {
        query = query.Trim();
        if (query.Length == 0) return ([], false);
        var aliases = places.Items.Where(p => p.Alias.Equals(query, StringComparison.OrdinalIgnoreCase))
            .Select(p => new WeatherCitySearchResult
            {
                Name = WeatherPlaceBook.Name(p, language, false), DisplayName = p.Name,
                Admin1 = p.Region, Country = p.Country, Latitude = p.Latitude, Longitude = p.Longitude,
                GeoId = p.GeoId, Level = p.Level, ExactMatch = true
            }).ToList();
        if (aliases.Count > 0) return (aliases, false);
        bool aliasPrefix = places.Items.Any(p => p.Alias.StartsWith(query, StringComparison.OrdinalIgnoreCase));
        if (!CanSearch(query)) return ([], false);
        await Task.Delay(125, ct);
        var local = await Task.Run(() => LocalSuggestions(query, language, latitude, longitude), ct);
        ct.ThrowIfCancellationRequested();
        if (aliasPrefix) return (local, false);
        if (local.Count > 0) preview(local);
        await Task.Delay(175, ct);
        return await SearchDetailedAsync(query, language, latitude, longitude, ct, local);
    }

    private static bool SamePlace(WeatherCitySearchResult a, WeatherCitySearchResult b)
    {
        if (a.GeoId > 0 && a.GeoId == b.GeoId) return true;
        if (a.Level != b.Level || (a.GeoId > 0 && b.GeoId > 0) ||
            a.CountryCode.Length > 0 && b.CountryCode.Length > 0 && a.CountryCode != b.CountryCode) return false;
        if (!string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) ||
            RemoveSuffix(a.Admin1) != RemoveSuffix(b.Admin1)) return false;
        return HaversineDistance(a.Latitude, a.Longitude, b.Latitude, b.Longitude) < 8;
    }
}
