using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Derive a local regression test from the accepted revision, never from its replacement.
/// Each accepted edit becomes the next baseline, including the user's manual changes.</summary>
internal static partial class WidgetBehaviorContinuity
{
    internal sealed record Review(string Status,int Assertions=0,string? Conflict=null);
    internal static bool ShouldPreserve(string prompt,bool cosmetic)
    {
        if(cosmetic)return true;
        if(string.IsNullOrWhiteSpace(prompt) || StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(prompt))return false;
        bool Has(params string[] terms)=>terms.Any(s=>prompt.Contains(s,StringComparison.OrdinalIgnoreCase));
        bool copy=Has("改名","标题改","按钮文字","按钮的文字","文案改","rename ","change the label");
        if(!copy && (StudioEditRegressionAnalyzer.RequestsRemoval(prompt) ||
            Has("每次改","改成","改为","改掉","修改计算","改逻辑","改功能","改绑定","改动作","不要再","fix ","instead","change how"))) return false;
        return copy || Has("再加","加个","加一个","加一列","加一行","加上","加入","多一","增加","新增","补个","再放","再留","添加","再给","还要一个",
            "再来一","给我个","留一列","保留原","之前的功能别动","其他不变","add a","add one","also show","another ","keep existing");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\$\{\s*\$?(state|computed)\.([a-zA-Z_][a-zA-Z0-9_]*)(?:\s*\}|\s)")]
    private static partial System.Text.RegularExpressions.Regex BoundReadout();

    private static string Normalize(string? key)=>CustomWidgetViewModel.NormalizeStateKey(key??"");

    private static IEnumerable<(string Id,string Kind,string Key,string? Amount)> Features(CustomWidgetManifest draft)
    {
        foreach(var n in draft.EnumerateAllNodes())
        {
            if(n.Id is not {Length:>0} id) continue;
            if(n.Bind is { } binding && (binding.StartsWith("state.",StringComparison.Ordinal) ||
                binding.StartsWith("$state.",StringComparison.Ordinal)))
                yield return (id,"bind",Normalize(binding),null);
            if(n.Type=="Text" && n.Text is {} text)
                foreach(System.Text.RegularExpressions.Match use in BoundReadout().Matches(text))
                    yield return (id,"display",use.Groups[1].Value+"."+use.Groups[2].Value,null);
            if(n.Type=="Table" && CustomWidgetTableValidation.CollectionName(n) is {Length:>0} name)
            {
                if(n.TableAllowAdd)yield return (id,"add",name,null);
                if(n.TableSearchable)yield return (id,"search",name,null);
                foreach(var c in n.TableColumns)
                {
                    if(c.Editable)yield return (id,"edit",name+"."+c.Field,null);
                    if(c.Aggregate is not null)yield return (id,c.Aggregate,name+"."+c.Field,null);
                }
            }
            foreach(var action in n.OnClick)
            {
                if(action.Type is not ("state.increment" or "state.set" or "state.toggle") ||
                    action.Key is not {Length:>0} key || key.Contains('$'))continue;
                string? amount=action.Type=="state.increment" ? action.Value??"1" :
                    action.Type=="state.set" && action.Value is {Length:>0} literal && !literal.Contains('$') ? literal : null;
                yield return (id,action.Type,Normalize(key),amount);
            }
        }
    }

    // Do not put user values, script bodies or collection contents into the continuity summary.
    internal static string Describe(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw) || CustomWidgetManifestParser.Parse(raw).Manifest is not { } manifest)return "";
        var items=Features(manifest).Take(16).Select(f=>f.Id+" "+f.Kind+" "+f.Key+
            (f.Kind=="state.increment" && int.TryParse(f.Amount,out var delta) ? " "+delta : ""));
        return string.Join(", ",items) is {Length:>0} words ? words[..Math.Min(words.Length,900)] : "";
    }

    internal static string? Lost(CustomWidgetManifest prior,CustomWidgetManifest next)
    {
        var available=Features(next).ToHashSet();
        foreach(var f in Features(prior))
            if(!available.Contains(f))
                return "Previous interaction #"+f.Id+" ("+f.Kind+" on "+f.Key+") is missing or changed. Keep its existing ID, binding and effect while adding the new feature.";
        return null;
    }

    private static bool Usable(JsonObject report)=>report["measured"]?.GetValue<bool>()==true &&
        report["complete"]?.GetValue<bool>()==true && report["failure"] is null &&
        report["status"]?.ToString()!="blocked";

    internal static async Task<Review> CheckAsync(WidgetPreviewBundle baseline,WidgetPreviewBundle candidate,CancellationToken token)
    {
        if(baseline.Revision==candidate.Revision)return new("unchanged");
        if(CustomWidgetManifestParser.Parse(baseline.Manifest).Manifest is not {} original ||
           CustomWidgetManifestParser.Parse(candidate.Manifest).Manifest is not {} edited)
            return new("unavailable");
        if(Lost(original,edited) is {} issue)return new("changed",Conflict:issue);
        if (UiDispatch.Phase != UiDispatch.PhaseKind.Ready)
            return new("structure_only");

        // Use separate, disposable VMs. If the original cannot pass, there is no evidence that
        // the edit caused a new failure. Never infer success from an unmeasured draft.
        try
        {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(6));
            IReadOnlyList<PreviewStep> steps = [];
            var plan = new WidgetPreviewPlan(0,0,"light",null,[],false,null,null)
                { AutoTest=true, CaptureInferred = selected => steps = selected };
            var before=await WidgetPreviewRunner.RunAsync(baseline,plan,budget.Token).ConfigureAwait(false);
            if(!Usable(before) || before["acceptance"]?["planned"] is not JsonArray {Count:>0} actions ||
                before["assertions"]?.GetValue<int>() is not >0) return new("structure_only");

            bool enhanced = false;
            var ids=actions.OfType<JsonObject>().Select(a=>a["id"]?.ToString()).OfType<string>().ToHashSet(StringComparer.Ordinal);
            // Replay exactly what ran on the previous draft. Re-inference could omit script and record assertions.
            // A working row editor can still have a broken filtered total. Reuse native footer
            // assertions for the table we actually exercised, keeping unrelated checks intact.
            if(original.EnumerateAllNodes().Any(n=>n.Type=="Table" && n.Id is {} id && ids.Contains(id) &&
               n.TableColumns.Any(c=>c.Editable && c.Aggregate=="sum")))
            {
                var totals=new WidgetCreationIntent(null,false,false,true,true,false,false,false)
                    .Infer(original,original.State,ids.Contains,_=>true);
                if(totals.Planned.Contains("computed_total"))
                {
                    var tables=totals.Steps.Where(s=>s.Op=="table_add").Select(s=>s.Id).ToHashSet();
                    var other=WidgetPreviewAcceptance.Infer(original,original.State,
                        id=>ids.Contains(id) && !tables.Contains(id),_=>true);
                    steps=[..other,..totals.Steps];
                    enhanced=true;
                }
            }
            if(steps.Count==0)return new("structure_only");
            var replay=plan with {Steps=steps,AutoTest=false,CaptureInferred=null};
            // The original run already verified the captured sequence. Only the augmented
            // table checks need a second baseline run before they can reject a regression.
            var control = enhanced ? await WidgetPreviewRunner.RunAsync(baseline,replay,budget.Token).ConfigureAwait(false) : before;
            if(!Usable(control))return new("structure_only");
            var actual=await WidgetPreviewRunner.RunAsync(candidate,replay,budget.Token).ConfigureAwait(false);
            if(!Usable(actual))
            {
                if(actual["steps"] is JsonArray results &&
                    results.OfType<JsonObject>().FirstOrDefault(s=>s["ok"]?.GetValue<bool>()==false) is { } failed &&
                    failed["reason"]?.ToString() is { } reason && reason!="unmeasured")
                    return new("regressed",Conflict:$"A previously working interaction failed at step {results.IndexOf(failed)+1} ({reason}). Restore its action and state binding.");
                return new("structure_only");
            }
            int assertions=actual["assertions"]?.GetValue<int>()??0;
            return assertions>0 && assertions==control["assertions"]?.GetValue<int>()
                ?new("passed",assertions):new("structure_only");
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){return new("timeout");}
        catch(Exception ex) when(ex is not OperationCanceledException)
        {
            App.Log($"[Studio] Revision replay unavailable ({ex.GetType().Name})");
            return new("structure_only");
        }
    }
}
