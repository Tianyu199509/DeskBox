using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

/// <summary>One in-memory run on the UI thread. Every target must exist in this particular rendering.</summary>
internal sealed class WidgetPreviewTrial(WidgetPreviewPlan plan, string manifestJson)
{
    internal WidgetCreationIntent.Checks? Expectations {get;private set;}
    internal IReadOnlyList<PreviewStep> Inferred { get; private set; } = [];
    internal WidgetReferenceProfile? Reference => plan.Reference;
    internal JsonObject? Performance { get; set; }
    internal WidgetReferenceMatch? Match { get; set; }
    internal int MaxWidth => Maximum("width");
    internal int MaxHeight => Maximum("height");
    internal WidgetPreviewInspection? Last { get; private set; }
    internal WidgetPreviewInspection? RepairTarget { get; private set; }
    internal int RepairWidth { get; private set; }
    internal string? Failure { get; private set; }
    internal JsonArray Results { get; } = [];
    internal List<PreviewFinding> Findings { get; } = [];
    internal List<WidgetVisualFinding> VisualFindings { get; } = [];
    private readonly HashSet<(string Code, string Id)> _visualKeys = [];
    internal int Renders { get; private set; }
    internal int Assertions { get; private set; }
    internal bool Partial { get; private set; }
    internal double ElapsedMs { get; set; }
    private readonly HashSet<(string,string?,string?)> _reported = [];
    private readonly JsonArray _sources = [];
    private readonly JsonArray _notes = [];
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private WidgetResponseProbe? _probe;
    private bool _testedRefresh, _observedRefresh;

    private int Maximum(string key) => plan.Steps.Where(x => x.Op == "resize" && x.Args.TryGetProperty(key, out _))
        .Select(x => x.Args.GetProperty(key).GetInt32()).DefaultIfEmpty().Max();

