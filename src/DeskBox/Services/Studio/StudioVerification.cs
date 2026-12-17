using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Host-only evidence for a single immutable bundle. Never serialize fixture contents or
/// accept a model's verdict as a receipt. Older receipts are useful only as replay instructions.</summary>
internal sealed record StudioVerification(
    string Revision, string Fixture, bool Capsule, string Behavior, string Reason,
    int Actions, int Assertions, int Effects, bool Simulated, bool Complete,
    string? Failure, IReadOnlyList<PreviewStep> Replay, IReadOnlyList<string> Notes)
{
    private static string Fingerprint(string? sample, WidgetPreviewBundle bundle)
    {
        if (string.IsNullOrWhiteSpace(sample)) return "";
        try { if (WidgetPreviewPlan.EffectiveSample(sample,CustomWidgetManifestParser.Parse(bundle.Manifest).Manifest) is null) return ""; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException) { }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sample)));
    }

    internal bool Matches(WidgetPreviewBundle bundle, string? sample, bool capsule) =>
        Revision == bundle.Revision && Fixture == Fingerprint(sample,bundle) && Capsule == capsule;

    // An independent run starts at the original scene. No actions or assertions
    // from the proposed run are allowed to carry over into this trace.
    internal static JsonObject? Independent(JsonObject result)
    {
        if (result["independentCheck"] is not JsonObject host ||
            host["authority"]?.ToString()!="host" || host["measured"]?.GetValue<bool>()!=true ||
            string.IsNullOrEmpty(result["revision"]?.ToString()) || host["revision"]?.ToString()!=result["revision"]?.ToString() ||
            host["complete"]?.GetValue<bool>()!=true || host["failure"] is not null || host["proposedFailure"] is not null ||
            !Counts(host).Clean) return null;
        return host;
    }

    internal static (int Actions,int Effects,bool Clean) Counts(JsonObject report)
    {
        int actions = 0, effects = 0;
        if (report["steps"] is not JsonArray trace) return (0,0,false);
        foreach (var step in trace)
        {
            if (step is not JsonObject row || row["ok"]?.GetValue<bool>()!=true) return (actions,0,false);
            if (WidgetScriptAcceptance.IsAction(row["op"]?.ToString())) actions++;
            if (actions>0 && row["op"]?.ToString()=="assert" && row["effectAssertion"]?.GetValue<bool>()==true) effects++;
        }
        return (actions,effects,true);
    }

    internal static bool SharesAction(JsonObject primary,JsonObject host)
    {
        static IEnumerable<(string? Op,string? Id)> Actions(JsonObject report) =>
            (report["steps"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(row=>WidgetScriptAcceptance.IsAction(row["op"]?.ToString()))
                .Select(row=>(row["op"]?.ToString(),row["id"]?.ToString()));
        return Actions(primary).Intersect(Actions(host)).Any();
    }

    internal static StudioVerification Read(WidgetPreviewBundle bundle, WidgetPreviewPlan plan, JsonObject result)
    {
        string revision = bundle.Revision;
        bool same = result["revision"]?.ToString() == revision;
        bool complete = same && result["complete"]?.GetValue<bool>() == true &&
            result["measured"]?.GetValue<bool>() == true;
        string? failure = result["failure"]?.ToString();
        bool disputed = result["proposedFailure"] is not null;
        bool model = plan.ModelSequence || result["authority"]?.ToString()=="model";
        var primary = Counts(result);
        int actions = primary.Actions, effects = model ? 0 : primary.Effects;
        bool modelObserved = model && primary.Effects>0;
        int assertions = same ? result["assertions"]?.GetValue<int>() ?? 0 : 0;
        if (complete && failure is null && !disputed && Independent(result) is { } host)
        {
            var separate = Counts(host);
            assertions += host["assertions"]?.GetValue<int>() ?? 0;
            actions += separate.Actions;
            effects += separate.Effects;
        }
        bool blocked = result["status"]?.ToString() == "blocked" || failure?.StartsWith("blocked:",StringComparison.Ordinal)==true;
        bool exploratory = plan.Evidence?.Exploratory == true;
        bool failed = complete && !blocked && !disputed && result["status"]?.ToString()=="failed" &&
            (!exploratory || failure=="script_error");
        bool verified = complete && !blocked && !disputed && failure is null && effects > 0 &&
            primary.Clean;
        var notes = result["verificationNotes"]?.AsArray().Select(n => n?["code"]?.ToString() ?? "").Distinct().ToArray() ?? [];
        string fixture = Fingerprint(plan.Sample,bundle);
        bool simulated = result["sources"] is JsonArray { Count: > 0 } ||
            result["suppressedEffects"] is JsonArray {Count:>0} || fixture.Length>0;
        string reason = !same ? (failure ?? "different_revision") : blocked ? "isolated" :
            !complete ? "incomplete" : disputed ? "expectation_mismatch" : failed ? "failed" :
            verified ? (WidgetScriptAcceptance.HasOutcome(result) ? "observed" : "partial") :
            modelObserved ? "proposal_only" : actions == 0 ? "no_safe_sequence" : "no_change_proven";
        return new(revision, fixture, plan.Capsule,
            failed ? "failed" : verified ? "passed" : "unverified", reason, actions, assertions, effects,
            simulated, complete, failed ? WidgetScriptAcceptance.Feedback(result) : result["proposedFailure"]?.ToString(),
            plan.Steps.Any(step=>step.Op=="assert") ? plan.Steps : [], notes);
    }
}
