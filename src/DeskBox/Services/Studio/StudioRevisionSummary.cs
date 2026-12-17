using DeskBox.Services.Studio;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Describe what was actually retained, including a rollback or a coalesced edit.
/// Never use the user's instruction, generated code, test results or record values as a change.</summary>
internal static class StudioRevisionSummary
{
    internal static string Describe(StudioPersistedRevision? previous, StudioPersistedRevision current,
        string language, string fallback)
    {
        string T(string key, params object[] args) =>
            LocalizationService.FormatForCulture(language, "CustomWidget.Workshop.History." + key, args);
        try
        {
            if (JsonNode.Parse(current.ManifestJson) is not JsonObject next) return fallback;
            string? name = Literal(next["name"]);
            if (previous is null)
            {
                if (current.IsCommitted || current.Source != "ai") return fallback;
                return name is not null ? T("Created", name) : T("CreatedDraft");
            }

            if (JsonNode.Parse(previous.ManifestJson) is not JsonObject old) return fallback;
            var changes = new List<string>();
            void Add(string text)
            {
                if (!changes.Contains(text, StringComparer.Ordinal)) changes.Add(text);
            }
            bool Changed(string key) => !JsonNode.DeepEquals(old[key], next[key]);
            if (Changed("name") && name is not null) Add(T("Renamed",name));
            if (Changed("defaultSize") && next["defaultSize"] is JsonObject size &&
                Number(size["width"]) is int width && Number(size["height"]) is int height)
                Add(T("Resized", $"{width} × {height}"));
            if (Changed("capsule"))
            {
                var before = old["capsule"] as JsonObject;
                var after = next["capsule"] as JsonObject;
                if (!JsonNode.DeepEquals(before?["primaryAction"], after?["primaryAction"]))
                    Add(T("CapsuleAction"));
                else Add(LocalizationService.TranslateForCulture(language, "CustomWidget.Workshop.Diff.UpdatedCapsule"));
            }
            if (Changed("settings") || !SameSettings(previous.PreviewSettings,current.PreviewSettings))
                Add(T("Settings"));
            if (Changed("sources") || Changed("collections")) Add(T("Data"));
            if (Changed("design") || Changed("icon") || Changed("theme")) Add(T("Style"));

            bool layout = Changed("root") || Changed("components") || Changed("popovers");
            bool behavior = Changed("events") || Changed("computed") || Changed("state") || Changed("script") ||
                !string.Equals(previous.LogicJs, current.LogicJs, StringComparison.Ordinal);
            bool style = false, copy = false;
            var labels = new List<string>();
            if (Changed("elements") && old["elements"] is JsonObject left && next["elements"] is JsonObject right)
            {
                foreach (string id in left.Select(k=>k.Key).Union(right.Select(k=>k.Key), StringComparer.Ordinal))
                {
                    var a=left[id] as JsonObject;
                    var b=right[id] as JsonObject;
                    if (a is null || b is null)
                    {
                        var node=a ?? b;
                        if (node?["type"]?.ToString() is "Button" or "IconButton" or "Toggle" or "CheckBox" &&
                            Literal(node["text"] ?? node["title"] ?? node["tooltip"]) is { } label)
                            labels.Add(T(a is null ? "Added" : "Removed", label));
                        else layout = true;
                        continue;
                    }
                    foreach (string key in a.Select(k=>k.Key).Union(b.Select(k=>k.Key), StringComparer.Ordinal))
                    {
                        if (JsonNode.DeepEquals(a[key],b[key])) continue;
                        if (key is "text" or "title" or "subtitle" or "label" or "placeholder" or "tooltip") copy = true;
                        else if (key is "color" or "textColor" or "fontSize" or "fontWeight" or "background" or
                            "cornerRadius" or "variant" or "style" or "icon" or "opacity" or "tone") style = true;
                        else if (key.StartsWith("on", StringComparison.Ordinal) ||
                            key is "bind" or "items" or "value" or "enabled" or "when") behavior = true;
                        else layout = true;
                    }
                }
            }
            foreach (var label in labels) Add(label);
            if (layout) Add(T("Layout"));
            if (style) Add(T("Style"));
            if (copy) Add(T("Copy"));
            if (behavior) Add(T("Behavior"));
            if (Changed("i18n") || previous.Locales?.ComputeSha256() != current.Locales?.ComputeSha256())
            {
                var oldLocales = previous.Locales?.Locales;
                int added = current.Locales?.Locales.Count(pair => pair.Value.Count > 0 &&
                    (oldLocales is null || !oldLocales.TryGetValue(pair.Key, out var prior) || prior.Count == 0)) ?? 0;
                Add(added > 0 ? T("LanguagesAdded", added) : T("LanguagesUpdated"));
            }
            return changes.Count==0 ? fallback : string.Join(" · ",changes.Take(2));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // An old or incomplete draft must not prevent opening the rest of history.
            return fallback;
        }
    }

    private static bool SameSettings(IReadOnlyDictionary<string,string>? left,IReadOnlyDictionary<string,string>? right) =>
        (left?.Count ?? 0)==(right?.Count ?? 0) &&
        (left is null || left.All(p=>right?.TryGetValue(p.Key,out var value)==true && value==p.Value));

    private static int? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out int n) && n>0 ? n : null;

    private static string? Literal(JsonNode? node)
    {
        if (node is not JsonValue scalar || !scalar.TryGetValue<string>(out var value) ||
            string.IsNullOrWhiteSpace(value) || value.Contains("${",StringComparison.Ordinal) ||
            StudioReplyPresentation.HasInternalNames(value)) return null;
        return StudioManifestInspector.TruncateTextElements(StudioReplyPresentation.RevisionTitle(value,""),20);
    }
}
