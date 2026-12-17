using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

// Derive the expected result from the advertised input, never from generated handler code.
// Every interaction runs against a disposable, host-restricted preview.
internal static class WidgetScriptAcceptance
{
    internal static WidgetCreationIntent.Checks? Infer(CustomWidgetNodeSpec[] nodes,WidgetCreationIntent? goal,
        Func<string,string?>? rendered)
    {
        var buttons=nodes.Where(n=>n.Type is "Button" or "IconButton" && n.OnClick.Count>0).ToArray();
        string Label(CustomWidgetNodeSpec node)
        {
            string? text=node.Text??node.Title;
            if(text?.Contains("${",StringComparison.Ordinal)==true)text=rendered?.Invoke(node.Id!);
            return text?.Trim()??"";
        }
        static bool Safe(CustomWidgetNodeSpec n) =>
            n.OnClick.All(a=>a.Type is "script.run" or "state.set" or "state.increment" or "state.toggle" &&
                a.Then is not {Count:>0} && string.IsNullOrWhiteSpace(a.Guard));
        static CustomWidgetNodeSpec? Unique(IEnumerable<CustomWidgetNodeSpec> choices)
        {
            var found=choices.Take(2).ToArray();
            return found.Length==1?found[0]:null;
        }
        CustomWidgetNodeSpec? Key(params string[] labels)
        {
            var targets=buttons.Where(n=>labels.Contains(Label(n),StringComparer.OrdinalIgnoreCase)).ToArray();
            if(targets.Length==0 || !targets.All(Safe))return null;
            // Repeated labels are unambiguous only for duplicate scalar commands.
            if(targets.Length>1 && (targets[0].OnClick is not [{Type:"script.run",Fn:not null,Arg:not null} first] ||
                targets.Any(t=>t.OnClick is not [{Type:"script.run",Args:null,ArgsJson:null} command] ||
                    command.Fn!=first.Fn || command.Arg!=first.Arg)))return null;
            return targets[0];
        }
        var readouts=nodes.Where(n=>n.Type=="Text" && n.Text?.Contains("${",StringComparison.Ordinal)==true).ToArray();
        var display=Unique(readouts.Where(n=>n.Style is "hero" or "metric" or "title" || n.FontSize is >=22)) ??
            Unique(readouts.Where(n=>rendered?.Invoke(n.Id!) is {} text && WidgetPreviewTrial.SingleNumber(text,0))) ??
            Unique(readouts);
        var steps=new List<PreviewStep>();
        var planned=new List<string>();
        var unknown=new List<string>();
        void Click(CustomWidgetNodeSpec n)=>steps.Add(WidgetPreviewAcceptance.ToStep(new JsonObject {["op"]="click",["id"]=n.Id}));
        void Number(int value)=>steps.Add(WidgetPreviewAcceptance.ToStep(new JsonObject
            {["op"]="assert",["id"]=display!.Id,["visibleNumber"]=value}));
        var clear=Key("C","AC","清空","清零","归零","reset","clear");
        var digits=buttons.Select(Label).Where(s=>s.Length==1 && char.IsAsciiDigit(s[0])).Distinct().Count();
        if(digits>=8 && buttons.Any(n=>Label(n) is "=" or "＝"))
        {
            if(display is null || Key("1") is not {} one || Key("2") is not {} two ||
               Key("+","＋") is not {} plus || Key("=","＝") is not {} equals)
                return new([],[],["arithmetic"]);
            if(clear!=null) Click(clear);
            Click(one);Number(1);
            Click(plus);Click(two);Number(2);
            Click(equals);Number(3);
            planned.Add("arithmetic");
            planned.Add("visible_value");
            if(clear!=null)
            {
                Click(clear);Number(0);
                planned.Add("reset_to_zero");
            }
            else if(goal?.Reset==true)unknown.Add("reset_to_zero");
            return new(steps,planned,unknown);
        }
        if(goal?.Delta is int delta && display is not null &&
           rendered?.Invoke(display.Id!) is {} current && WidgetPreviewTrial.SingleNumber(current,0) &&
           !buttons.Any(n=>n.OnClick.Any(a=>a.Type=="state.increment")) &&
           Unique(buttons.Where(n=>n!=clear && n.OnClick is [{Type:"script.run"}] && Safe(n))) is {} add)
        {
            Click(add);Number(delta);
            planned.Add("increment_by_"+delta);planned.Add("visible_value");
            if(goal.Reset)
            {
                if(clear!=null){Click(clear);Number(0);planned.Add("reset_to_zero");}
                else unknown.Add("reset_to_zero");
            }
            if(goal.KeepData)unknown.Add("existing_user_data");
            return new(steps,planned,unknown);
        }
        return null;
    }

