using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class StudioWorkspaceEngine
{
    // Recover only unambiguous local declarations. Never reinterpret a guarded action, scripted
    // handler, arbitrary state path, or a collection that already has a schema or external source.
    private static bool NormalizeLocalBindings(JsonObject root,JsonObject nodes)
    {
        if(root["script"]!=null || root["sources"] is not (null or JsonArray {Count:0})) return false;
        bool changed=false;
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
