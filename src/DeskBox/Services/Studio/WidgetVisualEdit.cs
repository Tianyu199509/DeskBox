using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>One editable copy of the authored graph. Never edit expanded instance children or runtime data.</summary>
internal sealed partial class WidgetVisualEdit
{
    internal static readonly IReadOnlyDictionary<string,string[]> Fields=new Dictionary<string,string[]>(StringComparer.Ordinal)
    {
        ["style"]=["body","bodyStrong","caption","subtitle","title","metric","hero","mono"],
        ["fontWeight"]=["normal","semibold","bold"],
        ["color"]=["default","secondary","muted","accent","success","warning","danger","indigo","rose","teal"],
        ["tone"]=["default","subtle","accent","clear","success","warning","danger"],
        ["variant"]=["standard","accent"],
        ["orientation"]=["vertical","horizontal"],
        ["horizontalAlignment"]=["stretch","left","center","right"],
        ["verticalAlignment"]=["stretch","top","center","bottom"],
        ["textAlignment"]=["left","center","right"],
        ["spacing"]=["none","xs","sm","md","lg","xl"],
        ["padding"]=["none","xs","sm","md","lg","xl"],
        ["margin"]=["none","xs","sm","md","lg","xl"]
    };

    internal static readonly IReadOnlyDictionary<string,string[]> Presets=new Dictionary<string,string[]>
    {
        ["reading"]=["comfortable","teal","default","soft","reduced","reading","system","solid"],
        ["focus"]=["standard","indigo","default","soft","expressive","display","prominent","tinted"],
        ["data"]=["compact","rose","default","system","system","numeric","compact","outline"]
    };
    internal static readonly string[] DesignKeys=["density","accent","surface","corners","motion","typography","icons","material"];
    internal WidgetPreviewBundle Source {get;}
    internal JsonObject Document {get;private set;}
    internal JsonObject Elements => Document["elements"]!.AsObject();
    internal string Root => Document["root"]!.ToString();
    internal JsonObject? Node(string id)=>Elements[id] as JsonObject;
    internal WidgetVisualEdit(WidgetPreviewBundle source)
    {
        Source=source;
        Document=StudioWorkspaceEngine.ParsePermissiveJsonNode(string.IsNullOrWhiteSpace(source.Logic)
            ? WidgetFeatureRequirements.NormalizePreviewMinimum(source.Manifest) : source.Manifest) as JsonObject ??
            throw new ArgumentException("Invalid widget manifest.");
        if (Document["elements"] is not JsonObject || Document["root"] is null || Node(Root) is null)
            throw new ArgumentException("Expected a flat element graph.");
    }

    internal static bool Supports(string type,string key) => key switch
    {
        "style" or "fontWeight" or "color" or "textAlignment" or "fontSize" or "wrapText"=>type=="Text",
        "orientation" or "spacing"=>type=="Stack",
        "tone"=>type is "Card" or "Badge",
        "variant"=>type=="Button",
        "padding"=>type is "Card" or "Stack" or "Grid" or "Wrap",
        "collapseBelow"=>type is "Stack" or "Grid",
        "text"=>type is "Text" or "Button" or "Badge" or "Toggle" or "CheckBox",
        "placeholder"=>type is "Input" or "TextArea",
        "icon"=>type is "Button" or "IconButton" or "Badge",
        "width" or "height" or "horizontalAlignment" or "verticalAlignment" or "margin"=>type!="Component",
        _=>false
    };

    internal static string ActualKey(JsonObject node,string key) => key switch
    {
        "text" when node["type"]?.ToString() is "Toggle" or "CheckBox" =>
            node["title"] is not null ? "title" : node["label"] is not null ? "label" :
            node["header"] is not null ? "header" : "text",
        "spacing" when node["spacing"] is null && node["gap"] is not null=>"gap",
        "orientation" when node["orientation"] is null && node["direction"] is not null=>"direction",
        _=>key
    };

    internal static bool Bound(JsonObject node,string key) =>
        node[ActualKey(node,key)]?.ToString().Contains("${",StringComparison.Ordinal)==true;

