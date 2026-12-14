using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

internal sealed record StudioWorkItem(string Title,string Status="pending",int Attempts=0,
    string? Before=null,string? Checked=null,int Assertions=0,string? Reason=null);

/// <summary>Durable local execution evidence. A model checklist alone never completes a step.</summary>
internal sealed partial record StudioWorkPlan(IReadOnlyList<StudioWorkItem> Items,string? Head=null)
{
    internal const int Limit=8;
    internal int Next => Items.TakeWhile(x=>x.Status=="passed").Count();
    internal bool Complete => Next==Items.Count;
    internal StudioWorkItem? Active => Complete ? null : Items[Next];

    internal static StudioWorkPlan Create(IEnumerable<string> titles,string? head=null)
    {
        var steps=titles.Select(x=>x.Trim()).Where(s=>s.Length>0).Take(Limit+1).ToArray();
        if (steps.Length is 0 or >Limit || steps.Any(s=>s.Length>600))
            throw new ArgumentException("Use 1–8 steps with at most 600 characters each.");
        return new(steps.Select(s=>new StudioWorkItem(s)).ToArray(),head);
    }

    [GeneratedRegex(@"(?m)^\s*(?:[-*•]|\d{1,2}[.、)）])\s*")]
    private static partial Regex Bullet();
    [GeneratedRegex(@"[\r\n；;]+|(?:[，,。]\s*)(?:然后|接着|再把|最后|之后|next\b|then\b|finally\b)\s*",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex Boundaries();
    internal static string[] Split(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return [];
        return Boundaries().Split(request.Trim()).Select(s=>Bullet().Replace(s.Trim(),"").Trim())
            .Where(s=>s.Length>0).ToArray();
    }

    internal StudioWorkPlan Revise(IEnumerable<string> lines,string? head)
    {
        var next=Create(lines,head);
        var steps=next.Items.ToArray();
        for(int i=0;i<Math.Min(Items.Count,steps.Length);i++)
        {
            if (steps[i].Title!=Items[i].Title) break;
            steps[i]=Items[i];
        }
        return new(steps,Head);
    }

    private StudioWorkPlan Replace(StudioWorkItem change,string? head)
    {
        if (Complete) throw new InvalidOperationException("All steps have finished.");
        var items=Items.ToArray();
        items[Next]=change;
        return new(items,head);
    }

    // If the user repaired an interrupted/failed step by hand, consume that revision before spending another request.
    internal bool NeedsLocalCheck(string? current) =>
        current is not null && Active is { Attempts:>0 } step && step.Before!=current &&
        (step.Status=="paused" && step.Reason is "interrupted" or "cancelled" or "awaiting_mcp" ||
         step.Status is "paused" or "failed" && step.Checked!=current && Head!=current);

    internal bool CanRepair(bool continuous,bool retried,int remaining) =>
        continuous && !retried && remaining>0 && Active is {Status:"failed"} failed &&
        failed.Reason is not ("incomplete_preview" or "preview_timeout" or "no_ui_host" or "blocked");

    internal StudioWorkPlan Begin(string? head)
    {
        var item=Active??throw new InvalidOperationException();
        return Replace(item with {Status="running",Before=head,Checked=null,Attempts=item.Attempts+1,Assertions=0},head);
    }
    internal StudioWorkPlan Pause(string reason) => Active is { } item ?
        Replace(item with {Status="paused",Reason=reason},Head) : this;
    internal StudioWorkPlan Reviewing(string revision) =>
        Active is { } item ? Replace(item with { Status="checking",Checked=revision },revision) : this;

    internal StudioWorkPlan Record(string revision,JsonObject result,string manifest)
    {
        if (Active is not {Status:"checking"} item || item.Checked!=revision || item.Before==revision ||
            result["revision"]?.ToString()!=revision) return Pause("revision_changed");
        var parsed=CustomWidgetManifestParser.Parse(manifest).Manifest;
        int firstRelevant=0;
        for(int i=0;i<=Next;i++)
            if (StudioEditRegressionAnalyzer.RequestsRemoval(Items[i].Title)) firstRelevant=i;
        string[] required=Items.Skip(firstRelevant).Take(Next+1-firstRelevant)
            .SelectMany(step=>WidgetElementRequirements.ReadPrompt(step.Title)).Distinct().ToArray();
        var missing=parsed is null ? required : required.Except(parsed.EnumerateAllNodes().Select(n=>n.Id)).ToArray();
        bool needsProof=parsed is not null && WidgetScriptAcceptance.HasInteractiveControls(parsed) && result["effectVerified"]?.GetValue<bool>()==false;
        bool valid=!needsProof && parsed is not null && missing.Length==0 && result["status"]?.ToString() is "passed" or "measured" or "review" &&
            WidgetDesignOptions.Verified(result);
        string? reason=needsProof && result["failure"] is null ? "interaction_unverified" : missing.Length>0 ? "missing: "+string.Join(",",missing.Take(4)) :
            result["failure"]?.ToString() ?? result["issues"]?.AsArray().OfType<JsonObject>().FirstOrDefault()?["code"]?.ToString() ??
            "incomplete_preview";
        return Replace(item with {Status=valid?"passed":"failed",Reason=valid?null:reason,
            Assertions=result["assertions"]?.GetValue<int>()??0},revision);
    }

    internal string Prompt()
    {
        var step=Active??throw new InvalidOperationException();
        string prior=string.Join("\n",Items.Take(Next).Select(s=>"- "+s.Title));
        string later=string.Join("\n",Items.Skip(Next+1).Select(s=>"- "+s.Title));
        return $"Approved DeskBox work plan, step {Next+1}/{Items.Count}. Implement only this step in the current widget. "+
            "Preserve working element IDs, user data, locks, manual changes and prior steps. Use a small edit, verify with test_widget. "+
            "If this is the first step, create a usable draft. Do not claim future work.\n"+
            $"Previously checked:\n{prior}\nCurrent step:\n{step.Title}\nPrevious diagnostic: {step.Reason}\nFor context only, later steps:\n{later}";
    }

    internal JsonObject Json()
    {
        var rows=new JsonArray();
        foreach (var item in Items)
            rows.Add((JsonNode)new JsonObject {["title"]=item.Title,["status"]=item.Status,["attempts"]=item.Attempts,
                ["before"]=item.Before,["revision"]=item.Checked,["assertions"]=item.Assertions,["reason"]=item.Reason});
        return new JsonObject {["head"]=Head,["verifiedSteps"]=Next,["complete"]=Complete,["steps"]=rows};
    }

    internal static StudioWorkPlan? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)||json.Length>64000) return null;
        try
        {
            var doc=JsonNode.Parse(json)!.AsObject();
            if (doc["steps"] is not JsonArray {Count:>0 and <=Limit} rows) return null;
            var items=new List<StudioWorkItem>();
            bool pending=false;
            foreach (var row in rows)
            {
                string title=row!["title"]!.GetValue<string>();
                string state=row["status"]!.GetValue<string>();
                if (string.IsNullOrWhiteSpace(title)||title.Length>600 || state is not
                    ("running" or "paused" or "pending" or "passed" or "failed" or "checking")) return null;
                string? reason=row["reason"]?.ToString();
                if (state is "running" or "checking") {state="paused";reason="interrupted";}
                if (state=="passed" && (pending || row["revision"] is null)) return null;
                pending|=state!="passed";
                items.Add(new(title,state,Math.Clamp(row["attempts"]?.GetValue<int>()??0,0,10000),
                    row["before"]?.ToString(),row["revision"]?.ToString(),row["assertions"]?.GetValue<int>()??0,reason));
            }
            return new(items,doc["head"]?.ToString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException or ArgumentException)
        { return null; }
    }
}
