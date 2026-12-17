using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Generate a brief before authoring and bounded, property-only alternatives after layout.</summary>
internal static class WidgetVisualPlanner
{
    internal const string SurfaceHint = "Make the purpose legible at a glance. Choose composition, proportion, visual rhythm and color to express this particular request. Keep controls reachable, edges aligned and contrast readable in light and dark. Fit the content instead of padding out an empty frame. Respect explicit sizes and style.";

    internal sealed record Proposal(string Name, string Manifest, JsonObject Nodes, JsonObject? RootPatch = null);

    internal static Proposal? MatchReference(string raw, WidgetReferenceProfile profile, Reading reading, string? focus, bool adjacent = false)
    {
        if (!profile.HasSignal || JsonNode.Parse(raw) is not JsonObject root || root["elements"] is not JsonObject elements)
            return null;

        var changes = new JsonObject();
        JsonObject? rootPatch = null;
        if (focus is null && profile.Accent != "system" && (root["design"] is null or JsonObject))
        {
            if (root["design"] is not JsonObject) root["design"] = new JsonObject();
            if (root["design"]!["accent"]?.ToString() != profile.Accent)
            {
                root["design"]!["accent"] = profile.Accent;
                rootPatch = new JsonObject { ["design"] = new JsonObject { ["accent"] = profile.Accent } };
            }
        }
        void Change(string? id, string key, string value)
        {
            if (id is null || (focus is not null && id != focus) || elements[id] is not JsonObject node ||
                node["type"]?.ToString() == "Component" || node[key]?.ToString() == value ||
                node[key]?.ToString().Contains("${",StringComparison.Ordinal) == true) return;
            node[key] = value;
            changes[id] = node.DeepClone();
        }
        if (profile.Bands.Count > 1)
        {
            // Ink bounds differ from the element bounds. Replay a neighboring spacing token too.
            static string Neighbor(string token) => token switch
            {
                "xs" => "sm", "sm" => "md", "md" => "lg", "lg" => "xl", _ => "lg"
            };
            Change(reading.Flow,"spacing",adjacent ? Neighbor(profile.Gap) : profile.Gap);
            if (profile.Inset > 0)
            {
                string padding = profile.Inset switch { <=1=>"sm", <=3=>"md", <=5=>"lg", _=>"xl" };
                Change(reading.Flow,"padding",adjacent ? Neighbor(padding) : padding);
            }
        }
        if (!reading.HasEmphasis && profile.Bands.Any(b=>b.Node == "Text.hero")) Change(reading.Focal,"style","hero");
        if (profile.Bands.Any(b=>b.Node == "Button"))
        {
            Change(reading.Primary,"variant","accent");
            Change(reading.Primary,"horizontalAlignment","stretch");
        }
        return changes.Count == 0 && rootPatch is null ? null : new("reference",root.ToJsonString(),changes,rootPatch);
    }
    internal sealed record Reading(string? Focal, string? Primary, string? Flow, bool HasEmphasis,
        bool HasPrimary, double Occupancy);

    internal static bool IsDesignTarget(string? message) =>
        !string.IsNullOrWhiteSpace(message) && new[] { "参考", "仿照", "照着", "还原", "类似", "复刻", "模仿", "按图",
            "like this", "match", "recreate", "reference", "based on", "similar", "replicate" }
            .Any(x=>message.Contains(x,StringComparison.OrdinalIgnoreCase));

    internal static bool PreserveExplicitStyle(string? prompt, string? brief)
    {
        string text = prompt + " " + brief;
        return new[] { "保持原样","锁定","不要改","不要调整","严格按照","原封不动","保留布局","照着","不要强调",
            "keep layout","preserve layout","exactly","pixel perfect","do not change","locked" }
            .Any(x=>text.Contains(x,StringComparison.OrdinalIgnoreCase));
    }

