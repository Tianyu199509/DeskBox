using System.Diagnostics;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.ViewModels;

namespace DeskBox.Services;

internal sealed record WidgetPreviewBundle(string Manifest, string? Logic, CustomWidgetLocaleCatalog? Locales)
{
    internal string Revision => CustomWidgetStudioSessionStore.ComputeManifestSha256(Manifest, Logic, Locales);
}

internal static class WidgetPreviewRunner
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task<JsonObject> RunAsync(WidgetPreviewBundle bundle, WidgetPreviewPlan plan, CancellationToken token)
    {
        if (plan.Revision is not null && plan.Revision != bundle.Revision)
            throw new ArgumentException("Preview revision changed. Read the current draft before testing.");
        if (UiDispatch.Phase != UiDispatch.PhaseKind.Ready) return Unmeasured("no_ui_host");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        bool entered = false;
        try
        {
            await Gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            entered = true;
            return await UiDispatch.RunAsync(() => RunOnUiAsync(bundle, plan, deadline.Token)).ConfigureAwait(false);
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
        var app = App.Current;
        if (app?.LocalizationService is null) return Unmeasured("no_localization");
        var manifest = CustomWidgetManifestParser.Parse(bundle.Manifest).Manifest;
        if (manifest is null) return Unmeasured("invalid_manifest");
        int width = plan.Width != 0 ? plan.Width : Math.Clamp(manifest.DefaultSize.Width, 200, 1200);
        int height = plan.Height != 0 ? plan.Height : Math.Clamp(manifest.DefaultSize.Height, 80, 1200);
        double textSize = app.SettingsService?.Settings.WidgetShell.TextSize ?? 14;
        DateTimeOffset now = DateTimeOffset.Now;

        async Task<(WidgetPreviewTrial Trial, WidgetPreviewRuntime Runtime)> Run(WidgetPreviewBundle candidate)
        {
            ct.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            var runtime = new WidgetPreviewRuntime { Now = now };
            var config = new WidgetConfig
            {
                Id = "__agent_trial_" + Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Custom,
                Name = manifest.Name, Width = width, Height = height
            };
            using var vm = new CustomWidgetViewModel(config, app.LocalizationService, isPreviewOnly: true,
                dispatcherQueue: Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())
            {
                IsUntrustedStagePreview = true, AllowPreviewHostStandIns = false, PreviewRuntime = runtime
            };
            vm.ApplyPreviewBundle(candidate.Manifest, candidate.Logic, candidate.Locales, preserveRuntimeData: false);
            if (!string.IsNullOrWhiteSpace(plan.Sample) && !vm.ApplyPreviewSampleDataJson(plan.Sample))
                throw new ArgumentException("No sample data could be applied.");
            var trial = new WidgetPreviewTrial(plan, candidate.Manifest);
            var capture = await WidgetManager.RenderIsolatedWidgetFrameAsync(config, vm, false, plan.Theme == "dark",
                textSize, trial, ct);
            ct.ThrowIfCancellationRequested();
            if (capture.Error is not null) throw new InvalidOperationException(capture.Error);
            trial.ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return (trial, runtime);
        }

        var first = await Run(bundle);
        var result = first.Trial.Report(first.Runtime, bundle.Revision);
        result["theme"] = plan.Theme;
        result["width"] = width;
        result["height"] = height;
        if (!plan.Repair || first.Trial.Last is not { Measured:true } || first.Runtime.Blocked is not null ||
            first.Trial.Partial || first.Runtime.SkippedVisuals.Count != 0) return result;

        if (first.Trial.RepairTarget is not { } target) return result;
        var patch = Suggest(bundle.Manifest, target.Issues, target.Nodes, first.Trial.RepairWidth);
        if (patch is null) return result;
        var candidate = bundle with { Manifest = patch.Value.Json };
        var compiled = CustomWidgetCompilerPipeline.Compile(candidate.Manifest, candidate.Logic, candidate.Locales,
            plan.Sample, runOnInitDryRun: false, normalizeDom: false, autoWireCapabilities: false);
        if (compiled.HasHardErrors) return result;
        var second = await Run(candidate);
        bool improved = second.Trial.Failure is null && !second.Trial.Partial && second.Trial.Last is { Measured:true }
            && second.Runtime.SkippedVisuals.Count == 0 && second.Trial.Assertions >= first.Trial.Assertions
            && Improves(first.Trial.Findings, second.Trial.Findings);
        result["repairCheck"] = second.Trial.Report(second.Runtime, candidate.Revision, summaryOnly:true);
        if (improved)
        {
            result["suggestedEdit"] = new JsonObject { ["upsertElements"] = patch.Value.Changes };
            result["instructions"] = "Replayed on an isolated copy only. Apply the proposed node to this revision and recheck other widths before committing.";
        }
        return result;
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
                    (type is "Row" or "HStack" || type == "Stack" && container["orientation"]?.ToString() == "horizontal" ||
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
