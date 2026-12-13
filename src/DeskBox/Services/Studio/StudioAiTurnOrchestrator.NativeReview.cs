using System.Text.Json.Nodes;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed partial class StudioAiTurnOrchestrator
{
    // Feed measured defects into the existing bounded repair loop and candidate comparison.
    // No XAML host (CLI validation, tests) means no evidence, not a failed widget.
    private static async Task<TwoTierGateEvaluation> ReviewNativeCandidateAsync(
        TwoTierGateEvaluation gate, WidgetPreviewBundle bundle, string? sample, WidgetPreviewPlan? replay, CancellationToken token)
    {
        if (gate.HasBlockingFailure || UiDispatch.Phase != UiDispatch.PhaseKind.Ready) return gate;
        try
        {
            var plan = replay ?? new WidgetPreviewPlan(0, 0, "light", sample, [], true, null, null);
            JsonObject result = await WidgetPreviewRunner.RunAsync(bundle, plan, token).ConfigureAwait(false);
            return ApplyNativeFindings(gate, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"[StudioAI] Native candidate review unavailable ({ex.GetType().Name}).");
            return gate;
        }
    }

    internal static TwoTierGateEvaluation ApplyNativeFindings(TwoTierGateEvaluation gate, JsonObject report)
    {
        if (report["complete"]?.GetValue<bool>() != true || gate.Facts is not { } facts) return gate;
        if (report["status"]?.GetValue<string>() == "failed" && report["steps"] is JsonArray steps &&
            steps.OfType<JsonObject>().FirstOrDefault(s => s["ok"]?.GetValue<bool>() == false) is { } failed)
        {
            string? id = failed["id"]?.GetValue<string>();
            string reason = $"Replay failed at step {steps.IndexOf(failed) + 1}: {failed["op"]} {id} ({failed["reason"]}). Check the binding or event, then replay the same assertions.";
            var diagnostic = new StudioAggregatedDiagnostic("behavior.preview_failed", 1, id is null ? [] : [id], reason, reason);
            return new(false, true, false, (gate.PreflightFeedback + "\n" + reason).Trim(),
                facts with { BlockingGroups = [.. facts.BlockingGroups, diagnostic] });
        }
        if (report["failure"] is not null || report["issues"] is not JsonArray issues) return gate;
        var blocking = facts.BlockingGroups.ToList();
        var soft = facts.SoftGroups.ToList();
        var reasons = new List<string>();
        foreach (var issue in issues.OfType<JsonObject>())
        {
            if (issue["id"]?.GetValue<string>() is not { Length: > 0 } id ||
                issue["code"]?.GetValue<string>() is not { } code) continue;
            bool blocked = issue["blocking"]?.GetValue<bool>() == true;
            // Single-line truncation can be deliberate. Do not consume a retry for it alone.
            if (!blocked && code != "layout.render_overlap") continue;
            string hint = issue["hint"]?.GetValue<string>() ?? code;
            var group = new StudioAggregatedDiagnostic(code, 1, [id], hint, hint);
            (blocked ? blocking : soft).Add(group);
            reasons.Add($"[{code}] #{id} — {hint}");
        }
        if (report["visualReview"]?["issues"] is JsonArray visual)
        {
            // Heuristic judgments never force a new model round. Only measured legibility or hit-size failures do.
            foreach (var issue in visual.OfType<JsonObject>().Where(i => i["confidence"]?.ToString() == "measured").Take(4))
            {
                string code = issue["code"]?.ToString() ?? "";
                if (code is not ("visual.contrast" or "visual.target" or "visual.small_text")) continue;
                string id = issue["id"]?.ToString() ?? "";
                string hint = $"{issue["hint"]} ({issue["evidence"]})";
                soft.Add(new StudioAggregatedDiagnostic(code,1,[id],hint,hint));
                reasons.Add($"[{code}] #{id} — {hint}");
            }
        }
        if (reasons.Count == 0) return gate;
        if (report["suggestedEdit"] is JsonObject patch)
        {
            string edit = patch.ToJsonString();
            if (edit.Length <= 2400) reasons.Add("Replayed improvement on a copy. Preserve all other nodes: " + edit);
        }
        bool hard = gate.HasBlockingFailure || blocking.Count > 0;
        return new(false, hard, !hard, (gate.PreflightFeedback + "\nWinUI preview:\n" +
            string.Join("\n", reasons)).Trim(), facts with { BlockingGroups = blocking, SoftGroups = soft });
    }
}
