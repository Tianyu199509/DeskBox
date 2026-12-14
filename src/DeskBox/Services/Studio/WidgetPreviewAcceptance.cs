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

    internal static PreviewStep ToStep(JsonObject step)
    {
        using var parsed = JsonDocument.Parse(step.ToJsonString());
        return new PreviewStep(step["op"]!.ToString(),step["id"]?.ToString(),parsed.RootElement.Clone());
    }
}
