using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioHealthRepairController
{
    private int _reviewEpoch;
    internal void InvalidateReviews() => _reviewEpoch++;

    private sealed record CandidateReview(List<StudioRepairIssueItem> Issues, RepairViewport? Viewport,
        bool Measured, string Scope, string Behavior, int Assertions);
    private string? _interactionRevision;
    private StudioRepairIssueItem? _interactionIssue;

    internal void ReviewImport(StudioPersistedRevision revision, IReadOnlyList<CustomWidgetValidationDiagnostic> diagnostics,
        StudioPersistedRevision? previous = null)
    {
        _session.LastDiagnostics = diagnostics;
        _session.LastBrokenJson = diagnostics.Count > 0 ? revision.ManifestJson : null;
        _session.LastBrokenLogicJs = diagnostics.Count > 0 ? revision.LogicJs : null;
        _session.AppendImportReview(new StudioChatMessage
        {
            Id = $"review-{Guid.NewGuid():N}",
            Role = "assistant", Kind = "edit", LinkedRevisionId = revision.RevisionId,
            Text = _loc.T("CustomWidget.Workshop.Review.Unmeasured")
        });
        ScheduleCandidateReview(revision, false, previous?.ManifestJson, previous?.LogicJs, null);
    }

    internal void ScheduleCandidateReview(StudioPersistedRevision revision, bool persist,
        string? baseline, string? previousScript, string? prompt, int unresolvedBlocking=0)
    {
        _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "CandidateReview", async () =>
        {
            var review = await MeasureCandidateAsync(revision, compareViewport: false, prompt);
            if (review is null) return;
            // Direct API candidates already ran the behavioral checks in the generation gate.
            if (revision.Source != "ai" && CustomWidgetManifestParser.Parse(revision.ManifestJson).Manifest is { } manifest)
            {
                var diagnostics = StudioBehavioralSmokeVerifier.Verify(manifest, revision.ManifestJson, revision.LogicJs,
                    revision.Locales, _session.IsSampleDataMutedInPreview ? null : _session.PreviewSampleDataJson,
                    _session.EffectivePreviewCultureName, runScriptHandlers: false);
                if (diagnostics.Count > 0)
                {
                    var existing = _session.LastBrokenJson == revision.ManifestJson ? _session.LastDiagnostics : [];
                    _session.LastDiagnostics = existing.Concat(diagnostics).Distinct().ToList();
                    _session.LastBrokenJson = revision.ManifestJson;
                    _session.LastBrokenLogicJs = revision.LogicJs;
                    review = review with { Issues = CollectCurrentIssues() };
                }
            }
            int issueCount=Math.Max(unresolvedBlocking,review.Issues.Count);
            string summary = issueCount > 0
                ? _loc.Format("CustomWidget.Workshop.RepairAll.Remaining", issueCount)
                : _loc.T(!review.Measured ? "CustomWidget.Workshop.Review.Unmeasured" :
                    review.Behavior=="unverified" ? "CustomWidget.Workshop.Review.InteractionUnknown" :
                    "CustomWidget.Workshop.Simple.Ready");
            var lines = new List<string> { summary };
            string? scope = summary == review.Scope ? null : review.Scope;
            lines.AddRange(review.Issues.OrderByDescending(issue => issue.IsBlocking).Take(3).Select(issue => issue.Message));
            if (!StudioEditRegressionAnalyzer.RequestsRemoval(prompt) &&
                FindRemovedFeatures(baseline, previousScript, revision) is { Count: > 0 } removed)
                lines.Add(_loc.Format("CustomWidget.Workshop.Review.Removed", string.Join(", ", removed.Take(3))));
            if (_session.PendingAgentStageId is { } stage && _session.PendingStageRevision == revision.ManifestSha256)
            {
                var report = _session.LatestHealthReport;
                var codes = new JsonArray();
                foreach (var code in review.Issues.Select(i => i.Code).Distinct().Take(16)) codes.Add((JsonNode?)code);
                var receipt = new JsonObject
                {
                    ["stageId"] = stage, ["revision"] = revision.ManifestSha256,
                    ["status"] = review.Measured ? "measured" : "unmeasured",
                    ["behavior"]=review.Behavior, ["assertions"]=review.Assertions,
                    ["checkedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["view"] = _session.IsCapsulePreviewMode ? "capsule" : "expanded",
                    ["selectedTabs"] = _shell.StageViewport.PreviewContent?.Renderer.PreviewTabSelection,
                    ["scope"] = review.Scope, ["width"] = report?.TargetWidth, ["height"] = report?.TargetHeight,
                    ["verticalOverflowPx"] = review.Measured ? report?.VerticalOverflowPx : null,
                    ["issueCount"] = issueCount, ["issueCodes"] = codes
                };
                if (review.Measured && _shell.StageViewport.PreviewContent is { } content)
                {
                    try
                    {
                        var inspection = WidgetPreviewInspection.Read(content, content.Renderer, content.ViewModel.Manifest,
                            _session.EffectivePreviewCultureName);
                        receipt["nodeCount"] = inspection.Nodes.Count;
                        receipt["layoutFindings"] = inspection.Findings(12);
                        receipt["visualReview"] = inspection.Visual.Json(samples:false);
                        receipt["performance"] = content.ViewModel.DescribePerformance();
                        receipt["layoutComplete"] = inspection.Measured && !inspection.Incomplete;
                    }
                    catch (Exception) { receipt["layoutComplete"] = false; }
                }
                _session.ReviewedStageId = stage;
                _session.StageReview = receipt;
            }
            RecordRepairReceipt(revision.RevisionId, string.Join("\n", lines), persist, scope,
                retainModelNote: issueCount == 0 && review.Measured && review.Behavior == "passed");
            _shell.HostBridge.Log($"[Studio] CandidateReview source={revision.Source} revision={revision.RevisionId} measured={review.Measured} behavior={review.Behavior} assertions={review.Assertions} issues={issueCount}");
        });
    }

    private static IReadOnlyList<string> FindRemovedFeatures(string? baseline, string? previousScript,
        StudioPersistedRevision revision)
    {
        if (string.IsNullOrWhiteSpace(baseline) || (baseline == revision.ManifestJson && previousScript == revision.LogicJs))
            return [];
        try
        {
            if (JsonNode.Parse(baseline) is JsonObject oldRoot && JsonNode.Parse(revision.ManifestJson) is JsonObject newRoot &&
                JsonNode.DeepEquals(oldRoot["id"], newRoot["id"]))
                return StudioEditRegressionAnalyzer.DetectLostFeatures(oldRoot, newRoot, previousScript, revision.LogicJs);
        }
        catch (System.Text.Json.JsonException)
        {
            // Older or rejected bundles may only have parser diagnostics available for this comparison.
        }
        return [];
    }

    private async Task<CandidateReview?> MeasureCandidateAsync(StudioPersistedRevision revision, bool compareViewport, string? request = null)
    {
        int epoch = _reviewEpoch;
        bool IsCurrent() => !_shell.IsClosed && epoch == _reviewEpoch && _session.Page == StudioPage.Preview &&
            _session.Revisions.ElementAtOrDefault(_session.RevisionIndex) is { } active &&
            active.RevisionId == revision.RevisionId && active.ManifestSha256 == revision.ManifestSha256;

        // Yield the dispatcher to mount the native preview. Only a candidate under review pays for these waits.
        await Task.Yield();
        for (int i = 0; i < 5 && IsCurrent() && _shell.StageViewport.PreviewContent?.HasCurrentPreviewLayout != true; i++)
            await Task.Delay(100);
        if (!IsCurrent() || _session.IsInPlaceGenerating) return null;
        _shell.StageViewport.PreviewContent?.UpdateLayout();
        var report = _shell.BuildCurrentHealthReport(revision.ManifestJson);
        _session.LatestHealthReport = report;
        bool measured = report is { MeasuredHeight: > 0 } && _shell.MeasureCurrentPreviewGeometry();
        string behavior="not_applicable";
        int assertions=0;
        JsonObject? proof=null;
        if(CustomWidgetManifestParser.Parse(revision.ManifestJson).Manifest is {} model &&
            WidgetScriptAcceptance.HasInteractiveControls(model))
        {
            behavior="unverified";
            if(measured && !_session.IsCapsulePreviewMode && WidgetRecordAcceptance.LocalPreview(model))
            {
                try
                {
                    var plan=new WidgetPreviewPlan(0,0,"light",
                        _session.IsSampleDataMutedInPreview?null:_session.PreviewSampleDataJson,[],false,null,null)
                        {AutoTest=true,Goal=WidgetCreationIntent.Read(request ?? revision.ChangeSummary)};
                    proof=await WidgetPreviewRunner.RunAsync(new WidgetPreviewBundle(revision.ManifestJson,revision.LogicJs,revision.Locales),
                        plan,CancellationToken.None);
                    assertions=proof["assertions"]?.GetValue<int>()??0;
                    if(WidgetScriptAcceptance.HasOutcome(proof))behavior="passed";
                    else if(proof["status"]?.ToString()=="failed" && proof["complete"]?.GetValue<bool>()==true)
                        behavior="failed";
                }
                catch(Exception ex){_shell.HostBridge.Log($"[Studio] Interaction review unavailable ({ex.GetType().Name}).");}
            }
        }
        if(!IsCurrent() || _session.IsInPlaceGenerating)return null;
        _interactionRevision=revision.ManifestSha256;
        _interactionIssue=behavior=="failed" ? new StudioRepairIssueItem("behavior.preview_failed",
            _loc.T("CustomWidget.Workshop.Review.InteractionFailed"),
            WidgetScriptAcceptance.Feedback(proof!),false,true,null) : null;
        var issues = CollectCurrentIssues();
        var viewport = compareViewport ? CaptureViewport(_session.LatestHealthReport) : null;
        string scope = measured
            ? _loc.Format("CustomWidget.Workshop.Review.Scope", report!.TargetWidth, report.TargetHeight)
            : _loc.T("CustomWidget.Workshop.Review.Unmeasured");
        string? sourceKey = _shell.StageViewport.PreviewVm?.PreviewNetworkSourceStatus switch
        {
            PreviewSourceStatus.NeedsSetup => "CustomWidget.Workshop.Source.NeedsSetup",
            PreviewSourceStatus.Unverified => "CustomWidget.Workshop.Source.Unverified",
            PreviewSourceStatus.Verified => "CustomWidget.Workshop.Source.Verified",
            _ => null
        };
        if (!_session.IsSampleDataMutedInPreview && !string.IsNullOrWhiteSpace(_session.PreviewSampleDataJson))
            scope += " · " + _loc.T("CustomWidget.Workshop.CoCreate.SampleDataShort");
        if (sourceKey is not null) scope += " · " + _loc.T(sourceKey);
        return new(issues,viewport,measured,scope,behavior,assertions);
    }
}
