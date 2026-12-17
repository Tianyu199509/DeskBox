using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

internal sealed partial class WidgetVisualEdit
{
    internal static readonly IReadOnlyDictionary<string,string[]> Sources=new Dictionary<string,string[]>(StringComparer.Ordinal)
    {
        ["clock"]=["fullTime","utcTime","localOffset","iso"],
        ["calendar"]=["today","monthTitle","weekday","lunarTitle","festival"],
        ["deviceState"]=["volume","volumeText","brightness","brightnessText","audioDeviceName"]
    };
    internal static readonly string[] Actions=["state.increment","state.set","state.toggle","collection.append","event.emit"];

    internal IEnumerable<string> Names(string section) => Document[section] is JsonObject map ?
        map.Select(x=>x.Key) : Enumerable.Empty<string>();

    private string FreeDataName(string section,string stem)
    {
        var names=Names(section).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string key=stem.Length>48?stem[..48]:stem;
        for (int i=1;;i++)
        {
            string candidate=i==1?key:key+i;
            if (!names.Contains(candidate)) return candidate;
        }
    }

    private JsonObject Section(string name)
    {
        Document[name]??=new JsonObject();
        return Document[name]!.AsObject();
    }

    private void EnsureState(string name,JsonNode? initial)
    {
        var state=Section("state");
        if (!state.ContainsKey(RequireName(name))) state[name]=initial?.DeepClone()??JsonValue.Create("");
    }
    private void EnsureCollection(string name)
    {
        var rows=Section("collections");
        if (!rows.ContainsKey(RequireName(name))) rows[name]=new JsonObject {["maxItems"]=200};
    }

    internal static JsonNode Scalar(string? text)
    {
        if (text is null) return JsonValue.Create("")!;
        if (bool.TryParse(text,out var b)) return JsonValue.Create(b)!;
        if (decimal.TryParse(text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out decimal n))
            return JsonValue.Create(n)!;
        return JsonValue.Create(text)!;
    }

    private static void RequireScalar(JsonNode? value)
    {
        if (value is not JsonValue || value.ToString().Length>512 || value.ToString().Contains("${",StringComparison.Ordinal))
            throw new ArgumentException("Expected a literal value.");
    }

    private static void Keys(JsonObject operation,params string[] allowed)
    {
        if (operation.Any(p=>p.Key!="op" && !allowed.Contains(p.Key,StringComparer.Ordinal)))
            throw new ArgumentException("Unexpected operation field.");
    }

    private void RequireDeclared(string section,string name)
    {
        if (Document[section] is not JsonObject map || !map.ContainsKey(RequireName(name)))
            throw new ArgumentException($"Undeclared {section} key.");
    }

    private static string Interpolate(string prefix,string expression,string suffix)
    {
        RequireScalar(prefix);
        RequireScalar(suffix);
        return prefix+"${"+expression+"}"+suffix;
    }

    private void Bind(JsonObject node,JsonObject op)
    {
        Keys(op,"id","kind","key","prefix","suffix","field");
        string kind=op["kind"]?.ToString()??"state";
        string key=RequireName(op["key"]?.ToString());
        string type=node["type"]!.ToString();
        string expression=kind+"."+key;
        if (kind=="collections")
        {
            RequireDeclared(kind,key);
            if(type=="Table") {node.Remove("items");node["collection"]=key;}
            else if(type is "List" or "ItemsGrid" or "ItemsWrap") node["items"]=key;
            else throw new ArgumentException("Collection needs a list or table.");
            if (op["field"] is {} field)
            {
                string name=RequireName(field.ToString());
                if (node["itemTemplate"] is not {} refId || Node(refId.ToString()) is not {} template ||
                    template["type"]?.ToString()!="Text") throw new ArgumentException("Expected a text item template.");
                template["text"]=Interpolate("","$item."+name,"");
            }
            return;
        }
        if (type is "Input" or "TextArea" or "Toggle" or "CheckBox" or "Slider" or "NumberBox" or "Select" or "Segmented")
        {
            if(kind!="state") throw new ArgumentException("Input needs a writable state binding.");
            RequireDeclared(kind,key);
            node["bind"]=expression;
            return;
        }
        if (type is not ("Text" or "Badge" or "Button" or "ProgressBar" or "ProgressRing" or "ProgressRow"))
            throw new ArgumentException("No compatible value slot.");
        if (kind is "state" or "computed") RequireDeclared(kind,key);
        else if (Sources.TryGetValue(kind,out string[]? fields) && fields.Contains(key))
        {
            Document["sources"]??=new JsonArray();
            var sources=Document["sources"]!.AsArray();
            if(!sources.Any(source=>source?["type"]?.ToString()==kind))
                sources.Add((JsonNode)new JsonObject {["type"]=kind,["intervalMs"]=kind switch {"clock"=>1000,"calendar"=>60000,_=>3000}});
            expression=(kind=="deviceState"?"$device":"$"+kind)+"."+key;
        }
        else throw new ArgumentException("Unknown data source or field.");
        if(type is "ProgressBar" or "ProgressRing" or "ProgressRow")
        {
            node.Remove("value");
            node["progress"]=Interpolate("",expression,"");
        }
        else node["text"]=Interpolate(op["prefix"]?.ToString()??"",expression,op["suffix"]?.ToString()??"");
    }

