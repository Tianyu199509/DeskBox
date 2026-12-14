using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Only explicit commands in the user's pinned section can block automated edits.</summary>
internal static class WidgetEditConstraints
{
    internal static string[] Read(string? markdown) =>
        CustomWidgetStudioSessionStore.ParseBriefMarkdown(markdown).PinnedConstraints
            .Where(p => p.StartsWith("@lock ", StringComparison.Ordinal))
            .Select(p => p[6..].Trim())
            .Where(p => p is "layout" or "style" or "behavior" || (p.StartsWith('#') && p.Length > 1 && !p.Any(char.IsWhiteSpace)))
            .Distinct(StringComparer.Ordinal).ToArray();

    internal static void WriteScopes(Utf8JsonWriter writer, string? brief)
    {
        writer.WriteStartArray("locked");
        foreach (string scope in Read(brief)) writer.WriteStringValue(scope);
        writer.WriteEndArray();
    }

    internal static (string? Brief, StudioPersistedRevision? Revision) ReadStored(string resolvedWidgetId,
        CustomWidgetStudioSessionStore? store = null)
    {
        store ??= CustomWidgetStudioSessionStore.Shared;
        if (store.TryLoadWidgetDraft(resolvedWidgetId) is { } draft &&
            string.Equals(draft.TargetWidgetId,resolvedWidgetId,StringComparison.OrdinalIgnoreCase))
            return (draft.BriefMarkdown, draft.Revisions.ElementAtOrDefault(draft.SelectedRevisionIndex));

        string path = Path.Combine(store.GetWidgetDirectory(resolvedWidgetId),
            CustomWidgetStudioSessionStore.BriefFileName);
        try { return (File.ReadAllText(path), null); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return default; }
    }

