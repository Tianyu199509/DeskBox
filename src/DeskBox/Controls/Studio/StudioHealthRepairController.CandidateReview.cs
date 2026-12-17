using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioHealthRepairController
{
    private int _reviewEpoch;
    internal void InvalidateReviews()
    {
        _reviewEpoch++;
        _verifiedRevisionId = null;
        _lastProof = null;
        _interactionRevision = null;
        _interactionIssue = null;
    }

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
        string? baseline, string? previousScript, string? prompt, int unresolvedBlocking=0, StudioVerification? verification=null)
    {
        _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "CandidateReview", async () =>
        {
            var review = await MeasureCandidateAsync(revision, compareViewport: false, prompt, verification);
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
            var visibleIssues = review.Issues.Where(i => !StudioHealthRepairPlanner.IsVisualSuggestion(i) &&
                i.Code is not ("behavior.expectation" or "navigation.no_entry")).ToList();
            int visibleCount = Math.Max(unresolvedBlocking, visibleIssues.Count);
            string summary = visibleCount > 0
                ? _loc.Format("CustomWidget.Workshop.RepairAll.Remaining", visibleCount)
                : _loc.T(!review.Measured ? "CustomWidget.Workshop.Review.Unmeasured" :
                    review.Behavior=="passed" ? "CustomWidget.Workshop.UX.ActionChecked" :
                    "CustomWidget.Workshop.UX.LayoutChecked");
            var lines = new List<string> { summary };
            if (_lastProof?.Notes.Contains("source.cadence")==true)
                lines.Add(_loc.Format("CustomWidget.Workshop.Review.Cadence", CustomWidgetSystemMetricsSource.MinimumSampleIntervalMs));
            if (_lastProof?.Notes.Contains("navigation.no_entry")==true)
                lines.Add(_loc.T("CustomWidget.Workshop.Review.Entrance"));
            string? scope = summary == review.Scope ? null : review.Scope;
            foreach (var tip in review.Issues.Where(StudioHealthRepairPlanner.IsVisualSuggestion).Take(3))
                scope = string.IsNullOrEmpty(scope) ? tip.Message : scope + "\n" + tip.Message;
            if (_lastProof?.Reason=="proposal_only")
                scope += "\n" + _loc.T("CustomWidget.Workshop.Review.Proposed");
            if (review.Behavior=="failed")
                lines.Add(_loc.T("CustomWidget.Workshop.Review.InteractionFailed"));
            else if (_lastProof?.Reason=="expectation_mismatch")
                lines.Add(_loc.T("CustomWidget.Workshop.Review.Mismatch"));
            else if (review.Behavior=="unverified" && review.Measured && _lastProof?.Reason!="proposal_only")
                scope += "\n" + _loc.T("CustomWidget.Workshop.Review.InteractionUnknown");
            foreach (var issue in visibleIssues.Where(i=>i.Code!="behavior.preview_failed").Take(3))
                scope += "\n" + issue.Message;
            if (!StudioEditRegressionAnalyzer.RequestsRemoval(prompt) &&
                FindRemovedFeatures(baseline, previousScript, revision) is { Count: > 0 } removed)
            {
                lines.Add(_loc.T("CustomWidget.Workshop.UX.ChangeReview"));
                scope = (scope + "\n" + _loc.Format("CustomWidget.Workshop.Review.Removed",string.Join(", ",removed.Take(3)))).Trim();
            }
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
                retainModelNote: true);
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

    private async Task<CandidateReview?> MeasureCandidateAsync(StudioPersistedRevision revision, bool compareViewport, string? request = null, StudioVerification? verification = null, bool repeatFailure=false)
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
        var capsule = _session.IsCapsulePreviewMode ? _shell.PreviewTheme.CapsulePreviewFrame : null;
        bool measured = capsule is not null ? capsule.IsLoaded && capsule.ActualHeight>0 && capsule.ActualWidth>0
            : report is { MeasuredHeight: > 0 } && _shell.MeasureCurrentPreviewGeometry();
        var bundle = new WidgetPreviewBundle(revision.ManifestJson, revision.LogicJs, revision.Locales);
        string? sample = _session.IsSampleDataMutedInPreview ? null : _session.PreviewSampleDataJson;
        bool compact = _session.IsCapsulePreviewMode;
        bool interactive = CustomWidgetManifestParser.Parse(revision.ManifestJson).Manifest is {} model &&
            (compact ? model.Capsule?.PrimaryAction is not null : WidgetScriptAcceptance.HasInteractiveControls(model));
        var proof = verification ?? (_verifiedRevisionId==revision.RevisionId ? _lastProof : null);
        // Retain the actual initial-data test scene when reviewing a generated draft.
        // Gallery example records must not leak into a zero-based replay.
        string? replaySample=proof is { Fixture.Length:0, Replay.Count:>0 } ? null : sample;
        bool same = proof?.Matches(bundle,sample,compact)==true;
        bool reused = !repeatFailure && same && proof!.Complete;
        if (!reused && measured && interactive)
        {
            try
            {
                // Re-run changed artifacts on a fresh copy. A result from another revision
                // is never inherited. Only its bounded trial instructions may be reused.
                var steps = proof?.Capsule==compact ? proof.Replay : [];
                var plan = new WidgetPreviewPlan(0,0,"light",replaySample,steps,false,null,bundle.Revision)
                {
                    Capsule=compact, ModelTrial=steps.Count>0, Proposed=steps.Count>0 && (!repeatFailure || proof?.Reason=="expectation_mismatch"), AutoTest=true,
                    LayoutSample=sample, Goal=WidgetCreationIntent.Read(request ?? revision.ChangeSummary)
                };
                var replayReport = await WidgetPreviewRunner.RunAsync(bundle,plan,CancellationToken.None);
                proof = StudioVerification.Read(bundle,plan,replayReport);
            }
            catch (Exception ex)
            {
                proof=null;
                _shell.HostBridge.Log($"[Studio] Interaction review unavailable ({ex.GetType().Name}).");
            }
        }
        else if (!reused) proof=null;
        if (!IsCurrent() || _session.IsInPlaceGenerating || compact!=_session.IsCapsulePreviewMode ||
            sample!=(_session.IsSampleDataMutedInPreview ? null : _session.PreviewSampleDataJson)) return null;
        string behavior = proof is { Behavior:"failed" } ? "failed"
            : !interactive && proof is not { Actions: >0 } ? "not_applicable" : proof?.Behavior ?? "unverified";
        int assertions = proof?.Assertions ?? 0;
        _lastProof = proof;
        _verifiedRevisionId = revision.RevisionId;
        _shell.HostBridge.Log($"[Studio] Verification revision={revision.RevisionId} reused={reused} actions={proof?.Actions} effects={proof?.Effects} reason={proof?.Reason ?? behavior} simulated={proof?.Simulated}");
        _interactionRevision=revision.ManifestSha256;
        _interactionIssue = behavior=="failed"
            ? new StudioRepairIssueItem("behavior.preview_failed",_loc.T("CustomWidget.Workshop.Review.InteractionFailed"),proof?.Failure,false,true,null)
            : proof?.Reason=="expectation_mismatch"
                ? new StudioRepairIssueItem("behavior.expectation",_loc.T("CustomWidget.Workshop.Review.Mismatch"),proof.Failure,true,false,null)
                : proof?.Notes.Contains("navigation.no_entry")==true
                    ? new StudioRepairIssueItem("navigation.no_entry",_loc.T("CustomWidget.Workshop.Review.Entrance"),null,true,false,null)
                    : null;
        var issues = CollectCurrentIssues();
        var viewport = compareViewport ? CaptureViewport(_session.LatestHealthReport) : null;
        string scope = measured
            ? _loc.Format("CustomWidget.Workshop.Review.Scope",
                capsule is null ? report!.TargetWidth : (int)Math.Round(capsule.ActualWidth),
                capsule is null ? report!.TargetHeight : (int)Math.Round(capsule.ActualHeight))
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
        if (proof?.Simulated==true) scope += "\n" + _loc.T("CustomWidget.Workshop.Review.Isolated");
        return new(issues,viewport,measured,scope,behavior,assertions);
    }
}
