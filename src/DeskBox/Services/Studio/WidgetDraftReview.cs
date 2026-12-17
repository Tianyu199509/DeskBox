using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>Opt-in initial MCP draft review on the same detached WinUI surfaces as Studio.
/// Only local, declarative previews participate. Lack of evidence always keeps the submitted draft.</summary>
internal static class WidgetDraftReview
{
    internal sealed record Result(string Status,string? Manifest=null);

    internal static async Task<Result> ImproveAsync(WidgetPreviewBundle bundle,string request,CancellationToken token)
    {
        if (UiDispatch.Phase!=UiDispatch.PhaseKind.Ready || WidgetVisualPlanner.PreserveExplicitStyle(request,null) ||
            WidgetVisualPlanner.IsDesignTarget(request) || !WidgetRemix.CanEmbed(bundle)) return new("not_applicable");
        var goal=WidgetCreationIntent.Read(request);
        if (goal.AppearanceOnly || WidgetCreationIntent.NeedsDecision(request,false)) return new("deferred");
        try
        {
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(9));
            var plan=new WidgetPreviewPlan(0,0,"light",null,[],false,null,bundle.Revision,Refine:true)
                { AutoTest=true, Goal=goal };
            var report=await WidgetPreviewRunner.RunAsync(bundle,plan,limit.Token);
            if (report["refinement"] is not JsonObject selection)
                return new(report["failure"]?.ToString() ?? "unmeasured");
            if (WidgetVisualPlanner.ApplyVerified(bundle,selection) is not { } winner)
                return new(selection["selection"]?.ToString()=="original" ? "keep_original" : "unverified_edit");
            winner=WidgetFeatureRequirements.Stamp(winner);
            var check=CustomWidgetCompilerPipeline.Compile(winner,null,bundle.Locales,runOnInitDryRun:false,
                normalizeDom:false,autoWireCapabilities:false);
            if (check.HasHardErrors || check.HasActionableSoftIssues || check.Manifest is null) return new("invalid_update");

            var final=await WidgetPreviewRunner.RunAsync(bundle with { Manifest=winner },
                plan with {Refine=false,Revision=null,ReviewMatrix=true},limit.Token);
            if (!WidgetDesignOptions.Verified(final)) return new("layout_regression");
            if (!JsonNode.DeepEquals(report["goalReview"],final["goalReview"]) ||
                report["assertions"]?.GetValue<int>()!=final["assertions"]?.GetValue<int>()) return new("interaction_regression");
            return new("verified",winner);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("timeout"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"[Studio] No verified MCP layout improvement ({ex.GetType().Name}).");
            return new("unavailable");
        }
    }
}
