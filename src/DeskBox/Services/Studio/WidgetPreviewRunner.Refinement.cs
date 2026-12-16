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
            ["scope"] = "current actions and independent light/dark layouts at 280 and 480 DIP"
        };
        result["refinement"] = summary;
        var variants = WidgetAdaptiveLayout.Propose(bundle.Manifest,reading,original.VisualFindings,plan.Focus,initial.Height)
            .Concat(WidgetVisualPlanner.Propose(bundle.Manifest,reading,original.VisualFindings,plan.Focus))
            .DistinctBy(p => p.Manifest).Take(3).ToList();
        var repair = original.RepairTarget is { } broken
            ? Suggest(bundle.Manifest,broken.Issues,broken.Nodes,original.RepairWidth)
            : SuggestVisual(bundle.Manifest,original.VisualFindings);
        if (repair is { } fix && (plan.Focus is null || fix.Changes.ContainsKey(plan.Focus)) &&
            fix.Changes.All(change=>change.Value is JsonObject))
            variants.Insert(0,new WidgetVisualPlanner.Proposal("repair",fix.Json,fix.Changes));
        variants = variants.DistinctBy(v=>v.Manifest).Take(3).ToList();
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
        if (WidgetKeypadLayout.Propose(bundle,manifest,initial,plan.Focus) is {} grid)
            variants=variants.Prepend(grid).DistinctBy(item=>item.Manifest).Take(3).ToList();
        if (plan.Reference is {HasSignal:true} targetImage && original.Match is not null &&
            WidgetKeypadLayout.Propose(bundle,manifest,initial,plan.Focus,targetImage,height) is {} gridMatch)
            variants=variants.Prepend(gridMatch).DistinctBy(item=>item.Manifest).Take(3).ToList();
        if (variants.Count == 0) { summary["reason"] = "no_safe_edits"; return; }
        var baselines = new List<(WidgetPreviewPlan Plan,WidgetPreviewTrial Trial)>();
        foreach (int width in new[] {280,480})
        foreach (string theme in new[] {"light","dark"})
        {
            // The primary run already exercises the full interaction. Also measure a populated
            // narrow/dark layout whenever an interaction can reveal controls or grow a list.
            bool checkPopulated = width == 280 && theme == "dark" && plan.Steps.Count is > 0 and <= 12 &&
                !plan.Steps.Any(step => step.Op is "resize" or "advance_time");
            var view = plan with { Width = width, Height = height, Theme = theme, Repair = false,
                ReviewMatrix = false, Refine = false, Steps = checkPopulated ? plan.Steps : [], Focus = null,
                Reference = null, AutoTest=false, CaptureInferred=null };
            if (checkPopulated) summary["populatedComparison"] = "280/dark";
            var baseline = await run(bundle,view);
            if (baseline.Trial.Failure is not null || baseline.Trial.Partial || baseline.Runtime.SkippedVisuals.Count > 0)
            {
                summary["reason"] = "incomplete_reference";
                return;
            }
            baselines.Add((view,baseline.Trial));
        }

        var heightChecks = new List<(WidgetPreviewPlan Plan,WidgetPreviewTrial Trial)>();
        if (variants.Any(p=>p.Name is "balanced" or "spotlight" or "split"))
        {
            foreach (int h in new[] { Math.Min(height,180),Math.Max(height,380) }.Distinct().Where(h=>h!=height))
            {
                var other = baselines[0].Plan with { Height=h };
                var control = await run(bundle,other);
                if (control.Trial.Failure is not null || control.Trial.Partial || control.Runtime.SkippedVisuals.Count>0)
                {
                    summary["reason"]="incomplete_height_check";
                    return;
                }
                heightChecks.Add((other,control.Trial));
            }
        }
        summary["extraHeightChecks"]=heightChecks.Count;
        int baseIssues = original.VisualFindings.Count + baselines.Sum(b => b.Trial.VisualFindings.Count);
        int baseDeficits = WidgetVisualPlanner.Deficits(reading);
        int baseLayout=original.Findings.Count + baselines.Sum(b=>b.Trial.Findings.Count);
        int bestLayout=baseLayout;
        double bestDistance = original.Match?.Distance ?? 0;
        int bestIssues = baseIssues, bestDeficits = baseDeficits;
        int bestChanges = int.MaxValue, bestSparse = WidgetVisualPlanner.SparseFlow(reading);
        summary["originalVisualFindingsAcrossViews"] = baseIssues;
        WidgetVisualPlanner.Proposal? winner = null;
        foreach (var proposed in variants)
        {
            var info = new JsonObject { ["name"] = proposed.Name, ["index"] = alternatives.Count, ["accepted"] = false };
            alternatives.Add((JsonNode)info);
            if (WidgetEditConstraints.Check(plan.Brief,bundle.Manifest,bundle.Logic,proposed.Manifest,bundle.Logic) is not null)
            {
                info["reason"]="design_locked";
                continue;
            }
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
            int layout=replay.Trial.Findings.Count;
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
                layout+=rendered.Trial.Findings.Count;
                checkedViews++;
            }
            info["viewsPassed"] = checkedViews;
            if (checkedViews != baselines.Count) { info["reason"] = "viewport_regression"; continue; }
            int heightsPassed=0;
            foreach (var (view,control) in heightChecks)
            {
                var rendered = await run(candidate,view);
                if (rendered.Runtime.SkippedVisuals.Count>0 || !WidgetVisualPlanner.Preserves(control,rendered.Trial)) break;
                heightsPassed++;
            }
            info["heightsPassed"]=heightsPassed;
            if (heightsPassed!=heightChecks.Count) { info["reason"]="height_regression"; continue; }
            int deficits = WidgetVisualPlanner.Deficits(next);
            info["visualFindingsAcrossViews"] = issues;
            info["layoutFindingsAcrossViews"]=layout;
            if (layout>baseLayout || issues > baseIssues || deficits > baseDeficits ||
                (original.Match is null && layout==baseLayout && issues == baseIssues && deficits == baseDeficits))
            {
                info["reason"] = "no_measured_improvement";
                continue;
            }
            info["accepted"] = true;
            info["changedNodes"] = proposed.Nodes.Count;
            int sparse = WidgetVisualPlanner.SparseFlow(next);
            double distance = replay.Trial.Match?.Distance ?? 0;
            if ((layout,distance,issues,deficits,sparse,proposed.Nodes.Count).CompareTo((bestLayout,bestDistance,bestIssues,bestDeficits,bestSparse,bestChanges)) >= 0) continue;
            bestLayout=layout;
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
        summary["selectedVisualFindingsAcrossViews"]=bestIssues;
        summary["removedVisualFindings"]=baseIssues-bestIssues;
        summary["edit"] = new JsonObject { ["upsertElements"] = winner.Nodes };
        if (winner.RootPatch is not null) summary["edit"]!["patchRoot"] = winner.RootPatch;
        if (original.Match is not null) summary["selectedDistance"] = Math.Round(bestDistance,5);
        summary["removedLayoutFindings"]=baseLayout-bestLayout;
        summary["reason"] = bestLayout < baseLayout ? "fewer_layout_findings" : original.Match is not null ? "closer_to_reference" : bestIssues < baseIssues ? "fewer_visual_findings" : "clearer_hierarchy";
        summary["reviewedRevision"] = bundle.Revision;
    }
}
