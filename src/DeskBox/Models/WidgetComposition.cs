using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Models;

internal sealed record WidgetComponentOrigin(string InstanceId, string Definition, string Part);

/// <summary>
/// Compile reusable definitions into the same graph used by rendering, trust checks and action validation.
/// The editable document is never rewritten. Instantiation cannot introduce arbitrary scripts or root properties.
/// </summary>
internal sealed partial class WidgetComposition
{
    private readonly Dictionary<string,WidgetComponentOrigin> _origins = new(StringComparer.Ordinal);
    private const int MaxNodes = 512;
    private const int MaxActions = 512;
    private const int MaxDepth = 12;
    private const int MaxExpandedChars = 2_000_000;
    private int _nodes;
    private int _actions;
    private int _characters;
    private readonly JsonObject _output = new();
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly JsonObject _components;
    private readonly JsonObject _events;
    private readonly JsonObject _state;
    private readonly HashSet<string> _componentStack = new(StringComparer.Ordinal);
    private readonly HashSet<string> _eventStack = new(StringComparer.Ordinal);

    private sealed class Invalid(string path, string message) : Exception(message)
    {
        public string Path { get; } = path;
    }

    private WidgetComposition(JsonObject source)
    {
        _components = Map(source, "components", "$");
        _events = Map(source, "events", "$");
        _state = Map(source, "state", "$");
    }

