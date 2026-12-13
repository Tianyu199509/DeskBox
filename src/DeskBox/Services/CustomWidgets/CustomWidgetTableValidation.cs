using System.Globalization;
using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

internal static class CustomWidgetTableValidation
{
    internal static string CollectionName(CustomWidgetNodeSpec node)
    {
        string value = (node.Items ?? node.Collection ?? "").Trim();
        return value.StartsWith("collections.", StringComparison.OrdinalIgnoreCase) ? value[12..] : value;
    }

    internal static bool CanWrite(CustomWidgetManifest? manifest, string name) =>
        manifest is not null && manifest.Collections.ContainsKey(name) &&
        !CustomWidgetHealthAnalyzer.GetHostMirroredCollectionNames(manifest).Contains(name) &&
        !manifest.Sources.Any(src => string.Equals(src.TargetCollection, name, StringComparison.Ordinal));

    internal static IEnumerable<CustomWidgetValidationDiagnostic> Check(CustomWidgetManifest manifest,
        string? sampleData, string? originalJson = null)
    {
        var tables = manifest.EnumerateAllNodes().Where(n => n.Type.Equals("Table", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (tables.Length == 0) yield break;
        Dictionary<string,List<CustomWidgetRecord>>? samples = null;
        if (!string.IsNullOrWhiteSpace(sampleData))
            CustomWidgetSampleDataHydrator.TryHydrate(manifest, sampleData, null, out _, out _, out samples, out _, synthesizeFallbacks: false);
        HashSet<string>? declared = null;
        if (!string.IsNullOrWhiteSpace(originalJson))
        {
            try
            {
                using var json = JsonDocument.Parse(originalJson);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("collections", out var raw) && raw.ValueKind == JsonValueKind.Object)
                    declared = raw.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            }
            catch (JsonException) { } // The main parser owns syntax diagnostics.
        }
        foreach (var table in tables)
        {
            string path = table.NodePath;
            string name = CollectionName(table);
            if (name.Length == 0) yield return new(path, "Table requires collection or items.", false, "table.invalid");
            if (declared is { Count: > 0 } && !declared.Contains(name) && !name.Contains('$') && CanWrite(manifest, name))
                yield return new(path + ".collection", $"'{name}' was auto-created. Verify the intended collection: {string.Join(", ", declared.Take(6))}.", false, "table.binding");
            if ((table.TableAllowAdd || table.TableAllowImport || table.TableColumns.Any(c => c.Editable)) && !CanWrite(manifest, name))
                yield return new(path, "Only local declared collections support edits or imports. Use onRowClick for source actions.", false, "table.invalid");
            if (table.TableAllowAdd && !table.TableColumns.Any(c => c.Editable))
                yield return new(path, "allowAdd needs an editable column.", false, "table.invalid");
            if (table.TableAllowImport && table.TableColumns.Count == 0)
                yield return new(path, "allowImport requires explicit columns.", false, "table.invalid");

            IReadOnlyList<CustomWidgetRecord>? rows = samples?.GetValueOrDefault(name);
            if (rows is not { Count: > 0 }) rows = manifest.Collections.GetValueOrDefault(name)?.SeedItems;
            var fields = rows?.SelectMany(r => r.Fields.Keys).ToHashSet(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            double fixedWidth = 0;
            for (int i = 0; i < table.TableColumns.Count; i++)
            {
                var col = table.TableColumns[i];
                string colPath = $"{path}.columns[{i}]";
                if (!keys.Add(col.Field))
                    yield return new(colPath, $"Duplicate field '{col.Field}'. Verify the sort and edit target.", false, "table.duplicate");
                if (fields is { Count: > 0 } && !fields.Contains(col.Field) && string.IsNullOrEmpty(col.Format) &&
                    col.Field is not ("id" or "createdAt" or "timeText" or "dateText" or "isToday") && col.Field.IndexOfAny(['.', '[']) < 0)
                    yield return new(colPath + ".key", $"No sample has '{col.Field}'. Available fields: {string.Join(", ", fields.Order(StringComparer.Ordinal).Take(10))}.", false, "table.field_not_in_sample");
                if (double.TryParse(col.Width, NumberStyles.Float, CultureInfo.InvariantCulture, out double width)) fixedWidth += width;
            }
            if (fixedWidth + 20 > manifest.DefaultSize.Width)
                yield return new(path + ".columns", "Fixed widths exceed the widget. Use * widths and column priority.", false, "table.width");
        }
    }
}
