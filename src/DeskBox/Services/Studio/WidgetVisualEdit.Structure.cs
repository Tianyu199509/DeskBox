using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>All structural operations target authored IDs. Repeated rows and component parts stay in their own scope.</summary>
internal sealed partial class WidgetVisualEdit
{
    internal static readonly string[] Palette=["Stack","Grid","Card","Text","Badge","Divider","Button",
        "Input","Toggle","NumberBox","Slider","ProgressBar","List","Table"];
    internal sealed record Layer(string Id,string Type,int Depth,string? Parent,bool CanMove);
    internal static bool IsContainer(JsonObject? node)=>node?["type"]?.ToString() is "Stack" or "Card" or "Grid" or "Wrap";

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,55}$",RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    internal static string RequireName(string? key) => key is not null && Identifier().IsMatch(key) &&
        !key.EndsWith('\n') ? key : throw new ArgumentException("Use a short identifier starting with a letter or underscore.");

    internal static WidgetPreviewBundle Blank(string name)
    {
        var document=new JsonObject
        {
            ["schemaVersion"]=1,["id"]="custom.canvas-"+Guid.NewGuid().ToString("N")[..8],["name"]=name,
            ["defaultSize"]=new JsonObject { ["width"]=360,["height"]=360 },
            ["root"]="body",["elements"]=new JsonObject { ["body"]=new JsonObject
                { ["type"]="Stack",["padding"]="md",["spacing"]="sm",["children"]=new JsonArray() } }
        };
        return new(document.ToJsonString(),null,null);
    }

    internal IEnumerable<Layer> Layers()
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var pending=new Stack<(string Id,int Depth,string? Parent,bool Direct)>();
        pending.Push((Root,0,null,false));
        while(pending.TryPop(out var item))
        {
            if (!seen.Add(item.Id) || Node(item.Id) is not {} node) continue;
            yield return new(item.Id,node["type"]?.ToString()??"",item.Depth,item.Parent,
                item.Direct && item.Parent is not null && IsContainer(Node(item.Parent)));
            foreach (var (key,_,child) in StudioElementGraph.EnumerateDirectRefs(node).Reverse())
                if (StudioElementGraph.StrictReferenceKeys.Contains(key)) pending.Push((child,item.Depth+1,item.Id,key=="children"));
        }
    }

    private HashSet<string> Branch(string id)
    {
        var result=new HashSet<string>(StringComparer.Ordinal);
        var pending=new Stack<string>();
        pending.Push(id);
        while (pending.TryPop(out var child))
        {
            if (!result.Add(child) || Node(child) is not {} node) continue;
            foreach (var (key,_,nested) in StudioElementGraph.EnumerateDirectRefs(node))
                if (StudioElementGraph.StrictReferenceKeys.Contains(key)) pending.Push(nested);
        }
        return result;
    }

    private string FreeId(string stem,IEnumerable<string>? extra=null)
    {
        var reserved=Elements.Select(p=>p.Key).Concat(extra??[]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name=stem.Length>46 ? stem[..46] : stem;
        for(int i=1;;i++)
        {
            var candidate=i==1 ? name : name+i;
            if (!reserved.Contains(candidate)) return candidate;
        }
    }

    private JsonArray Slots(string id)
    {
        if (Node(id) is not {} node || !IsContainer(node)) throw new ArgumentException("Select a Stack, Grid, Card or Wrap.");
        node["children"]??=new JsonArray();
        return node["children"]!.AsArray();
    }

    private (string Parent,int Index) Location(string id)
    {
        if (id==Root || Node(id) is null) throw new ArgumentException("Cannot move the root.");
        var edges=Elements.SelectMany(pair=>StudioElementGraph.EnumerateDirectRefs(pair.Value!.AsObject())
            .Where(link=>link.Id==id && StudioElementGraph.StrictReferenceKeys.Contains(link.Key))
            .Select(link=>(Parent:pair.Key,link.Key,link.Index))).ToArray();
        if (edges.Length!=1 || edges[0].Key!="children" || edges[0].Index<0 || !IsContainer(Node(edges[0].Parent)))
            throw new ArgumentException("Select an unshared child in a movable container.");
        var edge=edges[0];
        if (Slots(edge.Parent)[edge.Index]?.ToString()!=id) throw new ArgumentException("Unsupported nested reference.");
        return (edge.Parent,edge.Index);
    }

    internal (string? Parent, int Index, int Count) SiblingPosition(string id)
    {
        string? parent = Layers().FirstOrDefault(item => item.Id == id)?.Parent;
        if (parent is null || (!IsContainer(Node(parent)) && Node(parent)?["type"]?.ToString() != "Tabs") ||
            Node(parent)?["children"] is not JsonArray siblings ||
            siblings.Any(child => child is not JsonValue v || !v.TryGetValue<string>(out _))) return (null, -1, 0);
        int index = Array.IndexOf(Children(parent), id);
        return index < 0 ? (null, -1, 0) : (parent, index, siblings.Count);
    }

    internal string MoveSibling(string id, int offset)
    {
        var (parent, index, count) = SiblingPosition(id);
        int target = index + offset;
        if (parent is null || offset is not (-1 or 1) || target < 0 || target >= count)
            throw new ArgumentException("Cannot move beyond the first or last sibling.");
        var ordered = Children(parent);
        (ordered[index], ordered[target]) = (ordered[target], ordered[index]);
        Reorder(parent, ordered);
        return id;
    }

    internal string ContainerFor(string selected)
    {
        if (IsContainer(Node(selected))) return selected;
        var layer=Layers().FirstOrDefault(x=>x.Id==selected);
        if (layer?.Parent is {} parent && IsContainer(Node(parent))) return parent;
        if (IsContainer(Node(Root))) return Root;
        var wrapper=FreeId("body");
        Elements[wrapper]=new JsonObject { ["type"]="Stack",["spacing"]="sm",["children"]=new JsonArray(Root) };
        Document["root"]=wrapper;
        return wrapper;
    }

    private static int Position(int? index,int count) => index is null ? count :
        index>=0 && index<=count ? index.Value : throw new ArgumentException("Destination index is out of bounds.");

    internal string Add(string parent,string type,string? requested=null,int? index=null,string? text=null)
    {
        if (Elements.Count>=500 || !Palette.Contains(type)) throw new ArgumentException("Unsupported component or node limit.");
        if (text?.Contains("${",StringComparison.Ordinal)==true || text?.Length>240) throw new ArgumentException("Use plain text.");
        string id=requested is null ? FreeId(char.ToLowerInvariant(type[0])+type[1..]) : RequireName(requested);
        if (Elements.Any(p=>p.Key.Equals(id,StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Duplicate element ID.");
        var slots=Slots(parent);
        int at=Position(index,slots.Count);
        var node=new JsonObject {["type"]=type};
        Elements[id]=node;
        switch (type)
        {
            case "Stack": case "Grid": case "Card":
                node["children"]=new JsonArray();
                node["spacing"]="sm";
                if(type=="Grid"){node["columns"]="*,*";node["collapseBelow"]=340;}
                if(type=="Card")node["padding"]="md";
                break;
            case "Text": case "Badge": case "Button":
                node["text"]=text??type;
                if(type=="Text")node["wrapText"]=true;
                break;
            case "Input": case "NumberBox": case "Toggle": case "Slider":
                string key=FreeDataName("state",id);
                EnsureState(key,type switch { "Toggle" => JsonValue.Create(false), "Input" => JsonValue.Create(""), _=>JsonValue.Create(0) });
                node["bind"]="state."+key;
                if (type=="Toggle") node["label"]=text??type;
                if (type=="Input") node["placeholder"]=text??type;
                break;
            case "ProgressBar": node["progress"]=50;node["max"]=100;break;
            case "List": case "Table":
                string collection=FreeDataName("collections",id+"Rows");
                EnsureCollection(collection);
                if(type=="List")
                {
                    var label=FreeId(id+"Label");
                    node["items"]=collection;
                    node["itemTemplate"]=label;
                    Elements[label]=new JsonObject { ["type"]="Text",["text"]="${$item.text}",["wrapText"]=true };
                }
                else
                {
                    node["collection"]=collection;
                    node["allowAdd"]=true;
                    node["columns"]=new JsonArray(new JsonObject {["key"]="text",["header"]=text??"Text",["editable"]=true});
                    node["pageSize"]=5;
                }
                break;
        }
        slots.Insert(at,id);
        PlaceInCell(parent,id);
        return id;
    }

    private void PlaceInCell(string parent,string id)
    {
        var node=Node(id)!;
        foreach (string key in new[]{"row","column","rowSpan","columnSpan"}) node.Remove(key);
        var box=Node(parent)!;
        if (box["type"]?.ToString()!="Grid") return;
        int columns=Math.Max(1,(box["columns"]?.ToString()??"*").Split(',').Length);
        var used=new HashSet<(int,int)>();
        int Number(JsonObject n,string key,int defaultValue)=>int.TryParse(n[key]?.ToString(),out int v)?Math.Clamp(v,0,128):defaultValue;
        foreach (var other in Children(parent).Where(x=>x!=id))
        {
            if (Node(other) is not {} sibling) continue;
            int row=Number(sibling,"row",0),column=Number(sibling,"column",0);
            for(int r=row;r<row+Number(sibling,"rowSpan",1);r++)
                for(int c=column;c<column+Number(sibling,"columnSpan",1);c++) used.Add((r,c));
        }
        int slot=0;
        while(used.Contains((slot/columns,slot%columns)))slot++;
        node["column"]=slot%columns;
        node["row"]=slot/columns;
        int rows=(box["rows"]?.ToString()??"Auto").Split(',').Length;
        if(slot/columns>=rows)
            box["rows"]=(box["rows"]?.ToString()??"Auto")+string.Concat(Enumerable.Repeat(",Auto",slot/columns+1-rows));
    }

    internal void Move(string id,string parent,int? index=null)
    {
        var (old,from)=Location(id);
        if (Branch(id).Contains(parent)) throw new ArgumentException("Containers cannot contain themselves.");
        var destination=Slots(parent);
        if (old==parent)
        {
            var items=Children(parent).ToList();
            items.RemoveAt(from);
            items.Insert(Position(index,items.Count),id);
            Reorder(parent,items);
            return;
        }
        int at=Position(index,destination.Count);
        Slots(old).RemoveAt(from);
        destination.Insert(at,id);
        PlaceInCell(parent,id);
    }

    internal string Duplicate(string id,string? requested=null)
    {
        var (parent,index)=Location(id);
        var branch=Branch(id);
        if (Elements.Count+branch.Count>500) throw new ArgumentException("Node limit.");
        var remap=new Dictionary<string,string>(StringComparer.Ordinal);
        if (requested is not null)
        {
            RequireName(requested);
            if (Elements.Any(p=>p.Key.Equals(requested,StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Duplicate ID.");
            remap[id]=requested;
        }
        foreach (var key in branch)
            if (!remap.ContainsKey(key)) remap[key]=FreeId(key+"Copy",remap.Values);
        foreach (var (key,replacement) in remap)
        {
            var clone=Node(key)!.DeepClone().AsObject();
            foreach (string field in StudioElementGraph.StrictReferenceKeys)
            {
                if (clone[field] is JsonArray children)
                {
                    for(int i=0;i<children.Count;i++)
                        if (children[i] is JsonValue v && remap.TryGetValue(v.ToString(),out string? copy)) children[i]=copy;
                }
                else if (clone[field] is JsonValue single && remap.TryGetValue(single.ToString(),out string? copy)) clone[field]=copy;
            }
            Elements[replacement]=clone;
        }
        Slots(parent).Insert(index+1,remap[id]);
        PlaceInCell(parent,remap[id]);
        return remap[id];
    }

    internal string Remove(string id)
    {
        var (parent,index)=Location(id);
        var branch=Branch(id);
        Slots(parent).RemoveAt(index);
        // Keep shared templates and popover roots that are still reachable elsewhere.
        var live=StudioElementGraph.Build(Document).Reachable;
        foreach (string orphan in branch.Where(x=>!live.Contains(x))) Elements.Remove(orphan);
        return parent;
    }
}
