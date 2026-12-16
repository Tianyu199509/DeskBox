using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Recompose a working graph without regenerating its actions or moving live data.</summary>
internal static class WidgetDesignOptions
{
    internal sealed record Option(string Kind,WidgetPreviewBundle Bundle);

    internal static bool Requested(string? prompt) => !string.IsNullOrWhiteSpace(prompt) &&
        new[]{"多套方案","几套方案","多种方案","几种方案","三个方案","三套方案","两套方案","不同布局","多个方案","多种布局",
            "不同方案","不同的设计","多个设计方向","几个设计方案","多版设计","不同的布局","不同的方案","几版","三种设计","三版","两版","3个方案","2个方案","design options","multiple layouts","layout alternatives","three designs","two designs"}
            .Any(s=>prompt.Contains(s,StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<Option> Generate(WidgetPreviewBundle source,string? brief)
    {
        var root=JsonNode.Parse(source.Manifest)!.AsObject();
        if (root["elements"] is not JsonObject elements || root["root"]?.ToString() is not { } body ||
            elements[body] is not JsonObject original) yield break;
        string token="variant_";
        while (source.Manifest.Contains(token,StringComparison.Ordinal)) token="x"+token;
        bool stack=original["type"]?.ToString()=="Stack" && original["children"] is JsonArray { Count:>=2 } &&
            original["orientation"]?.ToString()!="horizontal" && original["direction"]?.ToString()!="horizontal";
        var ids=stack ? original["children"]!.AsArray().Select(x=>x!.ToString()).ToArray() : [body];
        if (ids.Length>40 || ids.Any(id=>elements[id] is not JsonObject)) yield break;
        int split=Math.Clamp(Array.FindIndex(ids,id=>elements[id]!["type"]?.ToString() is "Button" or "Input" or "Toggle" or "List" or "Table"),1,Math.Max(1,ids.Length-1));
        if (split==1 && ids.Length>=4) split=ids.Length/2;
        foreach (string kind in new[]{"cards","columns","pages"})
        {
            if (!stack && kind=="pages") continue;
            var doc=root.DeepClone().AsObject();
            var nodes=doc["elements"]!.AsObject();
            string frame=token+"surface", left=token+"primary", right=token+"secondary";
            var leading=stack ? ids[..split] : [token+"summary"];
            var trailing=stack ? ids[split..] : ids;
            if (!stack) nodes[leading[0]]=new JsonObject { ["type"]="Text",["style"]="title",["wrapText"]=true,
                ["text"]=(root["description"]??root["name"])?.DeepClone()??" " };
            static JsonArray Children(IEnumerable<string> group)
            {
                var result=new JsonArray();
                foreach (string key in group) result.Add((JsonNode?)key);
                return result;
            }
            JsonObject Section(string[] group,bool first)
            {
                var section=new JsonObject { ["type"]="Stack",["spacing"]="sm",["children"]=Children(group) };
                if (kind=="pages")
                {
                    string? title=group.Select(id=>nodes[id]?["title"]?.ToString()??nodes[id]?["label"]?.ToString()??
                        nodes[id]?["text"]?.ToString()).FirstOrDefault(t=>t is {Length:>0 and <26} && !t.Contains("${",StringComparison.Ordinal));
                    section["title"]=title??(first?"01":"02");
                    section["value"]=first?left:right;
                }
                if (kind=="columns") section["column"]=first?0:1;
                return section;
            }
            nodes[left]=Section(leading,true);
            nodes[right]=Section(trailing,false);
            if (kind=="cards")
            {
                string card=token+"feature";
                nodes[card]=new JsonObject { ["type"]="Card",["tone"]="accent",["padding"]="md",["children"]=Children([left]) };
                nodes[frame]=new JsonObject { ["type"]="Stack",["spacing"]="md",["children"]=Children([card,right]) };
            }
            if (kind=="columns")
                nodes[frame]=new JsonObject { ["type"]="Grid",["columns"]="*,*",["collapseBelow"]=384,
                    ["columnSpacing"]=12,["rowSpacing"]=12,["children"]=Children([left,right]) };
            if (kind=="pages")
            {
                doc["state"]??=new JsonObject();
                doc["state"]![token+"tab"]=left;
                nodes[frame]=new JsonObject { ["type"]="Tabs",["bind"]="state."+token+"tab",["children"]=Children([left,right]) };
            }
            if (stack)
            {
                nodes[body]!["children"]=Children([frame]);
                if (kind!="pages" && ids.Length<=6 && nodes[body]!["verticalAlignment"] is null &&
                    ids.All(key=>nodes[key]?["type"]?.ToString() is "Text" or "Button" or "Badge" or "Icon" or "IconButton"))
                    nodes[body]!["verticalAlignment"]="center";
                foreach (var command in trailing)
                    if (nodes[command] is JsonObject button && button["type"]?.ToString()=="Button" &&
                        button["width"] is null && button["horizontalAlignment"] is null)
                        button["horizontalAlignment"]="stretch";
            }
            else doc["root"]=frame;
            string raw=doc.ToJsonString();
            if (WidgetEditConstraints.Check(brief,source.Manifest,source.Logic,raw,source.Logic)!=null) continue;
            var compiled=CustomWidgetCompilerPipeline.Compile(raw,source.Logic,source.Locales,runOnInitDryRun:false,normalizeDom:false,autoWireCapabilities:false);
            if (compiled.Manifest is null || compiled.HasHardErrors) continue;
            yield return new(kind,source with {Manifest=WidgetFeatureRequirements.Stamp(raw)});
        }
    }

    internal static IReadOnlyList<PreviewStep> VisitPages(CustomWidgetManifest manifest,IReadOnlyList<PreviewStep> sequence)
    {
        var tabs=manifest.EnumerateAllNodes().FirstOrDefault(n=>n.Type=="Tabs" && n.Children.Count==2 &&
            n.Id?.EndsWith("variant_surface",StringComparison.Ordinal)==true);
        if (tabs is null) return sequence;
        var first=tabs.Children[0];
        var second=tabs.Children[1];
        var controls=new Dictionary<string,string>(StringComparer.Ordinal);
        void Tag(CustomWidgetNodeSpec node,string page)
        {
            if (node.Id is { } id) controls[id]=page;
            foreach (var child in node.Children) Tag(child,page);
        }
        Tag(first,first.Id!);
        Tag(second,second.Id!);
        string active=first.Id!;
        bool visited=false;
        var verified=new List<PreviewStep>();
        void Select(string page)
        {
            if (active==page) return;
            active=page;
            visited=true;
            verified.Add(WidgetPreviewAcceptance.ToStep(new JsonObject{["op"]="select",["id"]=tabs.Id,["value"]=page}));
            verified.Add(WidgetPreviewAcceptance.ToStep(new JsonObject{["op"]="assert",["id"]=page,["visible"]=true}));
        }
        foreach (var action in sequence)
        {
            if (action.Id is { } id && controls.TryGetValue(id,out var page)) Select(page);
            verified.Add(action);
        }
        if (!visited) Select(second.Id!);
        return verified;
    }

    internal static bool Verified(JsonObject result)
    {
        bool Check(JsonObject view) => view["complete"]?.GetValue<bool>()==true && view["measured"]?.GetValue<bool>()==true &&
            view["failure"] is null && view["issues"] is JsonArray issues && !issues.Any(i=>i?["blocking"]?.GetValue<bool>()==true);
        return Check(result) && result["visualMatrix"] is JsonArray {Count:4} views && views.OfType<JsonObject>().All(Check);
    }

    internal static async Task<JsonObject> CompareAsync(WidgetPreviewBundle source,WidgetPreviewPlan plan,CancellationToken ct)
    {
        var trial=plan with {Designs=false,ReviewMatrix=true,Repair=false,Refine=false,AutoTest=true};
        var result=await WidgetPreviewRunner.RunAsync(source,trial,ct);
        var options=new JsonArray();
        result["designOptions"]=options;
        result["designRevision"]=source.Revision;
        if (result["complete"]?.GetValue<bool>()!=true || result["failure"] is not null) return result;
        foreach (var choice in Generate(source,plan.Brief))
        {
            var report=await WidgetPreviewRunner.RunAsync(choice.Bundle,trial with { Revision=null,VisitPages=choice.Kind=="pages" },ct);
            bool verified=Verified(report);
            var row=new JsonObject { ["kind"]=choice.Kind, ["verified"]=verified, ["status"]=report["status"]?.DeepClone(),
                ["failure"]=report["failure"]?.DeepClone(), ["assertions"]=report["assertions"]?.DeepClone(),
                ["visualReview"]=report["visualReview"]?.DeepClone(), ["issues"]=report["issues"]?.DeepClone() };
            if (verified) row["manifestJson"]=choice.Bundle.Manifest;
            options.Add((JsonNode)row);
        }
        return result;
    }
}
