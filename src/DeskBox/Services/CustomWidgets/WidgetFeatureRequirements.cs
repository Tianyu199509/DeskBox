using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Feature floors belong to the runtime. Inspect the authored graph before component expansion.</summary>
internal static class WidgetFeatureRequirements
{
    internal const string NewRuntime = "1.6.3";
    private static readonly Version Floor = Version.Parse(NewRuntime + ".0");

    // Manifest schema 1 also runs on clients built before these native providers.
    // Script dependencies cannot always be inferred from the element tree. Retain
    // their explicit requirements when exporting, editing or remixing a widget.
    private static bool IsHostRequirement(string feature) => feature is
        "system.usageHistory" or "ai.usageHistory" or "countdown.draft" or "clock.transitions" or "text.securePassword";

    internal static bool Supports(string feature) => IsHostRequirement(feature) || feature is
        "design" or "components" or "computed" or "events" or "layout.collapse" or "script.typedEvents" or "script.visualTick" or
        "table.edit" or "table.columns" or "table.aggregate" or "table.tools" or
        "input.pair" or "layout.adaptiveRow" or "layout.itemsWrap" or "visual.caption" or "visual.icon" or "visual.shape";

    internal static string[] Detect(JsonObject root)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Graph(JsonObject graph)
        {
            if (graph["requiredFeatures"] is JsonArray requirements)
                foreach (var token in requirements)
                    if (token?.GetValueKind() == JsonValueKind.String && IsHostRequirement(token.ToString()))
                        names.Add(token.ToString());
            foreach (string key in new[] {"design","computed","events","components"})
                if (graph[key] is JsonObject {Count:>0}) names.Add(key);
            if (graph["components"] is JsonObject definitions)
                foreach (var (_,value) in definitions) if (value is JsonObject nested) Graph(nested);
            if (graph["elements"] is not JsonObject nodes) return;
            foreach (var (_,value) in nodes)
            {
                if (value is not JsonObject node) continue;
                string? type = node["type"]?.ToString();
                if (type?.Equals("XYPad",StringComparison.OrdinalIgnoreCase)==true ||
                    type?.Equals("RangeSlider",StringComparison.OrdinalIgnoreCase)==true) names.Add("input.pair");
                if (type == "Component") names.Add("components");
                if (CustomWidgetManifestParser.NativeShape(type) is not null) names.Add("visual.shape");
                if (type?.Equals("Icon",StringComparison.OrdinalIgnoreCase) == true) names.Add("visual.icon");
                if (type?.Equals("Caption",StringComparison.OrdinalIgnoreCase) == true) names.Add("visual.caption");
                if (type?.Equals("AdaptiveRow",StringComparison.OrdinalIgnoreCase) == true) names.Add("layout.adaptiveRow");
                if (type?.Equals("ItemsWrap",StringComparison.OrdinalIgnoreCase) == true) names.Add("layout.itemsWrap");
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
        if (root["script"] is JsonObject script && script["typedEvents"]?.GetValueKind() == JsonValueKind.True)
            names.Add("script.typedEvents");
        if (root["script"] is JsonObject animation && animation["visualTick"]?.GetValueKind() == JsonValueKind.True)
            names.Add("script.visualTick");
        Graph(root);
        return names.ToArray();
    }

    // Only the three original table manifests shipped in the misnumbered internal build.
    // Ignore installation timestamps, never an edited graph or an arbitrary future minimum.
    private const string PreviewMinimum = "1.6.4";

    internal static bool IsOriginalPreviewTemplate(JsonObject doc)
    {
        if (doc["minAppVersion"]?.ToString() != PreviewMinimum ||
            doc["id"]?.ToString() is not ("deskbox.ledger" or "deskbox.project" or "deskbox.schedule") ||
            doc["version"]?.ToString() != "1.0.0" || doc["origin"]?.ToString() != "official" ||
            doc["isCustomized"] is { } marker && marker.GetValueKind() != JsonValueKind.False) return false;
        // The retired templates are no longer in the built-in catalog. Verify the historical
        // manifest itself so already installed copies can still open without another template.
        var comparable = doc.DeepClone().AsObject();
        foreach (string key in new[] { "createdAtUtc", "updatedAtUtc", "isCustomized" })
            comparable.Remove(key);
        string hash = CustomWidgets.CustomWidgetCatalogSignatureVerifier.ComputeCanonicalJsonHash(comparable.ToJsonString());
        return hash is "e051dad16fe0de90094cb7a4b9d068fe02eac756fe80603407d1b0947c6a2f3f"
            or "d52e91c89a5c27345c4fd94c4bab4229e458c067118db00b28151dd6f790a231"
            or "fd9562f6712d61788401c199a3f9a92a2e9971c4d8412595044311673b75719a";
    }

    internal static string NormalizePreviewMinimum(string raw)
    {
        if (!raw.Contains(PreviewMinimum, StringComparison.Ordinal)) return raw;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject doc || !IsOriginalPreviewTemplate(doc)) return raw;
            doc["minAppVersion"] = NewRuntime;
            return doc.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return raw;
        }
    }

    // Private test builds stamped this feature set with a future version. Only a user-selected
    // workshop import may offer a copy. No change to the market, CLI or background version gate.
    internal static string? PreviewExportCopy(string raw)
    {
        if (CustomWidgetManifestParser.CurrentAppVersion.ToString(3) != NewRuntime ||
            !raw.Contains(PreviewMinimum, StringComparison.Ordinal)) return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject doc || doc["minAppVersion"]?.ToString() != PreviewMinimum ||
                doc["schemaVersion"]?.ToString() != "1" || doc["requiredFeatures"] is not JsonArray { Count: > 0 } declared ||
                doc["origin"]?.ToString() is not ("local" or "ai") ||
                doc["id"]?.ToString() is not { Length: > 0 } id ||
                !(id.StartsWith("user.", StringComparison.Ordinal) || id.StartsWith("custom.", StringComparison.Ordinal)))
                return null;
            string[] actual = Detect(doc);
            if (!declared.Select(f => f?.ToString()).SequenceEqual(actual, StringComparer.Ordinal)) return null;
            doc["minAppVersion"] = NewRuntime;
            return doc.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return null; }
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
            if (root["minAppVersion"] is null || IsOriginalPreviewTemplate(root) ||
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