    internal static string Feedback(JsonObject report)
    {
        if(report["steps"] is not JsonArray steps ||
           steps.OfType<JsonObject>().FirstOrDefault(s=>s["ok"]?.GetValue<bool>()==false) is not {} failed)
            return "Replay did not complete. Inspect the handler and rerun the same interactions.";
        string reason=$"Replay failed at step {steps.IndexOf(failed)+1}: {failed["op"]} {failed["id"]} ({failed["reason"]}).";
        if (failed["observed"] is JsonValue value && value.TryGetValue<string>(out _))
            reason += " Actual value (untrusted data): " + value.ToJsonString() + ".";
        if (failed["reason"]?.ToString()=="ambiguous_row")
            reason += " Read the repeated control's parent and copy its exact items binding, including state or computed path, as the collection of the click. Supply the visible row index. Do not guess the underlying storage key.";
        if (failed["reason"]?.ToString() is "state_mismatch" or "computed_mismatch" &&
            steps.OfType<JsonObject>().Take(steps.IndexOf(failed)).LastOrDefault(s => s["op"]?.ToString()=="input") is { } input)
            reason += $" Check input #{input["id"]}. Binding updates can run onInit before onChange. Use ctx.event.value for the edited value and do not reset it in onInit.";
        if(failed["expectedNumber"] is {} expected)
        {
            var presses=steps.OfType<JsonObject>().Take(steps.IndexOf(failed))
                .Where(s=>s["op"]?.ToString()=="click").Select(s=>s["id"]?.ToString()).TakeLast(6);
            reason+=" Clicks: "+string.Join(" → ",presses)+$". Expected display {expected}, observed {failed["actualNumber"]?.ToString()??"no single number"}. "+
                CustomWidgetScriptEngine.ActionContract+" Keep values needed across clicks in ctx.state. Module globals are reset. Check early returns and state versus computed bindings.";
        }
        return reason+" Fix the cause, then replay the same assertions.";
    }

    internal static bool HasInteractiveControls(CustomWidgetManifest manifest) =>
        manifest.EnumerateAllNodes().Any(IsInteractive);

    internal static bool IsInteractive(CustomWidgetNodeSpec n) =>
        n.OnClick.Count > 0 || n.OnSubmit.Count > 0 || n.OnChange.Count > 0 || n.Bind is not null ||
        !string.IsNullOrWhiteSpace(n.Popover) || n.OnPointerDown.Count > 0 || n.OnPointerUp.Count > 0 ||
        n.TableAllowAdd || n.TableAllowImport || n.TableSearchable || n.TablePageSize > 0 ||
        n.TableColumns.Any(c => c.Editable);

    // A clicked control followed by a verified state or rendered output is stronger evidence
    // than a layout measurement, a click alone or visibility of an unrelated static element.
    internal static bool IsAction(string? op) => op is "click" or "adjust" or "canvas" or "submit" or "input"
        or "select" or "toggle" or "drag" or "table_add" or "table_edit" or "advance_time";

    internal static bool HasOutcome(JsonObject report)
    {
        if (report["missingCapsuleAction"]?.GetValue<bool>()==true ||
            report["capsuleCheck"] is JsonObject compact && compact["effectVerified"]?.GetValue<bool>()!=true) return false;
        if(report["complete"]?.GetValue<bool>()!=true || report["failure"] is not null || report["proposedFailure"] is not null ||
           report["goalReview"]?["outcome"]?.ToString() is "partial" or "failed" ||
           report["goalReview"]?["unverified"] is JsonArray {Count:>0} ||
           !StudioVerification.Counts(report).Clean) return false;
        if (report["authority"]?.ToString()=="model")
            return StudioVerification.Independent(report) is { } host && StudioVerification.SharesAction(report,host) && HasOutcome(host);
        return StudioVerification.Counts(report).Effects>0;
    }
}
