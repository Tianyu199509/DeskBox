using System.Globalization;
using System.Text.Json;

namespace DeskBox.Services;

internal readonly record struct PersonalInput(JsonElement Data)
{
    internal bool Has(string key) => Data.TryGetProperty(key, out _);
    internal bool? Flag(string key) => Data.TryGetProperty(key, out var v) ? v.GetBoolean() : null;
    internal int? Number(string key, int min, int max)
    {
        if (!Data.TryGetProperty(key, out var value)) return null;
        int number = value.GetInt32();
        if (number < min || number > max) throw Invalid(key);
        return number;
    }
    internal static ArgumentException Invalid(string key) => new($"Invalid {key}.");
    internal static string String(JsonElement value, string key, int max = 256, bool multiline = false, bool empty = false)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid(key);
        string text = value.GetString()!;
        if (!multiline) text = text.Trim();
        if ((!empty && string.IsNullOrWhiteSpace(text)) || text.Length > max ||
            text.Any(c => char.IsControl(c) && !(multiline && c is '\r' or '\n' or '\t')))
            throw Invalid(key);
        return text;
    }
    internal string? Read(string key, int max = 256, bool multiline = false, bool empty = false) =>
        Data.TryGetProperty(key, out var value) ? String(value, key, max, multiline, empty) : null;
    internal string Need(string key) => Read(key) ?? throw Invalid(key);
    internal JsonElement[] Array(string key, int max, int min = 0)
    {
        if (!Data.TryGetProperty(key, out var v)) return [];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < min || v.GetArrayLength() > max)
            throw Invalid(key);
        return v.EnumerateArray().ToArray();
    }
    internal string[] Strings(string key, int max, int min = 0)
    {
        var result = Array(key, max, min).Select(e => String(e, key)).ToArray();
        if (result.Distinct(StringComparer.Ordinal).Count() != result.Length) throw Invalid(key);
        return result;
    }

    internal static PersonalInput Child(JsonElement node, params string[] allowed)
    {
        if (node.ValueKind != JsonValueKind.Object) throw Invalid("object");
        var names = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var prop in node.EnumerateObject())
            if (!names.Remove(prop.Name)) throw new ArgumentException("Unsupported or duplicate field.");
        return new(node);
    }

    internal void Identity(bool required, bool allowSourceOnly = false)
    {
        var source = Read("externalSource", 100);
        var external = Read("externalId");
        if (external is not null && source is null || source is not null && external is null && !allowSourceOnly)
            throw Invalid("externalSource + externalId");
        string? id = Read("id");
        if (id is not null && source is not null || required && id is null && external is null)
            throw Invalid("id or external pair");
        if (Read("ifUpdatedAt") is not null && id is null && external is null)
            throw Invalid("ifUpdatedAt");
    }

    internal DateOnly? Day(string key)
    {
        if (Read(key) is not { } raw) return null;
        if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.Year is < 1900 or > 9998) throw Invalid(key);
        return day;
    }
    internal DateTimeOffset? Time(string key)
    {
        if (Read(key) is not { } raw) return null;
        if (raw.Length < 17 || raw[10] != 'T' ||
            !(raw.EndsWith('Z') || raw[^6] is '+' or '-' && raw[^3] == ':') ||
            !DateTimeOffset.TryParseExact(raw.Replace("Z", "+00:00", StringComparison.Ordinal),
                ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) || time.Year is < 1900 or > 9998)
            throw Invalid(key);
        return time.ToLocalTime();
    }
}

internal sealed class PersonalSearch(PersonalInput input)
{
    private readonly string? _query = input.Read("q", 512);
    private readonly DateOnly? _from = input.Day("createdFrom"), _to = input.Day("createdTo");
    private readonly DateTimeOffset? _since = input.Time("updatedSince");
    private readonly int _limit = input.Number("limit", 1, 200) ?? 100;
    private readonly int _offset = input.Number("offset", 0, 1_000_000) ?? 0;

    internal bool Matches(DateTimeOffset created, DateTimeOffset updated, params string?[] values)
    {
        var day = DateOnly.FromDateTime(created.LocalDateTime);
        return !(_from > day || _to < day || _since >= updated) &&
            (_query is null || values.Any(s => s?.Contains(_query, StringComparison.OrdinalIgnoreCase) == true));
    }

    internal void Write<T>(Utf8JsonWriter writer, IEnumerable<T> rows, Action<Utf8JsonWriter, T> emit)
    {
        var page = rows.Skip(_offset).Take(_limit + 1).ToArray();
        writer.WriteStartArray("items");
        foreach (var item in page.Take(_limit)) emit(writer, item);
        writer.WriteEndArray();
        if (page.Length > _limit) writer.WriteNumber("nextOffset", _offset + _limit);
    }
}