    // Apply only the whitelisted presentation properties. Even a stale patch cannot rewrite behavior.
    internal static string? ApplyVerified(WidgetPreviewBundle bundle, JsonObject comparison)
    {
        if (comparison["reviewedRevision"]?.ToString() != bundle.Revision ||
            comparison["selection"]?.ToString() is not ("hierarchy" or "rhythm" or "reference" or "balanced" or "spotlight" or "split" or "action_grid" or "repair") ||
            comparison["edit"]?["upsertElements"] is not JsonObject edits ||
            JsonNode.Parse(bundle.Manifest) is not JsonObject root || root["elements"] is not JsonObject elements)
            return null;
        if (comparison["edit"]?["patchRoot"] is JsonObject patch)
        {
            if (comparison["selection"]?.ToString() != "reference" || patch.Count != 1 ||
                patch["design"] is not JsonObject design || design.Count != 1 ||
                design["accent"]?.ToString() is not ("violet" or "cyan" or "emerald" or "coral" or "amber")) return null;
            root["design"] ??= new JsonObject();
            if (root["design"] is not JsonObject existing) return null;
            existing["accent"] = design["accent"]!.DeepClone();
        }
        foreach (var (id,edit) in edits)
        {
            if (elements[id] is not JsonObject node || edit is not JsonObject proposed) return null;
            foreach (var (field,value) in proposed)
                if (!JsonNode.DeepEquals(value,node[field]))
                {
                    if (field=="type" && comparison["selection"]?.ToString()=="repair" &&
                        node["type"]?.ToString()=="ZStack" && value?.ToString()=="AdaptiveRow" &&
                        node["height"] is null && node["children"] is JsonArray {Count:2} &&
                        proposed["collapseBelow"]?.ToString()=="200")
                    {
                        // Only the layout wrapper may change. The full child order and
                        // event bindings are still compared below, including removals.
                        node[field]="AdaptiveRow";
                        continue;
                    }
                    if (field is "rowSpacing" or "columnSpacing" or "minHeight")
                    {
                        if (comparison["selection"]?.ToString()!="action_grid" ||
                            value is not JsonValue length || length.GetValueKind()!=System.Text.Json.JsonValueKind.Number ||
                            !double.TryParse(length.ToString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double n) ||
                            !double.IsFinite(n) || field is "rowSpacing" or "columnSpacing" && (node["type"]?.ToString()!="Grid" || n is <0 or >8) ||
                            field=="minHeight" && (node["type"]?.ToString()!="Button" || n is <30 or >120))return null;
                        node[field]=value.DeepClone();
                        continue;
                    }
                    if (field is not ("style" or "spacing" or "padding" or "variant" or "horizontalAlignment" or "verticalAlignment" or "gap" or "orientation" or "collapseBelow"
                        or "textAlignment" or "wrapText" or "maxLines" or "color" or "textColor")) return null;
                    if (field is "orientation" or "collapseBelow" && comparison["selection"]?.ToString() is not ("split" or "repair")) return null;
                    node[field] = value?.DeepClone();
                }
            if (comparison["selection"]?.ToString()=="repair" && !proposed.ContainsKey("fontSize") &&
                node["fontSize"]?.GetValueKind()==System.Text.Json.JsonValueKind.Number)
                node.Remove("fontSize");
            if (!JsonNode.DeepEquals(node,proposed)) return null;
        }
        return root.ToJsonString();
    }

