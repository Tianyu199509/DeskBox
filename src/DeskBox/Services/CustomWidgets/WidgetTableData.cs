using System.Globalization;
using System.Text;
using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

internal sealed record WidgetTableFilter(CustomWidgetTableColumnSpec Column, string Lower, string Upper)
{
    public bool IsRange => Column.Numeric || Column.CellType == "date";
    public bool Valid => !IsRange ||
        (WidgetTableData.TryNormalize(Column, Lower, out var lower) &&
         WidgetTableData.TryNormalize(Column, Upper, out var upper) &&
         (lower.Length == 0 || upper.Length == 0 || WidgetTableData.Compare(Column, lower, upper) <= 0));

    public bool Matches(CustomWidgetRecord record)
    {
        string raw = record.GetField(Column.Field);
        if (IsRange)
        {
            if (raw.Length == 0 || !WidgetTableData.TryNormalize(Column, raw, out string value) || value.Length == 0)
                return false;
            return (Lower.Length == 0 || WidgetTableData.Compare(Column, value, Lower) >= 0) &&
                (Upper.Length == 0 || WidgetTableData.Compare(Column, value, Upper) <= 0);
        }
        if (Column.CellType == "checkbox")
            return WidgetTableData.TryNormalize(Column, raw, out string normalized) && normalized == Lower;
        if (Column.CellType == "status") return raw == Lower;
        return raw.Contains(Lower, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class WidgetTableData
{
    internal static bool TryNumber(string? value, out decimal number) =>
        decimal.TryParse(value?.Trim().TrimStart('$', '¥', '€', '£').TrimEnd('%'), NumberStyles.Float |
            NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number);

    internal static bool TryNormalize(CustomWidgetTableColumnSpec column, string input, out string value)
    {
        value = input.Trim();
        if (value.Length > 4096) return false;
        if (value.Length == 0) return true;
        switch (column.CellType)
        {
            case "number" or "currency" or "percent" or "progress":
                if (!decimal.TryParse(value.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal n) ||
                    (column.CellType is "percent" or "progress" && n is < 0 or > 100)) return false;
                value = n.ToString(CultureInfo.InvariantCulture);
                return true;
            case "date":
                return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            case "status":
                return column.Choices.Count == 0 || column.Choices.Contains(value, StringComparer.Ordinal);
            case "checkbox":
                if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) value = "true";
                else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)) value = "false";
                else return false;
                return true;
            default: return true;
        }
    }

    internal static string Display(CustomWidgetTableColumnSpec column, string raw, CultureInfo culture)
    {
        if (column.CellType == "date" && DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)) return date.ToString("d", culture);
        if (!column.Numeric || !TryNumber(raw, out decimal number)) return raw;
        return column.CellType switch
        {
            "currency" => number.ToString("C2", culture),
            "percent" or "progress" => number.ToString("0.##", culture) + "%",
            _ => number.ToString("#,0.####", culture)
        };
    }

    internal static string Aggregate(CustomWidgetTableColumnSpec column, IEnumerable<CustomWidgetRecord> records,
        CultureInfo culture)
    {
        if (column.Aggregate == "count") return records.Count().ToString(culture);
        int count = 0;
        decimal total = 0;
        foreach (var record in records)
        {
            if (!TryNumber(record.GetField(column.Field), out var n)) continue;
            try
            {
                total = column.Aggregate switch
                {
                    "min" => count == 0 ? n : Math.Min(total, n),
                    "max" => count == 0 ? n : Math.Max(total, n),
                    _ => total + n
                };
            }
            catch (OverflowException) { return "—"; }
            count++;
        }
        if (count == 0) return "—";
        if (column.Aggregate == "avg") total /= count;
        return Display(column, total.ToString(CultureInfo.InvariantCulture), culture);
    }

    // Never sort a currency or number by its localized display string.
    internal static int Compare(CustomWidgetTableColumnSpec column, string x, string y)
    {
        if (column.CellType == "date" || column.CellType == "status")
            return StringComparer.OrdinalIgnoreCase.Compare(x, y);
        bool xn = TryNumber(x, out var a), yn = TryNumber(y, out var b);
        if (xn && yn) return a.CompareTo(b);
        if (xn != yn) return xn ? -1 : 1;
        return StringComparer.OrdinalIgnoreCase.Compare(x.Trim(), y.Trim());
    }

    internal static int[] Visible(IReadOnlyList<CustomWidgetTableColumnSpec> columns, double available)
    {
        var all = Enumerable.Range(0, columns.Count).ToArray();
        if (available <= 0 || columns.Count <= 1) return all;
        double used = 0;
        var visible = new List<int>();
        foreach (int i in all.OrderByDescending(i => columns[i].Priority))
        {
            var col = columns[i];
            double minimum = col.CellType switch
            {
                "checkbox" => 50, "date" => 96, "currency" or "status" => 100, _ => 76
            };
            if (double.TryParse(col.Width, NumberStyles.Float, CultureInfo.InvariantCulture, out double px))
                minimum = Math.Max(px, minimum);
            if (visible.Count > 0 && used + minimum + 8 > available) continue;
            used += minimum + (visible.Count == 0 ? 0 : 8);
            visible.Add(i);
        }
        visible.Sort();
        return visible.ToArray();
    }
}

