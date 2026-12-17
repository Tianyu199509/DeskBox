
using DeskBox.Contracts;
using DeskBox.Services;
namespace DeskBox.Helpers;

/// <summary>
/// Maps WMO weather interpretation codes to localized descriptions, emoji icons, and
/// weather condition categories for animation effects.
/// Reference: https://open-meteo.com/en/docs (WMO Weather interpretation codes)
/// </summary>
public static class WeatherCodeMapper
{
    // Internal extensions outside the WMO code space. WMO 77 is snow grains.
    public const int UnknownCode = -1;
    public const int RainSnow = 1001;
    public const int RainSnowShowers = 1002;

    public static bool IsKnown(int code) => GetDescriptionKey(code) != "Weather.Condition.Unknown";

    /// <summary>
    /// Weather condition category, used to drive skin animations.
    /// </summary>
    public enum WeatherCondition
    {
        Clear,
        Cloudy,
        Fog,
        Drizzle,
        Rain,
        Snow,
        Sleet,
        Thunderstorm,
        Unknown
    }

    /// <summary>
    /// Returns the bundled weather icon URI for the given WMO code and icon
    /// style. Bundled SVGs render identically on Windows 10 and 11.
    /// <c>DeskBox</c> icons live at Assets/WeatherIcons/*.svg;
    /// the bundled Meteocons styles (Flat / Fill / Line) live under
    /// Assets/WeatherIcons/{style}/ with their upstream file names; the
    /// Fluent style (Microsoft Fluent Emoji Color, MIT) lives under
    /// Assets/WeatherIcons/fluent/ using the DeskBox file names. The style
    /// match is case-insensitive, and anything that is not a known bundled
    /// style (Emoji or an unknown value) falls back to the DeskBox artwork
    /// so callers stay crash-safe. This render-side fallback contract
    /// intentionally differs from the settings layer's unknown→Cirrus
    /// persistence default: the icon combo always writes canonical values,
    /// so an unknown value here means stale or hand-edited state, where the
    /// guaranteed-bundled root set is the safe pick.
    /// </summary>
    public static Uri GetIconUri(int code, bool isDay = true, string? style = null)
    {
        if (!IsKnown(code))
        {
            return new Uri("ms-appx:///Assets/WeatherIcons/unknown.svg");
        }

        if (string.Equals(style, WeatherOptionKinds.IconStyleCirrus, StringComparison.OrdinalIgnoreCase))
        {
            string artwork = code switch
            {
                65 or 82 => "heavy-rain",
                _ => GetMeteoconsIconName(code, isDay)
            };
            return new Uri($"ms-appx:///Assets/WeatherIcons/cirrus/{artwork}.svg");
        }

        bool meteocons = style is not null &&
            (string.Equals(style, WeatherOptionKinds.IconStyleFlat, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(style, WeatherOptionKinds.IconStyleLine, StringComparison.OrdinalIgnoreCase));
        bool fluent = style is not null &&
            string.Equals(style, WeatherOptionKinds.IconStyleFluent, StringComparison.OrdinalIgnoreCase);
        string name = meteocons
            ? GetMeteoconsIconName(code, isDay)
            : GetDeskBoxIconName(code, isDay);
        string subdir = meteocons
            ? style!.ToLowerInvariant() + "/"
            : fluent ? "fluent/" : string.Empty;
        return new Uri($"ms-appx:///Assets/WeatherIcons/{subdir}{name}.svg");
    }

    /// <summary>File names of the bundled Meteocons styles (flat/fill/line).</summary>
    private static string GetMeteoconsIconName(int code, bool isDay)
    {
        return code switch
        {
            0 or 1 => isDay ? "clear-day" : "clear-night",
            2 => isDay ? "partly-cloudy-day" : "partly-cloudy-night",
            3 => "overcast",
            45 or 48 => isDay ? "fog-day" : "fog-night",
            51 or 53 or 55 => "drizzle",
            56 or 57 or 66 or 67 or RainSnow or RainSnowShowers => "sleet",
            >= 61 and <= 65 => "rain",
            >= 71 and <= 77 => "snow",
            80 => isDay ? "partly-cloudy-day-rain" : "partly-cloudy-night-rain",
            81 or 82 => "rain",
            85 or 86 => isDay ? "partly-cloudy-day-snow" : "partly-cloudy-night-snow",
            95 or 97 => "thunderstorms",
            96 or 99 => "thunderstorms-hail",
            _ => "unknown"
        };
    }

    /// <summary>File names of the in-repo hand-drawn DeskBox set.</summary>
    private static string GetDeskBoxIconName(int code, bool isDay)
    {
        return code switch
        {
            0 or 1 => isDay ? "clear-day" : "clear-night",
            2 => isDay ? "partly-cloudy-day" : "partly-cloudy-night",
            3 => "overcast",
            45 or 48 => "fog",
            51 or 53 or 55 => "drizzle",
            56 or 57 or 66 or 67 or RainSnow or RainSnowShowers => "sleet",
            >= 61 and <= 65 => "rain",
            >= 71 and <= 77 => "snow",
            80 => "rain-showers",
            81 or 82 => "rain",
            85 or 86 => "snow",
            95 or 97 => "thunderstorms",
            96 or 99 => "thunderstorms-hail",
            _ => "unknown"
        };
    }

    /// <summary>
    /// Returns the weather condition category for animation purposes.
    /// </summary>
    public static WeatherCondition GetCondition(int code)
    {
        return code switch
        {
            0 or 1 => WeatherCondition.Clear,
            2 or 3 => WeatherCondition.Cloudy,
            45 or 48 => WeatherCondition.Fog,
            51 or 53 or 55 => WeatherCondition.Drizzle,
            56 or 57 or 66 or 67 or RainSnow or RainSnowShowers => WeatherCondition.Sleet,
            61 or 63 or 65 or 80 or 81 or 82 => WeatherCondition.Rain,
            71 or 73 or 75 or 77 or 85 or 86 => WeatherCondition.Snow,
            95 or 96 or 97 or 99 => WeatherCondition.Thunderstorm,
            _ => WeatherCondition.Unknown
        };
    }

    // ── Reverse mapping: MSN weather description text → WMO code ──

    /// <summary>
    /// Maps a weather description string (as returned by MSN Weather API's "cap" field)
    /// to the closest WMO weather interpretation code.
    /// This allows MSN-sourced data to reuse the existing emoji/glyph/animation system
    /// that is keyed on WMO codes.
    /// </summary>
    public static int DescriptionToWmoCode(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return -1;
        }

        string d = string.Join(" ", description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
        return d switch
        {
            "晴" or "sunny" or "clear" or "clear sky" => 0,
            "晴间多云" or "mostly sunny" or "mainly clear" or "mostly clear" => 1,
            "多云" or "partly cloudy" or "partly sunny" or "scattered clouds" => 2,
            "阴" or "overcast" or "cloudy" or "mostly cloudy" => 3,
            "雾" or "fog" or "foggy" or "薄雾" or "mist" or "haze" or
                "沙尘暴" or "sandstorm" or "浮尘" or "dust" or "扬沙" or "sand" => 45,
            "冻雾" or "freezing fog" => 48,
            "light drizzle" or "毛毛雨" or "drizzle" => 51,
            "moderate drizzle" => 53,
            "heavy drizzle" => 55,
            "freezing drizzle" or "light freezing drizzle" => 56,
            "heavy freezing drizzle" => 57,
            "雨夹雪" or "sleet" or "rain and snow" or "light rain and snow" or
                "heavy rain and snow" or "rain/snow" or "rain mixed with snow" or
                "snow and rain" or "wintry mix" or "rain and snow mix" => RainSnow,
            "阵雨夹雪" or "rain and snow showers" or "light rain and snow showers" or
                "heavy rain and snow showers" or "rain/snow showers" or "sleet showers" => RainSnowShowers,
            "小雨" or "light rain" => 61,
            "中雨" or "rain" or "moderate rain" => 63,
            "大雨" or "heavy rain" or "暴雨" or "torrential rain" or "very heavy rain" => 65,
            "冻雨" or "freezing rain" or "light freezing rain" or "ice rain" => 66,
            "heavy freezing rain" => 67,
            "小雪" or "light snow" => 71,
            "中雪" or "moderate snow" or "snow" => 73,
            "大雪" or "heavy snow" => 75,
            "米雪" or "snow grains" => 77,
            "阵雨" or "rain showers" or "showers" or "scattered showers" or
                "light rain showers" or "light showers" or "isolated showers" => 80,
            "moderate rain showers" => 81,
            "强阵雨" or "heavy rain showers" or "heavy showers" => 82,
            "阵雪" or "snow showers" or "light snow showers" or "snow flurries" or "flurries" => 85,
            "强阵雪" or "heavy snow showers" => 86,
            "雷阵雨" or "thundershowers" or "thunderstorm" or "thunderstorms" or
                "thundershower" or "雷暴" or "thunder" or "scattered thunderstorms" => 95,
            "雷阵雨伴冰雹" or "thunderstorm with hail" => 96,
            "强雷暴" or "heavy thunderstorm" or "severe thunderstorms" => 97,
            "雷阵雨伴大冰雹" or "thunderstorm with heavy hail" => 99,
            _ => UnknownCode
        };
    }

    // MSN icons can be shared by steady precipitation and showers. Prefer
    // the specific caption, then the second caption, then a known symbol.
    public static int MsnDescriptionOrIconToWmoCode(string? description, int msnIcon,
        string? alternate = null, string? symbol = null)
    {
        int code = DescriptionToWmoCode(description ?? string.Empty);
        if (code < 0)
        {
            code = DescriptionToWmoCode(alternate ?? string.Empty);
        }
        if (code >= 0)
        {
            return code;
        }

        if (symbol is { Length: 5 } && symbol[0] is 'd' or 'n')
        {
            code = symbol[1..] switch
            {
                "0000" => 0, "1000" => 1, "2000" => 2, "3000" or "4000" => 3,
                "3100" => 80, "4100" => 61, "3120" => 85, "4120" => 71,
                "3110" => RainSnowShowers, "4110" => RainSnow,
                _ => UnknownCode
            };
            if (code >= 0) return code;
        }

        return msnIcon switch
        {
            1 or 28 => 0,
            2 or 29 => 1,
            3 or 30 => 2,
            4 or 5 or 31 or 32 => 3,
            19 or 46 => 61,
            20 or 47 => 71,
            75 or 76 => RainSnow,
            _ => UnknownCode
        };
    }

    // ── Legacy glyph support (kept for backward compatibility) ──

    /// <summary>
    /// Returns a Win10/Win11-compatible Segoe MDL2 Assets / Segoe Fluent Icons glyph
    /// for the given WMO weather code.
    /// </summary>
    public static string GetGlyph(int code, bool isDay = true)
    {
        return code switch
        {
            0 or 1 => isDay ? "\uE706" : "\uE708",
            2 or 3 => "\uE753",
            45 or 48 => "\uE753",
            >= 51 and <= 67 => "\uE753",
            >= 71 and <= 77 => "\uE753",
            >= 80 and <= 82 => "\uE753",
            85 or 86 => "\uE753",
            95 or 96 or 97 or 99 => "\uE945",
            RainSnow or RainSnowShowers => "\uE753",
            _ => "\uE9CE"
        };
    }

    /// <summary>
    /// Returns the localization resource key for the given WMO weather
    /// interpretation code ("Weather.Condition.*" in Strings/{lang}.json).
    /// Unrecognized codes fall back to "Weather.Condition.Unknown".
    /// </summary>
    public static string GetDescriptionKey(int code)
    {
        return code switch
        {
            0 => "Weather.Condition.0",
            1 => "Weather.Condition.1",
            2 => "Weather.Condition.2",
            3 => "Weather.Condition.3",
            45 => "Weather.Condition.45",
            48 => "Weather.Condition.48",
            51 => "Weather.Condition.51",
            53 => "Weather.Condition.53",
            55 => "Weather.Condition.55",
            56 => "Weather.Condition.56",
            57 => "Weather.Condition.57",
            61 => "Weather.Condition.61",
            63 => "Weather.Condition.63",
            65 => "Weather.Condition.65",
            66 => "Weather.Condition.66",
            67 => "Weather.Condition.67",
            71 => "Weather.Condition.71",
            73 => "Weather.Condition.73",
            75 => "Weather.Condition.75",
            77 => "Weather.Condition.77",
            80 => "Weather.Condition.80",
            81 => "Weather.Condition.81",
            82 => "Weather.Condition.82",
            85 => "Weather.Condition.85",
            86 => "Weather.Condition.86",
            95 => "Weather.Condition.95",
            96 => "Weather.Condition.96",
            97 => "Weather.Condition.97",
            99 => "Weather.Condition.99",
            RainSnow => "Weather.Condition.RainSnow",
            RainSnowShowers => "Weather.Condition.RainSnowShowers",
            _ => "Weather.Condition.Unknown"
        };
    }

    /// <summary>
    /// Returns the localized description for the given WMO weather interpretation
    /// code in the current UI language. The wording lives in the shared
    /// Strings/{lang}.json resources and is resolved through
    /// <see cref="LocalizationService"/>, so no language word table is compiled
    /// into this mapper.
    /// </summary>
    public static string GetDescription(int code, LocalizationService localizationService)
    {
        ArgumentNullException.ThrowIfNull(localizationService);
        return localizationService.T(GetDescriptionKey(code));
    }
}