    internal static JsonObject Brief(string? request, int width, int height, bool editing)
    {
        string text = request ?? "";
        bool Has(params string[] terms) => terms.Any(t => text.Contains(t,StringComparison.OrdinalIgnoreCase));
        var goal=WidgetCreationIntent.Read(text);
        bool simple=goal.PreferLocalPrimitives(text);
        bool interactive = goal.Delta.HasValue || goal.Toggle || goal.Records || Has("点击","操作","按钮","输入","切换","添加","记录","打卡","start","button","input","toggle","click");
        bool compare = Has("对比","并排","双列","多列","多组","compare","side by side","two columns");
        bool repeated = compare || Has("重复","复用","多个","一组","每个","多张","reusable","repeat","each");
        var ids = new JsonArray();
        foreach (string id in WidgetElementRequirements.ReadPrompt(text)) ids.Add((JsonNode?)id);
        return new JsonObject
        {
            ["width"] = width, ["height"] = height, ["requiredIds"] = ids,
            ["goal"]=goal.Describe(editing),
            ["copy"]="Use the language of the original request for the widget name and every visible label and action unless the user asks for another. Keep existing translations. Use a stable custom.* widget ID unrelated to MCP tool names.",
            ["needsDecision"]=WidgetCreationIntent.NeedsDecision(text,editing),
            ["mode"] = WidgetCreationIntent.NeedsDecision(text,editing) ? "ask only the missing user decision first" : editing ? "edit the supplied graph in place. Preserve every unrelated control, state key, label, design token and action" : "create a working preview now. Missing visual preferences never require a question",
            ["focus"] = compare ? "equal-weight values with short labels" : "choose the focal point that best expresses the task",
            ["flow"] = compare ? "Grid with explicit tracks; narrow reading order via collapseBelow" :
                "compose for the content and available area, with a clear reading order",
            ["action"] = simple && (goal.Native.Sheet || goal.Native.Checklist || goal.Native.Entry || goal.Native.Formula) &&
                !goal.Native.Counter ? "direct editing via native bindings. Avoid redundant buttons and manual save" :
                interactive ? "one named primary action adjacent to the value it changes" : "provide the interactions required by the intended outcome",
            ["reuse"] = repeated && !simple ? "define one Component with scalar params, then instantiate" : "ordinary native nodes",
            ["data"] = goal.Native.Keypad ? WidgetKeypadLayout.Guide : editing && goal.AppearanceOnly ? "preserve the complete interaction graph. Change visual properties in place" :
                simple ? goal.PrimitiveHint() : !editing && goal.SuggestByShape(text) ? goal.PrimitiveHint() : editing ? "The current draft is the source of truth. Apply the requested incremental change using the same native controls." :
                "prefer direct bindings. Use computed for derived values and event.emit only for shared interactions",
            ["verify"] = "test_widget(request=<original words>, refine=true) with assertions. Replay pre-edit actions at 280/480 DIP in light and dark."
        };
    }

    internal static Reading Read(CustomWidgetManifest manifest, WidgetPreviewInspection measurement)
    {
        var specs = manifest.EnumerateAllNodes().Where(n=>n.Id is not null && measurement.Nodes.GetValueOrDefault(n.Id)?.Visible == true).ToArray();
        var labels = specs.Where(n => n.Type == "Text" && !string.IsNullOrWhiteSpace(n.Text)).ToArray();
        var emphasized = labels.FirstOrDefault(n => n.Style is "title" or "hero" or "metric" or "subtitle" || n.FontSize is > 16);
        var focal = emphasized ?? labels.FirstOrDefault(n => n.Text!.Contains("${",StringComparison.Ordinal)) ?? labels.FirstOrDefault();
        var commands = specs.Where(n => n.Type == "Button" && n.OnClick.Count > 0).ToArray();
        var primary = commands.FirstOrDefault(n=>n.Variant == "accent");
        // A positive increment or an append is a better primary action than a neighboring reset.
        var positive = commands.Where(n=>n.Variant=="standard" && n.OnClick[0] is {Guard:null} a &&
            (a.Type is "collection.append" or "collection.prepend" || a.Type=="state.increment" &&
             int.TryParse(a.Value??"1",out int amount) && amount>0)).Take(2).ToArray();
        var main = primary ?? (positive.Length==1 ? positive[0] :
            commands.Length == 1 && commands[0].Variant == "standard" &&
            commands[0].OnClick[0].Type is not ("collection.clear" or "collection.remove") ? commands[0] : null);
        // Text samples alone miss large illustrations, diagrams and direct-manipulation controls.
        // Never promote an incidental caption above a dominant graphic or stretch a deliberate scene.
        double height = Math.Max(1, measurement.Height);
        double occupied = measurement.Visual.Samples.Select(s => s.Bounds.Bottom).DefaultIfEmpty().Max();
        foreach (var spec in specs)
        {
            if (spec.Type is not ("Canvas" or "Image" or "Chart" or "DonutChart" or "HeatmapGrid" or
                "RingGauge" or "RadialGauge" or "Table" or "Slider" or "TextArea" or "NumberBox")) continue;
            var bounds = measurement.Nodes[spec.Id!].VisibleBounds;
            occupied = Math.Max(occupied, bounds.Bottom);
            if (emphasized is null && bounds.Height >= height * .35 &&
                spec.Type is "Canvas" or "Image" or "Chart" or "DonutChart" or "HeatmapGrid" or "RingGauge" or "RadialGauge")
                focal = null;
        }
        double occupancy = Math.Clamp(occupied / height, 0, 1);
        return new(focal?.Id,main?.Id,manifest.View.Type == "Stack" && manifest.View.Orientation == "vertical" ? manifest.View.Id : null,
            emphasized is not null,primary is not null,occupancy);
    }

