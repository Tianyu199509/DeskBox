using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskBox.Platform;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Launcher = Windows.System.Launcher;

namespace DeskBox.Services;

public sealed record CustomWidgetClipboardSnapshot
{
    public static CustomWidgetClipboardSnapshot Empty { get; } = new();

    public string Text { get; init; } = string.Empty;
    public string Preview { get; init; } = string.Empty;
    public int Length { get; init; }
    public int LineCount { get; init; }
    public string Kind { get; init; } = "empty";
    public bool HasImage { get; init; }
    public bool HasText => !string.IsNullOrEmpty(Text);

    public static CustomWidgetClipboardSnapshot FromText(string? raw) => CreateFromText(raw);

    public static CustomWidgetClipboardSnapshot CreateFromText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return Empty;
        }

        string capped = raw.Length > 65536 ? raw[..65536] : raw;
        string trimmed = capped.Trim();
        if (trimmed.Length == 0)
        {
            return Empty;
        }

        int lines = 1;
        for (int i = 0; i < capped.Length; i++)
        {
            if (capped[i] == '\n')
            {
                lines++;
            }
        }

        string singleLine = trimmed
            .Replace("\r\n", " ↵ ", StringComparison.Ordinal)
            .Replace('\n', '↵')
            .Replace('\r', ' ');
        if (singleLine.Length > 120)
        {
            singleLine = singleLine[..120] + "…";
        }

        string kind = ClassifyClipboardText(trimmed);
        return new CustomWidgetClipboardSnapshot
        {
            Text = capped,
            Preview = singleLine,
            Length = capped.Length,
            LineCount = lines,
            Kind = kind
        };
    }

    public static async Task<(bool Succeeded, CustomWidgetDropFileContext? File, int Width, int Height, string? ErrorMessage)> CaptureImageToDirectoryAsync(
        string targetDirectory,
        string? fileNamePrefix = null)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return (false, null, 0, 0, "Target directory cannot be empty.");
        }

        const long MaxClipboardImageBytes = 32L * 1024 * 1024;
        try
        {
            byte[]? pngBytes = null;
            int width = 0;
            int height = 0;

            DataPackageView? dataView = Platform.ClipboardAccess.TryGetContent();
            if (dataView is not null && Platform.ClipboardAccess.Contains(dataView, StandardDataFormats.Bitmap))
            {
                try
                {
                    IRandomAccessStreamReference bmpRef = await Platform.ClipboardAccess.ReadBitmapAsync(dataView).ConfigureAwait(true);
                    using IRandomAccessStreamWithContentType stream = await bmpRef.OpenReadAsync().AsTask().ConfigureAwait(true);
                    if (stream.Size > 0 && (long)stream.Size <= MaxClipboardImageBytes * 4)
                    {
                        (pngBytes, width, height) = await TranscodeClipboardStreamToPngAsync(stream).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }

            if (pngBytes is null || pngBytes.Length == 0)
            {
                if (await Platform.ClipboardAccess.ReadDibAsync(MaxClipboardImageBytes) is { Length: > 0 } dibBmpBytes)
                {
                    using var ms = new MemoryStream(dibBmpBytes, writable: false);
                    using IRandomAccessStream winrtStream = ms.AsRandomAccessStream();
                    (pngBytes, width, height) = await TranscodeClipboardStreamToPngAsync(winrtStream).ConfigureAwait(false);
                }
            }

            if (pngBytes is null || pngBytes.Length == 0)
            {
                return (false, null, 0, 0, "No bitmap image is currently available on the system clipboard.");
            }

            Directory.CreateDirectory(targetDirectory);
            string safePrefix = string.IsNullOrWhiteSpace(fileNamePrefix)
                ? "clipboard"
                : FileService.SanitizeFileSystemName(fileNamePrefix);
            if (string.IsNullOrWhiteSpace(safePrefix))
            {
                safePrefix = "clipboard";
            }

            string desiredPath = Path.Combine(
                targetDirectory,
                FormattableString.Invariant($"{safePrefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png"));
            string finalPath = FileService.GetAvailablePath(desiredPath);
            await File.WriteAllBytesAsync(finalPath, pngBytes).ConfigureAwait(false);

            CustomWidgetDropFileContext ctx = CustomWidgetLocalFileEngine.BuildDropFileContext(finalPath);
            return (true, ctx, width, height, null);
        }
        catch (Exception ex)
        {
            return (false, null, 0, 0, ex.Message);
        }
    }

    private static async Task<(byte[]? Bytes, int Width, int Height)> TranscodeClipboardStreamToPngAsync(
        IRandomAccessStream inputStream)
    {
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(inputStream).AsTask().ConfigureAwait(false);
        using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);

        int width = softwareBitmap.PixelWidth;
        int height = softwareBitmap.PixelHeight;

        using var outputStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream).AsTask().ConfigureAwait(false);
        encoder.SetSoftwareBitmap(softwareBitmap);
        await encoder.FlushAsync().AsTask().ConfigureAwait(false);

        if (outputStream.Size == 0)
        {
            return (null, 0, 0);
        }

        byte[] bytes = new byte[outputStream.Size];
        using Stream netStream = outputStream.AsStreamForRead();
        netStream.Position = 0;
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = await netStream.ReadAsync(bytes.AsMemory(offset, bytes.Length - offset)).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            offset += read;
        }

        return offset == bytes.Length ? (bytes, width, height) : (bytes[..offset], width, height);
    }

    public string ResolveToken(string path, string? cultureName = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim() switch
        {
            "text" or "content" => Text,
            "preview" => string.IsNullOrEmpty(Preview)
                ? LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.EmptyPreview")
                : Preview,
            "length" or "chars" => Length.ToString(CultureInfo.InvariantCulture),
            "lines" or "lineCount" => LineCount.ToString(CultureInfo.InvariantCulture),
            "kind" or "type" => Kind,
            "hasText" => Length > 0 ? "true" : "false",
            "hasImage" => HasImage ? "true" : "false",
            "kindLabel" => Kind switch
            {
                "image" => "Image",
                "url" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Url"),
                "json" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Json"),
                "jwt" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Jwt"),
                "unicodeEscape" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.UnicodeEscape"),
                "urlEncoded" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.UrlEncoded"),
                "base64" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Base64"),
                "timestamp" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Timestamp"),
                "hexColor" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.HexColor"),
                "number" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Number"),
                "text" => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Text"),
                _ => LocalizationService.TranslateForCulture(cultureName, "CustomWidget.Clipboard.Kind.Empty")
            },
            _ => string.Empty
        };
    }

    private static string ClassifyClipboardText(string trimmed)
    {
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return "url";
        }

        if (IsJwtLikeText(trimmed))
        {
            return "jwt";
        }

        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            try
            {
                using JsonDocument _ = JsonDocument.Parse(trimmed);
                return "json";
            }
            catch
            {
            }
        }

        if (ContainsUnicodeEscapeSequence(trimmed))
        {
            return "unicodeEscape";
        }

        if ((trimmed.Length is 10 or 13 or 16 or 19) &&
            long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long ts))
        {
            long threshold = trimmed.Length switch
            {
                10 => 946_684_800L,
                13 => 946_684_800_000L,
                16 => 946_684_800_000_000L,
                _ => 946_684_800_000_000_000L
            };
            if (ts > threshold)
            {
                return "timestamp";
            }
        }

        if (trimmed.StartsWith('#') &&
            (trimmed.Length is 4 or 7 or 9) &&
            trimmed[1..].All(Uri.IsHexDigit))
        {
            return "hexColor";
        }

        if (LooksUrlEncoded(trimmed))
        {
            return "urlEncoded";
        }

        if (LooksLikeBase64Blob(trimmed))
        {
            return "base64";
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return "number";
        }

        return "text";
    }

    /// <summary>Three-segment <c>eyJ…</c> JWT shape (empty signature allowed for <c>alg=none</c>).</summary>
    private static bool IsJwtLikeText(string trimmed)
    {
        // ^eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]*)?$
        if (!trimmed.StartsWith("eyJ", StringComparison.Ordinal) || trimmed.Length < 8)
        {
            return false;
        }

        string[] parts = trimmed.Split('.');
        if (parts.Length is < 2 or > 3 || parts[0].Length < 4 || parts[1].Length < 4)
        {
            return false;
        }

        foreach (string part in parts)
        {
            foreach (char c in part)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    return false;
                }
            }
        }

        return parts[1].StartsWith("eyJ", StringComparison.Ordinal);
    }

    /// <summary>Contains at least one <c>\uXXXX</c> escape sequence.</summary>
    private static bool ContainsUnicodeEscapeSequence(string trimmed)
    {
        for (int i = 0; i + 5 < trimmed.Length; i++)
        {
            if (trimmed[i] == '\\' &&
                trimmed[i + 1] == 'u' &&
                Uri.IsHexDigit(trimmed[i + 2]) &&
                Uri.IsHexDigit(trimmed[i + 3]) &&
                Uri.IsHexDigit(trimmed[i + 4]) &&
                Uri.IsHexDigit(trimmed[i + 5]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksUrlEncoded(string trimmed)
    {
        // Percent-encoded bodies are compact printable ASCII with %XX pairs and no whitespace.
        if (trimmed.Length < 3 || trimmed.Length > 4096)
        {
            return false;
        }

        bool hasHexPair = false;
        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c) || c > 0x7E)
            {
                return false;
            }

            if (c == '%' )
            {
                hasHexPair = true;
            }
        }

        if (!hasHexPair)
        {
            return false;
        }

        for (int i = 0; i + 2 < trimmed.Length; i++)
        {
            if (trimmed[i] == '%' &&
                Uri.IsHexDigit(trimmed[i + 1]) &&
                Uri.IsHexDigit(trimmed[i + 2]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeBase64Blob(string trimmed)
    {
        // Base64 heuristic: >= 24 chars, base64 charset, decodes to valid UTF-8,
        // and carries at least one non-alphanumeric marker to avoid flagging plain words.
        if (trimmed.Length < 24 || trimmed.Length > 8192 || trimmed.Length % 4 == 1)
        {
            return false;
        }

        bool hasMarker = false;
        foreach (char c in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_'))
            {
                return false;
            }

            if (c is '+' or '/' or '=')
            {
                hasMarker = true;
            }
        }

        if (!hasMarker)
        {
            return false;
        }

        try
        {
            string decoded = CustomWidgetUtilityEngine.DecodeBase64Utf8(trimmed);
            if (decoded.IndexOf('\uFFFD') >= 0)
            {
                return false;
            }

            int printable = 0;
            foreach (char c in decoded)
            {
                if (!char.IsControl(c))
                {
                    printable++;
                }
            }

            return decoded.Length > 0 && printable * 100 / decoded.Length >= 90;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record CustomWidgetStorageDrivesSnapshot
{
    public static CustomWidgetStorageDrivesSnapshot Empty { get; } = new();

    public int Count { get; init; }
    public string Summary { get; init; } = string.Empty;
    public int PrimaryPercent { get; init; }
    public string PrimaryFreeGb { get; init; } = "0";
    public string PrimaryTotalGb { get; init; } = "0";
    public IReadOnlyList<CustomWidgetRecord> Records { get; init; } = [];

    public static CustomWidgetStorageDrivesSnapshot Capture(string? cultureName = null) =>
        QueryLocalDrives(cultureName);

    public static CustomWidgetStorageDrivesSnapshot QueryLocalDrives(string? cultureName = null)
    {
        string culture = string.IsNullOrWhiteSpace(cultureName)
            ? LocalizationService.ResolveAmbientCultureName()
            : cultureName;
        var records = new List<CustomWidgetRecord>();
        var summaryParts = new List<string>();
        int primaryPct = 0;
        string primaryFree = "0";
        string primaryTotal = "0";

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
                    {
                        continue;
                    }

                    long total = drive.TotalSize;
                    if (total <= 0)
                    {
                        continue;
                    }

                    long free = Math.Max(0, drive.AvailableFreeSpace);
                    long used = Math.Max(0, total - free);
                    int pct = (int)Math.Clamp(Math.Round((double)used * 100.0 / total), 0, 100);
                    double usedGb = used / (1024.0 * 1024.0 * 1024.0);
                    double freeGb = free / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = total / (1024.0 * 1024.0 * 1024.0);

                    string rootName = drive.Name.TrimEnd('\\');
                    string volLabel = string.Empty;
                    try
                    {
                        volLabel = drive.VolumeLabel?.Trim() ?? string.Empty;
                    }
                    catch
                    {
                    }

                    string displayTitle = string.IsNullOrWhiteSpace(volLabel)
                        ? rootName
                        : $"{volLabel} ({rootName})";
                    string usedStr = usedGb.ToString("0.0", CultureInfo.InvariantCulture);
                    string freeStr = freeGb.ToString("0.0", CultureInfo.InvariantCulture);
                    string totalStr = totalGb.ToString("0.0", CultureInfo.InvariantCulture);
                    string pctStr = pct.ToString(CultureInfo.InvariantCulture);
                    string itemSummary = $"{usedStr} / {totalStr} GB ({pctStr}%)";

                    var rec = new CustomWidgetRecord
                    {
                        Id = rootName.ToLowerInvariant().TrimEnd(':')
                    };
                    rec.Fields["name"] = rootName;
                    rec.Fields["label"] = volLabel;
                    rec.Fields["title"] = displayTitle;
                    string freeLabel = LocalizationService.FormatForCulture(culture, "CustomWidget.Renderer.Gpu.FreeGbFormat", freeStr);
                    rec.Fields["subtitle"] = $"{freeLabel} · {totalStr} GB";
                    rec.Fields["usedGb"] = usedStr;
                    rec.Fields["freeGb"] = freeStr;
                    rec.Fields["totalGb"] = totalStr;
                    rec.Fields["percent"] = pctStr;
                    rec.Fields["value"] = pctStr;
                    rec.Fields["summary"] = itemSummary;
                    records.Add(rec);

                    if (summaryParts.Count < 3)
                    {
                        summaryParts.Add($"{rootName} {pctStr}%");
                    }

                    if (records.Count == 1)
                    {
                        primaryPct = pct;
                        primaryFree = freeStr;
                        primaryTotal = totalStr;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return new CustomWidgetStorageDrivesSnapshot
        {
            Count = records.Count,
            Summary = string.Join(" · ", summaryParts),
            PrimaryPercent = primaryPct,
            PrimaryFreeGb = primaryFree,
            PrimaryTotalGb = primaryTotal,
            Records = records
        };
    }

    public string ResolveToken(string path) => (path?.Trim() ?? string.Empty) switch
    {
        "count" => Count.ToString(CultureInfo.InvariantCulture),
        "summary" => Summary,
        "primaryPercent" or "percent" => PrimaryPercent.ToString(CultureInfo.InvariantCulture),
        "primaryFreeGb" or "freeGb" => PrimaryFreeGb,
        "primaryTotalGb" or "totalGb" => PrimaryTotalGb,
        _ => string.Empty
    };
}

public sealed record QuickLaunchTarget(
    bool IsUri,
    string LaunchTarget,
    string TrustToken,
    string DisplayTarget,
    bool RequiresCommunityConsent);

/// <summary>
/// Sandboxed, 100% NativeAOT-compatible utility engine for Custom Widgets:
/// clipboard inspection, pure in-memory text transformation (<c>text.transform</c>),
/// multi-drive storage telemetry (<c>storageDrives</c>), world clock / timezone formatting (<c>tz(...)</c>),
/// and security-gated desktop workflow launching (<c>launcher.open</c>).
/// </summary>
public static partial class CustomWidgetUtilityEngine
{
    private static readonly System.Collections.Frozen.FrozenSet<string> AllowedExternalUriSchemes =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(
        [
            "http",
            "https",
            "vscode",
            "vscode-insiders",
            "cursor",
            "windsurf",
            "trae",
            "obsidian",
            "notion",
            "raycast",
            "steam",
            "ms-screenclip",
            "ms-clock",
            "ms-calculator",
            "ms-paint",
            "ms-todo"
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> IanaToWindowsTimeZoneFallback =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["UTC"] = "UTC",
            ["Etc/UTC"] = "UTC",
            ["GMT"] = "GMT Standard Time",
            ["Europe/London"] = "GMT Standard Time",
            ["Europe/Paris"] = "Romance Standard Time",
            ["Europe/Berlin"] = "W. Europe Standard Time",
            ["Europe/Moscow"] = "Russian Standard Time",
            ["Europe/Istanbul"] = "Turkey Standard Time",
            ["Asia/Shanghai"] = "China Standard Time",
            ["Asia/Chongqing"] = "China Standard Time",
            ["Asia/Hong_Kong"] = "China Standard Time",
            ["Asia/Macau"] = "China Standard Time",
            ["Asia/Taipei"] = "Taipei Standard Time",
            ["Asia/Singapore"] = "Singapore Standard Time",
            ["Asia/Tokyo"] = "Tokyo Standard Time",
            ["Asia/Seoul"] = "Korea Standard Time",
            ["Asia/Dubai"] = "Arabian Standard Time",
            ["Asia/Riyadh"] = "Arabian Standard Time",
            ["Asia/Kolkata"] = "India Standard Time",
            ["Asia/Colombo"] = "Sri Lanka Standard Time",
            ["Asia/Kathmandu"] = "Nepal Standard Time",
            ["Asia/Katmandu"] = "Nepal Standard Time",
            ["Asia/Tehran"] = "Iran Standard Time",
            ["Asia/Kabul"] = "Afghanistan Standard Time",
            ["Asia/Yangon"] = "Myanmar Standard Time",
            ["Asia/Rangoon"] = "Myanmar Standard Time",
            ["Asia/Karachi"] = "West Asia Standard Time",
            ["Asia/Bangkok"] = "SE Asia Standard Time",
            ["Asia/Jakarta"] = "SE Asia Standard Time",
            ["America/New_York"] = "Eastern Standard Time",
            ["America/Chicago"] = "Central Standard Time",
            ["America/Denver"] = "Mountain Standard Time",
            ["America/Phoenix"] = "US Mountain Standard Time",
            ["America/Los_Angeles"] = "Pacific Standard Time",
            ["America/Toronto"] = "Eastern Standard Time",
            ["America/Vancouver"] = "Pacific Standard Time",
            ["America/St_Johns"] = "Newfoundland Standard Time",
            ["America/Mexico_City"] = "Central Standard Time (Mexico)",
            ["America/Sao_Paulo"] = "E. South America Standard Time",
            ["Australia/Sydney"] = "AUS Eastern Standard Time",
            ["Australia/Adelaide"] = "Cen. Australia Standard Time",
            ["Australia/Darwin"] = "AUS Central Standard Time",
            ["Australia/Perth"] = "W. Australia Standard Time",
            ["Australia/Lord_Howe"] = "Lord Howe Standard Time",
            ["Pacific/Auckland"] = "New Zealand Standard Time"
        };

    /// <summary>Locale resolution order shared by <see cref="ResolveTimeZoneCityName"/> and tz label words.</summary>
    private static readonly string[] TzLocaleOrder =
    [
        "en-US", "zh-CN", "zh-TW", "ja-JP", "ko-KR", "de-DE", "es-ES", "fr-FR", "pt-BR", "ru-RU", "hi-IN", "ar-SA", "bn-BD", "tr-TR"
    ];

    private sealed record TzLocaleWords(
        string Ahead,
        string Behind,
        string SameOffset,
        string SameDay,
        string PrevDay,
        string NextDay);

    private static readonly TzLocaleWords[] TzLocaleWordsTable =
    [
        new("ahead", "behind", "same as local", "same day", "yesterday", "tomorrow"),
        new("快", "慢", "与本地一致", "同日", "昨天", "明天"),
        new("快", "慢", "與本地一致", "同日", "昨天", "明天"),
        new("進み", "遅れ", "ローカルと同じ", "同日", "昨日", "明日"),
        new("빠름", "느림", "현지와 동일", "같은 날", "어제", "내일"),
        new("voraus", "hinter", "wie lokal", "gleicher Tag", "gestern", "morgen"),
        new("adelantado", "retrasado", "igual que local", "mismo día", "ayer", "mañana"),
        new("en avance", "en retard", "identique à l'heure locale", "même jour", "hier", "demain"),
        new("à frente", "atrás", "igual ao local", "mesmo dia", "ontem", "amanhã"),
        new("впереди", "позади", "как местное", "тот же день", "вчера", "завтра"),
        new("आगे", "पीछे", "स्थानीय जैसा", "एक ही दिन", "बीता कल", "आने वाला कल"),
        new("متقدم", "متأخر", "مطابق للمحلي", "نفس اليوم", "أمس", "غدًا"),
        new("সামনে", "পিছনে", "স্থানীয়ের মতো", "একই দিন", "গতকাল", "আগামীকাল"),
        new("ileri", "geri", "yerel saatle aynı", "aynı gün", "dün", "yarın")
    ];

    /// <summary>
    /// Localized display names for the 24 built-in world-clock business cities,
    /// indexed identically to <see cref="TzLocaleOrder"/> ("本地惯例名 + 英文" principle).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> TzCityDisplayNameTable =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["America/Los_Angeles"] = ["San Francisco", "旧金山", "舊金山", "サンフランシスコ", "샌프란시스코", "San Francisco", "San Francisco", "San Francisco", "São Francisco", "Сан-Франциско", "सैन फ़्रांसिस्को", "سان فرانسيسكو", "সান ফ্রান্সিস্কো", "San Francisco"],
            ["America/New_York"] = ["New York", "纽约", "紐約", "ニューヨーク", "뉴욕", "New York", "Nueva York", "New York", "Nova Iorque", "Нью-Йорк", "न्यूयॉर्क", "نيويورك", "নিউইয়র্ক", "New York"],
            ["America/Chicago"] = ["Chicago", "芝加哥", "芝加哥", "シカゴ", "시카고", "Chicago", "Chicago", "Chicago", "Chicago", "Чикаго", "शिकागो", "شيكاغو", "শিকাগো", "Chicago"],
            ["America/Toronto"] = ["Toronto", "多伦多", "多倫多", "トロント", "토론토", "Toronto", "Toronto", "Toronto", "Toronto", "Торонто", "टोरंटो", "تورونتو", "টরন্টো", "Toronto"],
            ["America/Sao_Paulo"] = ["São Paulo", "圣保罗", "聖保羅", "サンパウロ", "상파울루", "São Paulo", "São Paulo", "São Paulo", "São Paulo", "Сан-Паулу", "साओ पाउलो", "ساو باولو", "সাও পাওলো", "São Paulo"],
            ["America/Mexico_City"] = ["Mexico City", "墨西哥城", "墨西哥城", "メキシコシティ", "멕시코시티", "Mexiko-Stadt", "Ciudad de México", "Mexico", "Cidade do México", "Мехико", "मेक्सिको सिटी", "مدينة المكسيك", "মেক্সিকো সিটি", "Meksiko"],
            ["Europe/London"] = ["London", "伦敦", "倫敦", "ロンドン", "런던", "London", "Londres", "Londres", "Londres", "Лондон", "लंदन", "لندن", "লন্ডন", "Londra"],
            ["Europe/Paris"] = ["Paris", "巴黎", "巴黎", "パリ", "파리", "Paris", "París", "Paris", "Paris", "Париж", "पैरिस", "باريس", "প্যারিস", "Paris"],
            ["Europe/Berlin"] = ["Berlin", "柏林", "柏林", "ベルリン", "베를린", "Berlin", "Berlín", "Berlin", "Berlim", "Берлин", "बर्लिन", "برلين", "বার্লিন", "Berlin"],
            ["Europe/Moscow"] = ["Moscow", "莫斯科", "莫斯科", "モスクワ", "모스크바", "Moskau", "Moscú", "Moscou", "Moscou", "Москва", "मॉस्को", "موسكو", "মস্কো", "Moskova"],
            ["Europe/Istanbul"] = ["Istanbul", "伊斯坦布尔", "伊斯坦堡", "イスタンブール", "이스탄불", "Istanbul", "Estambul", "Istanbul", "Istambul", "Стамбул", "इस्तांबुल", "إسطنبول", "ইস্তানবুল", "İstanbul"],
            ["Asia/Shanghai"] = ["Beijing", "北京", "北京", "北京", "베이징", "Peking", "Pekín", "Pékin", "Pequim", "Пекин", "बीजिंग", "بكين", "বেইজিং", "Pekin"],
            ["Asia/Hong_Kong"] = ["Hong Kong", "香港", "香港", "香港", "홍콩", "Hongkong", "Hong Kong", "Hong Kong", "Hong Kong", "Гонконг", "हांग कांग", "هونغ كونغ", "হংকং", "Hong Kong"],
            ["Asia/Taipei"] = ["Taipei", "台北", "台北", "台北", "타이베이", "Taipeh", "Taipéi", "Taipei", "Taipé", "Тайбэй", "ताइपे", "تايبيه", "তাইপেই", "Taipei"],
            ["Asia/Singapore"] = ["Singapore", "新加坡", "新加坡", "シンガポール", "싱가포르", "Singapur", "Singapur", "Singapour", "Singapura", "Сингапур", "सिंगापुर", "سنغافورة", "সিঙ্গাপুর", "Singapur"],
            ["Asia/Tokyo"] = ["Tokyo", "东京", "東京", "東京", "도쿄", "Tokio", "Tokio", "Tokyo", "Tóquio", "Токио", "टोक्यो", "طوكيو", "টোকিও", "Tokyo"],
            ["Asia/Seoul"] = ["Seoul", "首尔", "首爾", "ソウル", "서울", "Seoul", "Seúl", "Séoul", "Seul", "Сеул", "सियोल", "سول", "সিউল", "Seul"],
            ["Asia/Kolkata"] = ["New Delhi", "新德里", "新德里", "ニューデリー", "뉴델리", "Neu-Delhi", "Nueva Delhi", "New Delhi", "Nova Délhi", "Нью-Дели", "नई दिल्ली", "نيودلهي", "নয়াদিল্লি", "Yeni Delhi"],
            ["Asia/Bangkok"] = ["Bangkok", "曼谷", "曼谷", "バンコク", "방콕", "Bangkok", "Bangkok", "Bangkok", "Bangcoc", "Бангкок", "बैंकॉक", "بانكوك", "ব্যাংকক", "Bangkok"],
            ["Asia/Dubai"] = ["Dubai", "迪拜", "杜拜", "ドバイ", "두바이", "Dubai", "Dubái", "Dubaï", "Dubai", "Дубай", "दुबई", "دبي", "দুবাই", "Dubai"],
            ["Asia/Riyadh"] = ["Riyadh", "利雅得", "利雅德", "リヤド", "리야드", "Riad", "Riad", "Riyad", "Riade", "Рияд", "रियाद", "الرياض", "রিয়াদ", "Riyad"],
            ["Australia/Sydney"] = ["Sydney", "悉尼", "雪梨", "シドニー", "시드니", "Sydney", "Sídney", "Sydney", "Sydney", "Сидней", "सिडनी", "سيدني", "সিডনি", "Sidney"],
            ["Australia/Perth"] = ["Perth", "珀斯", "伯斯", "パース", "퍼스", "Perth", "Perth", "Perth", "Perth", "Перт", "पर्थ", "بيرث", "পার্থ", "Perth"],
            ["Pacific/Auckland"] = ["Auckland", "奥克兰", "奧克蘭", "オークランド", "오클랜드", "Auckland", "Auckland", "Auckland", "Auckland", "Окленд", "ऑकलैंड", "أوكلاند", "অকল্যান্ড", "Auckland"]
        };

    [GeneratedRegex(
        @"[A-Za-z0-9_]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex LatinWordRegex();

    public static bool IsSupportedTextTransform(string? op)
    {
        string norm = NormalizeTextOp(op);
        return norm is "jsonpretty" or "jsonminify" or "jsonpretty4"
                    or "urlencode" or "urldecode"
                    or "base64encode" or "base64decode"
                    or "htmlencode" or "htmldecode"
                    or "timestamptodate" or "datetotimestamp" or "datetotimestampms"
                    or "jwtdecode" or "jwtpayload" or "jwtheader"
                    or "unicodeunescape" or "unicodeescape"
                    or "jsonescape" or "jsonunescape"
                    or "uuid" or "uuidnodash" or "uuidupper" or "uuidnodashupper"
                    or "uuidv7" or "uuidv7nodash" or "uuidv7upper" or "uuidv7nodashupper"
                    or "upper" or "lower" or "trim"
                    or "wordcount" or "sha256" or "md5";
    }

    public static string NormalizeTextOp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string clean = raw.Trim().ToLowerInvariant()
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);

        return clean switch
        {
            "jsonformat" or "prettyjson" => "jsonpretty",
            "minifyjson" or "compactjson" => "jsonminify",
            "jsonformat4" or "prettyjson4" or "jsonindent4" => "jsonpretty4",
            "encodeuri" or "encodeuricomponent" => "urlencode",
            "decodeuri" or "decodeuricomponent" => "urldecode",
            "b64encode" or "tobase64" => "base64encode",
            "b64decode" or "frombase64" => "base64decode",
            "encodehtml" => "htmlencode",
            "decodehtml" => "htmldecode",
            "unixtodate" or "tstodate" => "timestamptodate",
            "totimestamp" or "unix" => "datetotimestamp",
            "totimestampms" or "unixms" or "nowms" => "datetotimestampms",
            "jwt" or "decodejwt" or "jwtsubject" => "jwtdecode",
            "jwtdecodepayload" => "jwtpayload",
            "jwtdecodeheader" => "jwtheader",
            "unicodetotext" or "unicodedecode" or "unicodetozh" => "unicodeunescape",
            "texttounicode" or "unicodeencode" => "unicodeescape",
            "escapejson" or "jsonstringescape" => "jsonescape",
            "unescapejson" or "jsonstringunescape" => "jsonunescape",
            "guid" or "uuid4" => "uuid",
            "uuidnodashes" or "guidnodash" => "uuidnodash",
            "uuiduppercase" or "guidupper" => "uuidupper",
            "uuidnodashuppercase" or "guidnodashupper" => "uuidnodashupper",
            "uuid7" or "guidv7" => "uuidv7",
            "uuid7nodash" => "uuidv7nodash",
            "uuid7upper" => "uuidv7upper",
            "uuid7nodashupper" => "uuidv7nodashupper",
            "uppercase" or "toupper" => "upper",
            "lowercase" or "tolower" => "lower",
            "count" or "stats" => "wordcount",
            _ => clean
        };
    }

    public static CustomWidgetTransformResult ExecuteTextTransform(
        string? input,
        string? operation,
        DateTimeOffset? nowOverride = null,
        string? cultureName = null)
    {
        string op = NormalizeTextOp(operation);
        string src = input ?? string.Empty;
        if (src.Length > 512 * 1024)
        {
            return new CustomWidgetTransformResult(
                false, op, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
                "Input text exceeds 512 KB limit.");
        }

        try
        {
            string jwtState = string.Empty;
            string output = op switch
            {
                "uuid" => Guid.NewGuid().ToString("D"),
                "uuidnodash" => Guid.NewGuid().ToString("N"),
                "uuidupper" => Guid.NewGuid().ToString("D").ToUpperInvariant(),
                "uuidnodashupper" => Guid.NewGuid().ToString("N").ToUpperInvariant(),
                "uuidv7" => Guid.CreateVersion7().ToString("D"),
                "uuidv7nodash" => Guid.CreateVersion7().ToString("N"),
                "uuidv7upper" => Guid.CreateVersion7().ToString("D").ToUpperInvariant(),
                "uuidv7nodashupper" => Guid.CreateVersion7().ToString("N").ToUpperInvariant(),
                "upper" => src.ToUpperInvariant(),
                "lower" => src.ToLowerInvariant(),
                "trim" => src.Trim(),
                "urlencode" => Uri.EscapeDataString(src),
                "urldecode" => Uri.UnescapeDataString(src.Replace('+', ' ')),
                "base64encode" => Convert.ToBase64String(Encoding.UTF8.GetBytes(src)),
                "base64decode" => DecodeBase64Utf8(src),
                "htmlencode" => System.Net.WebUtility.HtmlEncode(src),
                "htmldecode" => System.Net.WebUtility.HtmlDecode(src),
                "sha256" => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(src))).ToLowerInvariant(),
                "md5" => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(src))).ToLowerInvariant(),
                "jsonpretty" => FormatJsonText(src, indented: true),
                "jsonpretty4" => FormatJsonText(src, indented: true, indentSize: 4),
                "jsonminify" => FormatJsonText(src, indented: false),
                "jsonescape" => EscapeJsonStringLiteral(src),
                "jsonunescape" => UnescapeJsonStringLiteral(src),
                "unicodeescape" => EscapeNonAsciiAsUnicode(src),
                "unicodeunescape" => UnescapeUnicodeLiterals(src),
                "jwtdecode" => DecodeJwt(src, nowOverride ?? DateTimeOffset.Now, cultureName, out jwtState),
                "jwtpayload" => DecodeJwtCleanPart(src, returnHeader: false, nowOverride ?? DateTimeOffset.Now, cultureName, out jwtState),
                "jwtheader" => DecodeJwtCleanPart(src, returnHeader: true, nowOverride ?? DateTimeOffset.Now, cultureName, out jwtState),
                "timestamptodate" => ConvertTimestampToDate(src),
                "datetotimestamp" => ConvertDateToTimestamp(src, nowOverride ?? DateTimeOffset.Now, milliseconds: false),
                "datetotimestampms" => ConvertDateToTimestamp(src, nowOverride ?? DateTimeOffset.Now, milliseconds: true),
                "wordcount" => ComputeTextStatsSummary(src),
                _ => throw new InvalidOperationException($"Unsupported text.transform operation '{operation}'.")
            };

            return new CustomWidgetTransformResult(
                Succeeded: true,
                Operation: op,
                SourcePath: string.Empty,
                OutputPath: string.Empty,
                OutputName: string.Empty,
                SizeText: $"{output.Length} chars",
                ResultText: output,
                ErrorMessage: null,
                JwtState: jwtState);
        }
        catch (Exception ex)
        {
            return new CustomWidgetTransformResult(
                Succeeded: false,
                Operation: op,
                SourcePath: string.Empty,
                OutputPath: string.Empty,
                OutputName: string.Empty,
                SizeText: string.Empty,
                ResultText: string.Empty,
                ErrorMessage: ex.Message,
                JwtState: op is "jwtdecode" or "jwtpayload" or "jwtheader" ? "invalid" : string.Empty);
        }
    }

    internal static string DecodeBase64Utf8(string raw)
    {
        string cleaned = raw.Trim().Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", "+", StringComparison.Ordinal)
            .Replace("_", "/", StringComparison.Ordinal);
        int rem = cleaned.Length % 4;
        if (rem is 2 or 3)
        {
            cleaned = cleaned + new string('=', 4 - rem);
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(cleaned));
        }
        catch (FormatException)
        {
            throw new FormatException("Invalid Base64 input: the text is not valid Base64/Base64Url data.");
        }
    }

    private static string FormatJsonText(string raw, bool indented, int indentSize = 2)
    {
        using JsonDocument doc = JsonDocument.Parse(
            raw,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = indented,
            IndentSize = Math.Clamp(indentSize, 1, 8),
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            doc.RootElement.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private sealed record JwtLocaleWords(
        string VerifyNote,
        string NbfFormat,
        string ExpiredFormat,
        string ValidFormat,
        string NoExpLine,
        string DayHoursFormat,
        string DaysOnlyFormat,
        string HourMinutesFormat,
        string HoursOnlyFormat,
        string MinutesOnlyFormat);

    private static readonly JwtLocaleWords[] JwtLocaleWordsTable =
    [
        // en-US
        new("[ℹ️ Decode only · signature NOT verified]", " | ⏳ nbf not yet active (in {0})", "[⚠️ Expired {0} ago | exp: {1}]{2}", "[✅ Not expired · {0} left | exp: {1}]{2}", "[ℹ️ Payload has no exp claim; expiry unknown]{0}", "{0}d {1}h", "{0}d", "{0}h {1}m", "{0}h", "{0}m"),
        // zh-CN
        new("[ℹ️ 仅解码 · 未验证签名]", " | ⏳ nbf 未生效（约 {0} 后生效）", "[⚠️ 已过期 {0} | exp: {1}]{2}", "[✅ 未过期 · 剩余 {0} | exp: {1}]{2}", "[ℹ️ Payload 无 exp 声明，无法判断过期]{0}", "{0} 天 {1} 小时", "{0} 天", "{0} 小时 {1} 分", "{0} 小时", "{0} 分钟"),
        // zh-TW
        new("[ℹ️ 僅解碼 · 未驗證簽章]", " | ⏳ nbf 未生效（約 {0} 後生效）", "[⚠️ 已過期 {0} | exp: {1}]{2}", "[✅ 未過期 · 剩餘 {0} | exp: {1}]{2}", "[ℹ️ Payload 無 exp 宣告，無法判斷過期]{0}", "{0} 天 {1} 小時", "{0} 天", "{0} 小時 {1} 分", "{0} 小時", "{0} 分鐘"),
        // ja-JP
        new("[ℹ️ デコードのみ · 署名未検証]", " | ⏳ nbf 未発効（あと {0}）", "[⚠️ {0}前に期限切れ | exp: {1}]{2}", "[✅ 有効 · 残り {0} | exp: {1}]{2}", "[ℹ️ Payload に exp がなく有効期限不明]{0}", "{0}日 {1}時間", "{0}日", "{0}時間 {1}分", "{0}時間", "{0}分"),
        // ko-KR
        new("[ℹ️ 디코드 전용 · 서명 미검증]", " | ⏳ nbf 미발효 ({0} 후)", "[⚠️ {0} 전 만료 | exp: {1}]{2}", "[✅ 유효 · {0} 남음 | exp: {1}]{2}", "[ℹ️ Payload에 exp 클레임 없음]{0}", "{0}일 {1}시간", "{0}일", "{0}시간 {1}분", "{0}시간", "{0}분"),
        // de-DE
        new("[ℹ️ Nur dekodiert · Signatur NICHT geprüft]", " | ⏳ nbf noch nicht aktiv (in {0})", "[⚠️ Vor {0} abgelaufen | exp: {1}]{2}", "[✅ Gültig · noch {0} | exp: {1}]{2}", "[ℹ️ Payload enthält keinen exp-Claim]{0}", "{0} T {1} Std", "{0} T", "{0} Std {1} Min", "{0} Std", "{0} Min"),
        // es-ES
        new("[ℹ️ Solo decodificación · firma NO verificada]", " | ⏳ nbf aún inactivo (en {0})", "[⚠️ Expiró hace {0} | exp: {1}]{2}", "[✅ Vigente · quedan {0} | exp: {1}]{2}", "[ℹ️ El payload no incluye exp]{0}", "{0}d {1}h", "{0}d", "{0}h {1}min", "{0}h", "{0}min"),
        // fr-FR
        new("[ℹ️ Décodage seul · signature NON vérifiée]", " | ⏳ nbf pas encore actif (dans {0})", "[⚠️ Expiré il y a {0} | exp: {1}]{2}", "[✅ Valide · {0} restant | exp: {1}]{2}", "[ℹ️ Aucun champ exp dans le payload]{0}", "{0}j {1}h", "{0}j", "{0}h {1}min", "{0}h", "{0}min"),
        // pt-BR
        new("[ℹ️ Apenas decodificação · assinatura NÃO verificada]", " | ⏳ nbf ainda inativo (em {0})", "[⚠️ Expirou há {0} | exp: {1}]{2}", "[✅ Válido · faltam {0} | exp: {1}]{2}", "[ℹ️ Payload sem campo exp; validade desconhecida]{0}", "{0}d {1}h", "{0}d", "{0}h {1}min", "{0}h", "{0}min"),
        // ru-RU
        new("[ℹ️ Только декодирование · подпись НЕ проверена]", " | ⏳ nbf ещё не активен (через {0})", "[⚠️ Истёк {0} назад | exp: {1}]{2}", "[✅ Действителен · осталось {0} | exp: {1}]{2}", "[ℹ️ В payload нет поля exp]{0}", "{0}д {1}ч", "{0}д", "{0}ч {1}м", "{0}ч", "{0}м"),
        // hi-IN
        new("[ℹ️ केवल डिकोड · हस्ताक्षर सत्यापित नहीं]", " | ⏳ nbf अभी सक्रिय नहीं ({0} में)", "[⚠️ {0} पहले समाप्त | exp: {1}]{2}", "[✅ मान्य · {0} शेष | exp: {1}]{2}", "[ℹ️ Payload में exp दावा नहीं है]{0}", "{0} दि {1} घं", "{0} दि", "{0} घं {1} मि", "{0} घं", "{0} मि"),
        // ar-SA
        new("[ℹ️ فك ترميز فقط · التوقيع غير متحقق منه]", " | ⏳ nbf غير مفعل بعد (خلال {0})", "[⚠️ منتهي منذ {0} | exp: {1}]{2}", "[✅ صالح · متبقي {0} | exp: {1}]{2}", "[ℹ️ لا يحتوي Payload على حقل exp]{0}", "{0}ي {1}س", "{0}ي", "{0}س {1}د", "{0}س", "{0}د"),
        // bn-BD
        new("[ℹ️ শুধুমাত্র ডিকোড · স্বাক্ষর যাচাইকৃত নয়]", " | ⏳ nbf এখনো কার্যকর নয় ({0} পরে)", "[⚠️ {0} আগে মেয়াদোত্তীর্ণ | exp: {1}]{2}", "[✅ বৈধ · {0} বাকি | exp: {1}]{2}", "[ℹ️ Payload-এ exp দাবি নেই]{0}", "{0}দি {1}ঘ", "{0}দি", "{0}ঘ {1}মি", "{0}ঘ", "{0}মি"),
        // tr-TR
        new("[ℹ️ Yalnızca çözümleme · imza DOĞRULANMADI]", " | ⏳ nbf henüz etkin değil ({0} içinde)", "[⚠️ {0} önce süresi doldu | exp: {1}]{2}", "[✅ Geçerli · {0} kaldı | exp: {1}]{2}", "[ℹ️ Payload içinde exp alanı yok; süre bilinmiyor]{0}", "{0}g {1}sa", "{0}g", "{0}sa {1}dk", "{0}sa", "{0}dk")
    ];

    /// <summary>
    /// Offline Base64Url JWT decoder (header + payload pretty-print, exp/nbf diagnostics).
    /// Signature is NEVER verified — decode only.
    /// </summary>
    private static string DecodeJwt(string raw, DateTimeOffset now, string? cultureName, out string jwtState)
    {
        (string headerPretty, string payloadPretty, string statusLine, string verifyNote) =
            ParseJwtCore(raw, now, cultureName, out jwtState);

        return string.Join(Environment.NewLine,
            statusLine,
            verifyNote,
            "HEADER:",
            headerPretty,
            "PAYLOAD:",
            payloadPretty);
    }

    private static string DecodeJwtCleanPart(
        string raw,
        bool returnHeader,
        DateTimeOffset now,
        string? cultureName,
        out string jwtState)
    {
        (string headerPretty, string payloadPretty, _, _) =
            ParseJwtCore(raw, now, cultureName, out jwtState);
        return returnHeader ? headerPretty : payloadPretty;
    }

    private static (string HeaderPretty, string PayloadPretty, string StatusLine, string VerifyNote) ParseJwtCore(
        string raw,
        DateTimeOffset now,
        string? cultureName,
        out string jwtState)
    {
        jwtState = string.Empty;
        string trimmed = raw.Trim();
        string[] segments = trimmed.Split('.');
        if (segments.Length is < 2 or > 3 ||
            segments.Any(static s => s.Length == 0))
        {
            throw new FormatException("Invalid JWT: expected 'header.payload.signature' Base64Url segments.");
        }

        string headerPretty = FormatDecodedJwtSegment(segments[0], "JWT header");
        string payloadPretty = FormatDecodedJwtSegment(segments[1], "JWT payload");

        string effectiveCulture = cultureName ?? LocalizationService.ResolveAmbientCultureName();
        JwtLocaleWords words = JwtLocaleWordsTable[ResolveTzLocaleIndex(effectiveCulture)];
        string verifyNote = words.VerifyNote;
        string statusLine = BuildJwtExpiryStatusLine(payloadPretty, now, words, out jwtState);
        return (headerPretty, payloadPretty, statusLine, verifyNote);
    }

    private static string FormatDecodedJwtSegment(string segment, string label)
    {
        byte[] bytes;
        string b64 = segment.Replace("-", "+", StringComparison.Ordinal)
            .Replace("_", "/", StringComparison.Ordinal);
        int rem = b64.Length % 4;
        if (rem is 2 or 3)
        {
            b64 += new string('=', 4 - rem);
        }

        try
        {
            bytes = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            throw new FormatException($"Invalid JWT: {label} is not valid Base64Url data.");
        }

        string json = Encoding.UTF8.GetString(bytes);
        try
        {
            return FormatJsonText(json, indented: true);
        }
        catch (JsonException)
        {
            throw new FormatException($"Invalid JWT: {label} does not decode to valid JSON.");
        }
    }

    private static string BuildJwtExpiryStatusLine(
        string payloadPretty,
        DateTimeOffset now,
        JwtLocaleWords words,
        out string jwtState)
    {
        long? expUnix = TryReadJwtNumericClaim(payloadPretty, "exp");
        long? nbfUnix = TryReadJwtNumericClaim(payloadPretty, "nbf");

        string nbfNote = string.Empty;
        if (nbfUnix is long nbf && nbf > now.ToUnixTimeSeconds())
        {
            string until = HumanizeDuration(TimeSpan.FromSeconds(nbf - now.ToUnixTimeSeconds()), words);
            nbfNote = string.Format(CultureInfo.InvariantCulture, words.NbfFormat, until);
        }

        if (expUnix is long exp)
        {
            DateTimeOffset expLocal = DateTimeOffset.FromUnixTimeSeconds(exp).ToLocalTime();
            string expText = expLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (exp <= now.ToUnixTimeSeconds())
            {
                string ago = HumanizeDuration(TimeSpan.FromSeconds(now.ToUnixTimeSeconds() - exp), words);
                jwtState = "expired";
                return string.Format(CultureInfo.InvariantCulture, words.ExpiredFormat, ago, expText, nbfNote);
            }

            string left = HumanizeDuration(TimeSpan.FromSeconds(exp - now.ToUnixTimeSeconds()), words);
            jwtState = "valid";
            return string.Format(CultureInfo.InvariantCulture, words.ValidFormat, left, expText, nbfNote);
        }

        jwtState = "noexp";
        return string.Format(CultureInfo.InvariantCulture, words.NoExpLine, nbfNote);
    }

    private static long? TryReadJwtNumericClaim(string prettyJson, string claim)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(prettyJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty(claim, out JsonElement el) ||
                el.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            return (long)Math.Round(el.GetDouble());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string HumanizeDuration(TimeSpan span, JwtLocaleWords words)
    {
        if (span.TotalDays >= 1)
        {
            int days = (int)Math.Floor(span.TotalDays);
            int hours = span.Hours;
            return hours > 0
                ? string.Format(CultureInfo.InvariantCulture, words.DayHoursFormat, days, hours)
                : string.Format(CultureInfo.InvariantCulture, words.DaysOnlyFormat, days);
        }

        if (span.TotalHours >= 1)
        {
            int hours = (int)Math.Floor(span.TotalHours);
            int minutes = span.Minutes;
            return minutes > 0
                ? string.Format(CultureInfo.InvariantCulture, words.HourMinutesFormat, hours, minutes)
                : string.Format(CultureInfo.InvariantCulture, words.HoursOnlyFormat, hours);
        }

        int onlyMinutes = Math.Max(1, (int)Math.Floor(span.TotalMinutes));
        return string.Format(CultureInfo.InvariantCulture, words.MinutesOnlyFormat, onlyMinutes);
    }

    private static string EscapeNonAsciiAsUnicode(string raw)
    {
        var sb = new StringBuilder(raw.Length + 16);
        foreach (char c in raw)
        {
            if (c > 0x7E || c < 0x20)
            {
                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string UnescapeUnicodeLiterals(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' &&
                i + 5 < raw.Length &&
                raw[i + 1] == 'u' &&
                TryParseHex4(raw, i + 2, out char decoded))
            {
                sb.Append(decoded);
                i += 5;
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool TryParseHex4(string s, int start, out char value)
    {
        value = '\0';
        if (start + 4 > s.Length)
        {
            return false;
        }

        int acc = 0;
        for (int k = 0; k < 4; k++)
        {
            int d = s[start + k] switch
            {
                >= '0' and <= '9' => s[start + k] - '0',
                >= 'a' and <= 'f' => s[start + k] - 'a' + 10,
                >= 'A' and <= 'F' => s[start + k] - 'A' + 10,
                _ => -1
            };
            if (d < 0)
            {
                return false;
            }

            acc = (acc << 4) | d;
        }

        value = (char)acc;
        return true;
    }

    private static string EscapeJsonStringLiteral(string raw)
    {
        var sb = new StringBuilder(raw.Length + 16);
        foreach (char c in raw)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    private static string UnescapeJsonStringLiteral(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            trimmed = trimmed[1..^1];
        }

        var sb = new StringBuilder(trimmed.Length);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c != '\\' || i + 1 >= trimmed.Length)
            {
                sb.Append(c);
                continue;
            }

            char next = trimmed[++i];
            switch (next)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (TryParseHex4(trimmed, i + 1, out char decoded))
                    {
                        sb.Append(decoded);
                        i += 4;
                    }
                    else
                    {
                        sb.Append('\\').Append(next);
                    }

                    break;
                default:
                    sb.Append('\\').Append(next);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string ConvertTimestampToDate(string raw)
    {
        string trimmed = raw.Trim();
        if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
        {
            throw new FormatException("Invalid Unix timestamp integer.");
        }

        long abs = Math.Abs(val);
        DateTimeOffset dto = abs >= 100_000_000_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(val / 1_000_000L)
            : abs >= 100_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(val / 1_000L)
                : abs >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(val)
                    : DateTimeOffset.FromUnixTimeSeconds(val);
        return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static string ConvertDateToTimestamp(string raw, DateTimeOffset now, bool milliseconds)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "now", StringComparison.OrdinalIgnoreCase))
        {
            return milliseconds
                ? now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
                : now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset dto))
        {
            return milliseconds
                ? dto.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
                : dto.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        }

        throw new FormatException("Invalid date/time string.");
    }

    private static string ComputeTextStatsSummary(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "0 chars · 0 words · 0 lines";
        }

        int lines = 1;
        int cjkCount = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\n') lines++;
            if ((ch >= '\u4E00' && ch <= '\u9FFF') ||
                (ch >= '\u3400' && ch <= '\u4DBF') ||
                (ch >= '\u3040' && ch <= '\u30FF') ||
                (ch >= '\uAC00' && ch <= '\uD7AF'))
            {
                cjkCount++;
            }
        }

        int latinWords = LatinWordRegex().Matches(text).Count;
        int totalWords = cjkCount + latinWords;
        return $"{text.Length} chars · {totalWords} words · {lines} lines";
    }

    public static string ResolveClockToken(string path, DateTimeOffset now)
    {
        DateTimeOffset utc = now.ToUniversalTime();
        DateTimeOffset local = now.ToLocalTime();
        TimeSpan offset = local.Offset;
        string sign = offset >= TimeSpan.Zero ? "+" : "-";
        TimeSpan abs = offset.Duration();

        return (path?.Trim() ?? string.Empty) switch
        {
            "utc" or "utcTime" => utc.ToString("HH:mm", CultureInfo.InvariantCulture),
            "utcSeconds" or "utcFullTime" => utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            "utcDate" => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "localOffset" or "offset" => $"UTC{sign}{abs.Hours:00}:{abs.Minutes:00}",
            "unixSeconds" or "unix" => utc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "unixMs" => utc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            "iso" => local.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            "seconds" => local.ToString("ss", CultureInfo.InvariantCulture),
            "fullTime" => local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            _ => string.Empty
        };
    }

    public static string ResolveTimeZoneFormatted(
        string? zoneId,
        string? format,
        DateTimeOffset now,
        string? cultureName = null,
        double offsetHours = 0)
    {
        string effectiveFormat = string.IsNullOrWhiteSpace(format) ? "HH:mm" : format.Trim();
        if (effectiveFormat.Length > 32)
        {
            effectiveFormat = "HH:mm";
        }

        DateTimeOffset targetTime = ConvertToZone(ApplyScrubOffset(now, offsetHours), zoneId);
        CultureInfo culture = CultureInfo.InvariantCulture;
        if (!string.IsNullOrWhiteSpace(cultureName))
        {
            try
            {
                culture = LocalizationService.EnsureGregorianCalendar(
                    CultureInfo.GetCultureInfo(cultureName));
            }
            catch (CultureNotFoundException)
            {
            }
        }

        try
        {
            return targetTime.ToString(effectiveFormat, culture);
        }
        catch (FormatException)
        {
            return targetTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Returns a localized relative-difference label such as <c>"慢 7h · 同日"</c> / <c>"behind 7h · yesterday"</c>
    /// comparing the target zone wall clock against the local machine wall clock at the (optionally
    /// scrubbed) instant. DST is derived from <see cref="TimeZoneInfo"/> so transition weeks stay correct.
    /// </summary>
    public static string ResolveTimeZoneDiffLabel(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now,
        string? cultureName = null)
    {
        try
        {
            DateTimeOffset instant = ApplyScrubOffset(now, offsetHours);
            DateTimeOffset target = ConvertToZone(instant, zoneId);
            DateTimeOffset local = instant.ToLocalTime();
            int diffMinutes = (int)Math.Round(
                (target.Offset - local.Offset).TotalMinutes,
                MidpointRounding.AwayFromZero);
            TzLocaleWords words = TzLocaleWordsTable[ResolveTzLocaleIndex(cultureName)];

            string diffPart = diffMinutes == 0
                ? words.SameOffset
                : $"{(diffMinutes > 0 ? words.Ahead : words.Behind)} {FormatDiffHours(Math.Abs(diffMinutes))}h";
            string dayPart = target.Date == local.Date
                ? words.SameDay
                : target.Date > local.Date ? words.NextDay : words.PrevDay;
            return $"{diffPart} · {dayPart}";
        }
        catch (InvalidTimeZoneException)
        {
            return TzLocaleWordsTable[ResolveTzLocaleIndex(cultureName)].SameOffset;
        }
    }

    /// <summary>
    /// Classifies the target-zone wall clock at the (optionally scrubbed) instant into
    /// <c>"work"</c> (inside <paramref name="workWindow"/>), <c>"edge"</c> (07:00–window start or
    /// window end–22:00), or <c>"sleep"</c> (22:00–07:00).
    /// </summary>
    public static string ResolveTimeZoneWorkState(
        string? zoneId,
        string? workWindow,
        double offsetHours,
        DateTimeOffset now)
    {
        const string WorkStateWork = "work";
        const string WorkStateEdge = "edge";
        const string WorkStateSleep = "sleep";

        (int startMinutes, int endMinutes) = ParseWorkWindow(workWindow);
        const int EdgeMorningStart = 7 * 60;
        const int EdgeEveningEnd = 22 * 60;

        try
        {
            DateTimeOffset target = ConvertToZone(ApplyScrubOffset(now, offsetHours), zoneId);
            int minutes = target.Hour * 60 + target.Minute;
            if (minutes >= startMinutes && minutes < endMinutes)
            {
                return WorkStateWork;
            }
            if ((minutes >= EdgeMorningStart && minutes < startMinutes) ||
                (minutes >= endMinutes && minutes < EdgeEveningEnd))
            {
                return WorkStateEdge;
            }
            return WorkStateSleep;
        }
        catch (InvalidTimeZoneException)
        {
            return WorkStateSleep;
        }
    }

    /// <summary>
    /// Returns fractional local wall-clock hours in <c>[0, 24)</c> for <paramref name="zoneId"/>
    /// at the (optionally scrubbed) instant, suitable for analog dial hands and solar horizon arcs.
    /// </summary>
    public static double ResolveTimeZoneHourFloat(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now)
    {
        try
        {
            DateTimeOffset target = ConvertToZone(ApplyScrubOffset(now, offsetHours), zoneId);
            double hourFloat = target.Hour + (target.Minute / 60.0) + (target.Second / 3600.0);
            return Math.Clamp(hourFloat, 0.0, 23.999722);
        }
        catch (InvalidTimeZoneException)
        {
            DateTimeOffset utc = ApplyScrubOffset(now, offsetHours).ToUniversalTime();
            return Math.Clamp(utc.Hour + (utc.Minute / 60.0) + (utc.Second / 3600.0), 0.0, 23.999722);
        }
    }

    /// <summary>
    /// Classifies the target zone's solar-rhythm phase (<c>05–07</c> <c>"dawn"</c>,
    /// <c>07–17</c> <c>"day"</c>, <c>17–19</c> <c>"dusk"</c>, <c>19–05</c> <c>"night"</c>).
    /// </summary>
    public static string ResolveTimeZoneDayPhase(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now)
    {
        double h = ResolveTimeZoneHourFloat(zoneId, offsetHours, now);
        if (h is >= 5.0 and < 7.0) return "dawn";
        if (h is >= 7.0 and < 17.0) return "day";
        if (h is >= 17.0 and < 19.0) return "dusk";
        return "night";
    }

    /// <summary>
    /// Returns normalized sky-arc progress in <c>[0, 1]</c>:
    /// during daytime/twilight (<c>05:00–19:00</c>), maps <c>06:00–18:00</c> onto <c>[0, 1]</c>;
    /// during night (<c>19:00–05:00</c>), maps moon transit onto <c>[0, 1]</c>.
    /// </summary>
    public static double ResolveTimeZoneSolarProgress(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now)
    {
        double h = ResolveTimeZoneHourFloat(zoneId, offsetHours, now);
        if (h >= 19.0) return Math.Clamp((h - 19.0) / 10.0, 0.0, 1.0);
        if (h < 5.0) return Math.Clamp((h + 5.0) / 10.0, 0.0, 1.0);
        return Math.Clamp((h - 6.0) / 12.0, 0.0, 1.0);
    }

    /// <summary>
    /// Returns the integer wall-clock hour <c>0..23</c> for <paramref name="zoneId"/>
    /// at the (optionally scrubbed) instant.
    /// </summary>
    public static int ResolveTimeZoneFloorHour(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now) =>
        Math.Clamp((int)Math.Floor(ResolveTimeZoneHourFloat(zoneId, offsetHours, now)), 0, 23);

    /// <summary>
    /// Returns a compact relative-difference string such as <c>"-16h · 昨日"</c>,
    /// <c>"+1h · 同日"</c>, or <c>"Local · today"</c> suited to dense city comparison cards.
    /// </summary>
    public static string ResolveTimeZoneShortDiff(
        string? zoneId,
        double offsetHours,
        DateTimeOffset now,
        string? cultureName = null)
    {
        try
        {
            DateTimeOffset instant = ApplyScrubOffset(now, offsetHours);
            DateTimeOffset target = ConvertToZone(instant, zoneId);
            DateTimeOffset local = instant.ToLocalTime();
            int diffMinutes = (int)Math.Round(
                (target.Offset - local.Offset).TotalMinutes,
                MidpointRounding.AwayFromZero);
            TzLocaleWords words = TzLocaleWordsTable[ResolveTzLocaleIndex(cultureName)];

            string diffPart = diffMinutes == 0
                ? words.SameOffset
                : $"{(diffMinutes > 0 ? "+" : "-")}{FormatDiffHours(Math.Abs(diffMinutes))}h";
            string dayPart = target.Date == local.Date
                ? words.SameDay
                : target.Date > local.Date ? words.NextDay : words.PrevDay;
            return $"{diffPart} · {dayPart}";
        }
        catch (InvalidTimeZoneException)
        {
            return TzLocaleWordsTable[ResolveTzLocaleIndex(cultureName)].SameOffset;
        }
    }

    /// <summary>
    /// Resolves current UTC offset minutes, local date, fractional hour, and day/night phase
    /// for <paramref name="zoneId"/> so QuickJS widget logic can compute DST-safe timelines.
    /// </summary>
    public static (int OffsetMinutes, string IsoDate, double HourFloat, string Phase) ResolveTimeZoneSnapshot(
        string? zoneId,
        DateTimeOffset now)
    {
        try
        {
            DateTimeOffset target = ConvertToZone(now, zoneId);
            int offsetMinutes = (int)Math.Round(target.Offset.TotalMinutes, MidpointRounding.AwayFromZero);
            double hourFloat = Math.Clamp(target.Hour + (target.Minute / 60.0) + (target.Second / 3600.0), 0.0, 23.999722);
            string phase = hourFloat is >= 5.0 and < 7.0
                ? "dawn"
                : hourFloat is >= 7.0 and < 17.0
                    ? "day"
                    : hourFloat is >= 17.0 and < 19.0
                        ? "dusk"
                        : "night";
            return (offsetMinutes, target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), hourFloat, phase);
        }
        catch (InvalidTimeZoneException)
        {
            DateTimeOffset utc = now.ToUniversalTime();
            double hourFloat = Math.Clamp(utc.Hour + (utc.Minute / 60.0) + (utc.Second / 3600.0), 0.0, 23.999722);
            return (0, utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), hourFloat, "night");
        }
    }

    private static readonly string[] TzLocalDisplayNames =
    [
        "Local", "本地", "本地", "ローカル", "현지", "Lokal", "Local", "Local", "Local", "Местное", "स्थानीय", "محلي", "স্থানীয়", "Yerel"
    ];

    /// <summary>
    /// Returns the localized display name for a built-in world-clock city (24 business hubs across
    /// 14 locales); unknown zone IDs fall back to the trimmed input, and <c>"UTC"</c> stays verbatim.
    /// </summary>
    public static string ResolveTimeZoneCityName(string? zoneId, string? cultureName = null)
    {
        string clean = (zoneId ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        if (string.Equals(clean, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return "UTC";
        }

        if (string.Equals(clean, "local", StringComparison.OrdinalIgnoreCase))
        {
            return TzLocalDisplayNames[ResolveTzLocaleIndex(cultureName)];
        }

        return TzCityDisplayNameTable.TryGetValue(clean, out string[]? names)
            ? names[ResolveTzLocaleIndex(cultureName)]
            : clean;
    }

    private static DateTimeOffset ApplyScrubOffset(DateTimeOffset now, double offsetHours)
    {
        if (double.IsNaN(offsetHours) || double.IsInfinity(offsetHours) ||
            Math.Abs(offsetHours) < 1e-9 || Math.Abs(offsetHours) > 24 * 30)
        {
            return now;
        }

        return now.AddHours(offsetHours);
    }

    private static string FormatDiffHours(int absoluteMinutes)
    {
        double hours = absoluteMinutes / 60.0;
        double rounded = Math.Round(hours, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(rounded - Math.Truncate(rounded)) < 0.01)
        {
            return ((int)rounded).ToString(CultureInfo.InvariantCulture);
        }

        return rounded.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static (int StartMinutes, int EndMinutes) ParseWorkWindow(string? workWindow)
    {
        const int DefaultStart = 9 * 60;
        const int DefaultEnd = 18 * 60;
        string raw = (workWindow ?? string.Empty).Trim();
        int dash = raw.IndexOf('-', StringComparison.Ordinal);
        if (dash <= 0 || dash >= raw.Length - 1)
        {
            return (DefaultStart, DefaultEnd);
        }

        if (!TryParseClockMinutes(raw[..dash], out int start) ||
            !TryParseClockMinutes(raw[(dash + 1)..], out int end) ||
            start >= end)
        {
            return (DefaultStart, DefaultEnd);
        }

        return (start, end);
    }

    private static bool TryParseClockMinutes(string text, out int minutes)
    {
        minutes = 0;
        string trimmed = text.Trim();
        if (trimmed.Length is 0 or > 5)
        {
            return false;
        }

        int colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        string hourPart = colon < 0 ? trimmed : trimmed[..colon];
        string minutePart = colon < 0 ? "0" : trimmed[(colon + 1)..];
        if (!int.TryParse(hourPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(minutePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins) ||
            hours is < 0 or > 23 || mins is < 0 or > 59)
        {
            return false;
        }

        minutes = (hours * 60) + mins;
        return true;
    }

    private static int ResolveTzLocaleIndex(string? cultureName)
    {
        string raw = (cultureName ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return 0;
        }

        for (int i = 0; i < TzLocaleOrder.Length; i++)
        {
            if (string.Equals(TzLocaleOrder[i], raw, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        string primary = raw.Split('-')[0];
        for (int i = 0; i < TzLocaleOrder.Length; i++)
        {
            if (TzLocaleOrder[i].StartsWith(primary + "-", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static DateTimeOffset ConvertToZone(DateTimeOffset now, string? zoneId)
    {
        if (string.IsNullOrWhiteSpace(zoneId))
        {
            return now.ToLocalTime();
        }

        string clean = zoneId.Trim();
        if (string.Equals(clean, "local", StringComparison.OrdinalIgnoreCase))
        {
            return now.ToLocalTime();
        }

        if (string.Equals(clean, "UTC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "GMT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return now.ToUniversalTime();
        }

        // Fixed UTC offset syntax: "UTC+8", "UTC-5", "+09:00", "-04:00"
        string offsetCandidate = clean.StartsWith("UTC", StringComparison.OrdinalIgnoreCase)
            ? clean[3..].Trim()
            : clean;
        if (offsetCandidate.Length >= 2 && (offsetCandidate[0] is '+' or '-'))
        {
            int sign = offsetCandidate[0] == '-' ? -1 : 1;
            string body = offsetCandidate[1..];
            string[] parts = body.Split(':');
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hrs) &&
                hrs is >= 0 and <= 14)
            {
                int mins = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)
                    ? Math.Clamp(m, 0, 59)
                    : 0;
                return now.ToOffset(TimeSpan.FromMinutes(sign * ((hrs * 60) + mins)));
            }
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(clean, out TimeZoneInfo? tz) && tz is not null)
        {
            return TimeZoneInfo.ConvertTime(now, tz);
        }

        if (IanaToWindowsTimeZoneFallback.TryGetValue(clean, out string? winId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(winId, out TimeZoneInfo? fallbackTz) &&
            fallbackTz is not null)
        {
            return TimeZoneInfo.ConvertTime(now, fallbackTz);
        }

        return now.ToUniversalTime();
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> ExecutableOrScriptExtensions =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(
        [
            ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msc", ".cpl", ".scr", ".pif", ".hta", ".msi", ".msp",
            ".reg", ".jar", ".lnk", ".url", ".appref-ms", ".py", ".pyw", ".sh"
        ],
        StringComparer.OrdinalIgnoreCase);

    public static bool IsExecutableOrScriptPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string trimmed = path.Trim().Trim('"');
        int adsColon = trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'
            ? trimmed.IndexOf(':', 2)
            : trimmed.IndexOf(':');
        if (adsColon >= 0)
        {
            return true;
        }

        trimmed = trimmed.TrimEnd('.', ' ');
        string ext = Path.GetExtension(trimmed);
        return !string.IsNullOrEmpty(ext) && ExecutableOrScriptExtensions.Contains(ext);
    }

    public static bool TryResolveQuickLaunchTarget(
        string? rawTarget,
        CustomWidgetDataStore? store,
        out QuickLaunchTarget resolved)
    {
        resolved = new QuickLaunchTarget(false, string.Empty, string.Empty, string.Empty, true);
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return false;
        }

        string clean = rawTarget.Trim();

        // 1. Safe known folders (no arbitrary shell execution)
        string? knownFolderPath = clean.ToLowerInvariant() switch
        {
            "downloads" or "shell:downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            "desktop" or "shell:desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "documents" or "shell:documents" or "shell:personal" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "pictures" or "shell:pictures" or "shell:mypictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "music" or "shell:music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "videos" or "shell:videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "userprofile" or "home" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(knownFolderPath) && Directory.Exists(knownFolderPath))
        {
            resolved = new QuickLaunchTarget(
                IsUri: false,
                LaunchTarget: knownFolderPath,
                TrustToken: $"folder:{clean.ToLowerInvariant()}",
                DisplayTarget: knownFolderPath,
                RequiresCommunityConsent: true);
            return true;
        }

        // 2. Whitelisted URI schemes (vscode://, obsidian://, ms-screenclip:, https://, etc.)
        if (Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri) && !uri.IsFile)
        {
            if (!AllowedExternalUriSchemes.Contains(uri.Scheme))
            {
                return false;
            }

            string hostOrScheme = string.IsNullOrWhiteSpace(uri.DnsSafeHost)
                ? uri.Scheme.ToLowerInvariant()
                : $"{uri.Scheme.ToLowerInvariant()}:{uri.DnsSafeHost.ToLowerInvariant()}";
            bool isBuiltInUtilityUri = uri.Scheme.StartsWith("ms-", StringComparison.OrdinalIgnoreCase);

            resolved = new QuickLaunchTarget(
                IsUri: true,
                LaunchTarget: uri.AbsoluteUri,
                TrustToken: $"uri:{hostOrScheme}",
                DisplayTarget: uri.AbsoluteUri,
                RequiresCommunityConsent: !isBuiltInUtilityUri);
            return true;
        }

        // 3. Existing local file or directory path
        if (DeskBox.Models.CustomWidgetNetworkSecurity.IsBlockedUncOrRemoteFileUri(clean))
        {
            return false;
        }

        string candidatePath = store is not null ? store.ResolveRuntimePath(clean) : clean;
        if (string.IsNullOrWhiteSpace(candidatePath) ||
            DeskBox.Models.CustomWidgetNetworkSecurity.IsBlockedUncOrRemoteFileUri(candidatePath))
        {
            return false;
        }

#if DESKBOX_STORE
        if (IsExecutableOrScriptPath(candidatePath))
        {
            return false;
        }
#endif

        if (File.Exists(candidatePath) || Directory.Exists(candidatePath))
        {
            string fullPath = Path.GetFullPath(candidatePath);
            bool insideSandbox = store?.IsInsideManagedAttachments(fullPath) ?? false;
            bool isExecutable = IsExecutableOrScriptPath(fullPath);
            resolved = new QuickLaunchTarget(
                IsUri: false,
                LaunchTarget: fullPath,
                TrustToken: $"path:{fullPath.ToLowerInvariant()}",
                DisplayTarget: fullPath,
                RequiresCommunityConsent: !insideSandbox || isExecutable);
            return true;
        }

        return false;
    }

    public static async Task<bool> ExecuteQuickLaunchAsync(QuickLaunchTarget target)
    {
        try
        {
            if (target.IsUri && Uri.TryCreate(target.LaunchTarget, UriKind.Absolute, out Uri? uri))
            {
                return await Launcher.LaunchUriAsync(uri).AsTask().ConfigureAwait(false);
            }

            if (Directory.Exists(target.LaunchTarget) || File.Exists(target.LaunchTarget))
            {
                FileService.OpenItemResult openResult =
                    await ShellLaunchService.OpenPathAsync(target.LaunchTarget).ConfigureAwait(false);
                return openResult == FileService.OpenItemResult.OpenedOrHandled;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[CustomWidget] launcher.open failed for '{target.DisplayTarget}': {ex.Message}");
        }

        return false;
    }
}