    internal static bool TryExpand(JsonElement source, List<CustomWidgetValidationDiagnostic> diagnostics, out JsonDocument? expanded,
        out IReadOnlyDictionary<string,WidgetComponentOrigin>? origins)
    {
        expanded = null;
        origins = null;
        if (!source.TryGetProperty("components", out _) && !source.TryGetProperty("events", out _)) return true;
        try
        {
            var graph = JsonNode.Parse(source.GetRawText(), documentOptions:new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();
            var expander = new WidgetComposition(graph);
            expander.Compile(graph);
            origins = expander._origins;
            expanded = JsonDocument.Parse(graph.ToJsonString());
            return true;
        }
        catch (Invalid error)
        {
            diagnostics.Add(new(error.Path,error.Message,true,"composition.invalid"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            diagnostics.Add(new("$.elements","Invalid component or event structure: " + ex.Message,true,"composition.invalid"));
        }
        return false;
    }

    private static JsonObject Map(JsonObject obj, string key, string path)
    {
        if (!obj.ContainsKey(key)) return new();
        return obj[key] as JsonObject ?? throw new Invalid(path + "." + key,"Expected an object.");
    }

    private static string? String(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    internal static bool Identifier(string? name) => !string.IsNullOrEmpty(name) && name.Length <= 80 &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private void Compile(JsonObject graph)
    {
        if (graph["elements"] is not JsonObject elements) throw new Invalid("$.elements","Components require a flat elements map.");
        foreach (var (key,definition) in _components)
        {
            if (!Identifier(key) || definition is not JsonObject def || def["elements"] is not JsonObject locals ||
                String(def["root"]) is not { } root || !locals.ContainsKey(root))
                throw new Invalid("$.components." + key,"Each component needs an identifier, root ID and local elements.");
            foreach (var (prop,_) in def)
                if (prop is not ("root" or "elements" or "params" or "state"))
                    throw new Invalid("$.components." + key + "." + prop,"Only root, elements, params and state belong in a definition.");
        }
        foreach (var (name,body) in _events)
            if (!Identifier(name) || body is not JsonArray { Count: > 0 })
                throw new Invalid("$.events." + name,"Use a named, nonempty action array.");
        foreach (var (id,raw) in elements)
        {
            if (raw is not JsonObject obj) throw new Invalid("$.elements."+id,"Expected a node object.");
            Add(id, obj, "$.elements."+id);
        }
        graph["elements"] = _output;
        if (graph["state"] is null && _state.Count > 0) graph["state"] = _state;
        graph.Remove("components");
        graph.Remove("events");
        if (_events.Count == 0 && !graph.ToJsonString().Contains("event.emit",StringComparison.Ordinal)) return;
        foreach (var (id,element) in _output)
            if (element is JsonObject item) ExpandHandlers(item,"$.elements."+id,0);
        foreach (var section in new[] { "popovers", "onDrop", "capsule" })
            if (graph[section] is JsonObject map) ExpandHandlers(map, "$." + section, 0);
    }

    private void Add(string id, JsonObject node, string path, string? instance = null)
    {
        if (++_nodes > MaxNodes || id.Length > 192) throw new Invalid(path,"Component expansion exceeds the 512 node or 192 character ID limit.");
        if (String(node["type"]) != "Component")
        {
            if (!_ids.Add(id)) throw new Invalid(path,"Duplicate expanded ID: " + id);
            var native = node.Parent is null ? node : (JsonObject)node.DeepClone();
            Charge(native, path);
            _output[id] = native;
            return;
        }

        string name = String(node["component"]) ?? "";
        if (_components[name] is not JsonObject definition)
            throw new Invalid(path+".component",$"Unknown component '{name}'. Declare it under components.");
        if (_componentStack.Count >= MaxDepth || !_componentStack.Add(name))
            throw new Invalid(path,$"Recursive or excessively nested component '{name}'.");
        var parameters = Map(definition,"params","$.components."+name);
        var supplied = Map(node,"props",path);
        var properties = new Dictionary<string,JsonNode>(StringComparer.Ordinal);
        foreach (var (key,_) in supplied)
            if (!parameters.ContainsKey(key)) throw new Invalid(path+".props."+key,$"Unknown property for {name}.");
        foreach (var (key,fallback) in parameters)
        {
            if (!Identifier(key)) throw new Invalid("$.components."+name+".params","Invalid parameter name.");
            var value = supplied.ContainsKey(key) ? supplied[key] : fallback;
            if (value is not JsonValue || (String(value)?.Length ?? 0) > 4096)
                throw new Invalid(path+".props."+key,"Supply a scalar value for this parameter.");
            properties.Add(key,value);
        }
        var locals = Map(definition,"state","$.components."+name);
        Charge(locals,path+".state");
        foreach (var (key,initial) in locals)
        {
            string scoped = id+"__"+key;
            if (!Identifier(key) || !_state.TryAdd(scoped,initial?.DeepClone()))
                throw new Invalid(path+".state."+key,"Invalid local state name or collision with root state.");
        }

        var template = (JsonObject)definition["elements"]!;
        string root = String(definition["root"])!;
        string ResolveId(string child)
        {
            if (!template.ContainsKey(child)) throw new Invalid(path,"Component child must reference a local ID: " + child);
            return child == root ? id : id+"__"+child;
        }
        foreach (var (local,raw) in template)
        {
            if (!Identifier(local) || raw is not JsonObject source) throw new Invalid(path,"Invalid component element: " + local);
            if (source["id"] is not null && String(source["id"]) != local)
                throw new Invalid(path,"Component element ID must match its key.");
            var copy = (JsonObject)source.DeepClone();
            copy.Remove("id");
            foreach (string key in new[] { "children","hoverActions" })
                if (copy[key] is JsonArray array)
                    for (int i = 0; i < array.Count; i++) array[i] = ResolveId(String(array[i]) ?? "");
            foreach (string key in new[] { "itemTemplate","pane","actionButton" })
                if (String(copy[key]) is { } reference) copy[key] = ResolveId(reference);
            Substitute(copy, properties, locals, id, path);
            if (local == root)
            {
                foreach (var (key,value) in node)
                {
                    if (key is "type" or "component" or "props" or "id") continue;
                    if (key is not ("row" or "col" or "column" or "rowSpan" or "columnSpan" or "flex" or "when"
                        or "visible" or "width" or "height" or "minWidth" or "minHeight" or "maxWidth" or "maxHeight"
                        or "horizontalAlignment" or "verticalAlignment" or "margin" or "onClick" or "onChange" or "onSubmit"))
                        throw new Invalid(path+"."+key,"Pass component content and styling through declared props.");
                    copy[key] = value?.DeepClone();
                }
            }
            string generated = ResolveId(local);
            _origins[generated] = new(instance ?? id,name,local);
            Add(generated,copy,path+"."+local,instance ?? id);
        }
        _componentStack.Remove(name);
    }

    [GeneratedRegex(@"\$\{\$props\.([a-zA-Z_][a-zA-Z0-9_]*)\}|\$local\.([a-zA-Z_][a-zA-Z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex SlotPattern();

    private void Substitute(JsonNode node, Dictionary<string,JsonNode> props, JsonObject locals, string id, string path)
    {
        JsonNode? ConvertValue(JsonNode? raw)
        {
            if (raw is JsonObject or JsonArray) { Substitute(raw,props,locals,id,path); return raw; }
            if (String(raw) is not { } text || !text.Contains('$')) return raw;
            var matches = SlotPattern().Matches(text);
            if (matches.Count == 0) return raw;
            if (matches.Count > 64) throw new Invalid(path,"Too many placeholders in one value.");
            if (matches.Count == 1 && matches[0].Length == text.Length && matches[0].Groups[1].Success &&
                props.TryGetValue(matches[0].Groups[1].Value, out var scalar)) return scalar.DeepClone();
            long length = text.Length;
            foreach (Match match in matches)
            {
                if (match.Groups[1].Success && props.TryGetValue(match.Groups[1].Value, out var value))
                    length += value.ToString().Length;
                else length += id.Length;
            }
            if (length > 16384) throw new Invalid(path,"Expanded property too large.");
            string replaced = SlotPattern().Replace(text, m =>
            {
                if (m.Groups[1].Success)
                {
                    string key = m.Groups[1].Value;
                    return props.TryGetValue(key,out var value) ? value.ToString() :
                        throw new Invalid(path,"Undeclared prop: " + key);
                }
                string state = m.Groups[2].Value;
                if (!locals.ContainsKey(state)) throw new Invalid(path,"Undeclared local state: " + state);
                return "state." + id + "__" + state;
            });
            if (replaced.Length > 16384) throw new Invalid(path,"Expanded property too large.");
            return JsonValue.Create(replaced);
        }
        if (node is JsonObject map)
        {
            foreach (string key in map.Select(p=>p.Key).ToArray())
            {
                var value = ConvertValue(map[key]);
                if (!ReferenceEquals(value,map[key])) map[key] = value;
            }
        }
        else if (node is JsonArray items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var value = ConvertValue(items[i]);
                if (!ReferenceEquals(value,items[i])) items[i] = value;
            }
        }
    }

    private void ExpandHandlers(JsonObject map, string path, int depth)
    {
        if (depth > 64) throw new Invalid(path,"Too many nested action branches.");
        foreach (var (key,value) in map.ToArray())
        {
            string target = path+"."+key;
            if (key is "onClick" or "onChange" or "onSubmit" or "onDrop" or "onRowClick" or "onItemClick"
                or "onReorder" or "onInlineCommit" or "onPointerDown" or "onPointerMove" or "onPointerUp"
                or "onComplete" or "onProgress" or "onError" or "actions" or "action" or "then")
            {
                if (value is JsonObject or JsonArray) map[key] = ExpandActions(value,target,depth+1);
            }
            else if (key is "fields" or "args" or "body" or "headers" or "payload" or "value") continue;
            else if (value is JsonObject child) ExpandHandlers(child,target,depth+1);
            else if (value is JsonArray list)
                foreach (var item in list.OfType<JsonObject>()) ExpandHandlers(item,target,depth+1);
        }
    }

    private JsonArray ExpandActions(JsonNode node, string path, int depth)
    {
        if (depth > 64) throw new Invalid(path,"Too many nested actions.");
        var result = new JsonArray();
        void Append(JsonNode? item)
        {
            if (++_actions > MaxActions) throw new Invalid(path,"Expanded action budget exceeded.");
            if (item is not JsonObject action || String(action["type"]) != "event.emit")
            {
                var clone = item?.DeepClone();
                if (clone is JsonObject nested) ExpandHandlers(nested,path,depth+1);
                Charge(clone,path);
                result.Add(clone);
                return;
            }
            if (action.Any(p => p.Key is not ("type" or "name")))
                throw new Invalid(path,"event.emit takes name only. Put guards on the event actions.");
            string name = String(action["name"]) ?? "";
            if (_events[name] is not JsonArray handlers) throw new Invalid(path,"Unknown event: " + name);
            if (_eventStack.Count >= MaxDepth || !_eventStack.Add(name)) throw new Invalid(path,"Recursive event: " + name);
            foreach (var handler in handlers) Append(handler);
            _eventStack.Remove(name);
        }
        if (node is JsonArray array) { foreach (var item in array) Append(item); }
        else Append(node);
        return result;
    }

    private void Charge(JsonNode? node,string path)
    {
        _characters += node?.ToJsonString().Length ?? 0;
        if (_characters > MaxExpandedChars) throw new Invalid(path,"Expanded manifest exceeds its size budget.");
    }
}
