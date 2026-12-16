using DeskBox.Controls.WidgetContents;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

internal static partial class WidgetPreviewRunner
{
    // Render the desktop projection itself, with fresh data. Keep the main widget
    // out of the frame, and never send the live user's desktop or saved records.
    private static async Task<JsonObject> RunCapsuleAsync(WidgetPreviewBundle bundle, WidgetPreviewPlan plan,
        CustomWidgetManifest manifest, PreviewHost host, CustomWidgetHostAppearanceProfile appearance,
        double textSize, CancellationToken token)
    {
        var config = new WidgetConfig { Id="__agent_capsule_"+Guid.NewGuid().ToString("N"),
            WidgetKind=WidgetKind.Custom, Name=manifest.Name, Width=320, Height=52 };
        var runtime = new WidgetPreviewRuntime { Fixtures = new WidgetPreviewFixtures(manifest,
            host.Localization.CurrentCultureName, DateTimeOffset.Now) };
        using var vm = new CustomWidgetViewModel(config,host.Localization,isPreviewOnly:true,
            dispatcherQueue:Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())
        {
            IsUntrustedStagePreview=true, AllowPreviewHostStandIns=false, PreviewRuntime=runtime
        };
        vm.ApplyPreviewBundle(bundle.Manifest,bundle.Logic,bundle.Locales,preserveRuntimeData:false);
        if (!string.IsNullOrWhiteSpace(plan.Sample) && !vm.ApplyPreviewSampleDataJson(plan.Sample))
            throw new ArgumentException("No sample data could be applied.");
        async Task<bool> Measure(bool first)
        {
            var shot=await WidgetManager.RenderIsolatedWidgetFrameAsync(config,vm,true,plan.Theme=="dark",
                textSize,appearance,null,token);
            if (shot.PngBytes is not {Length:>0}) return false;
            if (plan.Evidence is { } evidence)
            {
                evidence.CapsuleLayout(shot.MeasuredWidth,shot.MeasuredHeight,vm.CapsuleHasPrimaryAction);
                await evidence.PixelsAsync(shot.PngBytes,first,token);
            }
            return true;
        }
        if (!await Measure(true)) return Unmeasured("capsule_unavailable");
        var steps=new JsonArray();
        string[] initialLabels = [vm.CapsuleTitle??"",vm.CapsuleSummary??"",vm.CapsuleBadge??""];
        // This probe is selected by the host. Never borrow a model assertion as its oracle.
        bool probe = plan.AutoTest && plan.Steps.Count==0 && vm.CapsuleHasPrimaryAction;
        if (probe)
            plan=plan with { Steps=[WidgetPreviewAcceptance.ToStep(new JsonObject{ ["op"]="click",["id"]="primaryAction" })] };
        int assertions=0;
        bool acted=false;
        string? failure=null;
        string Label(string? id) => (id switch { "title"=>vm.CapsuleTitle, "badge"=>vm.CapsuleBadge, _=>vm.CapsuleSummary }) ?? "";
        var original = plan.Steps.Where(s=>s.Op=="assert" && s.Id is not null).Distinct()
            .ToDictionary(s=>s, s=>Label(s.Id));
        var unchanged = plan.Steps.Where(s=>s.Op=="assert" && s.Id is null &&
            WidgetPreviewRuntime.CheckState(s,vm) is null).ToHashSet();
        foreach (var step in plan.Steps)
        {
            token.ThrowIfCancellationRequested();
            switch (step.Op)
            {
                case "click" when step.Id=="primaryAction" && vm.CapsuleHasPrimaryAction:
                    await vm.ExecuteCapsulePrimaryActionAsync();
                    acted=true;
                    break;
                case "assert" when step.Id is null:
                    assertions++;
                    failure=WidgetPreviewRuntime.CheckState(step,vm);
                    break;
                case "assert" when step.Id is "title" or "badge" or "summary" &&
                    (step.Args.TryGetProperty("text",out _) || step.Args.TryGetProperty("containsText",out _) || step.Args.TryGetProperty("changed",out _)):
                    assertions++;
                    string value=Label(step.Id);
                    if (original[step]==value)
                    {
                        unchanged.Add(step);
                        if (step.Args.TryGetProperty("changed",out _)) failure="no_visible_change";
                    }
                    if (step.Args.TryGetProperty("text",out var expected) && value!=expected.GetString() ||
                        step.Args.TryGetProperty("containsText",out var part) && !value.Contains(part.GetString()!,StringComparison.Ordinal))
                        failure="capsule_text_mismatch";
                    break;
                case "reload":
                    vm.ApplyPreviewManifestJson(bundle.Manifest,preserveRuntimeData:true);
                    acted=true;
                    break;
                case "advance_time":
                    runtime.Advance(vm,step.Args.GetProperty("ms").GetInt32(),token);
                    acted=true;
                    break;
                default: failure="capsule_target_unavailable"; break;
            }
            if (runtime.Blocked is not null) failure="blocked:"+runtime.Blocked;
            if (vm.LastScriptError is not null) failure="script_error";
            steps.Add((JsonNode)new JsonObject { ["op"]=step.Op, ["id"]=step.Id, ["ok"]=failure is null, ["effectAssertion"]=acted && step.Op=="assert" && failure is null && !unchanged.Contains(step), ["reason"]=failure });
            if (failure is not null) break;
        }
        if (acted && !await Measure(false)) return Unmeasured("capsule_unavailable");
        if (probe && acted && failure is null &&
            !initialLabels.SequenceEqual(new[] {vm.CapsuleTitle??"",vm.CapsuleSummary??"",vm.CapsuleBadge??""}))
        {
            assertions++;
            steps.Add((JsonNode)new JsonObject{["op"]="assert",["ok"]=true,["effectAssertion"]=true,["scope"]="capsule_projection_changed"});
        }
        var report = new JsonObject
        {
            ["sources"]=runtime.Fixtures.Sources.DeepClone(),
            ["authority"]=probe ? "host" : plan.ModelSequence ? "model" : "caller",
            ["mode"]="isolated_native_capsule", ["revision"]=bundle.Revision, ["theme"]=plan.Theme,
            ["status"]=failure is not null ? "failed" : assertions>0 ? "passed" : "measured",
            ["failure"]=failure, ["measured"]=true, ["complete"]=runtime.Blocked is null,
            ["steps"]=steps, ["assertions"]=assertions, ["issues"]=new JsonArray(),
            ["scope"]="Capsule only. The expanded view was not tested."
        };
        report["effectVerified"]=WidgetScriptAcceptance.HasOutcome(report);
        return report;
    }
}
