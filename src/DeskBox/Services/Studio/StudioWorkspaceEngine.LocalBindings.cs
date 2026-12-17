using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class StudioWorkspaceEngine
{
    // A list of flat entries is losslessly convertible if every key and every body
    // reference is present. Leave duplicate IDs, missing bodies and nested trees for
    // validation rather than dropping or merging any of their content.
    internal static bool NormalizeFlatPopovers(JsonObject root)
    {
        if (root["popovers"] is not JsonArray array || root["elements"] is not JsonObject elements)
            return false;
        var map = new JsonObject();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in array)
        {
            if (entry is not JsonObject popup ||
                popup["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) ||
                !WidgetComposition.Identifier(id) || !ids.Add(id) ||
                popup["root"] is not JsonValue rootValue || !rootValue.TryGetValue<string>(out var body) ||
                elements[body] is not JsonObject ||
                popup.Any(p => p.Key is "view" or "child" or "children" or "content")) return false;
            var value = popup.DeepClone().AsObject();
            value.Remove("id");
            map.Add(id, value);
        }
        root["popovers"] = map;
        return true;
    }

    // Applied to a newly authored graph only. Runtime loading, existing edits and imports
    // must keep literal strings and all original bindings unchanged.
    internal static bool NormalizeNewControlBindings(JsonObject root)
    {
        if (root["elements"] is not JsonObject nodes) return false;
        bool changed = false;
        foreach (var node in nodes.Select(p => p.Value).OfType<JsonObject>())
        {
            string? type = node["type"]?.ToString();
            // Preserve literal symbols and emoji. Resolve only unambiguous compound
            // semantic names. An unknown decorative icon must not displace a real label.
            static bool UnknownName(string raw) => raw.Length is >= 4 and <= 64 &&
                raw.All(c => char.IsAsciiLetter(c) || c is '-' or '_') &&
                !CustomWidgetSemanticIcons.TryResolve(raw, out _) &&
                !CustomWidgetTemplates.IsSegoeFluentGlyph(CustomWidgetManifestParser.NormalizeGlyph(raw));
            if (node["emptyState"] is JsonObject empty && empty["title"]?.ToString() is {Length: > 0} &&
                empty["icon"] is JsonValue icon && icon.TryGetValue<string>(out var name) && UnknownName(name))
            {
                empty.Remove("icon");
                changed = true;
            }
            if (type is "Icon" or "Button" or "IconButton" &&
                node["icon"] is JsonValue item && item.TryGetValue<string>(out var raw) && UnknownName(raw))
            {
                string[] words = raw.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 1 && words.All(w => CustomWidgetSemanticIcons.TryResolve(w, out _)) &&
                    words.Select(w => CustomWidgetManifestParser.NormalizeGlyph(w)).Distinct().Count() == 1)
                {
                    node["icon"] = words[0];
                    changed = true;
                }
                else if (type == "Button" && node["text"]?.ToString() is { Length: > 0 })
                {
                    node.Remove("icon");
                    changed = true;
                }
            }
            // A childless flow panel with a collection and an explicit template describes
            // a dynamic repeating layout. A static Wrap cannot instantiate a template.
            if (type == "Wrap" && (node["children"] is null or JsonArray { Count: 0 }) &&
                node["items"] is JsonValue source && source.TryGetValue<string>(out var items) &&
                !string.IsNullOrWhiteSpace(items) && node["itemTemplate"]?.ToString() is { Length: > 0 } id &&
                nodes[id] is JsonObject)
            {
                node["type"] = "ItemsWrap";
                changed = true;
                continue;
            }

            if (type is not ("Input" or "TextArea" or "NumberBox" or "Slider" or "Toggle" or
                "CheckBox" or "Select" or "Segmented" or "RadioGroup" or "SelectorBar") ||
                node["bind"] is not null || node["stateKey"] is not null ||
                node["value"] is not JsonValue literal || !literal.TryGetValue<string>(out var value) ||
                !value.StartsWith("state.", StringComparison.Ordinal) || root["state"] is not JsonObject state)
                continue;
            string key = value["state.".Length..];
            if (!WidgetComposition.Identifier(key) || !state.Any(p => p.Key == key && p.Value is JsonValue)) continue;
            node["bind"] = value;
            node.Remove("value");
            changed = true;
        }
        return changed;
    }

    // Recover only unambiguous local declarations. Never reinterpret a guarded action, scripted
    // handler, arbitrary state path, or a collection that already has a schema or external source.
    private static bool NormalizeScriptCallbacks(JsonObject root,JsonObject nodes,string script)
    {
        var recovered=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (id,child) in nodes)
        {
            if(child is not JsonObject node || node["type"]?.ToString() is not ("Button" or "IconButton") ||
                node["onClick"] is not JsonObject call || call["type"]?.ToString() is not (null or "script") ||
                call["script"]?.ToString()!="logic.js" || call["fn"] is not JsonValue fn ||
                !fn.TryGetValue<string>(out var name) || !WidgetComposition.Identifier(name) ||
                call.Any(p=>p.Key is not ("type" or "script" or "fn" or "arg" or "args"))) continue;
            // Only the local sidecar declared on this bundle. No new script, capabilities,
            // lifecycle invocation, or permission. The normal export and sandbox checks still run.
            call["type"]="script.run";
            call.Remove("script");
            recovered.Add(id);
        }
        if(recovered.Count==0)return false;
        // Some invalid generated grids duplicate a final primary button to fill the row.
        // Only coalesce the just-recovered pair. Preserve existing authored controls, references,
        // dynamic captions and any distinct argument or secondary behavior.
        foreach(var grid in nodes.Select(p=>p.Value).OfType<JsonObject>().Where(g=>g["type"]?.ToString()=="Grid").ToArray())
        {
            if(grid["children"] is not JsonArray {Count:>=6} children ||
               children[^2]?.ToString() is not {} first || children[^1]?.ToString() is not {} last ||
               first==last || !recovered.Contains(first) || !recovered.Contains(last) ||
               nodes[first] is not JsonObject left || nodes[last] is not JsonObject right ||
               left["type"]?.ToString()!="Button" || left["variant"]?.ToString()!="accent" ||
               left["text"]?.ToString() is not {Length:>0} caption || caption.Contains('$') ||
               left["columnSpan"]!=null || left["rowSpan"]!=null || left["row"]==null ||
               left["column"] is not JsonValue x || !x.TryGetValue<int>(out int index) ||
               right["column"] is not JsonValue y || !y.TryGetValue<int>(out int next) || next!=index+1 ||
               left["onClick"]?["arg"] is not JsonValue arg || arg.ToString().Contains('$') ||
               script.Contains(last,StringComparison.Ordinal))continue;
            var normalized=right.DeepClone().AsObject();
            normalized["column"]=index;
            if(!JsonNode.DeepEquals(normalized,left))continue;
            string idToken=last;
            // Include property names as well as string references. Only the definition and its
            // one parent link may mention this ID.
            if (root.ToJsonString().Split(idToken,4,StringSplitOptions.None).Length!=3) continue;
            left["columnSpan"]=2;
            children.RemoveAt(children.Count-1);
            nodes.Remove(last);
        }
        return true;
    }

    private static bool NormalizeLocalBindings(JsonObject root,JsonObject nodes)
    {
        bool changed = false;
        if (root["collections"] is JsonObject collections)
        {
            foreach (var entry in nodes.Select(p => p.Value).OfType<JsonObject>())
            {
                if (entry["type"]?.ToString() is not ("List" or "ItemsGrid" or "ItemsWrap" or "BarList")) continue;
                foreach (var key in new[] { "items", "itemsSource", "collection" })
                {
                    if (DeskBox.Models.CustomWidgetManifestParser.LiteralCollectionReference(
                            entry[key]?.ToString(), collections.ContainsKey) is not { } id) continue;
                    entry[key] = id;
                    changed = true;
                }
            }
        }
        if (root["script"] != null || root["sources"] is not (null or JsonArray {Count:0})) return changed;
        foreach(var (_,value) in nodes)
        {
            if(value is not JsonObject node) continue;
            // A spacing token is not a pixel width. Only adapt known tokens, using relative
            // weights so a narrow column can still fit the renderer's minimum content width.
            if(node["type"]?.ToString()=="Table" && node["columns"] is JsonArray columns)
                foreach(var column in columns.OfType<JsonObject>())
                {
                    string? adaptive=column["width"]?.ToString() switch
                    {
                        "xs" or "sm"=>"*", "md"=>"2*", "lg" or "xl"=>"3*", _=>null
                    };
                    if(adaptive is null)continue;
                    column["width"]=adaptive;
                    changed=true;
                }
            if(node["type"]?.ToString()=="Chart" && node["collection"] is JsonValue name &&
                name.TryGetValue<string>(out var key) && WidgetComposition.Identifier(key) &&
                node["seedItems"] is JsonArray {Count:>0 and <=100} seed &&
                seed.All(p=>p is JsonObject row && row.All(cell=>cell.Value is JsonValue)) &&
                root["collections"] is null or JsonObject && root["collections"]?[key] is null &&
                nodes.Count(p=>p.Value is JsonObject n && n["collection"]?.ToString()==key)==1)
            {
                root["collections"]??=new JsonObject();
                node.Remove("seedItems");
                root["collections"]![key]=new JsonObject { ["seedItems"]=seed };
                changed=true;
            }
            if(root["state"] is not JsonObject state)continue;
            if(node["type"]?.ToString() is "Button" or "IconButton" && node["onClick"] is JsonObject {Count:2} toggle &&
                !toggle.ContainsKey("type") && toggle["action"]?.ToString()=="state.toggle" &&
                toggle["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var stateKey) &&
                WidgetComposition.Identifier(stateKey) && state[stateKey] is JsonValue declared && declared.TryGetValue<bool>(out _))
            {
                toggle.Remove("action");
                toggle["type"]="state.toggle";
                changed=true;
            }
            if(node["type"]?.ToString() is "Input" or "TextArea" or "NumberBox" &&
                node["bind"] is null && node["onChange"] is JsonObject {Count:1} handler &&
                handler["setState"] is JsonObject {Count:1} map)
            {
                var field=map.First();
                if(state[field.Key] is JsonValue && WidgetComposition.Identifier(field.Key) &&
                    node["value"]?.ToString()=="${state."+field.Key+"}" && field.Value?.ToString() is "${event.value}" or "${$value}")
                {
                    node["bind"]="state."+field.Key;
                    node.Remove("onChange");
                    node.Remove("value");
                    changed=true;
                }
            }
            if(node["type"]?.ToString() is "Button" or "IconButton" &&
                node["onClick"] is JsonObject {Count:2} action && action["type"]?.ToString() is "SetState" or "state.set" or "setState" &&
                action["state"] is JsonObject {Count:>0 and <=16} values &&
                values.All(p=>WidgetComposition.Identifier(p.Key) && state[p.Key] is JsonValue && p.Value is JsonValue &&
                    !p.Value.ToString().Contains("${",StringComparison.Ordinal)))
            {
                var writes=new JsonArray();
                foreach(var (field,scalar) in values)
                    writes.Add((JsonNode)new JsonObject {["type"]="state.set",["key"]=field,["value"]=scalar!.DeepClone()});
                node["onClick"]=writes;
                changed=true;
            }
        }
        return changed;
    }
}
