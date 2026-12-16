using System.Globalization;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Explore the rendered controls on a disposable copy. No prompt matching or data writes on the desktop.</summary>
internal static class WidgetPreviewDiscovery
{
    internal static IReadOnlyList<PreviewStep> Paths(CustomWidgetManifest manifest,
        IReadOnlyDictionary<string,string> state, Func<string,bool> usable,
        Func<string,CustomWidgetRecord?> firstRecord)
    {
        var steps = new List<PreviewStep>();
        void Add(JsonObject args) => steps.Add(WidgetPreviewAcceptance.ToStep(args));
        var visible = manifest.View.EnumerateAllNodes().Where(n => n.Id is { Length: >0 } id && usable(id)).ToArray();

        // Follow the real opener, not a direct switch to another view. Only target a declared
        // single, unconditional route. The model can exercise guarded and script-driven paths.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in visible)
        {
            string? target = n.OnClick.Count == 0 ? n.Popover :
                n.OnClick is [{ Type: "popover.open" or "popover.toggle", Guard: null } a] && a.Then is not {Count:>0}
                    ? a.PopoverId ?? a.TargetId ?? a.Key ?? a.Value : null;
            if (string.IsNullOrWhiteSpace(target) || !visited.Add(target)) continue;
            var overlay = manifest.Popovers.FirstOrDefault(p =>
                string.Equals(p.PopoverId ?? p.Id,target,StringComparison.OrdinalIgnoreCase));
            if (overlay?.Children.FirstOrDefault() is not {Id:{Length:>0} body, When:null}) continue;
            Add(new() { ["op"]="click", ["id"]=n.Id });
            Add(new() { ["op"]="assert", ["id"]=body, ["visible"]=true });
            Add(new() { ["op"]="dismiss" });
            Add(new() { ["op"]="assert", ["id"]=n.Id, ["visible"]=true });
            if (steps.Count>=8) break;
        }
        foreach (var table in visible.Where(n=>n.Type=="Table"))
        {
            string collection = CustomWidgetTableValidation.CollectionName(table);
            if (!CustomWidgetTableValidation.CanWrite(manifest,collection) || firstRecord(collection) is not {} row)
                continue;
            var field = table.TableColumns.FirstOrDefault(column => column.Editable && column.CellType == "text")
                ?? table.TableColumns.FirstOrDefault(column => column.Editable && column.Numeric);
            if (field is null) continue;
            string value = field.Numeric ? "17" : "Check";
            if (row.GetField(field.Field)==value) value = field.Numeric ? "23" : "Check 2";
            Add(new() { ["op"]="table_edit", ["id"]=table.Id, ["index"]=0, ["field"]=field.Field, ["value"]=value });
            JsonObject Expect() => new() { ["op"]="assert", ["collection"]=collection, ["index"]=0, ["field"]=field.Field, ["value"]=value };
            Add(Expect());
            Add(new() { ["op"]="reload" });
            Add(Expect());
            break;
        }
        foreach (var control in visible)
        {
            if (control.Bind is not { Length:>0 } bind || control.OnChange.Count>0 ||
                !(bind.StartsWith("state.",StringComparison.Ordinal) || bind.StartsWith("$state.",StringComparison.Ordinal))) continue;
            string key = CustomWidgetViewModel.NormalizeStateKey(bind);
            string? initial = state.GetValueOrDefault(key);
            string? value;
            string op = "select";
            if (control.Type=="Tabs" && control.Children.Count>1)
            {
                value = WidgetTabKeys.Key(control, WidgetTabKeys.Find(control,initial)==1 ? 0 : 1);
            }
            else if (control.Type is "Segmented" or "Select" or "RadioGroup" or "SelectorBar" && control.Options.Count>1)
                value = control.Options.Select(o=>o.Value).FirstOrDefault(v=>v!=initial && !string.IsNullOrWhiteSpace(v));
            else if (control.Type is "Slider" or "Rating" or "NumberBox" && control.Max>control.Min)
            {
                op = "input";
                value = control.Max.ToString(CultureInfo.InvariantCulture);
                if (value==initial) value = control.Min.ToString(CultureInfo.InvariantCulture);
            }
            else continue;
            if (string.IsNullOrWhiteSpace(value) || value==initial) continue;
            Add(new() { ["op"]=op, ["id"]=control.Id, ["value"]=value });
            Add(new() { ["op"]="assert", ["state"]=key, ["value"]=value });
            break;
        }
        return steps;
    }

    internal static IEnumerable<string> MissingRoutes(CustomWidgetManifest manifest, string? script)
    {
        if (manifest.Popovers.Count==0) yield break;
        var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<CustomWidgetNodeSpec>();
        pending.Enqueue(manifest.View);
        foreach (var action in CustomWidgetNodeSpec.ExpandActionList(manifest.Capsule?.PrimaryAction?.OnClick))
            VisitAction(action);
        while (pending.TryDequeue(out var view))
        {
            foreach (var node in view.EnumerateAllNodes())
            {
                Visit(node.Popover);
                foreach (var action in node.EnumerateDirectAndNestedActions(false)) VisitAction(action);
            }
        }
        void VisitAction(CustomWidgetActionSpec action)
        {
            if (action.Type is "popover.open" or "popover.toggle")
                Visit(action.PopoverId ?? action.TargetId ?? action.Key ?? action.Value);
        }
        void Visit(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || !reached.Add(id)) return;
            var pop = manifest.Popovers.FirstOrDefault(p=>string.Equals(p.PopoverId??p.Id,id,StringComparison.OrdinalIgnoreCase));
            if (pop is not null) pending.Enqueue(pop);
        }
        // Dynamic dispatch cannot be disproved by a static scan. This finding is advisory.
        if (reached.Any(id=>id.Contains('$')) || script?.Contains("popover.open",StringComparison.OrdinalIgnoreCase)==true ||
            script?.Contains("popover.toggle",StringComparison.OrdinalIgnoreCase)==true) yield break;
        foreach (var pop in manifest.Popovers)
            if ((pop.PopoverId ?? pop.Id) is {} id && !reached.Contains(id)) yield return id;
    }
}
