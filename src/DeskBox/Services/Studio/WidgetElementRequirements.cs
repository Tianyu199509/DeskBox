using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Keep explicit UI identifiers stable for downstream tests and local edits.</summary>
internal static partial class WidgetElementRequirements
{
    [GeneratedRegex("""(?:按钮|控件|节点|元素|标题|输入框|开关|标签|列表|卡片|button|control|node|element|title|input|toggle|label|list|card)\s*(?:的\s*)?id\s*(?:为|是|=|:|：|is\s+|must\s+be\s+)\s*["'`“]?#?([a-zA-Z_][a-zA-Z0-9_.-]{0,79})(?:$|[\s"'`”，。；,;、!！?？])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExplicitIdRegex();

    internal static string[] ReadPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || StudioEditRegressionAnalyzer.RequestsRemoval(prompt)) return [];
        return ExplicitIdRegex().Matches(prompt).Select(m => m.Groups[1].Value.TrimEnd('.'))
            .Distinct(StringComparer.Ordinal).Take(16).ToArray();
    }

    // Only for newly generated declarative widgets. Never rename user-owned nodes during an edit.
    internal static bool RestoreNamedKeys(JsonObject manifest, IReadOnlyList<string> requested)
    {
        if (manifest["elements"] is not JsonObject elements || manifest.ContainsKey("script")) return false;
        bool changed = false;
        foreach (string target in requested)
        {
            if (elements.Any(p => p.Key.Equals(target,StringComparison.OrdinalIgnoreCase))) continue;
            var matches = elements.Where(p => p.Value is JsonObject obj &&
                PrefixMatches(p.Key, obj["type"]?.ToString(), target)).Take(2).ToArray();
            if (matches.Length != 1 || requested.Contains(matches[0].Key)) continue;
            string old = matches[0].Key;
            var node = matches[0].Value!.AsObject();
            if (node.ContainsKey("id") && node["id"]?.ToString() != old) continue;
            var edits = new List<Action>();
            bool safe = true;
            void Visit(JsonNode? part)
            {
                if (part is JsonObject map)
                {
                    foreach (var (key,value) in map)
                    {
                        if (key == old && map != elements) safe = false;
                        if (key == "root" && map == manifest && value?.ToString() == old)
                            edits.Add(() => map[key] = target);
                        else if (key == "id" && map == node) edits.Add(() => map[key] = target);
                        else if (key == "children" && map.Parent == elements && value is JsonArray children)
                        {
                            for (int i = 0; i < children.Count; i++)
                            {
                                int at = i;
                                if (children[i]?.ToString() == old) edits.Add(() => children[at] = target);
                                else Visit(children[i]);
                            }
                        }
                        else Visit(value);
                    }
                }
                else if (part is JsonArray arr) { foreach (var item in arr) Visit(item); }
                else if (part is JsonValue token && token.TryGetValue<string>(out var s) && s.Contains(old,StringComparison.Ordinal))
                    safe = false;
            }
            Visit(manifest);
            if (!safe || edits.Count == 0) continue;
            foreach (var edit in edits) edit();
            elements.Remove(old);
            elements[target] = node;
            changed = true;
        }
        return changed;
    }

    private static bool PrefixMatches(string key, string? type, string requested)
    {
        int sep = key.IndexOfAny(['_','-']);
        if (sep <= 0 || key[(sep + 1)..] != requested) return false;
        string prefix = key[..sep].ToLowerInvariant();
        return string.Equals(prefix,type,StringComparison.OrdinalIgnoreCase) ||
            (prefix,type) is ("btn","Button" or "IconButton") or ("txt" or "lbl","Text") or ("tb","Input");
    }

    internal static IReadOnlyList<CustomWidgetValidationDiagnostic> Check(CustomWidgetManifest manifest, IEnumerable<string> requested)
    {
        var ids = manifest.EnumerateAllNodes().Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        return requested.Distinct(StringComparer.Ordinal).Where(id => !ids.Contains(id)).Select(id =>
            new CustomWidgetValidationDiagnostic("$.elements." + id,
                $"Missing requested element ID '{id}'. Use that exact key and update references without renaming unrelated nodes.",
                true,"element.required_id")).ToArray();
    }

    internal static IReadOnlyList<string> ParseArgument(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("requiredIds", out var list)) return [];
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 32)
            throw new ArgumentException("requiredIds must be an array of up to 32 element IDs.");
        var result = new List<string>();
        foreach (var el in list.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()) || el.GetString()!.Length > 128)
                throw new ArgumentException("Invalid required element ID.");
            result.Add(el.GetString()!.Trim());
        }
        return result;
    }
}