    internal async Task ExecuteAsync(CustomWidgetViewModel vm, CustomWidgetNativeRenderer renderer,
        Border body, Border frame, Grid host, CancellationToken ct)
    {
        WidgetPreviewRuntime runtime = vm.PreviewRuntime!;
        void Note(string code,string id,string hint)
        {
            if (_notes.Count<12 && !_notes.Any(n=>n?["code"]?.ToString()==code && n["id"]?.ToString()==id))
                _notes.Add((JsonNode)new JsonObject { ["code"]=code, ["id"]=id, ["hint"]=hint });
        }
        void Measure()
        {
            body.UpdateLayout();
            Last = WidgetPreviewInspection.Read(body, renderer, vm.Manifest, vm.ActiveCultureName);
            foreach (var canvas in vm.Manifest.EnumerateAllNodes().Where(n => n.Type=="Canvas").Take(8))
            {
                if (canvas.Id is not {} id || !Last.Nodes.TryGetValue(id,out var node) || !node.Visible) continue;
                var ctx = vm.CreateEvaluationContext();
                var parts = CustomWidgetNativeRenderer.ResolveCanvasElements(canvas,ctx);
                Last.Nodes[id] = node with { Drawing=StudioCanvasObservation.Fingerprint(parts,
                    expression=>CustomWidgetExpressionEvaluator.Interpolate(expression,ctx)) };
                if (canvas.OnItemClick.Count>0 && StudioCanvasObservation.CoincidentTargets(parts)>0)
                    Note("visual.coincident_targets",id,"Several drawing targets share a position and size. Verify their hit areas as data grows.");
            }
            Renders++;
            Partial |= Last.Incomplete;
            if (!Last.Measured) Failure ??= "unmeasured";
            foreach (var issue in Last.Visual.Findings)
                if (_visualKeys.Add((issue.Code,issue.Id))) VisualFindings.Add(issue);
            if (Last.Issues.Count > 0 && (RepairTarget is null ||
                (!RepairTarget.Issues.Any(i => i.Blocking) && Last.Issues.Any(i => i.Blocking))))
            {
                RepairTarget = Last;
                RepairWidth = (int)Math.Round(frame.Width);
            }
            foreach (var finding in Last.Issues)
                if (_reported.Add((finding.Code, finding.Id, finding.Parent))) Findings.Add(finding);
            if (runtime.Blocked is not null) Failure = "blocked:" + runtime.Blocked;
            else if (vm.LastScriptError is not null) Failure = "script_error";
        }
        // Capture only the offscreen preview frame. Host probes and layout variants share
        // a plan but must not overwrite the evidence from the requested action sequence.
        var evidence = plan.Evidence is { } sink && sink.Claim() ? sink : null;
        async Task CaptureAsync(bool initial)
        {
            if (evidence is null || Last is not { Measured:true } || runtime.SkippedVisuals.Count != 0 ||
                runtime.Blocked is not null) return;
            try
            {
                var shot = await WidgetManager.RenderElementToPngAsync(frame, plan.Theme == "dark", compositeOpaqueBackdrop:false);
                await evidence.PixelsAsync(shot.PngBytes, initial, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.Log($"[StudioAI] Could not capture isolated frame ({ex.GetType().Name})");
            }
        }
        Measure();
        if (runtime.Fixtures is { } fixtures)
        {
            foreach (var source in fixtures.Sources) _sources.Add(source?.DeepClone());
            if (fixtures.SampleInterval > 0 && vm.Manifest.Sources.Any(source =>
                source.Type=="systemMetrics" && source.IntervalMs < CustomWidgetSystemMetricsSource.MinimumSampleIntervalMs))
                _notes.Add((JsonNode)new JsonObject { ["code"]="source.cadence", ["floorMs"]=fixtures.SampleInterval,
                    ["hint"]="The live sampler cannot produce a new sample every script tick. Keep UI motion independent of data freshness and report the actual sampling limit." });
        }
        foreach (string id in WidgetPreviewDiscovery.MissingRoutes(vm.Manifest, plan.TrialScript).Take(6))
            _notes.Add((JsonNode)new JsonObject { ["code"]="navigation.no_entry", ["id"]=id,
                ["hint"]="No reachable opener found from the main view. Check the intended route and pass selection context through it. An editor preview switch is not a user control." });
        if (evidence is not null && Last is { Measured:true } measured)
        {
            evidence.Layout(measured);
            evidence.Scenes(vm.Manifest, vm.CreateEvaluationContext());
            await CaptureAsync(true);
        }
        if (plan.AutoTest && plan.Steps.Count == 0 && Failure is null && Last is { Measured:true } first)
        {
            bool Usable(string id)=>plan.VisitPages || first.Nodes.TryGetValue(id,out var node) && node.Visible && node.Enabled && node.HitTest &&
                node.CoveredBy is null && !runtime.SkippedVisuals.Contains(id);
            bool Empty(string name)=>vm.Collections.GetValueOrDefault(name) is null or {Count:0};
            string? Rendered(string id)=>first.Nodes.GetValueOrDefault(id)?.Text;
            var goal = plan.Goal ?? (vm.Manifest.EnumerateAllNodes().Any(WidgetRecordAcceptance.IsSave)
                ? WidgetCreationIntent.Read("") : null);
            Expectations=goal?.Infer(vm.Manifest,vm.State,Usable,Empty,Rendered) ??
                WidgetScriptAcceptance.Infer(vm.Manifest.EnumerateAllNodes().Where(n=>n.Id is {} id && (n.Type=="Text" || Usable(id))).ToArray(),null,Rendered);
            Inferred=Expectations is {Steps.Count:>0} checks ? checks.Steps :
                WidgetPreviewAcceptance.Infer(vm.Manifest,vm.State,Usable,Empty);
            // Probe complete routes before simple binding echoes. Existing intent-specific
            // oracles remain independent and are never replaced by an exploratory click.
            if (Expectations is not { Steps.Count: > 0 } && !plan.VisitPages)
            {
                var paths = WidgetPreviewDiscovery.Paths(vm.Manifest, vm.State, Usable,
                    name => vm.Collections.GetValueOrDefault(name)?.FirstOrDefault(row => !row.IsDeleted));
                if (paths.Count > 0) Inferred = paths;
                else if (WidgetPreviewAcceptance.Reversible(vm.Manifest,vm.State,Usable) is { Count:>0 } roundTrip)
                    Inferred = roundTrip;
            }
            // A state echo alone is insufficient. When there is no stronger contract, try a
            // host-chosen interaction and independently test the resulting rendered surface.
            if (Expectations is not { Steps.Count: > 0 } && !plan.VisitPages &&
                plan.CaptureInferred is null && (Inferred.Count==0 ||
                Inferred.All(s=>s.Op is "input" or "select" or "assert")) &&
                WidgetResponseProbe.Create(vm.Manifest,vm.State,Usable,Empty,vm.CreateEvaluationContext()) is { } probe)
            {
                _probe=probe;
                Inferred=probe.Steps;
            }
            if (Expectations is not { Steps.Count: > 0 } && _probe is null && Inferred.Count>0 &&
                Inferred.All(s=>s.Op is "input" or "select" or "assert"))
            {
                // Binding round-trips remain useful diagnostics, but don't count an
                // unchanged user-facing output as a completed interaction.
                Inferred=Inferred.Select(s=>s.Op=="assert" ? s with { BindingOnly=true } : s).ToList();
            }
            if (Inferred.Count == 0)
                Inferred = WidgetPreviewAcceptance.PairedInputs(vm.Manifest, vm.State, Usable);
            // If no stronger oracle applies, try a real alternative on the isolated surface.
            // A selector may legitimately control something else, so unchanged art is a review note.
            if (Inferred.Count == 0 && first.Nodes.Values.Any(n => n.Drawing.HasValue) && !plan.VisitPages)
            {
                var choices = vm.Manifest.EnumerateAllNodes().Where(n=>n.Type is "Select" or "Segmented" or "RadioGroup" or "SelectorBar")
                    .Where(n=>n.Id is {} id && Usable(id) && n.Options.Count>1 && !string.IsNullOrEmpty(n.Bind)).Take(2).ToList();
                if (choices.Count==1)
                {
                    var option=choices[0];
                    string? from=vm.State.GetValueOrDefault(CustomWidgetViewModel.NormalizeStateKey(option.Bind!));
                    var different=option.Options.FirstOrDefault(o=>!string.IsNullOrEmpty(o.Value) && o.Value!=from);
                    if (from is not null && different is not null)
                    {
                        Inferred=[WidgetPreviewAcceptance.ToStep(new JsonObject
                            { ["op"]="select", ["id"]=option.Id, ["value"]=different.Value })];
                        if (evidence is not null) evidence.Exploratory=true;
                    }
                }
            }
            if (Inferred.Count == 0 && evidence is not null && !plan.Proposed)
            {
                Inferred = WidgetPreviewAcceptance.Explore(vm.Manifest, Usable);
                evidence.Exploratory = Inferred.Count>0;
            }
        }
        if (plan.AutoTest && plan.Steps.Count == 0 && !plan.VisitPages && Inferred.Count < WidgetPreviewPlan.StepLimit &&
            runtime.Fixtures?.SampleInterval is > 0 and var cadence &&
            !Inferred.Any(step => step.Op == "advance_time"))
        {
            int tick = vm.ResolveEffectiveScriptTickIntervalMs();
            int ms = tick>0 ? ((cadence+tick-1)/tick)*tick : cadence;
            if (ms<=6000) Inferred = [..Inferred, WidgetPreviewAcceptance.ToStep(new JsonObject { ["op"]="advance_time", ["ms"]=ms })];
        }
        var sequence=Inferred.Count>0 ? Inferred : plan.Steps;
        var startFrame = Last;
        if (plan.VisitPages)
        {
            sequence=WidgetDesignOptions.VisitPages(vm.Manifest,sequence);
            if (sequence.Count>WidgetPreviewPlan.StepLimit) { Failure="too_many_steps"; return; }
        }
        // An assertion that was already true before the first interaction is not
        // evidence that the proposed action worked. Compare on the original frame.
        var unchanged = new HashSet<PreviewStep>();
        if (Failure is null && Last is { } initial)
        {
            foreach (var probe in sequence.Where(s => s.Op == "assert"))
            {
                if (probe.Args.TryGetProperty("changed", out _)) continue;
                string? error = probe.Id is null ? WidgetPreviewRuntime.CheckState(probe, vm) :
                    CheckNode(probe.Args, initial.Nodes.GetValueOrDefault(probe.Id), initial.Incomplete);
                if (error is null && !probe.Args.TryGetProperty("tableTotal",out _)) unchanged.Add(probe);
                if (probe.Args.TryGetProperty("tableTotal",out var total) && probe.Id is {} table &&
                    runtime.VisibleTotals.TryGetValue((table,probe.Args.GetProperty("field").GetString()!),out var existing) &&
                    vm.Manifest.EnumerateAllNodes().FirstOrDefault(n=>n.Id==table)?.TableColumns.FirstOrDefault(col=>
                        col.Field==probe.Args.GetProperty("field").GetString()) is {} field &&
                    existing.Value==WidgetTableData.Display(field,total.GetRawText(),existing.Culture))
                    unchanged.Add(probe);
            }
        }
        var recentInputs = new Dictionary<string,(string Id,string? Before,string Value)>(StringComparer.Ordinal);
        foreach (var step in sequence)
        {
            ct.ThrowIfCancellationRequested();
            if (Failure is not null) break;
            // A synthetic repeat may legitimately navigate away or disable its own trigger.
            // Stop probing without turning it into a failed user operation.
            if (_probe is not null && step.Id is { } trigger && step.Op is "click" or "submit" or "canvas" &&
                Last?.Nodes.GetValueOrDefault(trigger) is not {Visible:true, Enabled:true, CoveredBy:null})
                break;
            long start = Stopwatch.GetTimestamp();
            bool reRender = false;
            bool revealed = false;
            var before = Last!;
            int samplesBefore = runtime.Fixtures?.Samples ?? 0;
            int prevActions = runtime.ActionCount;
            var recordCounts = step.Op is "click" or "submit"
                ? vm.Collections.ToDictionary(pair=>pair.Key,pair=>pair.Value.Count(record=>!record.IsDeleted))
                : null;
            if (step.Op == "assert") Assertions++;
            if (step.Op is not ("input" or "assert")) recentInputs.Clear();
            switch (step.Op)
            {
                case "resize":
                    if (step.Args.TryGetProperty("width", out var width))
                        host.Width = (frame.Width = vm.Config.Width = width.GetInt32()) + 8;
                    if (step.Args.TryGetProperty("height", out var height))
                        host.Height = (frame.Height = vm.Config.Height = height.GetInt32()) + 8;
                    break;
                case "advance_time":
                    runtime.Advance(vm, step.Args.GetProperty("ms").GetInt32(),ct);
                    reRender = true;
                    break;
                case "dismiss":
                    if (runtime.ActivePopover is null) Failure = "no_open_popover";
                    else
                    {
                        runtime.Navigate(vm.Manifest, "close", "*");
                        reRender = true;
                    }
                    break;
                case "reload":
                    runtime.Navigate(vm.Manifest, "close", "*");
                    vm.ApplyPreviewManifestJson(manifestJson, preserveRuntimeData: true);
                    reRender = true;
                    break;
                case "assert" when step.Id is null:
                    Failure = WidgetPreviewRuntime.CheckState(step, vm);
                    if (step.NumericEcho && Failure is not null)
                    {
                        // Legitimate validation, clamping or formatting may change the input.
                        // Such a probe is inconclusive, never evidence of a broken widget.
                        Failure = null;
                        Assertions--;
                        Partial = true;
                        Results.Add((JsonNode)new JsonObject { ["op"]="input_review", ["ok"]=false,
                            ["reason"]="input_not_retained", ["id"]=Results.LastOrDefault()?["id"]?.DeepClone() });
                    }
                    if (step.NumericEcho && Partial) return;
                    break;
                default:
                    string key = step.Id!;
                    var spec = vm.Manifest.EnumerateAllNodes().FirstOrDefault(n => n.Id == key);
                    before.Nodes.TryGetValue(key, out var node);
                    // Reveal an off-screen action target as a user would. Never change the viewport
                    // for an assertion or allow a hidden/covered element to bypass the normal checks.
                    if (node is {Visible:false,InScroll:true,Enabled:true,HitTest:true} &&
                        step.Op is "click" or "adjust" or "canvas" or "input" or "toggle" or "select" or "submit" or "table_add" or "table_edit" &&
                        renderer.TryResolveElementById(key) is FrameworkElement target && TryReveal(target))
                    {
                        frame.UpdateLayout();
                        await Task.Delay(36,ct);
                        frame.UpdateLayout();
                        Measure();
                        Last!.Nodes.TryGetValue(key,out node);
                        revealed=node?.Visible==true;
                    }
                    if (spec is null) Failure = "unknown_id";
                    else if (step.Op=="assert" && step.Args.TryGetProperty("tableTotal",out var expectedTotal))
                    {
                        string field=step.Args.GetProperty("field").GetString()!;
                        var col=spec.TableColumns.FirstOrDefault(c=>c.Field==field && c.Aggregate=="sum");
                        if (node?.Visible!=true || col is null || !runtime.VisibleTotals.TryGetValue((key,field),out var total) ||
                            total.Value!=WidgetTableData.Display(col,expectedTotal.GetRawText(),total.Culture))
                            Failure="table_total_mismatch";
                    }
                    else if (step.Op == "assert")
                    {
                        if (step.Args.TryGetProperty("changed", out _))
                        {
                            if (!ObservedChange(startFrame?.Nodes.GetValueOrDefault(key), node))
                                Failure = "no_visible_change";
                        }
                        else Failure = CheckNode(step.Args, node, before.Incomplete);
                    }
                    else if (node is null || !node.Visible) Failure = "not_visible";
                    else if (!node.Enabled || !node.HitTest) Failure = "not_interactive";
                    else if (node.CoveredBy is not null) Failure = "center_covered_by:" + node.CoveredBy;
                    else if (runtime.SkippedVisuals.Contains(key)) Failure = "blocked:external_visual";
                    else if (step.Op == "scroll")
                    {
                        var scroll = WidgetPreviewInspection.FindScroll(renderer.TryResolveElementById(key));
                        if (scroll is null || scroll.ScrollableHeight <= 0) Failure = "not_scrollable";
                        else
                        {
                            double y = Math.Min(scroll.ScrollableHeight, step.Args.GetProperty("offset").GetInt32());
                            scroll.ChangeView(null, y, null, true);
                            scroll.UpdateLayout();
                            await Task.Delay(24, ct);
                            if (Math.Abs(scroll.VerticalOffset - y) > 2) Failure = "scroll_not_applied";
                        }
                    }
                    else
                    {
                        string? field = evidence is not null && step.Op == "input" && spec.Type is "Input" or "TextArea" &&
                            spec.Bind?.StartsWith("state.", StringComparison.Ordinal) == true ? spec.Bind[6..] : null;
                        string? original = field is null ? null : vm.State.GetValueOrDefault(field);
                        Failure = await WidgetPreviewRuntime.ActAsync(vm, step, spec);
                        if (Failure is null && field is not null)
                        {
                            foreach (var (name, earlier) in recentInputs)
                                if (name != field && vm.State.GetValueOrDefault(name)==earlier.Before && earlier.Before!=earlier.Value)
                                    evidence!.InputReverted(earlier.Id, key);
                            if (vm.State.GetValueOrDefault(field)==step.Value)
                                recentInputs[field]=(key, original, step.Value);
                        }
                        else recentInputs.Clear();
                        reRender = Failure is null && runtime.Blocked is null;
                    }
                    break;
            }
            if (runtime.Blocked is not null) Failure = "blocked:" + runtime.Blocked;
            else if (vm.LastScriptError is not null) Failure = "script_error";
            if (Failure is null && step.Op != "assert")
            {
                if (reRender)
                {
                    runtime.VisibleTotals.Clear();
                    body.Child = null;
                    renderer.UpdateActivePopoverPreviewId(runtime.ActivePopover);
                    body.Child = renderer.BuildRootElement();
                }
                frame.UpdateLayout();
                await Task.Delay(20, ct);
                frame.UpdateLayout();
                Measure();
                if (Last is not null)
                {
                    evidence?.Change(step, before, Last);
                    if (Failure is null) _probe?.Observe(step, Last, vm);
                    if (recordCounts is not null && vm.Collections.Any(pair=>
                            pair.Value.Count(record=>!record.IsDeleted)>recordCounts.GetValueOrDefault(pair.Key)) &&
                        !vm.Manifest.EnumerateAllNodes().Any(n=>n.Type is "List" or "Table" or "ItemsRepeater" or "DataGrid" or "Carousel"))
                        Note("collection.review_access",step.Id??"",
                            "The action added a record. If these are user-facing records, check how the user can revisit them. Internal history does not need a list.");
                    if (step.Op=="select" && step.Id is {} selector && before.Nodes.Values.Any(n=>n.Drawing.HasValue) &&
                        before.Nodes.Values.Where(n=>n.Drawing.HasValue).All(n=>Last.Nodes.GetValueOrDefault(n.Id)?.Drawing==n.Drawing))
                        Note("visual.static_drawing",selector,
                            "The selection changed without changing the drawing. If this control selects the visual mode, verify actual geometry or color changes, not the label.");
                    if (step.Op=="advance_time" && runtime.Fixtures?.Samples>samplesBefore)
                    {
                        _testedRefresh=true;
                        _observedRefresh |= Last.Nodes.Any(pair=>ObservedChange(before.Nodes.GetValueOrDefault(pair.Key),pair.Value));
                    }
                    foreach (var (id, current) in Last.Nodes)
                        if (ObservedChange(before.Nodes.GetValueOrDefault(id), current)) _changed.Add(id);
                }
            }
            var result = new JsonObject
            {
                ["op"] = step.Op, ["id"] = step.Id, ["ok"] = Failure is null,
                ["width"] = frame.Width, ["height"] = frame.Height,
                ["durationMs"] = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1),
                ["actions"] = runtime.ActionCount - prevActions
            };
            if (step.Op=="assert" && Failure is null && !step.NumericEcho && !step.BindingOnly && !unchanged.Contains(step) &&
                (step.Id is null || step.Args.TryGetProperty("visible",out _) || step.Args.TryGetProperty("changed",out _) ||
                 step.Args.TryGetProperty("text",out _) ||
                step.Args.TryGetProperty("visibleNumber",out _) || step.Args.TryGetProperty("containsText",out _) ||
                step.Args.TryGetProperty("tableTotal",out _) || step.Args.TryGetProperty("enabled",out _)))
                result["effectAssertion"]=true;
            if (Failure is not null && step.Args.TryGetProperty("visibleNumber",out var expected))
            {
                result["expectedNumber"]=expected.GetDecimal();
                if (step.Id is {} readout && before.Nodes.GetValueOrDefault(readout)?.Text is {} value &&
                    decimal.TryParse(value,System.Globalization.NumberStyles.Number,System.Globalization.CultureInfo.InvariantCulture,out var actual))
                    result["actualNumber"]=actual;
            }
            if (runtime.ActivePopover is { } currentPanel) result["popover"]=currentPanel;
            if (revealed) result["scrolledIntoView"]=true;
            if (Failure is not null)
            {
                result["reason"] = Failure;
                // Only expose a bounded scalar from a fresh, content-safe, isolated trial.
                if (step.Op=="assert" && evidence?.AllowsSyntheticValues==true)
                {
                    string? observed = null;
                    if (step.Id is { } target && before.Nodes.GetValueOrDefault(target) is { Visible:true } actual)
                        observed = actual.Text;
                    else if (step.Args.TryGetProperty("state",out var key))
                        observed = vm.State.GetValueOrDefault(key.GetString()!);
                    else if (step.Args.TryGetProperty("computed",out var computed) &&
                             vm.CreateEvaluationContext().Computed.TryGetValue(computed.GetString()!,out var value))
                        observed = PreviewStep.Scalar(value);
                    if (observed is { Length: <= 120 }) result["observed"]=observed;
                }
            }
            if (vm.LastScriptError is { } error)
            {
                result["function"] = error.FunctionName;
                result["line"] = error.ErrorLine;
            }
            if (Last is { Issues.Count: > 0 }) result["issues"] = Last.Findings(3);
            if (Last is { Visual.Findings.Count: > 0 }) result["visualIssueCount"] = Last.Visual.Findings.Count;
            Results.Add((JsonNode)result);
        }
        if (_probe is not null && Failure is null && !Partial && runtime.SkippedVisuals.Count==0)
        {
            if (_probe.Output is { } output)
            {
                Assertions++;
                Results.Add((JsonNode)new JsonObject { ["op"]="assert", ["id"]=output, ["ok"]=true,
                    ["property"]=_probe.Kind, ["effectAssertion"]=true });
                Expectations=new([..Inferred],[_probe.Kind],["request_semantics"]);
            }
            else
                Note("interaction.no_proof",Inferred[0].Id??"",
                    "The independent probe found no repeatable output. Try the intended inputs and verify the visible result. Do not change valid behavior to satisfy a probe.");
        }
        if (_testedRefresh && !_observedRefresh)
            _notes.Add((JsonNode)new JsonObject { ["code"]="source.static_readout",
                ["hint"]="The simulated input changed, but no visible text changed. If live output is expected, check units, binding types and lifecycle. Graphics-only changes need separate verification." });
        if (evidence is not null && sequence.Any(step => step.Op != "assert") && Renders>1)
            await CaptureAsync(false);
        if (plan.Focus is not null && !vm.Manifest.EnumerateAllNodes().Any(n => n.Id == plan.Focus)) Failure ??= "unknown_focus_id";
    }

