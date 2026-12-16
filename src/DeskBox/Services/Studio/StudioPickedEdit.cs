using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

/// <summary>Offer a shortcut only when the selection has a single, unambiguous source.</summary>
internal sealed partial record StudioPickedEdit(
    string Path, string Property, string Value, string? LocaleKey = null, string? SettingKey = null)
{
    internal const int MaxLength = 1024;

    [GeneratedRegex(@"^[^$]*\$\{\s*\$?settings\.([a-zA-Z_][\w-]*)\s*\}[^$]*$", RegexOptions.CultureInvariant)]
    private static partial Regex DirectSetting();

    internal static StudioPickedEdit? Resolve(WidgetPreviewBundle source, string path, string culture,
        IReadOnlyList<CustomWidgetSettingDefinition> settings)
    {
        if (StudioWorkspaceEngine.ParsePermissiveJsonNode(source.Manifest) is not JsonObject root ||
            !StudioManifestInspector.TryResolveJsonNodeByPath(root, path, out var node) || node is null ||
            node["type"] is not JsonValue kind || !kind.TryGetValue<string>(out var type) || type == "Component")
            return null;

        string key = WidgetVisualEdit.Supports(type, "placeholder") ? "placeholder" : "text";
        string property = WidgetVisualEdit.ActualKey(node, key);
        string? raw = node[property] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;

        // A displayed value such as "+250" is often also consumed by a button's script.
        string? setting = raw is not null && DirectSetting().Match(raw) is { Success: true } match
            ? match.Groups[1].Value : null;
        if (setting is null && node["bind"]?.ToString() is { } bind && bind.StartsWith("settings.", StringComparison.Ordinal))
            setting = bind["settings.".Length..];
        if (setting is not null && settings.Any(d => d.Key == setting &&
            !string.Equals(d.Type, "secret", StringComparison.OrdinalIgnoreCase)))
            return new(path, property, "", SettingKey: setting);

        if (!WidgetVisualEdit.Supports(type, key) || string.IsNullOrWhiteSpace(raw) ||
            node["spans"] is not null || (type is "Text" or "Badge" && node["bind"] is not null) ||
            IsSharedElement(root, path)) return null;

        if (StudioManifestInspector.TryExtractPureI18nKey(raw, out var name))
        {
            string locale = CustomWidgetLocaleCatalog.NormalizeLocaleFileCode(culture);
            if (source.Locales is null || !source.Locales.Locales.TryGetValue(locale, out var labels) ||
                !labels.TryGetValue(name, out var value) || !IsLiteral(value) || IsSharedLabel(root, name))
                return null;
            return new(path, property, value, name);
        }
        return IsLiteral(raw) ? new(path, property, raw) : null;
    }

    internal static bool IsLiteral(string value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaxLength && !value.Contains("${", StringComparison.Ordinal) &&
        !value.TrimStart().StartsWith("@i18n:", StringComparison.OrdinalIgnoreCase);

    internal WidgetPreviewBundle Replace(WidgetPreviewBundle source, string culture, string value)
    {
        if (SettingKey is not null || !IsLiteral(value) || Resolve(source, Path, culture, []) != this)
            throw new InvalidOperationException("The selected label is no longer editable.");
        if (value == Value) return source;

        if (LocaleKey is not null)
            return source with { Locales = CustomWidgetManifestCompatibility.WithUpdatedLocaleKey(
                source.Locales, LocaleKey, value, culture) };

        var root = StudioWorkspaceEngine.ParsePermissiveJsonNode(source.Manifest)!.AsObject();
        if (!StudioManifestInspector.TryResolveJsonNodeByPath(root, Path, out var target) || target is null)
            throw new InvalidOperationException("The selected element is unavailable.");
        target[Property] = value;
        var candidate = source with { Manifest = root.ToJsonString() };
        if (CustomWidgetManifestParser.Parse(candidate.Manifest).Manifest is null)
            throw new InvalidDataException("Invalid widget after editing a label.");
        return candidate;
    }

    private static bool IsSharedElement(JsonObject root, string path)
    {
        if (!path.StartsWith('#')) return path.Contains(".itemTemplate", StringComparison.Ordinal);
        var graph = StudioElementGraph.Build(root);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in graph.Elements.Values)
        foreach (var (key, _, child) in StudioElementGraph.EnumerateDirectRefs(owner))
            if (key == "itemTemplate" || !referenced.Add(child)) shared.Add(child);

        var visited = new HashSet<string>(StringComparer.Ordinal);
        string id = path[1..];
        while (visited.Add(id))
        {
            if (shared.Contains(id)) return true;
            if (!graph.Parents.TryGetValue(id, out var parent)) return false;
            id = parent.ParentId;
        }
        return true;
    }

    private static bool IsSharedLabel(JsonObject root, string key)
    {
        int hits = 0;
        string token = "$i18n." + key;
        bool Visit(JsonNode? node)
        {
            if (node is JsonObject obj) return obj.Any(p => Visit(p.Value));
            if (node is JsonArray array) return array.Any(Visit);
            if (node is not JsonValue scalar || !scalar.TryGetValue<string>(out var str)) return false;
            int at = 0;
            while ((at = str.IndexOf(token, at, StringComparison.Ordinal)) >= 0)
            {
                at += token.Length;
                if (at < str.Length && (char.IsLetterOrDigit(str[at]) || str[at] is '_' or '-' or '.')) continue;
                if (++hits > 1) return true;
            }
            return false;
        }
        return Visit(root);
    }
}
