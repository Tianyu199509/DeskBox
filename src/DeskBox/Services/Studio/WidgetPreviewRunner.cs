using System.Diagnostics;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.ViewModels;

namespace DeskBox.Services;

internal sealed record WidgetPreviewBundle(string Manifest, string? Logic, CustomWidgetLocaleCatalog? Locales)
{
    internal string Revision => CustomWidgetStudioSessionStore.ComputeManifestSha256(Manifest, Logic, Locales);
}

internal static partial class WidgetPreviewRunner
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record PreviewHost(LocalizationService Localization, SettingsService Settings);
    private static PreviewHost? _host;

    // The desktop, Studio and settings processes each own their UI services.
    internal static void ConfigureHost(LocalizationService localization, SettingsService settings) =>
        _host = new PreviewHost(localization, settings);

    internal static async Task<JsonObject> RunAsync(WidgetPreviewBundle bundle, WidgetPreviewPlan plan, CancellationToken token)
    {
        if (plan.Designs) return await WidgetDesignOptions.CompareAsync(bundle,plan,token).ConfigureAwait(false);
        if (plan.Revision is not null && plan.Revision != bundle.Revision)
            throw new ArgumentException("Preview revision changed. Read the current draft before testing.");
        if (UiDispatch.Phase != UiDispatch.PhaseKind.Ready) return Unmeasured("no_ui_host");
        if (plan.Editor is { } properties)
        {
            var edit=new WidgetVisualEdit(bundle);
            edit.Apply(properties);
            var candidate=edit.Build(plan.Brief);
            var report=await RunAsync(candidate,plan with {Editor=null,Revision=null,AutoTest=true,ReviewMatrix=true,Refine=false,Repair=false},token)
                .ConfigureAwait(false);
            report["sourceRevision"]=bundle.Revision;
            if (WidgetDesignOptions.Verified(report)) report["editorEdit"]=edit.Changes();
            return report;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        bool entered = false;
        try
        {
            await Gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            entered = true;
            return await UiDispatch.RunAsync(async () =>
            {
                var primary = await RunOnUiAsync(bundle, plan, deadline.Token);
                if (plan.ReviewMatrix && primary["measured"]?.GetValue<bool>() == true &&
                    primary["status"]?.ToString() != "blocked")
                {
                    var views = new JsonArray();
                    foreach (int width in new[] {280,480})
                    foreach (string theme in new[] {"light","dark"})
                    {
                        // Compare the same initial snapshot. Avoid implying these extra layouts ran the actions.
                        var options = plan with { Width = width, Theme = theme, Steps = [], Repair = false, ReviewMatrix = false, Refine = false, Reference = null, AutoTest = false, VisitPages=false };
                        var view = await RunOnUiAsync(bundle, options, deadline.Token);
                        view.Remove("nodes");
                        view.Remove("steps");
                        view.Remove("trace");
                        view["visualReview"]?.AsObject().Remove("samples");
                        views.Add((JsonNode)view);
                    }
                    primary["visualMatrix"] = views;
                }
                return primary;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Unmeasured("preview_timeout");
        }
        finally { if (entered) Gate.Release(); }
    }

    private static JsonObject Unmeasured(string reason) => new()
    {
        ["status"] = "unmeasured", ["measured"] = false, ["complete"] = false, ["failure"] = reason
    };

    private static async Task<JsonObject> RunOnUiAsync(WidgetPreviewBundle bundle, WidgetPreviewPlan plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_host is not { } host) return Unmeasured("no_localization");
        var manifest = CustomWidgetManifestParser.Parse(bundle.Manifest).Manifest;
        if (manifest is null) return Unmeasured("invalid_manifest");
        int width = plan.Width != 0 ? plan.Width : Math.Clamp(manifest.DefaultSize.Width, 200, 1200);
        int height = plan.Height != 0 ? plan.Height : Math.Clamp(manifest.DefaultSize.Height, 80, 1200);
        var settings = host.Settings.Settings;
        double textSize = settings.WidgetShell.TextSize;
        var appearance = CustomWidgetHostAppearanceProfile.FromSettings(settings);
        DateTimeOffset now = DateTimeOffset.Now;

        async Task<(WidgetPreviewTrial Trial, WidgetPreviewRuntime Runtime)> Run(WidgetPreviewBundle candidate, WidgetPreviewPlan options)
        {
            ct.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            var runtime = new WidgetPreviewRuntime { Now = now };
            var config = new WidgetConfig
            {
                Id = "__agent_trial_" + Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Custom,
                Name = manifest.Name, Width = options.Width > 0 ? options.Width : width, Height = options.Height > 0 ? options.Height : height
            };
            using var vm = new CustomWidgetViewModel(config, host.Localization, isPreviewOnly: true,
                dispatcherQueue: Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())
            {
                IsUntrustedStagePreview = true, AllowPreviewHostStandIns = false, PreviewRuntime = runtime
            };
            vm.ApplyPreviewBundle(candidate.Manifest, candidate.Logic, candidate.Locales, preserveRuntimeData: false);
            if (!string.IsNullOrWhiteSpace(plan.Sample) && !vm.ApplyPreviewSampleDataJson(plan.Sample))
                throw new ArgumentException("No sample data could be applied.");
            var trial = new WidgetPreviewTrial(options, candidate.Manifest);
            var capture = await WidgetManager.RenderIsolatedWidgetFrameAsync(config, vm, false, options.Theme == "dark",
                textSize, appearance, trial, ct);
            ct.ThrowIfCancellationRequested();
            if (capture.Error is not null) throw new InvalidOperationException(capture.Error);
            trial.Performance = vm.DescribePerformance();
            trial.ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return (trial, runtime);
        }

        var first = await Run(bundle,plan);
        var result = first.Trial.Report(first.Runtime, bundle.Revision);
        if (plan.Goal is not null && plan.Steps.Count>0 && first.Trial.Failure is null)
        {
            var independent=await Run(bundle,plan with {Steps=[],AutoTest=true,Reference=null});
            if (independent.Trial.Expectations is { } checks)
            {
                if (checks.Steps.Count>0 && independent.Trial.Failure is not null)
                    return independent.Trial.Report(independent.Runtime,bundle.Revision);
                result["goalReview"]=checks.Evidence(!independent.Trial.Partial && independent.Trial.Failure is null &&
                    independent.Runtime.SkippedVisuals.Count==0);
            }
        }
        result["effectVerified"]=WidgetScriptAcceptance.HasOutcome(result);
        if (first.Trial.Inferred.Count > 0)
            plan = plan with { Steps=first.Trial.Inferred, AutoTest=false };
        if (plan.Reference is not null) result["reference"] = plan.Reference.Describe();
        result["theme"] = plan.Theme;
        result["width"] = width;
        result["height"] = height;
        if (plan.Refine)
            await CompareAsync(bundle,plan,manifest,first.Trial,first.Runtime,result,Run,height);
        if (!plan.Repair || first.Trial.Last is not { Measured:true } || first.Runtime.Blocked is not null ||
            first.Trial.Partial || first.Runtime.SkippedVisuals.Count != 0) return result;

        var patch = first.Trial.RepairTarget is { } target
            ? Suggest(bundle.Manifest, target.Issues, target.Nodes, first.Trial.RepairWidth)
            : SuggestVisual(bundle.Manifest, first.Trial.VisualFindings);
        if (patch is null || WidgetEditConstraints.Check(plan.Brief,bundle.Manifest,bundle.Logic,patch.Value.Json,bundle.Logic) is not null)
            return result;
        var candidate = bundle with { Manifest = patch.Value.Json };
        var compiled = CustomWidgetCompilerPipeline.Compile(candidate.Manifest, candidate.Logic, candidate.Locales,
            plan.Sample, runOnInitDryRun: false, normalizeDom: false, autoWireCapabilities: false);
        if (compiled.HasHardErrors) return result;
        var second = await Run(candidate,plan);
        bool improved = (first.Trial.Match is null || second.Trial.Match?.Distance <= first.Trial.Match.Distance) &&
            second.Trial.Failure is null && !second.Trial.Partial && second.Trial.Last is { Measured:true }
            && second.Runtime.SkippedVisuals.Count == 0 && second.Trial.Assertions >= first.Trial.Assertions
            && (first.Trial.RepairTarget is not null
                ? Improves(first.Trial.Findings, second.Trial.Findings)
                : second.Trial.Findings.Count == 0 && second.Trial.VisualFindings.Count < first.Trial.VisualFindings.Count)
            && second.Trial.VisualFindings.All(f => first.Trial.VisualFindings.Any(b => f.Id == b.Id && f.Code == b.Code));
        result["repairCheck"] = second.Trial.Report(second.Runtime, candidate.Revision, summaryOnly:true);
        if (improved)
        {
            result["suggestedEdit"] = new JsonObject { ["upsertElements"] = patch.Value.Changes };
            result["instructions"] = "Replayed on an isolated copy only. Apply the proposed node to this revision and recheck other widths before committing.";
        }
        return result;
    }

    internal static (string Json, JsonObject Changes)? SuggestVisual(string raw, IReadOnlyList<WidgetVisualFinding> findings)
    {
        if (findings.Count == 0 || JsonNode.Parse(raw) is not JsonObject root ||
            root["elements"] is not JsonObject elements) return null;
        foreach (var finding in findings)
        {
            if (elements[finding.Id] is not JsonObject node) continue;
            string? kind = node["type"]?.ToString();
            switch (finding.Code)
            {
                case "contrast" when kind == "Badge" && node["textColor"] is null && node["color"] is null:
                    node["textColor"] = "default";
                    break;
                case "contrast" when kind == "Text" && node["color"]?.ToString() is "muted" or "secondary":
                    node["color"] = "default";
                    break;
                case "primary_actions" when kind == "Button" && node["variant"]?.ToString() == "accent":
                    node["variant"] = "standard";
                    break;
                case "small_text" when kind == "Text" && node["fontSize"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number:
                    node.Remove("fontSize");
                    break;
                default: continue;
            }
            return (root.ToJsonString(),new JsonObject { [finding.Id] = node.DeepClone() });
        }
        return null;
    }

    internal static bool Improves(IReadOnlyList<PreviewFinding> before, IReadOnlyList<PreviewFinding> after) =>
        after.Count < before.Count && after.All(issue => before.Any(old => old.Id == issue.Id && old.Code == issue.Code &&
            old.Parent == issue.Parent && (!issue.Blocking || old.Blocking)));

    internal static (string Json, JsonObject Changes)? Suggest(string raw, IEnumerable<PreviewFinding> findings,
        IReadOnlyDictionary<string,PreviewNode> measured, int width)
    {
        if (JsonNode.Parse(raw) is not JsonObject root || root["elements"] is not JsonObject elements) return null;
        foreach (var issue in findings.OrderByDescending(x => x.Blocking))
        {
            if (issue.Id is not { } id || elements[id] is not JsonObject node) continue;
            if (issue.Code == "layout.trimmed" && node["type"]?.ToString() == "Text" &&
                node["height"] is null && node["maxHeight"] is null)
            {
                node["wrapText"] = true;
                node["maxLines"] = 0;
                return Edit(id, node);
            }
            string? parent = issue.Parent;
            for (int i = 0; i < 5 && parent is not null && elements[parent] is JsonObject container; ++i)
            {
                string? type = container["type"]?.ToString();
                if (container["collapseBelow"] is null &&
                    (type is "Row" or "HStack" || type == "Stack" && (container["orientation"] ?? container["direction"])?.ToString() == "horizontal" ||
                    type == "Grid" && container["columns"]?.ToString().Contains(',') == true))
                {
                    int minimum = measured.TryGetValue(parent, out var owner)
                        ? (int)Math.Ceiling(owner.Bounds.Width) : width + 1;
                    container["collapseBelow"] = Math.Clamp(minimum, 1, 1201);
                    return Edit(parent, container);
                }
                parent = measured.GetValueOrDefault(parent)?.ParentId;
            }
        }
        return null;

        (string, JsonObject) Edit(string id, JsonObject value) =>
            (root.ToJsonString(), new JsonObject { [id] = value.DeepClone() });
    }
}