    // A new visible target, or an actual change of text/enabled state on a still visible
    // target, is observable. A hidden node or unrelated animation proves nothing.
    private static bool ObservedChange(PreviewNode? before, PreviewNode? after) =>
        after is {Visible:true} && (before is not {Visible:true} ||
            before.Text != after.Text || before.Enabled != after.Enabled || before.Drawing != after.Drawing);

    private static bool TryReveal(FrameworkElement target)
    {
        if(target.ActualWidth<=0 || target.ActualHeight<=0)return false;
        for(DependencyObject? cur=target;cur is UIElement ui;cur=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
        {
            if(ui.Visibility!=Visibility.Visible || ui.Opacity<=0.01)return false;
            if(cur is not ScrollViewer viewer || viewer.ScrollableHeight<=0 || viewer.ViewportHeight<=0)continue;
            var point=target.TransformToVisual(viewer).TransformPoint(new global::Windows.Foundation.Point(0,0));
            double next=Math.Clamp(viewer.VerticalOffset+point.Y-Math.Max(0,(viewer.ViewportHeight-target.ActualHeight)/2),
                0,viewer.ScrollableHeight);
            if(double.IsFinite(next) && Math.Abs(viewer.VerticalOffset-next)>0.5 && viewer.ChangeView(null,next,null,true))
                return true;
        }
        return false;
    }

    // Read a single numeric value, never a substring of a different value or an unrelated metric.
    internal static bool SingleNumber(string text, decimal expected)
    {
        int first=-1,last=-1;
        for(int i=0;i<text.Length;i++)
        {
            if(!char.IsAsciiDigit(text[i])) continue;
            if(first<0) first=i;
            last=i;
        }
        if(first<0) return false;
        if(first>0 && text[first-1]=='-') first--;
        if(first>0 && text[first-1] is '.' or ',' or '−') return false;
        return decimal.TryParse(text.AsSpan(first,last-first+1),
            System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture,out decimal value) && value==expected;
    }

    internal static string? CheckNode(JsonElement args, PreviewNode? node, bool incomplete)
    {
        if (node is null && incomplete) return "unmeasured";
        if (args.TryGetProperty("visible", out var visible) && visible.GetBoolean() != (node?.Visible ?? false))
            return "visibility_mismatch";
        if (args.TryGetProperty("text", out var text) && (node is not { Visible:true } || node.Text != text.GetString()))
            return "text_mismatch";
        if (args.TryGetProperty("containsText",out var part) &&
            (node is not {Visible:true,Text:{ } label} || !label.Contains(part.GetString()!,StringComparison.Ordinal)))
            return "text_fragment_mismatch";
        if (args.TryGetProperty("visibleNumber",out var number) &&
            (node is not {Visible:true,Text:{ } content} || !SingleNumber(content,number.GetDecimal())))
            return "visible_number_mismatch";
        if (args.TryGetProperty("enabled", out var enabled) && node?.Enabled != enabled.GetBoolean())
            return "enabled_mismatch";
        if (args.TryGetProperty("trimmed", out var trimmed) && node?.Trimmed != trimmed.GetBoolean())
            return "trimmed_mismatch";
        return null;
    }

    internal JsonObject Report(WidgetPreviewRuntime runtime, string revision, bool summaryOnly = false)
    {
        var issues = new JsonArray();
        foreach (var finding in Findings.OrderByDescending(f => f.Blocking).Take(24)) issues.Add((JsonNode)finding.ToJson());
        var actions = new JsonArray();
        foreach (string type in runtime.Actions) actions.Add((JsonNode?)type);
        var skipped = new JsonArray();
        foreach (string id in runtime.SkippedVisuals.Take(24)) skipped.Add((JsonNode?)id);
        var isolated = new JsonArray();
        foreach (string id in runtime.IsolatedVisuals.Take(24)) isolated.Add((JsonNode?)id);
        var suppressed = new JsonArray();
        foreach (string effect in runtime.SuppressedEffects) suppressed.Add((JsonNode?)effect);
        bool measured = Last is { Measured:true };
        bool complete = measured && !Partial && runtime.SkippedVisuals.Count == 0;
        string status = Failure?.StartsWith("blocked:", StringComparison.Ordinal) == true ? "blocked" :
            !measured ? "unmeasured" : Failure is not null ? "failed" :
            !complete ? "partial" : Findings.Count > 0 ? "review" : Assertions > 0 ? "passed" : "measured";
        var report = new JsonObject
        {
            ["authority"]=plan.ModelSequence ? "model" : plan.Steps.Count==0 ? "host" : "caller",
            ["revision"] = revision, ["status"] = status, ["measured"] = measured, ["complete"] = complete,
            ["assertions"] = Assertions, ["failure"] = Failure, ["issueCount"] = Findings.Count, ["issues"] = issues,
            ["contentWidth"] = Last?.Width, ["contentHeight"] = Last?.Height,
            ["nodeCount"] = Last?.Nodes.Count ?? 0, ["skippedVisuals"] = skipped,
            ["isolatedVisuals"] = isolated, ["suppressedEffects"] = suppressed,
            ["renders"] = Renders, ["durationMs"] = Math.Round(ElapsedMs, 1),
            ["mode"] = "isolated_native_layout_and_semantic_actions"
        };
        var review = Last?.Visual.Json(!summaryOnly,plan.Focus) ?? new JsonObject { ["status"] = "unmeasured" };
        if (VisualFindings.Count > 0)
        {
            var findings = new JsonArray();
            foreach (var f in VisualFindings.Take(16)) findings.Add((JsonNode)f.ToJson());
            review["issues"] = findings;
            review["issueCount"] = VisualFindings.Count;
            review["status"] = "review";
        }
        report["visualReview"] = review;
        if(runtime.AdvancedMs>0)
            report["clock"]=new JsonObject { ["advancedMs"]=runtime.AdvancedMs, ["scriptTicks"]=runtime.ScriptTicks };
        if (_sources.Count > 0) report["sources"] = _sources.DeepClone();
        if (_notes.Count > 0) report["verificationNotes"] = _notes.DeepClone();
        if (!summaryOnly)
        {
            report["changedControls"] = new JsonArray(_changed.Take(20).Select(s => (JsonNode?)s).ToArray());
            if (runtime.Fixtures?.Samples > 0) report["sampleUpdates"] = runtime.Fixtures.Samples;
        }
        if (!summaryOnly && Performance is not null) report["performance"] = Performance;
        if (plan.AutoTest && !summaryOnly)
        {
            var tested = new JsonArray();
            foreach (var item in (Inferred.Count>0 ? Inferred : plan.Steps).Where(s=>s.Op!="assert"))
                tested.Add((JsonNode)new JsonObject { ["op"]=item.Op, ["id"]=item.Id });
            report["acceptance"] = new JsonObject
            {
                ["source"]=plan.Proposed ? "proposed" : plan.Steps.Count>0 ? "explicit" : Inferred.Count>0 ? "inferred" : "no_safe_interaction",
                ["planned"]=tested, ["scope"]="Local state and collection checks only. Other interactions remain unverified."
            };
        }
        if (_probe is not null)
        {
            report["probe"]=_probe.Kind;
            report["probeOutput"]=_probe.Output;
            // Arbitrary synthetic input may be rejected legitimately. A script error
            // or host isolation failure must never be recategorized as a review.
            if (Failure is not null and not "script_error" && runtime.Blocked is null)
            {
                report["status"]="partial";
                report["complete"]=false;
            }
        }
        if (Expectations is not null) report["goalReview"]=Expectations.Evidence(complete && Failure is null);
        if (Match is not null) report["referenceComparison"] = Match.ToJson();
        if (!summaryOnly)
        {
            report["trace"] = actions;
            report["steps"] = Results;
            report["nodes"] = Last?.Tree(plan.Focus);
            report["nodesLimited"] = plan.Focus is not null || Last?.Nodes.Count > 96;
        }
        if (!summaryOnly) report["effectVerified"]=WidgetScriptAcceptance.HasOutcome(report);
        return report;
    }
}
