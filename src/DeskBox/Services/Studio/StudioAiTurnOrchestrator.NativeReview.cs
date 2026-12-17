using System.Text.Json.Nodes;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed partial class StudioAiTurnOrchestrator
{
    // Feed measured defects into the existing bounded repair loop and candidate comparison.
    // No XAML host (CLI validation, tests) means no evidence, not a failed widget.
    private static async Task<(TwoTierGateEvaluation Gate, StudioTurnResult Turn)> ReviewNativeCandidateAsync(
        TwoTierGateEvaluation gate, StudioTurnResult turn, WidgetPreviewBundle bundle, string? sample,
        WidgetPreviewPlan? replay, bool refine, CancellationToken token, WidgetReferenceProfile? reference, string? briefMarkdown, WidgetCreationIntent? goal, bool observe, bool includeImages, bool structureOnly)
    {
        if (gate.HasBlockingFailure || UiDispatch.Phase != UiDispatch.PhaseKind.Ready) return (gate,turn);
        try
        {
            var plan = (replay ?? new WidgetPreviewPlan(0, 0, reference?.Dark == true ? "dark" : "light", sample, [], true, null, null)) with { Sample=replay is null ? sample : replay.Sample, Refine = refine, Reference = reference, Brief=briefMarkdown, AutoTest = true, Goal=goal };
            if (observe)
            {
                bool content = StudioRenderEvidence.AllowContent(true, structureOnly, plan.Sample, bundle);
                plan = plan with { Evidence = new StudioRenderEvidence(content, includeImages), ReviewMatrix=true };
            }
            // Collect populated-layout evidence separately without seeding user workflow actions.
            if (sample is not null && plan.Sample is null && plan.ReviewMatrix)
                plan=plan with { LayoutSample=sample };
            if (goal?.CapsuleOnly==true)
                plan = plan with { Capsule=true, ReviewMatrix=false, Refine=false, Repair=false };
            JsonObject result = await WidgetPreviewRunner.RunAsync(bundle, plan, token).ConfigureAwait(false);
            turn = turn with { Verification = StudioVerification.Read(bundle, plan, result) };
            var reviewed = WithEvidence(ApplyObservedFindings(gate,result,plan.Evidence), plan.Evidence, result);
            if (refine && result["refinement"] is JsonObject comparison &&
                WidgetVisualPlanner.ApplyVerified(bundle, comparison) is { } updated)
            {
                updated=WidgetFeatureRequirements.Stamp(updated);
                var check = CustomWidgetCompilerPipeline.Compile(updated,bundle.Logic,bundle.Locales,sample,
                    runOnInitDryRun:false,normalizeDom:false,autoWireCapabilities:false);
                if (!check.HasHardErrors && !check.HasActionableSoftIssues)
                {
                    // Resolve the original diagnostics against a fresh replay of the exact final bundle.
                    var confirmationPlan = plan with { Refine=false, Repair=false, Revision=null,
                        ReviewMatrix=observe, Evidence=plan.Evidence?.Fresh() };
                    var confirmation = await WidgetPreviewRunner.RunAsync(bundle with { Manifest=updated },
                        confirmationPlan, token).ConfigureAwait(false);
                    if (confirmation["complete"]?.GetValue<bool>()!=true || confirmation["failure"] is not null ||
                        confirmation["assertions"]?.GetValue<int>()!=result["assertions"]?.GetValue<int>()) return (reviewed,turn);
                    var verified=WithEvidence(ApplyObservedFindings(gate,confirmation,confirmationPlan.Evidence), confirmationPlan.Evidence, confirmation);
                    if (!verified.IsClean) return (reviewed,turn);
                    var parsed = check.ValidationResult.ToParseResult();
                    if (parsed.Manifest is not null && bundle.Locales is { HasAnyLocale:true })
                        parsed = parsed with { Manifest = parsed.Manifest.WithLocales(bundle.Locales) };
                    return (verified, turn with { ManifestJson=updated, ParseResult=parsed, WasAutoRepaired=true,
                    Verification=StudioVerification.Read(bundle with { Manifest=updated }, confirmationPlan, confirmation) });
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

    internal static TwoTierGateEvaluation ApplyObservedFindings(TwoTierGateEvaluation gate, JsonObject report,
        StudioRenderEvidence? evidence)
    {
        // Exploratory input can legitimately be rejected. Keep the evidence, and let
        // independently specified outcomes determine whether a candidate can be used.
        if (evidence?.Exploratory == true && report["failure"] is not null &&
            report["failure"]?.ToString() != "script_error") return gate;
        return ApplyNativeFindings(gate,report);
    }

    private static TwoTierGateEvaluation WithEvidence(TwoTierGateEvaluation gate, StudioRenderEvidence? evidence, JsonObject report)
    {
        if (evidence?.Measured != true || report["measured"]?.GetValue<bool>() != true) return gate;
        evidence.Complete(report);
        return gate with { Evidence=evidence };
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
        if (report["proposedFailure"] is JsonValue mismatch && mismatch.TryGetValue<string>(out var explanation))
        {
            string hint = "The proposed check did not match. Compare the actual behavior with the user request. " +
                "Correct the implementation or a mistaken expectation, without deleting functionality. " + explanation;
            soft.Add(new StudioAggregatedDiagnostic("behavior.proposed_check", 1, [], hint, hint));
            reasons.Add(hint);
        }
        // Missing coverage is not a failing assertion. Ask for evidence without
        // mandating a particular component tree or a domain-specific implementation.
        if (report["verificationNotes"] is JsonArray notes)
        {
            foreach (var note in notes.OfType<JsonObject>().Where(n=>n["code"]?.ToString() is "navigation.no_entry" or "visual.static_drawing" or "visual.coincident_targets" or "collection.review_access").Take(3))
            {
                string id = note["id"]?.ToString() ?? "";
                string hint = $"Check #{id}: {note["hint"]}";
                soft.Add(new StudioAggregatedDiagnostic(note["code"]!.ToString(), 1, [id], hint, hint));
                reasons.Add(hint);
            }
        }
        foreach (var issue in issues.OfType<JsonObject>())
        {
            if (issue["id"]?.GetValue<string>() is not { Length: > 0 } id ||
                issue["code"]?.GetValue<string>() is not { } code) continue;
            bool blocked = issue["blocking"]?.GetValue<bool>() == true;
            // Single-line truncation can be deliberate. Do not consume a retry for it alone.
            if (!blocked && code is not ("layout.render_overlap" or "layout.center_covered" or "layout.hit_test_disabled")) continue;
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
