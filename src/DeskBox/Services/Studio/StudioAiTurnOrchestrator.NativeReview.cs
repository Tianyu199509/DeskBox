using System.Text.Json.Nodes;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed partial class StudioAiTurnOrchestrator
{
    // Feed measured defects into the existing bounded repair loop and candidate comparison.
    // No XAML host (CLI validation, tests) means no evidence, not a failed widget.
    private static async Task<(TwoTierGateEvaluation Gate, StudioTurnResult Turn)> ReviewNativeCandidateAsync(
        TwoTierGateEvaluation gate, StudioTurnResult turn, WidgetPreviewBundle bundle, string? sample,
        WidgetPreviewPlan? replay, bool refine, CancellationToken token, WidgetReferenceProfile? reference, string? briefMarkdown, WidgetCreationIntent? goal)
    {
        if (gate.HasBlockingFailure || UiDispatch.Phase != UiDispatch.PhaseKind.Ready) return (gate,turn);
        try
        {
            var plan = (replay ?? new WidgetPreviewPlan(0, 0, reference?.Dark == true ? "dark" : "light", sample, [], true, null, null)) with { Refine = refine, Reference = reference, Brief=briefMarkdown, AutoTest = true, Goal=goal };
            JsonObject result = await WidgetPreviewRunner.RunAsync(bundle, plan, token).ConfigureAwait(false);
            var reviewed = ApplyNativeFindings(gate,result);
            if (refine && result["refinement"] is JsonObject comparison &&
                WidgetVisualPlanner.ApplyVerified(bundle, comparison) is { } updated)
            {
                updated=WidgetFeatureRequirements.Stamp(updated);
                var check = CustomWidgetCompilerPipeline.Compile(updated,bundle.Logic,bundle.Locales,sample,
                    runOnInitDryRun:false,normalizeDom:false,autoWireCapabilities:false);
                if (!check.HasHardErrors && !check.HasActionableSoftIssues)
                {
                    // Resolve the original diagnostics against a fresh replay of the exact final bundle.
                    var confirmation = await WidgetPreviewRunner.RunAsync(bundle with { Manifest=updated },
                        plan with { Refine=false, Repair=false, Revision=null, ReviewMatrix=false },token).ConfigureAwait(false);
                    if (confirmation["complete"]?.GetValue<bool>()!=true || confirmation["failure"] is not null ||
                        confirmation["assertions"]?.GetValue<int>()!=result["assertions"]?.GetValue<int>()) return (reviewed,turn);
                    var verified=ApplyNativeFindings(gate,confirmation);
                    if (!verified.IsClean) return (reviewed,turn);
                    var parsed = check.ValidationResult.ToParseResult();
                    if (parsed.Manifest is not null && bundle.Locales is { HasAnyLocale:true })
                        parsed = parsed with { Manifest = parsed.Manifest.WithLocales(bundle.Locales) };
                    return (verified, turn with { ManifestJson=updated, ParseResult=parsed, WasAutoRepaired=true });
                }
            }
            return (reviewed,turn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"[StudioAI] Native candidate review unavailable ({ex.GetType().Name}).");
            return (gate,turn);
        }
    }

    internal static TwoTierGateEvaluation ApplyNativeFindings(TwoTierGateEvaluation gate, JsonObject report)
    {
        if (report["complete"]?.GetValue<bool>() != true || gate.Facts is not { } facts) return gate;
        if (report["status"]?.GetValue<string>() == "failed" && report["steps"] is JsonArray steps &&
            steps.OfType<JsonObject>().FirstOrDefault(s => s["ok"]?.GetValue<bool>() == false) is { } failed)
        {
            string? id = failed["id"]?.GetValue<string>();
            string reason=WidgetScriptAcceptance.Feedback(report);
            var diagnostic = new StudioAggregatedDiagnostic("behavior.preview_failed", 1, id is null ? [] : [id], reason, reason);
            return new(false, true, false, (gate.PreflightFeedback + "\n" + reason).Trim(),
                facts with { BlockingGroups = [.. facts.BlockingGroups, diagnostic] });
        }
        if (report["failure"] is not null || report["issues"] is not JsonArray issues) return gate;
        var blocking = facts.BlockingGroups.ToList();
        var soft = facts.SoftGroups.ToList();
        var reasons = new List<string>();
        if(report["goalReview"]?["unverified"] is JsonArray unverified && unverified.Any(n=>n?.ToString()=="arithmetic"))
        {
            const string missing="No verified arithmetic readout. Check for missing or overlapping active keys, initialize a visible dynamic result and replay a whole operation including equals. "+CustomWidgetScriptEngine.ActionContract;
            blocking.Add(new StudioAggregatedDiagnostic("behavior.unverified",1,[],missing,missing));
            reasons.Add(missing);
        }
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
                if (code is not ("visual.contrast" or "visual.target" or "visual.small_text" or "visual.grid_key_clipped")) continue;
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
