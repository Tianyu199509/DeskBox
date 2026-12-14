using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;

namespace DeskBox.Services;

/// <summary>Derive presentation-only alternatives from measured content, keeping the user's frame fixed.</summary>
internal static class WidgetAdaptiveLayout
{
    internal static IEnumerable<WidgetVisualPlanner.Proposal> Propose(string json,
        WidgetVisualPlanner.Reading reading, IReadOnlyList<WidgetVisualFinding> findings, string? focus, double height)
    {
        if (reading.Occupancy is <=0 or >=0.7 || JsonNode.Parse(json) is not JsonObject source ||
            source["root"]?.ToString() is not {Length:>0} id || focus is not null && focus!=id ||
            source["elements"]?[id] is not JsonObject container || container["type"]?.ToString() is not ("Stack" or "Grid") ||
            container["children"] is not JsonArray {Count:>0} children || container["verticalAlignment"] is not null ||
            container["height"] is not null || container["minHeight"] is not null) yield break;
        bool sparse = findings.Any(f=>f.Code=="unused_space") || reading.Occupancy<0.55;
        if (!sparse) yield break;

        // Native alignment recenters as the window grows, and the viewport can scroll at compact heights.
        foreach (string name in new[] { "balanced", "spotlight", "split" })
        {
            var draft = source.DeepClone().AsObject();
            var edits = new JsonObject();
            var nodes = draft["elements"]!.AsObject();
            var body = nodes[id]!.AsObject();
            body["verticalAlignment"] = "center";
            if (name == "split")
            {
                if (reading.Flow!=id || children.Count!=2 || body["collapseBelow"] is not null ||
                    body["direction"] is not null || body["orientation"] is not null) continue;
                body["orientation"]="horizontal";
                body["collapseBelow"]=420;
            }
            if (name=="spotlight")
            {
                if (reading.Flow==id && children.Count>1)
                {
                    string key = body["gap"] is not null ? "gap" : "spacing";
                    if (body[key] is null)
                    {
                        double spare = height * (1-reading.Occupancy);
                        body[key]=spare / (children.Count+1) > 32 ? "lg" : "md";
                    }
                }
                if (!reading.HasEmphasis && reading.Focal is { } label && nodes[label] is JsonObject text &&
                    text["type"]?.ToString()=="Text" && text["style"] is null && text["fontSize"] is null &&
                    (focus is null || focus==label))
                {
                    text["style"]=text["text"]?.ToString().Contains("${",StringComparison.Ordinal)==true ? "hero" : "title";
                    edits[label]=text.DeepClone();
                }
                if (!reading.HasPrimary && reading.Primary is { } command && nodes[command] is JsonObject button &&
                    button["type"]?.ToString()=="Button" && button["variant"] is null && (focus is null || focus==command))
                {
                    button["variant"]="accent";
                    edits[command]=button.DeepClone();
                }
            }
            // Center a compact group as a unit. Leave form controls, tables and grids at full width.
            if (focus is null && reading.Flow==id && children.Count<=4 && name!="split" &&
                children.All(child=>nodes[child!.ToString()] is JsonObject n &&
                    n["type"]?.ToString() is "Text" or "Badge" or "Button" or "Stack"))
            {
                foreach (var child in children)
                {
                    string key=child!.ToString();
                    var node=nodes[key]!.AsObject();
                    if (node["horizontalAlignment"] is not null || node["width"] is not null) continue;
                    if (node["type"]?.ToString()=="Stack" && node["children"] is JsonArray nested &&
                        !nested.All(part=>nodes[part!.ToString()]?["type"]?.ToString() is "Text" or "Badge" or "Button" or "Icon")) continue;
                    node["horizontalAlignment"]=name=="spotlight" && node["type"]?.ToString()=="Button" ? "stretch" : "center";
                    if (node["type"]?.ToString()=="Text" && node["textAlignment"] is null) node["textAlignment"]="center";
                    edits[key]=node.DeepClone();
                }
            }
            edits[id]=body.DeepClone();
            yield return new(name,draft.ToJsonString(),edits);
        }
    }
}