    internal static string Toggle(string text, string scope, bool enabled, bool english)
    {
        var brief = CustomWidgetStudioSessionStore.ParseBriefMarkdown(text);
        string pin = "@lock " + scope;
        if (enabled && (brief.PinnedConstraints.Count >= CustomWidgetStudioSessionStore.MaxBulletsPerBriefSection ||
            brief.PinnedConstraints.Contains(pin,StringComparer.Ordinal))) return text;

        // Keep the user's formatting and unknown sections intact, including longer notes.
        var lines = text.ReplaceLineEndings("\n").Split('\n').ToList();
        int section = -1;
        bool inSection = false;
        for (int i=0;i<lines.Count;i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('#'))
            {
                inSection = line.TrimStart('#').Trim() is "固定约束" or "Pinned constraints";
                if (inSection) section=i;
            }
            else if (!enabled && inSection && line.TrimStart('-','*','•','+',' ').Trim() == pin)
                lines.RemoveAt(i--);
        }
        if (enabled)
        {
            if (section < 0)
            {
                lines.Add(english ? "## Pinned constraints" : "## 固定约束");
                section = lines.Count-1;
            }
            lines.Insert(section+1,"- "+pin);
        }
        return string.Join("\n",lines).Trim();
    }

    internal static string? Check(string? brief, string? baseline, string? logic, string? candidate, string? nextLogic)
    {
        if (string.IsNullOrWhiteSpace(brief) || string.IsNullOrWhiteSpace(baseline)) return null;
        var scopes = Read(brief);
        if (scopes.Length == 0) return null;
        try
        {
            if (JsonNode.Parse(baseline) is not JsonObject before || candidate is null ||
                JsonNode.Parse(candidate) is not JsonObject after) return "Cannot verify the locked draft.";
            foreach (var scope in scopes)
            {
                string? difference = scope switch
                {
                    "behavior" when (logic ?? "").ReplaceLineEndings() != (nextLogic ?? "").ReplaceLineEndings() => "logic.js",
                    "layout" or "style" or "behavior" => FirstChange(Project(before,scope), Project(after,scope)),
                    _ => FirstChange(Region(before,scope[1..]), Region(after,scope[1..]))
                };
                if (difference is not null)
                    return $"@lock {scope} protects {difference}. Restore the original there and edit outside the lock. Only the user can unlock it in the design brief.";
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return "Cannot verify the locked draft.";
        }
        return null;
    }

    private static string? FirstChange(JsonObject old, JsonObject next)
    {
        foreach (var path in old.Select(p=>p.Key).Union(next.Select(p=>p.Key),StringComparer.Ordinal))
            if (!old.ContainsKey(path) || !next.ContainsKey(path) || !JsonNode.DeepEquals(old[path],next[path])) return path;
        return null;
    }

    private static bool Link(string key) => key is "children" or "child" or "content" or "header" or "footer" or
        "itemTemplate" or "pane" or "actionButton" or "emptyView" or "tabs" or "items" or "template" or "body";

    private static bool Protects(string scope, string key) => scope switch
    {
        "layout" => Link(key) || key is "root" or "defaultSize" or "minSize" or "maxSize" or "type" or
            "orientation" or "columns" or "rows" or "column" or "row" or "rowSpan" or "columnSpan" or "spacing" or
            "gap" or "padding" or "margin" or "rowSpacing" or "columnSpacing" or "collapseBelow" or "component" or
            "horizontalAlignment" or "verticalAlignment" or "visible" or "visibility" or "wrap" ||
            key.EndsWith("Width",StringComparison.OrdinalIgnoreCase) || key.EndsWith("Height",StringComparison.OrdinalIgnoreCase),
        "style" => key is "design" or "theme" or "style" or "variant" or "background" or "foreground" or "accent" or
            "opacity" or "cornerRadius" or "border" or "borderThickness" or "shadow" or "tint" or "weight" ||
            key.StartsWith("font",StringComparison.OrdinalIgnoreCase) || key.EndsWith("Color",StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith("Brush",StringComparison.OrdinalIgnoreCase),
        _ => key is "events" or "script" or "capabilities" or "sources" or "settings" or "state" or "collections" or
            "computed" or "actions" or "action" or "bind" or "binding" or "command" or "enabled" or "isEnabled" or
            "source" or "itemsSource" or "collection" or "value" or "selectedIndex" or "checked" or "inputType" or
            "min" or "max" or "step" || key.StartsWith("on",StringComparison.Ordinal) || key.StartsWith("bind",StringComparison.Ordinal)
    };

    private static JsonObject Project(JsonObject document, string scope)
    {
        var result = new JsonObject();
        Visit(document,"$");
        return result;

        void Visit(JsonObject obj, string prefix)
        {
            foreach (var (key,value) in obj)
            {
                string path = prefix + "." + key;
                if (key is "elements" or "components" && value is JsonObject map)
                {
                    foreach (var (id,entry) in map)
                        if (entry is JsonObject element) Visit(element,path+"."+id);
                }
                else if (Protects(scope,key)) result[path] = value?.DeepClone();
                else if (key is "view" or "capsule" or "props" or "params" && value is JsonObject nested) Visit(nested,path);
                else if (value is JsonArray array)
                {
                    for (int i=0;i<array.Count;i++)
                        if (array[i] is JsonObject member) Visit(member,$"{path}[{i}]");
                }
                else if (scope=="behavior" && value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                    text.Contains("${",StringComparison.Ordinal)) result[path] = text;
            }
            if (scope=="behavior" && obj.Any(p=>p.Key.StartsWith("on",StringComparison.Ordinal)))
                result[prefix+".type"] = obj["type"]?.DeepClone();
        }
    }

    // Follow graph edges and shared definitions. Incoming positions prevent orphaning or moving a locked subtree.
    private static JsonObject Region(JsonObject document, string id)
    {
        var result = new JsonObject();
        if (document["elements"] is not JsonObject nodes || nodes[id] is null) return result;
        var links = new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var children = new Dictionary<string,List<string>>(StringComparer.Ordinal);
        foreach (var (key,entry) in nodes)
        {
            if (entry is not JsonObject element) continue;
            foreach (var (property,child) in element)
                if (Link(property)) Collect(key,property,child);
        }
        void Collect(string owner, string path, JsonNode? value)
        {
            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var target) && nodes.ContainsKey(target))
            {
                if (!links.TryGetValue(target,out var parents)) links[target] = parents = [];
                parents.Add(owner+"."+path);
                if (!children.TryGetValue(owner,out var refs)) children[owner] = refs = [];
                refs.Add(target);
            }
            if (value is JsonArray items)
                for (int i=0;i<items.Count;i++) Collect(owner,$"{path}[{i}]",items[i]);
            if (value is JsonObject obj)
                foreach (var (key,nested) in obj) Collect(owner,path+"."+key,nested);
        }
        var pending = new Stack<string>();
        pending.Push(id);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out string? key))
        {
            if (!visited.Add(key) || nodes[key] is not JsonObject node) continue;
            result["elements."+key] = node.DeepClone();
            if (node["component"]?.ToString() is { } name)
                result["components."+name] = document["components"]?[name]?.DeepClone();
            if (children.TryGetValue(key,out var descendants))
                foreach (string child in descendants) pending.Push(child);
        }
        result["root"] = document["root"]?.DeepClone();
        result["design"] = document["design"]?.DeepClone();
        if (links.TryGetValue(id,out var incoming)) result["parent"] = string.Join("|",incoming.Order(StringComparer.Ordinal));
        return result;
    }
}
