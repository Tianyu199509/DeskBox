using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

internal sealed partial class StudioAiTurnOrchestrator
{
    private sealed partial class TurnExecution
    {
        private async Task<StudioTurnResult?> ProcessToolCallsAsync(
            IReadOnlyList<AiToolCallSpec> activeCalls,
            bool usedNativeCallArray,
            bool allowDiscoveryTools,
            int roundIdxForStreaming,
            bool isTruncated,
            int beforeRound)
        {
            var toolResults = new List<(string Id, string Name, string Content, bool TruncatedArgs)>(activeCalls.Count);
            StudioFinishTurnSpec? turnFinish = null;
            string? overlappingAnswer = null;
            string? finishCallId = null;
            bool hadNonFinishMutationOrRead = false;
            bool roundHadDiscoveryCall = false;
            bool testedPreview = false;
            StudioRenderEvidence? testObservation = null;
            bool observationIsRepair = true;
            bool roundMutatedWorkspace = false;
            bool roundHadToolError = false;
            bool roundSalvagedWriteBundle = false;
            bool roundAppliedWriteBundle = false;
            bool roundAppliedPatchScript = false;
            bool roundWriteBundleDeclaredScriptWithoutLogic = false;
            bool roundWriteBundleOmittedLogicOnScriptedEdit = false;
            int lastMutationResultIdx = -1;

            var toolCallCountsByName = new Dictionary<string, int>(StringComparer.Ordinal);
            string ResolveStepId(string toolName)
            {
                toolCallCountsByName.TryGetValue(toolName, out int seenCount);
                toolCallCountsByName[toolName] = seenCount + 1;
                return seenCount == 0
                    ? $"r{roundIdxForStreaming}-{toolName}"
                    : $"r{roundIdxForStreaming}-{toolName}-{seenCount}";
            }

            static string? ResolveSectionReadTargetLabel(StudioReadWorkspaceRequest req)
            {
                string section = (req.Section ?? string.Empty).Trim().ToLowerInvariant();
                string rangeSuffix = req.StartLine.HasValue || req.EndLine.HasValue
                    ? $":{req.StartLine ?? 1}-{req.EndLine?.ToString() ?? "end"}"
                    : string.Empty;
                return section switch
                {
                    "script" or "logic" => $"logic.js{rangeSuffix}",
                    "locales" or "locale" => "locales",
                    "manifest" or "manifest_section" => $"manifest.json{rangeSuffix}",
                    _ => null
                };
            }

            for (int tcIdx = 0; tcIdx < activeCalls.Count; tcIdx++)
            {
                AiToolCallSpec tc = activeCalls[tcIdx];
                string stepId = ResolveStepId(tc.Name);
                if (readOnly && tc.Name is StudioToolTransport.ToolWriteBundle or StudioToolTransport.ToolEditManifest or StudioToolTransport.ToolPatchScript)
                {
                    hadNonFinishMutationOrRead = true;
                    string guidance = discussion
                        ? "Read-only discussion. Answer the request with finish_turn without editing."
                        : "Plan confirmation gate is active. Call finish_turn(kind='clarify', reply, planChecklist, questions) before editing.";
                    toolResults.Add((tc.Id, tc.Name, guidance, false));
                    continue;
                }
                switch (tc.Name)
                {
                    case StudioToolTransport.ToolTestWidget:
                    {
                        hadNonFinishMutationOrRead = true;
                        testedPreview = true;
                        string label = TranslateStep("CustomWidget.AgentHub.Tool.TestWidget");
                        UpsertStep(stepId, StudioStreamStepState.Running, label);
                        try
                        {
                            if (requestBudget.Trials.UseHostTrial)
                            {
                                toolResults.Add((tc.Id, tc.Name, "The host is checking this draft. Finish without more tests.",false));
                                UpsertStep(stepId, StudioStreamStepState.Completed, label);
                                continue;
                            }
                            if (readOnly || !workspace.HasManifest || ++previewChecks > requestBudget.Limit)
                                throw new InvalidOperationException("Testing needs an editable draft and available trial budget.");
                            using var options = System.Text.Json.JsonDocument.Parse(tc.ArgumentsJson);
                            var plan = WidgetPreviewPlan.Parse(options.RootElement, isInitialTurn ? null : existingSampleDataJson) with {Brief=briefMarkdown,Goal=goal,AutoTest=true,ModelTrial=true};
                            if (reference is not null)
                                plan = plan with {Reference=reference, Theme=options.RootElement.TryGetProperty("theme",out _) ? plan.Theme : reference.Dark ? "dark" : "light"};
                            // A tool trial needs the same compilation as delivery (event types,
                            // recovered bindings, layout, translations and script normalization).
                            var (preview, _) = BuildWorkspaceTurnResult(workspace, firstFinish, latestFinish,
                                capturedSampleDataJson, existingSampleDataJson, currentManifestJson, currentLogicJs,
                                currentLocales, effectiveLanguage, preferredEmoji, isInitialTurn, wasAutoRepaired,
                                providerId, resolved.Model, forbidSizeGrowth:IsSizeGrowthForbidden(),
                                requiredIds:requestedIds, appearanceOnly:goal.AppearanceOnly, capsuleOnly:capsuleOnly, requestedAccent:goal.Native.Accent,
                                requestedDefaults:goal.Native, appearanceTargetId:goal.AppearanceTargetId,
                                allowCanvasFit:isInitialTurn && reference is null && WidgetEditConstraints.Read(briefMarkdown).Length==0 &&
                                    !WidgetVisualPlanner.PreserveExplicitStyle(userMessage,briefMarkdown));
                            if (!IsStructurallyValidEdit(preview) || string.IsNullOrWhiteSpace(preview.ManifestJson))
                                throw new InvalidOperationException(preview.ParseResult?.Diagnostics.FirstOrDefault(d=>d.IsError)?.Message ??
                                    "Complete the draft before testing.");
                            var bundle = new WidgetPreviewBundle(preview.ManifestJson,
                                StudioTurnResponseParser.ResolveEffectiveLogicJs(currentLogicJs,preview.LogicJsPatchMode,preview.LogicJs),
                                preview.Locales ?? currentLocales);
                            if (capsuleOnly) plan = plan with { Capsule = true, Refine = false, ReviewMatrix = false };
                            if (CanObserve() && !plan.Designs && plan.Editor is null)
                            {
                                bool content = StudioRenderEvidence.AllowContent(isInitialTurn, structureOnly, plan.Sample, bundle);
                                plan = plan with { Evidence=new StudioRenderEvidence(content, allowRenderedImages) };
                            }
                            var report = await WidgetPreviewRunner.RunAsync(bundle, plan, cancellationToken);
                            if (plan.Evidence is { Measured:true } recorded)
                            {
                                recorded.Complete(report);
                                testObservation = recorded;
                            }
                            requestBudget.Trials.Observe(plan,report,requestBudget);
                            if (requestBudget.Trials.PendingReplay(plan,report) is { } retained)
                            {
                                var repeated=await WidgetPreviewRunner.RunAsync(bundle,retained,cancellationToken);
                                requestBudget.Trials.Observe(retained,repeated,requestBudget);
                                report["previousCheck"]=new JsonObject
                                {
                                    ["resolved"]=!requestBudget.Trials.HasPending,
                                    ["steps"]=repeated["steps"]?.DeepClone(),
                                    ["message"]=requestBudget.Trials.HasPending
                                        ? "An earlier action sequence is still unresolved on this revision. " + WidgetScriptAcceptance.Feedback(repeated)
                                        : "Original sequence also passed on this revision."
                                };
                            }
                            string? status = report["status"]?.GetValue<string>();
                            requestBudget.Observe(workspace.ManifestRoot,workspace.LogicJs,
                                status=="failed",plan.Steps.Count>=5);
                            App.Log($"[StudioAI] Trial turn={turnId} revision={bundle.Revision[..12]} status={status} steps={plan.Steps.Count} assertions={report["assertions"]} effect={report["effectVerified"]} retained={requestBudget.Trials.HasPending} fallback={requestBudget.Trials.UseHostTrial} failure={report["failure"]?.ToString()?.Split(':')[0]}");
                            if (plan.Editor is null && !plan.Designs && (status is "failed" or "review" or "passed") &&
                                plan.Steps.Any(s=>WidgetScriptAcceptance.IsAction(s.Op)) && plan.Steps.Any(s => s.Op == "assert"))
                                replay = plan with { Editor=null, Designs=false, Revision = null, Repair = false,
                                    ReviewMatrix = false, Refine = false, Proposed = true, Evidence=null };
                            roundHadToolError |= status is "failed" or "blocked" or "unmeasured";
                            toolResults.Add((tc.Id, tc.Name, report.ToJsonString(), false));
                            UpsertStep(stepId, StudioStreamStepState.Completed, label, detail: status);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            roundHadToolError = true;
                            string trialReason = ex switch
                            {
                                JsonException => "invalid_json",
                                ArgumentException => "invalid_plan",
                                _ => "preview_unavailable"
                            };
                            string advice = ex is JsonException or ArgumentException
                                ? " Send one short valid steps array. Omit revision to use the current draft. " + WidgetPreviewPlan.AssertionGuide
                                : "";
                            if (trialReason is "invalid_json" or "invalid_plan") requestBudget.Trials.Invalid();
                            string location = ex is JsonException jsonError ? $" line={jsonError.LineNumber} byte={jsonError.BytePositionInLine}" : "";
                            App.Log($"[StudioAI] Trial skipped turn={turnId} reason={trialReason} exception={ex.GetType().Name}{location} hostFallback={requestBudget.Trials.UseHostTrial}");
                            toolResults.Add((tc.Id, tc.Name, "Preview unavailable: " + ex.Message + advice, false));
                            UpsertStep(stepId, StudioStreamStepState.Completed, label, detail: "unmeasured");
                        }
                        break;
                    }
                    case StudioToolTransport.ToolReadWorkspace:
                    {
                        hadNonFinishMutationOrRead = true;
                        if (!workspace.HasManifest)
                        {
                            UpsertStep(stepId, StudioStreamStepState.Completed, TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace"));
                            toolResults.Add((
                                tc.Id,
                                tc.Name,
                                readOnly ? "There is no existing widget. Use inspect_capabilities if needed, then finish the discussion." : "Workspace is currently empty (initial creation). Do not call read_workspace; call inspect_capabilities or write_bundle directly.",
                                false));
                            EmitTrace(AiGenerationStage.ReadingWorkspace, thinkingReply, assistantReply, 0, 0, null, tc.Name);
                            break;
                        }
                        if (!allowDiscoveryTools)
                        {
                            UpsertStep(stepId, StudioStreamStepState.Completed, TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace"));
                            toolResults.Add((
                                tc.Id,
                                tc.Name,
                                readOnly ? "Use the available workspace and capability evidence to finish this read-only turn." : "Discovery budget is already exhausted for this turn — read_workspace is disabled. Do not call read_workspace again; apply your changes immediately with edit_manifest / patch_script (or write_bundle) and call finish_turn.",
                                false));
                            EmitTrace(AiGenerationStage.ReadingWorkspace, thinkingReply, assistantReply, 0, 0, null, tc.Name);
                            break;
                        }
                        roundHadDiscoveryCall = true;
                        if (!discussion && !StudioWorkspaceEngine.IsWorkspaceFolded(
                                workspace.GetManifestJson(indented: false),
                                workspace.LogicJs))
                        {
                            discoveryRoundsUsed = MaxDiscoveryRounds;
                            UpsertStep(stepId, StudioStreamStepState.Completed, TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace"));
                            toolResults.Add((
                                tc.Id,
                                tc.Name,
                                readOnly ? "Use the available workspace and capability evidence to finish this read-only turn." : "Full manifest.json and logic.js are already provided verbatim in the user prompt above. Do not call read_workspace again; emit your edit_manifest / patch_script / finish_turn calls directly.",
                                false));
                            EmitTrace(AiGenerationStage.ReadingWorkspace, thinkingReply, assistantReply, 0, 0, null, tc.Name);
                            break;
                        }
                        if (StudioToolTransport.TryParseReadWorkspaceArgs(tc.ArgumentsJson, out StudioReadWorkspaceRequest? readReq, out string? readErr) &&
                            readReq is not null)
                        {
                            string content = workspace.ReadWorkspace(readReq);
                            toolResults.Add((tc.Id, tc.Name, content, false));
                            string? readTarget = !string.IsNullOrWhiteSpace(readReq.NodePath)
                                ? readReq.NodePath.Trim()
                                : (!string.IsNullOrWhiteSpace(readReq.Symbol)
                                    ? readReq.Symbol.Trim()
                                    : ResolveSectionReadTargetLabel(readReq));
                            string readLabel = !string.IsNullOrWhiteSpace(readTarget)
                                ? TranslateStep("CustomWidget.Workshop.Stream.StepReadNodeFormat", readTarget)
                                : TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace");
                            UpsertStep(
                                stepId,
                                StudioStreamStepState.Completed,
                                readLabel,
                                phase: StudioProcessPhase.Understand,
                                detail: readTarget,
                                targetNodes: !string.IsNullOrWhiteSpace(readReq.NodePath) ? [readReq.NodePath.Trim()] : null);
                            EmitTrace(AiGenerationStage.ReadingWorkspace, thinkingReply, assistantReply, 0, 0, null, tc.Name);
                        }
                        else
                        {
                            roundHadToolError = true;
                            bool readTruncated = isTruncated || IsTruncatedJsonError(readErr);
                            RecordToolWarningStep(
                                stepId,
                                tc.Name,
                                TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace"),
                                TranslateStep(readTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                                readTruncated,
                                readErr);
                            toolResults.Add((tc.Id, tc.Name, $"Tool error: {readErr}", readTruncated));
                        }
                        break;
                    }

                    case StudioToolTransport.ToolInspectCapabilities:
                    case StudioToolTransport.ToolProbeHttp:
                    {
                        hadNonFinishMutationOrRead = true;
                        roundHadDiscoveryCall = true;
                        if (!await RunDiscoveryAsync(tc, stepId, isTruncated, toolResults))
                            roundHadToolError = true;
                        break;
                    }

                    case StudioToolTransport.ToolEditManifest:
                    {
                        hadNonFinishMutationOrRead = true;
                        long editStartMs = sw.ElapsedMilliseconds;
                        if (StudioToolTransport.TryParseEditManifestArgs(tc.ArgumentsJson, out StudioFlatManifestEditRequest? flatEdit, out string? flatErr) &&
                            flatEdit is not null)
                        {
                            StudioWorkspaceOpResult opRes = workspace.ApplyFlatManifestEdit(flatEdit);
                            int editCount = Math.Max(1, opRes.TouchedPaths?.Count ?? 1);
                            if (opRes.Succeeded)
                            {
                                workspaceMutated = true;
                                roundMutatedWorkspace = true;
                                lastMutationResultIdx = toolResults.Count;
                                UpsertStep(
                                    stepId,
                                    StudioStreamStepState.Completed,
                                    TranslateStep("CustomWidget.Workshop.Stream.StepPatchManifestFormat", editCount),
                                    phase: StudioProcessPhase.Assemble,
                                    detail: opRes.Summary,
                                    targetNodes: NormalizeStepTargetNodes(opRes.TouchedPaths),
                                    durationMs: Math.Max(1, sw.ElapsedMilliseconds - editStartMs));
                                EmitTrace(AiGenerationStage.PatchingWorkspace, thinkingReply, assistantReply, 0, 0, AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply), tc.Name);
                            }
                            else
                            {
                                roundHadToolError = true;
                                RecordToolWarningStep(
                                    stepId,
                                    tc.Name,
                                    TranslateStep("CustomWidget.Workshop.Stream.StepPatchManifestFormat", editCount),
                                    TranslateStep("CustomWidget.Workshop.Stream.ReasonPatchMismatch"),
                                    isTruncatedArg: false,
                                    rawErrorForLog: $"{opRes.Summary}: {opRes.ErrorMessage}");
                            }
                            string msg = opRes.Succeeded
                                ? opRes.Summary
                                : $"Tool error ({opRes.Summary}): {opRes.ErrorMessage}";
                            toolResults.Add((tc.Id, tc.Name, msg, false));
                        }
                        else
                        {
                            roundHadToolError = true;
                            bool flatTruncated = isTruncated || IsTruncatedJsonError(flatErr);
                            RecordToolWarningStep(
                                stepId,
                                tc.Name,
                                TranslateStep("CustomWidget.Workshop.Stream.StepPatchManifestStreaming"),
                                TranslateStep(flatTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                                flatTruncated,
                                flatErr);
                            toolResults.Add((tc.Id, tc.Name, $"Tool error: {flatErr}", flatTruncated));
                        }
                        break;
                    }

                    case StudioToolTransport.ToolPatchScript:
                    {
                        hadNonFinishMutationOrRead = true;
                        long scriptStartMs = sw.ElapsedMilliseconds;
                        string scriptBaseLabel = TranslateStep("CustomWidget.Workshop.Stream.StepPatchScript");
                        if (StudioToolTransport.TryParsePatchScriptArgs(tc.ArgumentsJson, out var hunks,
                            out var completeScript, out var part, out var hunkErr))
                        {
                            int priorPartVersion = recovery.Parts.Version;
                            StudioWorkspaceOpResult opRes = recovery.ApplyScript(workspace,hunks,completeScript,part);
                            bool staged = recovery.Parts.Pending;
                            if (opRes.Succeeded)
                            {
                                if (!staged)
                                {
                                    workspaceMutated = true;
                                    roundMutatedWorkspace = true;
                                    roundAppliedPatchScript = true;
                                    lastMutationResultIdx = toolResults.Count;
                                }
                                if (part is {} piece && priorPartVersion != recovery.Parts.Version)
                                    recovery.RewardPart(requestBudget,piece.Name);
                                UpsertStep(stepId,StudioStreamStepState.Completed,scriptBaseLabel,
                                    phase:StudioProcessPhase.Script, detail:opRes.Summary,
                                    targetNodes:["logic.js"],durationMs:Math.Max(1,sw.ElapsedMilliseconds-scriptStartMs));
                                EmitTrace(AiGenerationStage.PatchingWorkspace, thinkingReply, assistantReply,
                                    0,0,AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply),tc.Name);
                                toolResults.Add((tc.Id,tc.Name,opRes.Summary,false));
                            }
                            else
                            {
                                roundHadToolError = true;
                                RecordToolWarningStep(stepId,tc.Name,scriptBaseLabel,
                                    TranslateStep("CustomWidget.Workshop.Stream.ReasonPatchMismatch"),
                                    false,opRes.Summary);
                                toolResults.Add((tc.Id,tc.Name,$"Tool error ({opRes.Summary}): {opRes.ErrorMessage}",false));
                            }
                        }
                        else
                        {
                            roundHadToolError = true;
                            bool scriptTruncated = isTruncated || IsTruncatedJsonError(hunkErr);
                            RecordToolWarningStep(
                                stepId,
                                tc.Name,
                                scriptBaseLabel,
                                TranslateStep(scriptTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                                scriptTruncated,
                                hunkErr);
                            toolResults.Add((tc.Id, tc.Name, $"Tool error: {hunkErr}", scriptTruncated));
                        }
                        break;
                    }

                    case StudioToolTransport.ToolWriteBundle:
                    {
                        hadNonFinishMutationOrRead = true;
                        long bundleStartMs = sw.ElapsedMilliseconds;
                        string bundleBaseLabel = TranslateStep("CustomWidget.Workshop.Stream.StepWriteBundle");
                        if (StudioToolTransport.TryParseWriteBundleArgs(
                                tc.ArgumentsJson,
                                out string wbManifest,
                                out string? wbLogicJs,
                                out CustomWidgetLocaleCatalog? wbLocales,
                                out bool wbDelScript,
                                out string? wbSampleData,
                                out string? wbErr))
                        {
                            StudioWorkspaceOpResult opRes;
                            if (string.IsNullOrWhiteSpace(wbManifest))
                            {
                                if (!workspace.HasManifest)
                                {
                                    opRes = new StudioWorkspaceOpResult(
                                        false,
                                        "write_bundle failed",
                                        "Workspace does not have manifest.json yet. Include 'manifest' in your first write_bundle call.");
                                }
                                else
                                {
                                    if (wbDelScript || wbLogicJs is not null)
                                    {
                                        workspace.SetLogicJs(wbLogicJs, deleteScript: wbDelScript);
                                    }
                                    if (wbLocales is not null)
                                    {
                                        workspace.Locales = wbLocales;
                                    }
                                    opRes = new StudioWorkspaceOpResult(
                                        true,
                                        "Updated companion bundle files on existing workspace.",
                                        TouchedPaths: ["logic.js"]);
                                }
                            }
                            else
                            {
                                opRes = workspace.SetFullBundle(wbManifest, wbLogicJs, locales: wbLocales, deleteScript: wbDelScript);
                            }
                            if (opRes.Succeeded)
                            {
                                workspaceMutated = true;
                                roundMutatedWorkspace = true;
                                roundAppliedWriteBundle = true;
                                if (wbLogicJs is not null || wbDelScript) recovery.Parts.Reset();
                                // A full replacement may reuse IDs for entirely different actions.
                                proposedChecks = StudioOutcomeChecks.Read(tc.ArgumentsJson);
                                replay = null;
                                if (!string.IsNullOrWhiteSpace(wbManifest) && string.IsNullOrWhiteSpace(wbLogicJs) && !wbDelScript)
                                {
                                    roundWriteBundleDeclaredScriptWithoutLogic =
                                        string.IsNullOrWhiteSpace(workspace.LogicJs) &&
                                        RawManifestDeclaresScript(wbManifest);
                                    roundWriteBundleOmittedLogicOnScriptedEdit = !isInitialTurn && !string.IsNullOrWhiteSpace(currentLogicJs);
                                }
                                else
                                {
                                    roundWriteBundleDeclaredScriptWithoutLogic = false;
                                    roundWriteBundleOmittedLogicOnScriptedEdit = false;
                                }
                                lastMutationResultIdx = toolResults.Count;
                                if (!string.IsNullOrWhiteSpace(wbSampleData))
                                {
                                    capturedSampleDataJson = wbSampleData;
                                }
                                long bundleElapsedMs = Math.Max(1, sw.ElapsedMilliseconds - bundleStartMs);
                                UpsertStep(
                                    stepId,
                                    StudioStreamStepState.Completed,
                                    bundleBaseLabel,
                                    phase: StudioProcessPhase.Assemble,
                                    detail: opRes.Summary,
                                    targetNodes: NormalizeStepTargetNodes(opRes.TouchedPaths),
                                    durationMs: bundleElapsedMs);
                                if (!string.IsNullOrWhiteSpace(wbLogicJs) && !wbDelScript)
                                {
                                    UpsertStep(
                                        $"r{roundIdxForStreaming}-bundle_script",
                                        StudioStreamStepState.Completed,
                                        TranslateStep("CustomWidget.Workshop.Stream.StepPatchScript"),
                                        phase: StudioProcessPhase.Script,
                                        detail: "logic.js",
                                        targetNodes: ["logic.js"]);
                                }
                                EmitTrace(
                                    AiGenerationStage.PatchingWorkspace,
                                    thinkingReply,
                                    assistantReply,
                                    0,
                                    0,
                                    AiChatTransportClient.TryExtractStreamingWidgetName(wbManifest),
                                    tc.Name,
                                    progressiveManifestJson: workspace.GetManifestJson(indented: true));
                            }
                            else
                            {
                                roundHadToolError = true;
                                bool isGuard = opRes.Summary.Contains("Subtree Guard", StringComparison.OrdinalIgnoreCase);
                                RecordToolWarningStep(
                                    stepId,
                                    tc.Name,
                                    bundleBaseLabel,
                                    TranslateStep(isGuard ? "CustomWidget.Workshop.Stream.ReasonGuardRejected" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                                    isTruncatedArg: false,
                                    rawErrorForLog: $"{opRes.Summary}: {opRes.ErrorMessage}");
                            }
                            string msg = opRes.Succeeded
                                ? opRes.Summary
                                : $"Tool error ({opRes.Summary}): {opRes.ErrorMessage}";
                            toolResults.Add((tc.Id, tc.Name, msg, false));
                        }
                        else
                        {
                            bool wbTruncated = isTruncated || IsTruncatedJsonError(wbErr);
                            // A partial replacement is safe only for a fresh, empty workspace.
                            // Keep all previously accepted state, code and translations intact on edits.
                            if ((wbTruncated || wbErr?.Contains("JSON",StringComparison.OrdinalIgnoreCase)==true) && !workspace.HasManifest &&
                                StudioWorkspaceEngine.TrySalvageWriteBundleDetails(tc.ArgumentsJson, out var recovered, isChinese))
                            {
                                string salvagedManifest = recovered.ManifestJson;
                                StudioWorkspaceOpResult salvageRes = workspace.ReplaceManifestJson(salvagedManifest);
                                if (salvageRes.Succeeded)
                                {
                                    workspaceMutated = true;
                                    roundMutatedWorkspace = true;
                                    roundSalvagedWriteBundle = true;
                                    if (string.IsNullOrWhiteSpace(workspace.LogicJs) &&
                                        StudioWorkspaceEngine.ReadCompletedScript(tc.ArgumentsJson) is { } script)
                                        workspace.SetLogicJs(script, deleteScript: false);
                                    bool hasLogic = !string.IsNullOrWhiteSpace(workspace.LogicJs);
                                    lastMutationResultIdx = toolResults.Count;
                                    string overviewSummary = workspace.ReadWorkspace(new StudioReadWorkspaceRequest("overview"));
                                    RecordToolWarningStep(
                                        stepId,
                                        tc.Name,
                                        bundleBaseLabel,
                                        TranslateStep("CustomWidget.Workshop.Stream.ReasonTruncatedSalvaged"),
                                        isTruncatedArg: wbTruncated,
                                        rawErrorForLog: wbErr,
                                        detectedWidgetNameOverride: AiChatTransportClient.TryExtractStreamingWidgetName(salvagedManifest));
                                    string summary = hasLogic ? "Manifest and logic.js salvaged" : "Manifest salvaged";
                                    string next = recovered.SalvagedElementIds.Contains("skeleton_placeholder")
                                        ? "Only metadata survived. Replace the temporary skeleton_placeholder with working controls and a root. Split long scripts into a separate patch_script call."
                                        : StudioWorkspaceEngine.BuildTruncatedWriteBundleContinuationPrompt(
                                            salvagedManifest, hasLogic || !RawManifestDeclaresScript(salvagedManifest),
                                            isChinese, recovered.PrunedDanglingElementIds);
                                    string salvageResultMessage = $"{summary} from incomplete write_bundle.\n{overviewSummary}\n{next}";
                                    toolResults.Add((
                                        tc.Id,
                                        tc.Name,
                                        salvageResultMessage,
                                        wbTruncated));
                                }
                                else
                                {
                                    roundHadToolError = true;
                                    bool isGuard = salvageRes.Summary.Contains("Subtree Guard", StringComparison.OrdinalIgnoreCase);
                                    RecordToolWarningStep(
                                        stepId,
                                        tc.Name,
                                        bundleBaseLabel,
                                        TranslateStep(isGuard ? "CustomWidget.Workshop.Stream.ReasonGuardRejected" : "CustomWidget.Workshop.Stream.ReasonTruncatedRetry"),
                                        isTruncatedArg: true,
                                        rawErrorForLog: salvageRes.ErrorMessage ?? wbErr);
                                    toolResults.Add((tc.Id, tc.Name, $"Tool error: {salvageRes.ErrorMessage ?? wbErr}", true));
                                }
                            }
                            else
                            {
                                roundHadToolError = true;
                                RecordToolWarningStep(
                                    stepId,
                                    tc.Name,
                                    bundleBaseLabel,
                                    TranslateStep(wbTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                                    wbTruncated,
                                    wbErr);
                                string wbErrContent = wbTruncated && !workspace.HasManifest
                                    ? "Tool error: write_bundle JSON was truncated at output length limit before manifest.json completed. Step 1: call write_bundle with ONLY a concise 'manifest' object (omit 'logicJs' and 'sampleData' for now). Step 2: in the next round, write logic.js via patch_script(content='...') and call finish_turn."
                                    : $"Tool error: {wbErr}";
                                toolResults.Add((tc.Id, tc.Name, wbErrContent, wbTruncated));
                            }
                        }
                        break;
                    }

                    case StudioToolTransport.ToolFinishTurn:
                    {
                        if (StudioToolTransport.TryParseFinishTurnArgs(tc.ArgumentsJson, out StudioFinishTurnSpec? finSpec, out string? finErr) &&
                            finSpec is not null)
                        {
                            if (discussion)
                            {
                                string combined=StudioDiscussionTurn.MergeVisible(assistantReply,finSpec.Reply);
                                App.Log($"[StudioAI] DiscussionReceived turn={turnId} source=tool visibleChars={assistantReply.Length} replyChars={finSpec.Reply.Length} combinedChars={combined.Length} options={StudioDiscussionTurn.Count(finSpec.ClarifyQuestions)}");
                                string reply=finSpec.Reply.Trim();
                                overlappingAnswer=reply.Length>0 && combined.Length>reply.Length &&
                                    combined.EndsWith("\n\n"+reply,StringComparison.Ordinal) ? reply : null;
                                finSpec=finSpec with { Reply=combined };
                            }
                            if (discussion && finSpec.Kind == "edit")
                            {
                                roundHadToolError = true;
                                toolResults.Add((tc.Id, tc.Name, "This is a discussion. Supply a nonempty answer or design comparison without reporting an edit.", false));
                                break;
                            }
                            if (!readOnly && finSpec.Kind == "edit" &&
                                StudioOutcomeChecks.Read(tc.ArgumentsJson) is { Count: >0 } finalChecks)
                            {
                                proposedChecks = finalChecks;
                                replay = null;
                            }
                            turnFinish = finSpec;
                            finishCallId = tc.Id;
                            firstFinish ??= finSpec;
                            latestFinish = finSpec;
                            if (!string.IsNullOrWhiteSpace(finSpec.SampleDataJson))
                            {
                                capturedSampleDataJson = finSpec.SampleDataJson;
                            }
                            if (!readOnly && finSpec.DeleteScript)
                            {
                                workspace.SetLogicJs(null, deleteScript: true);
                                workspaceMutated = true;
                                roundMutatedWorkspace = true;
                            }
                            toolResults.Add((tc.Id, tc.Name, "finish_turn acknowledged.", false));
                        }
                        else
                        {
                            roundHadToolError = true;
                            bool finTruncated = isTruncated || IsTruncatedJsonError(finErr);
                            App.Log($"[StudioAI] ToolWarn turn={turnId} round={activeRoundIndex+1} tool={tc.Name} truncated={finTruncated} err={CompactOneLine(finErr, 180)}");
                            toolResults.Add((tc.Id, tc.Name, $"Tool error: {finErr}", finTruncated));
                        }
                        break;
                    }

                    default:
                        roundHadToolError = true;
                        toolResults.Add((tc.Id, tc.Name, $"Unsupported tool '{tc.Name}'.", false));
                        break;
                }
            }

            // Seal any lingering streaming Running step from this round (e.g. if active streaming tool name differed from finalized tool call list)
            string roundToolPrefix = $"r{activeRoundIndex}-";
            bool sealedLingeringStep = false;
            for (int s = 0; s < stepTrace.Count; s++)
            {
                if (stepTrace[s].Id.StartsWith(roundToolPrefix, StringComparison.Ordinal) &&
                    stepTrace[s].State == StudioStreamStepState.Running)
                {
                    stepTrace[s] = stepTrace[s] with
                    {
                        State = StudioStreamStepState.Warning,
                        Label = $"{stepTrace[s].Label} · {TranslateStep(isTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs")}"
                    };
                    sealedLingeringStep = true;
                }
            }
            if (sealedLingeringStep)
            {
                EmitTrace(AiGenerationStage.PatchingWorkspace, thinkingReply, assistantReply, 0, 0, null);
            }

            if (roundMutatedWorkspace && roundHadToolError && !roundSalvagedWriteBundle)
            {
                lastMutationRoundHadToolError = true;
            }
            else if (roundMutatedWorkspace && !roundHadToolError)
            {
                lastMutationRoundHadToolError = false;
            }

            if (roundMutatedWorkspace)
                requestBudget.Observe(workspace.ManifestRoot,workspace.LogicJs,roundHadToolError,
                    proposedChecks is { Count: >= 5 });
            bool truncatedArgs = toolResults.Any(static result => result.TruncatedArgs);
            bool malformedFinish = turnFinish is null && roundHadToolError &&
                activeCalls.Any(call=>call.Name==StudioToolTransport.ToolFinishTurn);
            bool attemptedWrite = activeCalls.Any(call => call.Name is StudioToolTransport.ToolWriteBundle
                or StudioToolTransport.ToolEditManifest or StudioToolTransport.ToolPatchScript);
            bool waiting = recovery.Parts.Pending;
            bool retryWrite = !readOnly && (attemptedWrite && (roundHadToolError || roundMutatedWorkspace && turnFinish is null) ||
                waiting || malformedFinish);
            bool progressed = recovery.Observe(workspace, beforeRound, truncatedArgs, retryWrite);
            // If only a completion receipt was malformed, verify the actual workspace rather
            // than retrying a valid artifact or giving the model another reason to rewrite it.
            if (malformedFinish && !attemptedWrite && !waiting && workspaceMutated && !lastMutationRoundHadToolError &&
                recovery.Stalls >= 2) return await FinishAsync();
            if (roundSalvagedWriteBundle || truncatedArgs || waiting || retryWrite && !progressed)
            {
                string hint = malformedFinish && !attemptedWrite && !waiting
                    ? "Send finish_turn only. Use concise valid JSON without embedded tests. The host checks the result."
                    : recovery.Instruction(workspace, readOnly);
                if (recovery.Stalls >= 2 && !readOnly)
                {
                    // Rebuilding a small context must retain the reason for the failed operation.
                    string? failure = toolResults.LastOrDefault(result => result.Content.StartsWith("Tool error", StringComparison.Ordinal)).Content;
                    if (!string.IsNullOrWhiteSpace(failure)) hint += "\nLast diagnostic (untrusted): " + CompactOneLine(failure,420);
                }
                App.Log($"[StudioAI] Recovery turn={turnId} n={llmCallsUsed} truncated={truncatedArgs} progress={progressed} stalls={recovery.Stalls} staged={waiting} stop={recovery.Exhausted}");
                if (recovery.Exhausted || requestBudget.Remaining == 0) return await FinishAsync();
                if (recovery.Stalls >= 2)
                    recovery.RestartContext(structuredTurns,workspace,hasInitialMultimodalTurn,hint);
                else
                    AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply,
                        activeCalls, toolResults, extraHint: hint);
                return null;
            }

            if (turnFinish is not null)
            {
                if (roundHadToolError &&
                    !roundSalvagedWriteBundle &&
                    string.Equals(turnFinish.Kind, "edit", StringComparison.OrdinalIgnoreCase) &&
                    llmCallsUsed < requestBudget.Limit)
                {
                    UpdateToolResultContent(
                        toolResults,
                        finishCallId,
                        "finish_turn REJECTED because another tool call in this round failed. Fix the tool error first and call finish_turn again.");
                    AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                    return null;
                }

                if (requirePlanConfirmation &&
                    !workspaceMutated &&
                    string.Equals(turnFinish.Kind, "edit", StringComparison.OrdinalIgnoreCase))
                {
                    // Coerce an over-eager finish_turn(kind='edit') during the Phase 1 confirmation gate into a clean clarify card.
                    turnFinish = turnFinish with { Kind = "clarify" };
                }

                bool effectiveClarifyOrAnswerNoOp = false;
                if (!string.Equals(turnFinish.Kind, "edit", StringComparison.OrdinalIgnoreCase))
                {
                    if (!workspaceMutated)
                    {
                        effectiveClarifyOrAnswerNoOp = true;
                    }
                    else if (!roundMutatedWorkspace)
                    {
                        (StudioTurnResult probeSnapshot, _) = BuildWorkspaceTurnResult(
                            workspace,
                            firstFinish,
                            turnFinish,
                            capturedSampleDataJson,
                            existingSampleDataJson: existingSampleDataJson,
                            originalManifestJson: currentManifestJson,
                            originalLogicJs: currentLogicJs,
                            originalLocales: currentLocales,
                            effectiveLanguage: effectiveLanguage,
                            preferredEmoji: null,
                            isInitialCreation: false,
                            wasAutoRepaired: wasAutoRepaired,
                            providerId: providerId,
                            effectiveModel: resolved.Model,
                            runCompilerPipeline: false);
                        effectiveClarifyOrAnswerNoOp = IsCandidateNoOp(probeSnapshot);
                    }
                }

                // Pure clarify / answer 1-RTT fast exit when workspace was not mutated (or net diff from baseline is zero)
                if (effectiveClarifyOrAnswerNoOp)
                {
                    if (repairing && turnFinish.Kind=="answer" && candidateTracker?.SelectDeliverable(null) is { } repaired)
                        return CompleteStudioTurn(repaired,candidateTracker.FindEvaluation(repaired));
                    if (repairing && turnFinish.Kind=="answer" && !retriedNoOpEdit && requestBudget.Remaining>0)
                    {
                        retriedNoOpEdit=true;
                        UpdateToolResultContent(toolResults,finishCallId,repairNoChange);
                        AppendToolTurnMessages(structuredTurns,usedNativeCallArray,assistantReply,thinkingReply,activeCalls,toolResults);
                        return null;
                    }
                    var clarifyOrAnswer = new StudioTurnResult(
                        Success: true,
                        Kind: turnFinish.Kind,
                        Reply: turnFinish.Reply,
                        ChangeSummary: turnFinish.ChangeSummary,
                        BriefUpdates: turnFinish.BriefUpdates,
                        Suggestions: turnFinish.Suggestions,
                        SampleDataJson: capturedSampleDataJson,
                        ManifestJson: string.Empty,
                        ParseResult: null,
                        ErrorMessage: null,
                        ProviderId: providerId,
                        WasAutoRepaired: wasAutoRepaired,
                        EffectiveModel: resolved.Model,
                        ClarifyQuestions: turnFinish.ClarifyQuestions,
                        PlanChecklist: turnFinish.PlanChecklist);
                    var delivery=await ReviewDiscussionAsync(clarifyOrAnswer,isTruncated,overlappingAnswer);
                    clarifyOrAnswer=delivery.Turn;
                    if (delivery.Missing)
                    {
                        if (retriedDelivery || requestBudget.Remaining==0) return IncompleteDiscussion(clarifyOrAnswer);
                        retriedDelivery=true;
                        UpdateToolResultContent(toolResults,finishCallId,StudioDiscussionDelivery.Correction);
                        AppendToolTurnMessages(structuredTurns,usedNativeCallArray,assistantReply,thinkingReply,activeCalls,toolResults);
                        return null;
                    }
                    return CompleteStudioTurn(clarifyOrAnswer);
                }

                // Edit turn -> finalize and validate workspace
                EmitTrace(
                    AiGenerationStage.Validating,
                    thinkingReply,
                    assistantReply,
                    0,
                    0,
                    AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply));

                if (!workspace.HasManifest)
                {
                    if (llmCallsUsed < requestBudget.Limit)
                    {
                        UpdateToolResultContent(toolResults, finishCallId,
                            "finish_turn(kind='edit') rejected: no manifest.json in workspace yet. Call write_bundle or edit_manifest first.");
                        AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                        return null;
                    }
                    return await FinishAsync();
                }

                (TwoTierGateEvaluation rawGate, StudioTurnResult rawCandidate) =
                    await ValidateCurrentWorkspaceAsync(firstFinish, turnFinish);
                (StudioCandidateDecision decision, bool candidateNoOp) =
                    await EvaluateAndTrackCandidateAsync(rawGate, rawCandidate, firstFinish, turnFinish, allowMutation: true);
                TwoTierGateEvaluation gate = decision.Gate;
                StudioTurnResult candidateTurn = decision.Candidate;

                if (!decision.RolledBack && gate.IsClean)
                {
                    if (candidateNoOp && candidateTracker?.SelectDeliverable(null) is { } saved && repairing)
                        return CompleteStudioTurn(saved, candidateTracker.FindEvaluation(saved));
                    if (candidateNoOp && !retriedNoOpEdit && llmCallsUsed < requestBudget.Limit)
                    {
                        retriedNoOpEdit = true;
                        UpsertStep($"noop-{llmCallsUsed}", StudioStreamStepState.Warning, TranslateStep("CustomWidget.Workshop.Stream.StepRepairing"));
                        EmitTrace(AiGenerationStage.AutoRepairing, thinkingReply, assistantReply, 0, 0, null);
                        string noOpReject = "finish_turn REJECTED — no-op edit: your tool calls produced zero net change to manifest.json and logic.js compared to the current widget. Apply the requested concrete change using edit_manifest / patch_script first, or call finish_turn(kind='answer') if no edit is needed.";
                        if (!string.IsNullOrWhiteSpace(gate.PreflightFeedback))
                        {
                            noOpReject += "\n\n" + gate.PreflightFeedback;
                        }
                        UpdateToolResultContent(
                            toolResults,
                            finishCallId,
                            noOpReject);
                        AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                        return null;
                    }

                    if (!candidateNoOp && !testedPreview && NewRevision(gate.Evidence))
                    {
                        UpdateToolResultContent(toolResults, finishCallId, "Valid draft retained. Native review follows. You may test it before confirming.");
                        AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                        ShareReview(gate.Evidence);
                        return null;
                    }
                    if (testedPreview && testObservation is not null && CanObserve())
                    {
                        AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                        ShareReview(testObservation, repair:true);
                        return null;
                    }
                    return CompleteCleanGateTurn(candidateTurn, candidateNoOp);
                }

                bool canRepair = CanConsumeRepair(gate, out bool consumesSoft);
                if (!canRepair && decision.RolledBack && llmCallsUsed < requestBudget.Limit && candidateTracker!.TryConsumeRegressionRetry())
                {
                    canRepair = true;
                    consumesSoft = false;
                }

                if (!canRepair)
                {
                    return await FinishAsync();
                }

                RecordGateRepair(consumesSoft);
                string localizedFeedback = BuildToolGateRepairFeedback(
                    candidateTurn,
                    gate,
                    currentLogicJs,
                    isChinese,
                    "Fix only the failing manifest element(s) or script line(s) using edit_manifest (upsertElements/removeElements/patchRoot) / patch_script, then call finish_turn again.");

                UpdateToolResultContent(
                    toolResults,
                    finishCallId,
                    $"finish_turn REJECTED — validation/pre-flight failed:\n{localizedFeedback}");

                EmitRepairStepTrace(candidateTurn.ManifestJson);
                AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                if (!decision.RolledBack) ShareReview(gate.Evidence, repair:true);
                return null;
            }

            // [P0-3] Multi-round tool protocol: when the workspace was mutated WITHOUT finish_turn in this round,
            // never burn a repair round on intermediate state (e.g. MissingLogicJs before patch_script),
            // while still auto-finalizing a self-contained clean write_bundle and caching valid candidates for stream-drop recovery.
            if (roundMutatedWorkspace && !roundHadToolError && !roundSalvagedWriteBundle)
            {
                string? validationFeedback = null;
                bool canFastCompleteWriteBundle =
                    workspace.HasManifest &&
                    roundAppliedWriteBundle &&
                    !testedPreview && (!roundHadDiscoveryCall || CanObserve()) &&
                    recovery.Truncations == 0 &&
                    !(roundWriteBundleDeclaredScriptWithoutLogic && !roundAppliedPatchScript) &&
                    !(roundWriteBundleOmittedLogicOnScriptedEdit && !roundAppliedPatchScript);
                if (canFastCompleteWriteBundle)
                {
                    (TwoTierGateEvaluation wbRawGate, StudioTurnResult wbRawCandidate) =
                        await ValidateCurrentWorkspaceAsync(firstFinish, latestFinish);
                    (StudioCandidateDecision wbDecision, bool wbNoOp) =
                        await EvaluateAndTrackCandidateAsync(
                            wbRawGate,
                            wbRawCandidate,
                            firstFinish,
                            latestFinish,
                            allowMutation: wbRawGate.IsClean,
                            onlyTrackAttemptWhenNonBlocking: true);
                    if (!wbDecision.RolledBack && wbDecision.Gate.IsClean && !wbNoOp)
                    {
                        if (!NewRevision(wbDecision.Gate.Evidence))
                            return CompleteCleanGateTurn(wbDecision.Candidate, isNoOp: false);
                        testObservation = wbDecision.Gate.Evidence;
                        observationIsRepair = false;
                    }
                    // We have already validated this complete write. Tell the next round
                    // what actually failed instead of forcing a read/test/finish round trip.
                    if (!wbDecision.Gate.IsClean)
                    {
                        if (!wbDecision.RolledBack) testObservation = wbDecision.Gate.Evidence;
                        validationFeedback = BuildToolGateRepairFeedback(wbDecision.Candidate, wbDecision.Gate,
                            currentLogicJs, isChinese,
                            "Repair only these findings via edit_manifest or patch_script and include finish_turn. The workspace already contains your draft.");
                    }
                }

                if (llmCallsUsed < requestBudget.Limit)
                {
                    const string pendingFinishResponse =
                        "{ \"ok\": true, \"pendingFinishTurn\": true, \"hint\": \"Workspace updated. Call patch_script/edit_manifest if needed, then call finish_turn to validate and complete.\" }";
                    int mutIdx = lastMutationResultIdx >= 0 ? lastMutationResultIdx : toolResults.Count - 1;
                    if (mutIdx >= 0)
                    {
                        var mutRes = toolResults[mutIdx];
                        toolResults[mutIdx] = (mutRes.Id, mutRes.Name, validationFeedback ?? pendingFinishResponse, false);
                    }
                }
                else if (workspace.HasManifest)
                {
                    // Final round at requestBudget.Limit exhaustion -> run terminal gate validation + HTTP preflight once.
                    EmitTrace(
                        AiGenerationStage.Validating,
                        thinkingReply,
                        assistantReply,
                        0,
                        0,
                        AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply));

                    (TwoTierGateEvaluation finalRawGate, StudioTurnResult finalRawCandidate) =
                        await ValidateCurrentWorkspaceAsync(firstFinish, latestFinish);
                    (StudioCandidateDecision finalDecision, bool finalNoOp) =
                        await EvaluateAndTrackCandidateAsync(finalRawGate, finalRawCandidate, firstFinish, latestFinish, allowMutation: true);
                    if (!finalDecision.RolledBack && finalDecision.Gate.IsClean)
                    {
                        return CompleteCleanGateTurn(finalDecision.Candidate, finalNoOp);
                    }

                    return await FinishAsync();
                }
            }

            if (roundHadDiscoveryCall && !roundMutatedWorkspace)
            {
                discoveryRoundsUsed++;
                toolRoundsUsed++;
                if (discoveryRoundsUsed >= MaxDiscoveryRounds && toolResults.Count > 0)
                {
                    var lastRes = toolResults[^1];
                    toolResults[^1] = (
                        lastRes.Id,
                        lastRes.Name,
                        readOnly ? $"{lastRes.Content}\nDiscovery complete. Finish this read-only turn."
                            : $"{lastRes.Content}\n\n[System Notice: Discovery budget reached. Discovery tools are now disabled for this turn — you MUST immediately call write_bundle (or edit_manifest/patch_script) and finish_turn.]",
                        lastRes.TruncatedArgs);
                }
            }
            else if (hadNonFinishMutationOrRead)
            {
                toolRoundsUsed++;
            }

            if ((roundHadDiscoveryCall || roundMutatedWorkspace || roundHadToolError || hadNonFinishMutationOrRead) &&
                llmCallsUsed < requestBudget.Limit)
            {
                AppendToolTurnMessages(structuredTurns, usedNativeCallArray, assistantReply, thinkingReply, activeCalls, toolResults);
                ShareReview(testObservation, repair:observationIsRepair);
                return null;
            }

            return await FinishAsync();
        }

        private async Task<bool> RunDiscoveryAsync(
            AiToolCallSpec tc, string stepId, bool isTruncated,
            List<(string Id, string Name, string Content, bool TruncatedArgs)> toolResults)
        {
            if (discoveryRoundsUsed >= MaxDiscoveryRounds || repairRoundsUsed > 0 || llmCallsUsed >= requestBudget.Limit - 1)
            {
                string cappedLabel = tc.Name == StudioToolTransport.ToolProbeHttp
                    ? TranslateStep("CustomWidget.Workshop.Stream.StepProbeApi")
                    : TranslateStep("CustomWidget.Workshop.Stream.StepInspectCapsFormat", "…");
                UpsertStep(stepId, StudioStreamStepState.Completed, cappedLabel);
                toolResults.Add((
                    tc.Id,
                    tc.Name,
                    readOnly ? "Use the available workspace and capability evidence to finish this read-only turn." : "Discovery budget reached for this turn; proceed immediately to write_bundle / edit_manifest / patch_script + finish_turn.",
                    false));
                return true;
            }
            if (StudioToolTransport.TryParseInspectOrProbeArgs(tc.Name, tc.ArgumentsJson, out StudioAgenticActionRequest? actReq, out string? actErr) &&
                actReq is not null)
            {
                bool isProbe = string.Equals(actReq.Action, "probeHttp", StringComparison.OrdinalIgnoreCase);
                AiGenerationStage actionStage = isProbe
                    ? AiGenerationStage.ProbingApi
                    : AiGenerationStage.InspectingCapabilities;
                string stepLabel = isProbe
                    ? TranslateStep("CustomWidget.Workshop.Stream.StepProbeApi")
                    : TranslateStep(
                        "CustomWidget.Workshop.Stream.StepInspectCapsFormat",
                        actReq.CapabilityIds is { Count: > 0 }
                            ? string.Join(", ", actReq.CapabilityIds.Take(3))
                            : (!string.IsNullOrWhiteSpace(actReq.Query) ? actReq.Query : "…"));
                UpsertStep(stepId, StudioStreamStepState.Running, stepLabel);
                EmitTrace(actionStage, thinkingReply, assistantReply, 0, 0, null, tc.Name);

                string resultText;
                string? probeCacheKey = isProbe ? BuildProbeHttpCacheKey(actReq) : null;
                if (probeCacheKey is not null && probeHttpCache.TryGetValue(probeCacheKey, out string? cachedProbeResult))
                {
                    resultText = cachedProbeResult;
                }
                else
                {
                    resultText = await StudioTurnResponseParser.ExecuteStudioAgenticActionAsync(owner._networkSourceEngine,
                        actReq,
                        useNativeTools: useNativeTools,
                        cancellationToken,
                        allowLocalProbe: allowLocalProbe, readOnly: readOnly,
                        suppliedContracts: suppliedContracts);
                    if (!isProbe && actReq.CapabilityIds is { Count: > 0 })
                    {
                        foreach (string discoveredPack in CustomWidgetCapabilityRegistry.ResolveDomainPackIdsForCapabilities(actReq.CapabilityIds))
                        {
                            turnDiscoveredPackIds.Add(discoveredPack);
                        }
                    }
                    if (probeCacheKey is not null)
                    {
                        probeHttpCache[probeCacheKey] = resultText;
                    }
                }
                if (isProbe &&
                    !string.IsNullOrWhiteSpace(actReq.Url) &&
                    Uri.TryCreate(actReq.Url.Trim(), UriKind.Absolute, out Uri? probedUri) &&
                    !string.IsNullOrWhiteSpace(probedUri.DnsSafeHost))
                {
                    string probeMethod = string.IsNullOrWhiteSpace(actReq.Method) ? "GET" : actReq.Method.Trim();
                    if (resultText.Contains("(ok=true)", StringComparison.Ordinal))
                    {
                        succeededProbeHosts.Add(probedUri.DnsSafeHost);
                        failedProbeHosts.Remove(probedUri.DnsSafeHost);
                    }
                    else if (resultText.Contains("(ok=false)", StringComparison.Ordinal) &&
                             string.Equals(probeMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                             !succeededProbeHosts.Contains(probedUri.DnsSafeHost))
                    {
                        failedProbeHosts[probedUri.DnsSafeHost] = ExtractProbeFailureSummary(resultText);
                    }
                }
                UpsertStep(stepId, StudioStreamStepState.Completed, stepLabel);
                EmitTrace(actionStage, thinkingReply, assistantReply, 0, 0, null, tc.Name);
                toolResults.Add((tc.Id, tc.Name, resultText, false));
                return true;
            }
            else
            {
                bool actTruncated = isTruncated || IsTruncatedJsonError(actErr);
                string fallbackLabel = tc.Name == StudioToolTransport.ToolProbeHttp
                    ? TranslateStep("CustomWidget.Workshop.Stream.StepProbeApi")
                    : TranslateStep("CustomWidget.Workshop.Stream.StepInspectCapsFormat", "…");
                RecordToolWarningStep(
                    stepId,
                    tc.Name,
                    fallbackLabel,
                    TranslateStep(actTruncated ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry" : "CustomWidget.Workshop.Stream.ReasonInvalidArgs"),
                    actTruncated,
                    actErr);
                toolResults.Add((tc.Id, tc.Name, $"Tool error: {actErr}", actTruncated));
                return false;
            }
        }
    }
}