/// <summary>Parse into a detached preview first. Nothing is appended until every row passes.</summary>
internal static class WidgetTableImport
{
    internal const int MaxChars = 512 * 1024;
    internal const int MaxRows = 1000;

    // Unlike a drop preview, an import must never accept a truncated file.
    internal static async Task<string> ReadFileAsync(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".csv" or ".tsv" or ".json") ||
            DeskBox.Platform.DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(path))
            throw new FormatException("CSV / TSV / JSON");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxChars) throw new FormatException("≤ 512 KiB");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        string text = await reader.ReadToEndAsync();
        if (text.Contains('\0') || text.Contains('\uFFFD')) throw new FormatException("UTF-8");
        return text;
    }

    internal static List<CustomWidgetRecord> Parse(string text, IReadOnlyList<CustomWidgetTableColumnSpec> columns,
        int capacity)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxChars || columns.Count == 0)
            throw new FormatException("CSV / TSV / JSON");
        text = text.TrimStart('\uFEFF');
        var keys = new Dictionary<string, CustomWidgetTableColumnSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            foreach (string label in new[] { col.Field, col.Header.Trim() })
            {
                if (label.Length == 0) continue;
                if (keys.TryGetValue(label, out var other) && other.Field != col.Field)
                    throw new FormatException(label);
                keys[label] = col;
            }
        }
        var results = new List<CustomWidgetRecord>();
        void Add(IEnumerable<(string Name, string Value)> fields)
        {
            if (results.Count >= Math.Min(MaxRows, capacity)) throw new FormatException($"≤ {Math.Max(0, Math.Min(MaxRows, capacity))}");
            var row = new CustomWidgetRecord();
            bool hasContent = false;
            foreach (var (name, raw) in fields)
            {
                if (!keys.TryGetValue(name.Trim(), out var col) || row.Fields.ContainsKey(col.Field) ||
                    col.Field is "id" or "createdAt" or "dateText" or "isToday" or "timeText" ||
                    !WidgetTableData.TryNormalize(col, raw, out var value))
                    throw new FormatException($"#{results.Count + 1} · {name[..Math.Min(60, name.Length)]}");
                hasContent |= value.Length > 0;
                row.Fields[col.Field] = value;
            }
            if (!hasContent) throw new FormatException($"#{results.Count + 1}");
            results.Add(row);
        }

        if (text.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4 });
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new FormatException($"#{results.Count + 1}");
                Add(item.EnumerateObject().Select(prop => (prop.Name, prop.Value.ValueKind switch
                {
                    JsonValueKind.Null => "",
                    JsonValueKind.String => prop.Value.GetString()!,
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => prop.Value.GetRawText(),
                    _ => throw new FormatException($"#{results.Count + 1}")
                })));
            }
        }
        else
        {
            string[]? header = null;
            foreach (string[] cells in Delimited(text))
            {
                if (header is null) { header = cells; continue; }
                if (cells.Length != header.Length) throw new FormatException($"#{results.Count + 1}");
                Add(header.Zip(cells));
            }
        }
        if (results.Count == 0) throw new FormatException("0");
        return results;
    }

    private static IEnumerable<string[]> Delimited(string text)
    {
        int end = text.IndexOfAny(['\r', '\n']);
        char delimiter = text.AsSpan(0, end < 0 ? text.Length : end).Contains('\t') ? '\t' : ',';
        var cells = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false, closed = false;
        for (int i = 0; i <= text.Length; ++i)
        {
            char c = i == text.Length ? '\n' : text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else { quoted = false; closed = true; }
                continue;
            }
            if (c == delimiter || c is '\r' or '\n')
            {
                if (cells.Count >= 128) throw new FormatException("≤ 128");
                cells.Add(cell.ToString());
                cell.Clear();
                closed = false;
                if (c == delimiter) continue;
                if (cells.Count != 1 || cells[0].Length > 0) yield return cells.ToArray();
                cells.Clear();
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (closed) throw new FormatException("CSV");
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == '"') throw new FormatException("CSV");
            else cell.Append(c);
        }
        if (quoted) throw new FormatException("CSV");
    }
}