    internal static IEnumerable<Proposal> Propose(string raw, Reading reading, List<WidgetVisualFinding> visual, string? focusId)
    {
        if (JsonNode.Parse(raw) is not JsonObject source || source["elements"] is not JsonObject) yield break;
        foreach (string name in new[] { "hierarchy","rhythm" })
        {
            var candidate = (JsonObject)source.DeepClone();
            var elements = candidate["elements"]!.AsObject();
            var changes = new JsonObject();
            void Set(string? id, string field, string value)
            {
                if (id is null || focusId is not null && focusId != id || elements[id] is not JsonObject node ||
                    node["type"]?.ToString() == "Component" || node[field]?.ToString() == value ||
                    node[field]?.ToString().Contains("${",StringComparison.Ordinal) == true) return;
                node[field] = value;
                changes[id] = node.DeepClone();
            }
            if (!reading.HasEmphasis && reading.Focal is { } focal && elements[focal] is JsonObject text &&
                text["fontSize"] is null && text["style"]?.ToString() is null or "body" or "bodyStrong")
                Set(focal,"style",text["text"]?.ToString().Contains("${",StringComparison.Ordinal) == true ? "hero" : "title");
            if (!reading.HasPrimary && reading.Primary is { } action &&
                elements[action] is JsonObject button && button["variant"] is null)
                Set(action,"variant","accent");
            if (name == "rhythm" && reading.Flow is { } root && elements[root] is JsonObject stack)
            {
                if (reading.Occupancy is > 0 and < 0.65 || visual.Any(f => f.Code is "unused_space" or "spacing"))
                {
                    if (stack["spacing"] is null && stack["gap"] is null)
                        Set(root,"spacing",reading.Occupancy < 0.45 ? "xl" : "lg");
                    if (stack["padding"] is null) Set(root,"padding","lg");
                }
                if (reading.Primary is { } id && elements[id] is JsonObject primary &&
                    primary["horizontalAlignment"] is null && primary["width"] is null &&
                    stack["children"] is JsonArray children && children.Any(n=>n?.ToString() == id))
                    Set(id,"horizontalAlignment","stretch");
            }
            if (changes.Count > 0) yield return new(name,candidate.ToJsonString(),changes);
        }
    }

    internal static JsonObject Describe(Reading reading) => new()
    {
        ["focalId"] = reading.Focal, ["primaryActionId"] = reading.Primary, ["flowId"] = reading.Flow,
        ["hasEmphasis"] = reading.HasEmphasis, ["hasPrimaryAction"] = reading.HasPrimary,
        ["contentBottomFraction"] = Math.Round(reading.Occupancy,3)
    };

    internal static bool Preserves(WidgetPreviewTrial before, WidgetPreviewTrial after) =>
        before.Last is { Measured:true } && after.Last is { Measured:true } &&
        before.Failure is null && after.Failure is null && !before.Partial && !after.Partial &&
        before.Assertions == after.Assertions &&
        before.Results.Count == after.Results.Count &&
        before.Results.OfType<JsonObject>().Zip(after.Results.OfType<JsonObject>())
            .All(pair => pair.First["effectAssertion"] is null || pair.Second["effectAssertion"] is not null) &&
        after.Findings.All(f => before.Findings.Any(old=>old.Id == f.Id && old.Code == f.Code && (!f.Blocking || old.Blocking))) &&
        after.VisualFindings.All(f => before.VisualFindings.Any(old=>old.Id == f.Id && old.Code == f.Code)) &&
        before.Last.Nodes.Values.Where(n=>n.Visible && n.Enabled && n.HitTest).All(n=>
            after.Last.Nodes.TryGetValue(n.Id,out var next) && next.Visible && next.Enabled && next.HitTest &&
            (n.CoveredBy is not null || next.CoveredBy is null) && (!next.Clipped || n.Clipped));

    // Only breaks ties between already verified improvements, never changes a user's height.
    internal static int SparseFlow(Reading reading) =>
        reading.Flow is not null && reading.Occupancy is > 0 and < 0.55 ? 1 : 0;

    internal static int Deficits(Reading reading) =>
        (reading.Focal is not null && !reading.HasEmphasis ? 1 : 0) +
        (reading.Primary is not null && !reading.HasPrimary ? 1 : 0);
}