    private void SetAction(JsonObject node,JsonObject op)
    {
        Keys(op,"id","kind","key","value","field","from");
        if (node["type"]?.ToString() is not ("Button" or "IconButton")) throw new ArgumentException("Expected a button.");
        string kind=op["kind"]?.ToString()??"";
        if (!Actions.Contains(kind)) throw new ArgumentException("Unsupported local action.");
        string name=RequireName(op["key"]?.ToString());
        if (node["onClick"] is {} prior && (prior is not JsonObject entry ||
            !Actions.Contains(entry["type"]?.ToString()) || entry["then"]!=null || entry["guard"]!=null))
            throw new ArgumentException("Preserve the existing action chain.");
        var action=new JsonObject { ["type"]=kind };
        if (kind=="event.emit")
        {
            RequireDeclared("events",name);
            action["name"]=name;
        }
        else
        {
            if (kind!="state.toggle")
            {
                JsonNode? value=op["value"];
                if (op["from"] is {} from)
                {
                    RequireDeclared("state",from.ToString());
                    value=Interpolate("","state."+from,"");
                }
                else
                {
                    if (kind=="state.increment") value??=JsonValue.Create(1);
                    RequireScalar(value);
                    if (kind=="state.increment" && value!.GetValueKind()!=JsonValueKind.Number)
                        throw new ArgumentException("Increment must be numeric.");
                }
                if (kind=="collection.append")
                {
                    RequireDeclared("collections",name);
                    var parsed=CustomWidgetManifestParser.Parse(Document.ToJsonString()).Manifest;
                    if (parsed is null || !CustomWidgetTableValidation.CanWrite(parsed,name)) throw new ArgumentException("Read-only collection.");
                    action["collection"]=name;
                    action["item"]=new JsonObject { [RequireName(op["field"]?.ToString()??"text")]=value!.DeepClone() };
                }
                else action["value"]=value!.DeepClone();
            }
            if (kind!="collection.append")
            {
                RequireDeclared("state",name);
                action["key"]="state."+name;
            }
        }
        node["onClick"]=action;
    }

    internal string Execute(JsonObject op)
    {
        string? id=op["id"]?.GetValue<string>()?.TrimStart('#');
        string? parent=op["parent"]?.GetValue<string>()?.TrimStart('#');
        int? at=op["index"]?.GetValue<int>();
        string name=op["key"]?.ToString()??"";
        switch(op["op"]?.ToString())
        {
            case "add":
                Keys(op,"type","parent","index","id","text");
                return Add(parent??Root,op["type"]?.ToString()??"",id,at,op["text"]?.GetValue<string>());
            case "move":
                Keys(op,"id","parent","index");
                Move(id??"",parent??Root,at);return id!;
            case "copy":
                Keys(op,"id","newId");return Duplicate(id??"",op["newId"]?.ToString());
            case "remove":
                Keys(op,"id");return Remove(id??"");
            case "state":
                Keys(op,"key","value");
                RequireScalar(op["value"]);
                if (Section("state")[RequireName(name)] is JsonObject or JsonArray)
                    throw new ArgumentException("Cannot replace structured data with a scalar.");
                Section("state")[name]=op["value"]!.DeepClone();
                return Root;
            case "collection":
                Keys(op,"key");EnsureCollection(name);return Root;
            case "formula":
                Keys(op,"key","expression");
                string? formula=op["expression"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(formula)||formula.Length>512)throw new ArgumentException("Enter a formula.");
                Section("computed")[RequireName(name)]=formula;
                return Root;
            case "bind": Bind(Node(id??"")??throw new ArgumentException("Select a control."),op);return id!;
            case "action": SetAction(Node(id??"")??throw new ArgumentException("Select a button."),op);return id!;
            default: throw new ArgumentException("Unknown builder operation.");
        }
    }
}
