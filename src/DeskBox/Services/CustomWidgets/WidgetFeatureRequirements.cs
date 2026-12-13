using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Feature floors belong to the runtime. Inspect the authored graph before component expansion.</summary>
internal static class WidgetFeatureRequirements
{
    internal const string NewRuntime = "1.6.4";
    private static readonly Version Floor = Version.Parse(NewRuntime + ".0");

    internal static bool Supports(string feature) => feature is
        "design" or "components" or "computed" or "events" or "layout.collapse" or
        "table.edit" or "table.columns" or "table.aggregate" or "table.tools";

    internal static string[] Detect(JsonObject root)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Graph(JsonObject graph)
        {
            foreach (string key in new[] {"design","computed","events","components"})
                if (graph[key] is JsonObject {Count:>0}) names.Add(key);
            if (graph["components"] is JsonObject definitions)
                foreach (var (_,value) in definitions) if (value is JsonObject nested) Graph(nested);
            if (graph["elements"] is not JsonObject nodes) return;
            foreach (var (_,value) in nodes)
            {
                if (value is not JsonObject node) continue;
                string? type = node["type"]?.ToString();
                if (type == "Component") names.Add("components");
                if (node.ContainsKey("collapseBelow")) names.Add("layout.collapse");
                if (type is not ("Table" or "DataTable" or "DataGrid")) continue;
                if (node.Any(p=>p.Key is "searchable" or "pageSize" or "allowImport" or "allowAdd" or "filterable" or "sortable"))
                    names.Add("table.tools");
                if (node["columns"] is JsonArray columns)
                    foreach (var col in columns.OfType<JsonObject>())
                    {
                        if (col.ContainsKey("editable")) names.Add("table.edit");
                        if (col.ContainsKey("aggregate")) names.Add("table.aggregate");
                        if (col.Any(p=>p.Key is "type" or "priority" or "color" or "format" or "options" or "filterable" or "sortable"))
                            names.Add("table.columns");
                    }
            }
        }
        Graph(root);
        return names.ToArray();
    }

    internal static string Stamp(string raw)
    {
        try
        {
            if (JsonNode.Parse(raw,documentOptions:new JsonDocumentOptions
                { AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip }) is not JsonObject root) return raw;
            string[] features = Detect(root);
            if (features.Length == 0) return raw;
            bool changed = false;
            if (root["minAppVersion"] is null ||
                (CustomWidgetManifestParser.TryParseLooseVersion(root["minAppVersion"]?.ToString(),out var version) &&
                 version < Floor))
            {
                root["minAppVersion"] = NewRuntime;
                changed = true;
            }
            // Retain unknown requirements so an older host cannot silently downgrade a newer package.
            if (root["requiredFeatures"] is { } declared &&
                (declared is not JsonArray array || array.Any(x=>x is null || !Supports(x.ToString())))) return raw;
            var required = new JsonArray();
            foreach (string name in features) required.Add((JsonNode?)name);
            if (!JsonNode.DeepEquals(root["requiredFeatures"],required))
            {
                root["requiredFeatures"] = required;
                changed = true;
            }
            return changed ? root.ToJsonString(new JsonSerializerOptions { WriteIndented=true,
                Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) : raw;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Preserve the original diagnostics for malformed input.
            return raw;
        }
    }

    internal static bool MeetsFloor(string raw, string? catalogMinimum)
    {
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject root) return false;
            var declared = root["minAppVersion"]?.ToString();
            if (Detect(root).Length > 0 &&
                (!CustomWidgetManifestParser.TryParseLooseVersion(declared,out var v) || v < Floor))
                return false;
            return string.IsNullOrEmpty(declared) ||
                CustomWidgetManifestParser.TryParseLooseVersion(declared,out var minimum) &&
                CustomWidgetManifestParser.TryParseLooseVersion(catalogMinimum,out var advertised) && advertised >= minimum;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return false; }
    }
}
