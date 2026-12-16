using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Generate only reversible local assertions with an independent, literal expected result.
/// The same steps are reused unchanged across every alternative and repair replay.</summary>
internal static class WidgetPreviewAcceptance
{
    internal static IReadOnlyList<PreviewStep> Infer(CustomWidgetManifest manifest,
        IReadOnlyDictionary<string,string> state, Func<string,bool> usable, Func<string,bool>? isEmpty = null)
    {
        var steps = new List<PreviewStep>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in manifest.EnumerateAllNodes())
        {
            if (steps.Count >= 8) break;
            if (node.Id is not {Length:>0} id || !usable(id)) continue;
            if (node.Type=="Table" && node.TableAllowAdd && steps.Count<=4 &&
                node.TableColumns.FirstOrDefault(c=>c.Editable && c.CellType=="text") is { } field)
            {
                string collection=CustomWidgetTableValidation.CollectionName(node);
                if (!CustomWidgetTableValidation.CanWrite(manifest,collection) || isEmpty?.Invoke(collection)!=true ||
                    !used.Add("collection."+collection)) continue;
                steps.Add(ToStep(new JsonObject { ["op"]="table_add",["id"]=id,["field"]=field.Field,["value"]="Trial" }));
                steps.Add(ToStep(new JsonObject { ["op"]="assert",["collection"]=collection,["count"]=1 }));
                steps.Add(ToStep(new JsonObject { ["op"]="table_edit",["id"]=id,["field"]=field.Field,["value"]="Edited",["index"]=0 }));
                steps.Add(ToStep(new JsonObject { ["op"]="assert",["collection"]=collection,["index"]=0,["field"]=field.Field,["value"]="Edited" }));
                continue;
            }
            string key;
            string expected;
            var action = new JsonObject { ["id"]=id };
            if (node.Type is "Button" or "IconButton" && node.OnClick is [var click] &&
                string.IsNullOrWhiteSpace(click.Guard) && click.Then is not {Count:>0} &&
                click.Key is {Length:>0} input && !input.Contains('$') && !input.StartsWith("settings.",StringComparison.Ordinal))
            {
                key = CustomWidgetViewModel.NormalizeStateKey(input);
                if (!state.TryGetValue(key,out string? start)) continue;
                if (click.Type == "state.increment" && int.TryParse(start,NumberStyles.Integer,CultureInfo.InvariantCulture,out int n) &&
                    int.TryParse(click.Value ?? "1",NumberStyles.Integer,CultureInfo.InvariantCulture,out int delta) &&
                    delta!=0 && (long)n+delta is >= int.MinValue and <= int.MaxValue)
                    expected = (n+delta).ToString(CultureInfo.InvariantCulture);
                else if (click.Type=="state.toggle")
                    expected=CustomWidgetExpressionEvaluator.IsTruthy(start) ? "false" : "true";
                else if (click.Type=="state.set" && click.Value is {Length:>0} literal &&
                    !literal.Contains('$') && literal!=start) expected=literal;
                else continue;
                action["op"]="click";
            }
            else if (node.Type is "Input" or "TextArea" or "Toggle" or "CheckBox" &&
                node.Bind is { Length:>0 } bind && bind.StartsWith("state.",StringComparison.Ordinal) &&
                node.OnChange.Count==0)
            {
                key = CustomWidgetViewModel.NormalizeStateKey(bind);
                if (!state.TryGetValue(key,out var initial)) continue;
                if (node.Type is "Toggle" or "CheckBox")
                {
                    bool next = !CustomWidgetExpressionEvaluator.IsTruthy(initial);
                    expected = next ? "true" : "false";
                    action["op"]="toggle";
                    action["value"]=next;
                }
                else
                {
                    expected = initial=="A" ? "B" : "A";
                    action["op"]="input";
                    action["value"]=expected;
                }
            }
            else continue;
            if (!used.Add(key)) continue;
            steps.Add(ToStep(action));
            steps.Add(ToStep(new JsonObject { ["op"]="assert",["state"]=key,["value"]=expected }));
        }
        return steps;
    }

    // Derive a second, inverse operation without trusting a supplied expected result.
    // Only unconditional native actions with a concrete starting value qualify.
    internal static IReadOnlyList<PreviewStep> Reversible(CustomWidgetManifest manifest,
        IReadOnlyDictionary<string,string> state, Func<string,bool> usable)
    {
        var buttons = manifest.View.EnumerateAllNodes().Where(node =>
            node.Id is {Length:>0} id && usable(id) && string.IsNullOrEmpty(node.Popover) &&
            node.Type is "Button" or "IconButton" &&
            node.OnClick is [{Guard:null,Key:{Length:>0},Then:null or {Count:0}}]).ToArray();
        foreach (var button in buttons)
        {
            var action = button.OnClick[0];
            string key = CustomWidgetViewModel.NormalizeStateKey(action.Key!);
            if (!state.TryGetValue(key,out var original) || action.Key!.Contains('$')) continue;
            string? next = null;
            string? undo = null;
            if (action.Type=="state.toggle" && bool.TryParse(original,out var flag))
            {
                next=flag ? "false" : "true";
                undo=button.Id;
            }
            else if (action.Type=="state.increment" && int.TryParse(original,NumberStyles.Integer,CultureInfo.InvariantCulture,out int old) &&
                int.TryParse(action.Value??"1",NumberStyles.Integer,CultureInfo.InvariantCulture,out int by) &&
                by>0 && (long)old+by<=int.MaxValue)
            {
                var inverse = buttons.FirstOrDefault(b=>b.OnClick[0] is { Type:"state.increment" } reverse &&
                    reverse.Key==action.Key && reverse.Value==(-by).ToString(CultureInfo.InvariantCulture));
                next=(old+by).ToString(CultureInfo.InvariantCulture);
                undo=inverse?.Id;
            }
            if (next is null || undo is null) continue;
            return [ToStep(new JsonObject { ["op"]="click",["id"]=button.Id }),
                ToStep(new JsonObject { ["op"]="assert",["state"]=key,["value"]=next }),
                ToStep(new JsonObject { ["op"]="click",["id"]=undo }),
                ToStep(new JsonObject { ["op"]="assert",["state"]=key,["value"]=original })];
        }
        return [];
    }

    // Detect a lifecycle hook swallowing an edit before its handler sees it. The expected
    // mathematical conversion is not inferred here: the changed field must at least be writable.
    internal static IReadOnlyList<PreviewStep> PairedInputs(CustomWidgetManifest manifest,
        IReadOnlyDictionary<string,string> state, Func<string,bool> usable)
    {
        var pair = manifest.EnumerateAllNodes().Where(n => n.Id is { Length: > 0 } id && usable(id) &&
            n.Type is "Input" or "NumberBox" && n.OnChange is [{ Type: "script.run", Guard: null }] &&
            n.Bind?.StartsWith("state.", StringComparison.Ordinal) == true).Take(3).ToArray();
        if (pair.Length != 2 || pair[0].Bind == pair[1].Bind) return [];
        var steps = new List<PreviewStep>();
        foreach (var input in pair)
        {
            string key = CustomWidgetViewModel.NormalizeStateKey(input.Bind!);
            if (!decimal.TryParse(state.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var old))
                return [];
            int next = old == 13 ? 17 : 13;
            if (input.Type == "NumberBox" && (input.Min > next || input.Max < next || input.Step != 1)) return [];
            steps.Add(ToStep(new JsonObject { ["op"]="input", ["id"]=input.Id, ["value"]=next }));
            steps.Add(ToStep(new JsonObject { ["op"]="assert", ["state"]=key, ["value"]=next }) with { NumericEcho = true });
        }
        return steps;
    }

    // Exercise a reachable local control on a disposable trial when nobody supplied an
    // expected result. An observation has no assertion and never earns a verified outcome.
    internal static IReadOnlyList<PreviewStep> Explore(CustomWidgetManifest manifest, Func<string,bool> visible)
    {
        static bool Local(IReadOnlyList<CustomWidgetActionSpec> actions) => actions.Count>0 &&
            actions.All(a=>a.Type is "state.set" or "state.increment" or "state.toggle" or "script.run" &&
                (a.Then is not {Count:>0} || Local(a.Then)));
        var targets=manifest.EnumerateAllNodes().Where(n=>n.Id is {Length:>0} id && visible(id)).ToList();
        foreach (var node in targets)
        {
            if (WidgetDualInput.Valid(node))
                return [ToStep(new JsonObject { ["op"]="adjust", ["id"]=node.Id, ["x"]=.3, ["y"]=.7 })];
            if (node.Type=="Canvas" && Local(node.OnPointerDown))
            {
                PreviewStep At(string kind,double at)=>ToStep(new JsonObject
                    {["op"]="canvas",["id"]=node.Id,["event"]=kind,["x"]=at,["y"]=.46});
                var gesture=new List<PreviewStep>{At("down",.32)};
                if (Local(node.OnPointerMove)) gesture.Add(At("move",.62));
                if (Local(node.OnPointerUp)) gesture.Add(At("up",.62));
                return gesture;
            }
            if (node.Type=="Canvas" && Local(node.OnClick))
                return [ToStep(new JsonObject {["op"]="canvas",["id"]=node.Id,["event"]="click",["x"]=.4,["y"]=.6})];
        }
        // Use distinct synthetic inputs without submitting a form. A lifecycle callback
        // may reset a previous edit only when a second binding changes.
        var textFields = targets.Where(n=>n.Type is "Input" or "TextArea" &&
            n.Bind?.StartsWith("state.",StringComparison.Ordinal)==true &&
            (n.OnChange.Count==0 || Local(n.OnChange)))
            .DistinctBy(n=>n.Bind).Take(3).ToArray();
        if (textFields.Length>=2)
            return textFields.Select((field,index)=>ToStep(new JsonObject
                {["op"]="input",["id"]=field.Id,["value"]="Sample "+(index+1)})).ToArray();
        var input=targets.FirstOrDefault(n=>n.Type is "NumberBox" or "Slider" &&
            n.Bind?.StartsWith("state.",StringComparison.Ordinal)==true && n.Max>n.Min &&
            (n.OnChange.Count==0 || Local(n.OnChange)));
        if (input is not null)
            return [ToStep(new JsonObject {["op"]="input",["id"]=input.Id,["value"]=Math.Min(input.Max,input.Min+input.Step)})];
        var button=targets.Where(n=>n.Type=="Button" && Local(n.OnClick))
            .OrderByDescending(n=>n.Variant=="accent").FirstOrDefault();
        if (button is null) return [];
        var sequence=new List<PreviewStep> { ToStep(new JsonObject { ["op"]="click", ["id"]=button.Id }) };
        if (manifest.Script?.TickIntervalMs is >0 and <=2000)
            sequence.Add(ToStep(new JsonObject { ["op"]="advance_time", ["ms"]=manifest.Script.TickIntervalMs*2 }));
        return sequence;
    }

    internal static PreviewStep ToStep(JsonObject step)
    {
        using var parsed = JsonDocument.Parse(step.ToJsonString());
        return new PreviewStep(step["op"]!.ToString(),step["id"]?.ToString(),parsed.RootElement.Clone());
    }
}
