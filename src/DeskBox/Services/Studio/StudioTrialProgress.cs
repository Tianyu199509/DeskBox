using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Keep a failed expectation separate from the model's latest demonstration.</summary>
internal sealed class StudioTrialProgress
{
    private WidgetPreviewPlan? _pending;
    private string? _failure;
    private int _repeats;
    private int _badPlans;
    internal bool UseHostTrial => _badPlans >= 2 || _repeats >= 3;
    internal bool HasPending => _pending is not null;
    internal WidgetPreviewPlan? PendingReplay(WidgetPreviewPlan latest,JsonObject report)
    {
        if (_pending is null || latest.Editor is not null || latest.Designs ||
            report["measured"]?.GetValue<bool>()!=true || report["complete"]?.GetValue<bool>()!=true ||
            report["failure"] is not null || report["status"]?.ToString() is not ("passed" or "review") ||
            SameScene(_pending,latest)) return null;
        // Never clear a previous contradiction based on different actions or a different fixture.
        return _pending with { Proposed=false,ModelTrial=true,AutoTest=true,ReviewMatrix=false,
            Evidence=latest.Evidence?.Fresh(),Reference=null };
    }

    internal static bool SameScene(WidgetPreviewPlan a,WidgetPreviewPlan b) =>
        a.Capsule==b.Capsule && a.Theme==b.Theme && a.Width==b.Width && a.Height==b.Height &&
        a.Sample==b.Sample && SameSequence(a.Steps,b.Steps);

    internal void Invalid() => _badPlans++;

    internal void Carry(StudioVerification? receipt)
    {
        if (receipt is not { Replay.Count: > 0 } || receipt.Reason is not ("expectation_mismatch" or "failed")) return;
        _pending ??= new WidgetPreviewPlan(0,0,"light",null,receipt.Replay,false,null,null)
            { Capsule=receipt.Capsule, Proposed=true, AutoTest=true };
    }

    internal WidgetPreviewPlan? ForReview(WidgetPreviewPlan? latest, IReadOnlyList<PreviewStep>? checks,
        string? sample, bool dark) => _pending ?? StudioOutcomeChecks.Replay(latest,checks,sample,dark);

    internal static bool SameSequence(IReadOnlyList<PreviewStep> a, IReadOnlyList<PreviewStep> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.Op == pair.Second.Op &&
            JsonNode.DeepEquals(JsonNode.Parse(pair.First.Args.GetRawText()),JsonNode.Parse(pair.Second.Args.GetRawText())));

    internal void Observe(WidgetPreviewPlan plan, JsonObject report, StudioRequestBudget budget)
    {
        _badPlans = 0;
        if (plan.Editor is not null || plan.Designs || plan.Steps.Count == 0) return;
        string? reason = report["failure"]?.ToString();
        if (reason is not null && report["steps"] is JsonArray trace)
        {
            var failure = trace.OfType<JsonObject>().FirstOrDefault(step=>step["ok"]?.GetValue<bool>() == false);
            if (failure?["op"]?.ToString() == "assert" && plan.Steps.Any(s=>WidgetScriptAcceptance.IsAction(s.Op)))
            {
                // The host reruns the original sequence even if a later proposal omits the failing check.
                _pending ??= plan with { Editor=null, Designs=false, Revision=null, Repair=false,
                    ReviewMatrix=false, Refine=false, Proposed=true, Evidence=null, CaptureInferred=null };
                int i = trace.IndexOf(failure);
                var check = i>=0 && i<plan.Steps.Count ? plan.Steps[i] : null;
                string key = reason + "/" + (check?.Id ?? check?.Args.GetRawText());
                _repeats = _failure == key ? _repeats+1 : 1;
                _failure = key;
            }
            return;
        }
        if (report["complete"]?.GetValue<bool>()!=true || report["measured"]?.GetValue<bool>()!=true ||
            report["proposedFailure"] is not null || report["status"]?.ToString() is not ("passed" or "review")) return;
        if (_pending is not null && SameScene(_pending,plan))
        {
            _pending = null;
            _repeats = 0;
            budget.Progress("recovered/" + _failure);
        }
        if (StudioVerification.Independent(report) is { } host && StudioVerification.Counts(host).Effects>0 &&
            host["steps"] is JsonArray steps)
        {
            var targets = steps.OfType<JsonObject>().Where(s=>WidgetScriptAcceptance.IsAction(s["op"]?.ToString()))
                .Select(s=>s["id"]?.ToString()).Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct().Order();
            budget.Progress("observed/" + string.Join("/",targets));
        }
    }
}