    internal void Set(string id,string key,JsonNode? value)
    {
        var node=Node(id)??throw new ArgumentException("Unknown source element.");
        if (!Supports(node["type"]?.ToString()??"",key) || Bound(node,key))
            throw new ArgumentException($"Property {key} is bound or unavailable.");
        string actual=ActualKey(node,key);
        if (value is null) {node.Remove(actual);return;}
        if (key is "text" or "icon" or "placeholder")
        {
            if (value.GetValueKind()!=JsonValueKind.String || value.ToString().Length>1024 ||
                value.ToString().Contains("${",StringComparison.Ordinal)) throw new ArgumentException("Expected literal text.");
        }
        else if (key=="wrapText")
        {
            if (value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Expected boolean.");
        }
        else if (key is "width" or "height" or "fontSize" or "collapseBelow")
        {
            if (value.GetValueKind()!=JsonValueKind.Number || !int.TryParse(value.ToString(),out int n) ||
                n<1 || n>1200 || key=="fontSize" && n is <10 or >96) throw new ArgumentException("Value outside the editor's range.");
        }
        else if (!Fields.TryGetValue(key,out var tokens)||!tokens.Contains(value.ToString(),StringComparer.Ordinal))
            throw new ArgumentException($"Unknown value for {key}.");
        node[actual]=value.DeepClone();
    }

    internal void Design(string key,string? value)
    {
        if (!CustomWidgetDesign.Choices.TryGetValue(key,out var choices) ||
            value is not null && !choices.Contains(value,StringComparer.Ordinal)) throw new ArgumentException("Unknown design token.");
        Document["design"]??=new JsonObject();
        if (value is null) Document["design"]!.AsObject().Remove(key);
        else Document["design"]![key]=value;
    }

    internal string? MatchingPreset()
    {
        if (Document["design"] is not JsonObject design) return null;
        foreach (var (name,tokens) in Presets)
            if (DesignKeys.Select((key,i)=>(design[key]?.ToString()??CustomWidgetDesign.Choices[key][0])==tokens[i]).All(s=>s))
                return name;
        return null;
    }

    internal void Preset(string name)
    {
        if (!Presets.TryGetValue(name,out var tokens)) throw new ArgumentException("Unknown preset.");
        for(int i=0;i<DesignKeys.Length;i++) Design(DesignKeys[i],tokens[i]);
    }

    internal string[] Children(string id) =>
        Node(id)?["children"] is JsonArray children ? children.Select(n=>n!.GetValue<string>()).ToArray() : [];

    internal void Reorder(string parent,IReadOnlyList<string> sequence)
    {
        string[] before=Children(parent);
        if (before.Length<2 || before.Length!=sequence.Count || before.Distinct(StringComparer.Ordinal).Count()!=before.Length ||
            !before.Order(StringComparer.Ordinal).SequenceEqual(sequence.Order(StringComparer.Ordinal)) ||
            Node(parent)?["type"]?.ToString() is not ("Stack" or "Grid" or "Card" or "Wrap" or "Tabs"))
            throw new ArgumentException("Order must be a permutation of the direct child IDs.");
        // Explicit Grid coordinates define slots. Preserve each slot, moving the content to the requested position.
        if (Node(parent)!["type"]!.ToString()=="Grid")
        {
            string[] keys=["row","column","rowSpan","columnSpan"];
            var cells=before.Select(id=>Node(id)!.DeepClone().AsObject()).ToArray();
            for(int i=0;i<before.Length;i++)
            foreach (string key in keys)
            {
                if (cells[i][key] is {} field) Node(sequence[i])![key]=field.DeepClone();
                else Node(sequence[i])!.Remove(key);
            }
        }
        var list=new JsonArray();
        foreach(string child in sequence) list.Add((JsonNode?)child);
        Node(parent)!["children"]=list;
    }

    internal void Restore(JsonObject snapshot) => Document=snapshot.DeepClone().AsObject();

    internal void Apply(JsonObject request)
    {
        var original=Document;
        Document=Document.DeepClone().AsObject();
        try { ApplyCore(request); }
        catch { Document=original; throw; }
    }

    private void ApplyCore(JsonObject request)
    {
        if (request.Any(p=>p.Key is not ("id" or "properties" or "design" or "preset" or "order" or "operations")))
            throw new ArgumentException("Unsupported editor option.");
        if (request["operations"] is {} batch)
        {
            if(batch is not JsonArray {Count:>=1 and <=24} operations) throw new ArgumentException("Expected 1–24 operations.");
            foreach(var op in operations) Execute(op as JsonObject??throw new ArgumentException("Expected an operation object."));
        }
        string id=request["id"]?.ToString().TrimStart('#')??Root;
        if (Node(id) is null) throw new ArgumentException("Unknown source element.");
        if (request["preset"] is {} preset) Preset(preset.ToString());
        if (request["design"] is {} design)
            foreach (var (key,value) in design.AsObject()) Design(key,value?.ToString());
        if (request["properties"] is {} fields)
            foreach (var (key,value) in fields.AsObject()) Set(id,key,value);
        if (request["order"] is {} order) Reorder(id,order.AsArray().Select(n=>n!.GetValue<string>()).ToArray());
    }

    internal WidgetPreviewBundle Build(string? brief, CustomWidgetLocaleCatalog? locales = null)
    {
        string manifest=Document.ToJsonString();
        if (WidgetEditConstraints.Check(brief,Source.Manifest,Source.Logic,manifest,Source.Logic) is {} reason)
            throw new InvalidOperationException(reason);
        return WidgetRemix.Validate(Source with { Manifest=manifest, Locales=locales ?? Source.Locales });
    }

    internal JsonObject Changes()
    {
        var original=StudioWorkspaceEngine.ParsePermissiveJsonNode(Source.Manifest)!.AsObject();
        var result=new JsonObject();
        var nodes=new JsonObject();
        var removed=new JsonArray();
        foreach(var (id,_) in original["elements"]!.AsObject())
            if (!Elements.ContainsKey(id)) removed.Add((JsonNode?)id);
        if (removed.Count>0) result["removeElements"]=removed;
        foreach (var (id,n) in Elements)
        {
            if (JsonNode.DeepEquals(original["elements"]![id],n)) continue;
            var patch=n!.DeepClone().AsObject();
            if (original["elements"]![id] is JsonObject old)
                foreach (var (key,_) in old) if (!patch.ContainsKey(key)) patch[key]=null;
            nodes[id]=patch;
        }
        if (nodes.Count>0) result["upsertElements"]=nodes;
        var root=new JsonObject();
        foreach(string key in new[]{"design","root","state","collections","computed","sources"})
            if (!JsonNode.DeepEquals(original[key],Document[key])) root[key]=Document[key]?.DeepClone();
        if (root.Count>0) result["patchRoot"]=root;
        return result;
    }
}
