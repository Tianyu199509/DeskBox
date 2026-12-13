using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;

namespace DeskBox.Services;

internal static partial class WidgetPreviewRunner
{
    private delegate Task<(WidgetPreviewTrial Trial,WidgetPreviewRuntime Runtime)> RenderCase(
        WidgetPreviewBundle bundle, WidgetPreviewPlan options);

    // Compare real UI measurements and the original assertions. Never accept a trade of one defect for another.
    private static async Task CompareAsync(WidgetPreviewBundle bundle, WidgetPreviewPlan plan,
        CustomWidgetManifest manifest, WidgetPreviewTrial original, WidgetPreviewRuntime runtime,
        JsonObject result, RenderCase run, int height)
    {
        if (original.Last is not { Measured:true } initial || original.Partial ||
            original.Failure is not null || runtime.SkippedVisuals.Count > 0) return;
        var reading = WidgetVisualPlanner.Read(manifest,initial);
        var alternatives = new JsonArray();
        var summary = new JsonObject
        {
            ["original"] = WidgetVisualPlanner.Describe(reading),
            ["variants"] = alternatives, ["selection"] = "original",
            ["scope"] = "current actions + independent light/dark layouts at 280 and 480 DIP"
        };
        result["refinement"] = summary;
        var variants = WidgetVisualPlanner.Propose(bundle.Manifest,reading,original.VisualFindings,plan.Focus)
            .DistinctBy(p => p.Manifest).Take(2).ToList();
        if (plan.Reference is { HasSignal:true } image && original.Match is not null)
        {
            summary["originalDistance"] = original.Match.ToJson()["distance"]!.DeepClone();
            if (WidgetVisualPlanner.MatchReference(bundle.Manifest,image,reading,plan.Focus) is { } matching)
            {
                var adjacent = WidgetVisualPlanner.MatchReference(bundle.Manifest,image,reading,plan.Focus,adjacent:true);
                variants = new[] { matching,adjacent }.OfType<WidgetVisualPlanner.Proposal>()
                    .Concat(variants).DistinctBy(p=>p.Manifest).Take(2).ToList();
            }
        }
        if (variants.Count == 0) { summary["reason"] = "no_safe_edits"; return; }
        var baselines = new List<(WidgetPreviewPlan Plan,WidgetPreviewTrial Trial)>();
        foreach (int width in new[] {280,480})
        foreach (string theme in new[] {"light","dark"})
        {
            var view = plan with { Width = width, Height = height, Theme = theme, Repair = false,
                ReviewMatrix = false, Refine = false, Steps = [], Focus = null, Reference = null };
            var baseline = await run(bundle,view);
            if (baseline.Trial.Failure is not null || baseline.Trial.Partial || baseline.Runtime.SkippedVisuals.Count > 0)
            {
                summary["reason"] = "incomplete_reference";
                return;
            }
            baselines.Add((view,baseline.Trial));
        }

        int baseIssues = original.VisualFindings.Count + baselines.Sum(b => b.Trial.VisualFindings.Count);
        int baseDeficits = WidgetVisualPlanner.Deficits(reading);
        double bestDistance = original.Match?.Distance ?? 0;
        int bestIssues = baseIssues, bestDeficits = baseDeficits;
        int bestChanges = int.MaxValue, bestSparse = WidgetVisualPlanner.SparseFlow(reading);
        summary["originalVisualFindingsAcrossViews"] = baseIssues;
        WidgetVisualPlanner.Proposal? winner = null;
        foreach (var proposed in variants)
        {
            var info = new JsonObject { ["name"] = proposed.Name, ["index"] = alternatives.Count, ["accepted"] = false };
            alternatives.Add((JsonNode)info);
            var compiled = CustomWidgetCompilerPipeline.Compile(proposed.Manifest,bundle.Logic,bundle.Locales,
                plan.Sample,runOnInitDryRun:false,normalizeDom:false,autoWireCapabilities:false);
            if (compiled.HasHardErrors || compiled.Manifest is null) { info["reason"] = "invalid"; continue; }
            var candidate = bundle with {Manifest=proposed.Manifest};
            var replay = await run(candidate,plan);
            if (replay.Runtime.SkippedVisuals.Count > 0 || !WidgetVisualPlanner.Preserves(original,replay.Trial) ||
                !replay.Runtime.Actions.SequenceEqual(runtime.Actions))
            {
                info["reason"] = "interaction_or_layout_regression";
                continue;
            }
            if (original.Match is { } before)
            {
                if (replay.Trial.Match is not { } after) { info["reason"] = "missing_frame"; continue; }
                info["comparison"] = after.ToJson();
                if (after.Distance >= before.Distance - 0.00001) { info["reason"] = "no_reference_improvement"; continue; }
            }
            var next = WidgetVisualPlanner.Read(compiled.Manifest,replay.Trial.Last!);
            info["plan"] = WidgetVisualPlanner.Describe(next);
            info["assertions"] = replay.Trial.Assertions;
            int issues = replay.Trial.VisualFindings.Count;
            int checkedViews = 0;
            foreach (var (view,reference) in baselines)
            {
                var rendered = await run(candidate,view);
                if (rendered.Runtime.SkippedVisuals.Count != 0 || !WidgetVisualPlanner.Preserves(reference, rendered.Trial))
                {
                    info["rejectedAt"] = $"{view.Width}/{view.Theme}";
                    break;
                }
                issues += rendered.Trial.VisualFindings.Count;
                checkedViews++;
            }
            info["viewsPassed"] = checkedViews;
            if (checkedViews != baselines.Count) { info["reason"] = "viewport_regression"; continue; }
            int deficits = WidgetVisualPlanner.Deficits(next);
            info["visualFindingsAcrossViews"] = issues;
            if (issues > baseIssues || deficits > baseDeficits || (original.Match is null && issues == baseIssues && deficits == baseDeficits))
            {
                info["reason"] = "no_measured_improvement";
                continue;
            }
            info["accepted"] = true;
            info["changedNodes"] = proposed.Nodes.Count;
            int sparse = WidgetVisualPlanner.SparseFlow(next);
            double distance = replay.Trial.Match?.Distance ?? 0;
            if ((distance,issues,deficits,sparse,proposed.Nodes.Count).CompareTo((bestDistance,bestIssues,bestDeficits,bestSparse,bestChanges)) >= 0) continue;
            bestDistance = distance;
            summary["selectedIndex"] = alternatives.Count - 1;
            bestSparse = sparse;
            winner = proposed;
            bestIssues = issues;
            bestDeficits = deficits;
            bestChanges = proposed.Nodes.Count;
        }
        if (winner is null) { summary["reason"] = "keep_original"; return; }
        summary["selection"] = winner.Name;
        summary["edit"] = new JsonObject { ["upsertElements"] = winner.Nodes };
        if (winner.RootPatch is not null) summary["edit"]!["patchRoot"] = winner.RootPatch;
        if (original.Match is not null) summary["selectedDistance"] = Math.Round(bestDistance,5);
        summary["reason"] = original.Match is not null ? "closer_to_reference" : bestIssues < baseIssues ? "fewer_visual_findings" : "clearer_hierarchy";
        summary["reviewedRevision"] = bundle.Revision;
    }
}
