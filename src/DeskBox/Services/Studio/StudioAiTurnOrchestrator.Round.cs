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
        // A null result schedules another request within the same turn budget.
        private async Task<StudioTurnResult?> RunRoundAsync()
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (candidateTracker?.SelectDeliverable(null) is not null || lastAttemptTurn is not null)
                {
                    return await FinishAsync();
                }

                return CompleteStudioTurn(
                    new StudioTurnResult(
                        Success: false,
                        Kind: "edit",
                        Reply: string.Empty,
                        ChangeSummary: string.Empty,
                        BriefUpdates: null,
                        Suggestions: [],
                        SampleDataJson: null,
                        ManifestJson: string.Empty,
                        ParseResult: null,
                        ErrorMessage: Localized.T("CustomWidget.AiApi.Error.GenerationCancelled"),
                        ProviderId: providerId,
                        EffectiveModel: resolved.Model));
            }

            string activeSystemPrompt = useNativeTools ? GetNativeSystemPrompt() : GetBlockSystemPrompt();
            if (!readOnly && recovery.Parts.Pending)
                activeSystemPrompt += "\n" + recovery.Instruction(workspace, false);
            if (!readOnly && requestBudget.Trials.UseHostTrial)
                activeSystemPrompt += "\nRepeated trial error. The host will run its own preview. Stop submitting test sequences. Apply only a concrete correction or finish now. Report unresolved outcomes.";
            if (workspaceMutated && requestBudget.Remaining<=2)
                activeSystemPrompt += "\nOnly "+requestBudget.Remaining+" provider request(s) left. Use the available evidence to make the smallest necessary correction and finish. Avoid another discovery loop. Do not change the expected result solely to make a test pass.";
            bool allowDiscoveryTools = discoveryRoundsUsed < MaxDiscoveryRounds &&
                                       repairRoundsUsed == 0 &&
                                       llmCallsUsed < requestBudget.Limit - 1;
            int roundIdxForStreaming = llmCallsUsed;
            activeRoundIndex = roundIdxForStreaming;
            latestLiveThoughtTitle = null;
            long roundStartElapsedMs = sw.ElapsedMilliseconds;
            long? roundThinkingElapsedMs = null;

            StudioProcessPhase ResolveRoundThinkPhase(string? activeToolName, IReadOnlyList<AiToolCallSpec>? completedCalls = null)
            {
                if (readOnly)
                {
                    return StudioProcessPhase.Understand;
                }

                if (completedCalls is { Count: > 0 })
                {
                    if (completedCalls.Any(static c => c.Name is StudioToolTransport.ToolWriteBundle or StudioToolTransport.ToolEditManifest))
                    {
                        return StudioProcessPhase.Assemble;
                    }

                    if (completedCalls.Any(static c => c.Name == StudioToolTransport.ToolPatchScript))
                    {
                        return StudioProcessPhase.Script;
                    }

                    return repairRoundsUsed > 0 ? StudioProcessPhase.Validate : StudioProcessPhase.Understand;
                }

                if (activeToolName is StudioToolTransport.ToolWriteBundle or StudioToolTransport.ToolEditManifest)
                {
                    return StudioProcessPhase.Assemble;
                }

                if (activeToolName == StudioToolTransport.ToolPatchScript)
                {
                    return StudioProcessPhase.Script;
                }

                return repairRoundsUsed > 0 ? StudioProcessPhase.Validate : StudioProcessPhase.Understand;
            }

            void CommitRoundThinkingStep(
                int roundIdx,
                string? explicitTitle,
                string? rawThinking,
                StudioProcessPhase thinkPhase,
                long durationMs)
            {
                if (string.IsNullOrWhiteSpace(explicitTitle) && string.IsNullOrWhiteSpace(rawThinking))
                {
                    return;
                }

                string resolvedThoughtTitle = StudioProcessTracePlanner.ResolveThoughtTitle(
                    explicitTitle,
                    rawThinking,
                    thinkPhase,
                    isChinese,
                    k => TranslateStep(k));
                string? boundedThinkDetail = string.IsNullOrWhiteSpace(rawThinking)
                    ? null
                    : (rawThinking.Length > 4000 ? "…\n" + rawThinking[^4000..] : rawThinking);
                InsertStepBeforePrefix(
                    $"r{roundIdx}-",
                    new StudioStreamStepItem(
                        $"r{roundIdx}-think",
                        StudioStreamStepState.Completed,
                        resolvedThoughtTitle,
                        Phase: thinkPhase,
                        Kind: StudioProcessStepKind.Thinking,
                        Detail: boundedThinkDetail,
                        DurationMs: durationMs));
            }

            Action<AiGenerationStreamProgress>? roundProgress = onProgress is null
                ? null
                : raw =>
                {
                    if (raw.Stage != AiGenerationStage.Connecting)
                    {
                        UpsertStep("connect", StudioStreamStepState.Completed, TranslateStep("CustomWidget.Workshop.Stream.StepConnect"));
                    }

                    if (!string.IsNullOrWhiteSpace(raw.LiveThoughtTitle))
                    {
                        latestLiveThoughtTitle = raw.LiveThoughtTitle;
                    }

                    if (raw.Stage != AiGenerationStage.Thinking &&
                        (!string.IsNullOrWhiteSpace(raw.ThinkingText) || !string.IsNullOrWhiteSpace(latestLiveThoughtTitle)))
                    {
                        roundThinkingElapsedMs ??= Math.Max(0, sw.ElapsedMilliseconds - roundStartElapsedMs);
                        CommitRoundThinkingStep(
                            roundIdxForStreaming,
                            latestLiveThoughtTitle,
                            raw.ThinkingText,
                            ResolveRoundThinkPhase(raw.ActiveToolName),
                            roundThinkingElapsedMs.Value);
                    }

                    if (!string.IsNullOrWhiteSpace(raw.ActiveToolName))
                    {
                        string? streamingStepId = null;
                        string? streamingStepLabel = null;
                        StudioProcessPhase streamingPhase = StudioProcessPhase.Understand;
                        switch (raw.ActiveToolName)
                        {
                            case StudioToolTransport.ToolReadWorkspace:
                                streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolReadWorkspace}";
                                streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepReadWorkspace");
                                streamingPhase = StudioProcessPhase.Understand;
                                break;
                            case StudioToolTransport.ToolInspectCapabilities:
                                streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolInspectCapabilities}";
                                streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepInspectCapsFormat", "…");
                                streamingPhase = StudioProcessPhase.Understand;
                                break;
                            case StudioToolTransport.ToolProbeHttp:
                                streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolProbeHttp}";
                                streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepProbeApi");
                                streamingPhase = StudioProcessPhase.Understand;
                                break;
                            case StudioToolTransport.ToolWriteBundle:
                                if (!readOnly)
                                {
                                    streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolWriteBundle}";
                                    streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepWriteBundle");
                                    streamingPhase = StudioProcessPhase.Assemble;
                                }
                                break;
                            case StudioToolTransport.ToolEditManifest:
                                if (!readOnly)
                                {
                                    streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolEditManifest}";
                                    streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepPatchManifestStreaming");
                                    streamingPhase = StudioProcessPhase.Assemble;
                                }
                                break;
                            case StudioToolTransport.ToolPatchScript:
                                if (!readOnly)
                                {
                                    streamingStepId = $"r{roundIdxForStreaming}-{StudioToolTransport.ToolPatchScript}";
                                    streamingStepLabel = TranslateStep("CustomWidget.Workshop.Stream.StepPatchScript");
                                    streamingPhase = StudioProcessPhase.Script;
                                }
                                break;
                        }

                        if (streamingStepId is not null && streamingStepLabel is not null)
                        {
                            UpsertStep(streamingStepId, StudioStreamStepState.Running, streamingStepLabel, phase: streamingPhase);
                        }
                    }

                    bool isStreamingThinking = raw.Stage == AiGenerationStage.Thinking;
                    EmitTrace(
                        raw.Stage,
                        isStreamingThinking ? raw.ThinkingText : string.Empty,
                        raw.ContentText,
                        raw.ReasoningChars,
                        raw.ContentChars,
                        raw.DetectedWidgetName,
                        raw.ActiveToolName,
                        raw.StreamingHint,
                        roundThinkingTokens: raw.ThinkingTokens,
                        roundContentTokens: raw.ContentTokens,
                        roundOutputTokens: raw.TotalOutputTokens,
                        liveThoughtTitle: isStreamingThinking ? raw.LiveThoughtTitle : null,
                        replyPreview: discussion ? raw.ReplyPreview : null);
                };

            ResolvedAiInvocation roundResolved = StudioTurnStageRouter.ResolveRoundInvocation(
                resolved,
                structuredTurns.Count,
                workspaceMutated,
                isRepairRound: repairRoundsUsed > 0,
                synthesisThinkingConsumed,
                owner._aiService.IsThinkingParamsUnsupportedRoute(resolved),
                owner._aiService.CredentialStore.Get(resolved.Preset.Id)?.FetchedModels,
                out bool allowRoundSynthesisThinking);
            IReadOnlyList<AiChatTurnMessage> compactedTurns =
                StudioContextCompactor.CompactSupersededStructuredTurns(
                    structuredTurns,
                    compactAllWriteBundles: false);


            string wireUserPrompt = hasInitialMultimodalTurn ? string.Empty : userPrompt;
            string? compactRoundPrompt = null;
            string CompactPromptForRound()
            {
                if (compactRoundPrompt is not null) return compactRoundPrompt;
                compactRoundPrompt = buildCompactUserPrompt();
                if (workspaceMutated && workspace.HasManifest)
                {
                    string outline = StudioWorkspaceEngine.BuildCompactViewOutline(workspace.GetManifestJson(indented: false), maxLines: 14);
                    compactRoundPrompt += "\nCurrent workspace after tool edits:\n" + outline;
                }
                return compactRoundPrompt;
            }
            // An open local creation starts with the actual artifact. Keep the broad contract on
            // repairs, references, user pins, integrations and every edit of an existing workspace.
            var roundScope = llmCallsUsed == 0 && scope == StudioToolScope.LocalAuthoring &&
                !workspace.HasManifest && string.IsNullOrWhiteSpace(currentManifestJson)
                ? StudioToolScope.FirstDraft : scope;
            if (discussion && (retriedDelivery || !allowDiscoveryTools || llmCallsUsed >= 2))
            {
                roundScope = StudioToolScope.FinishDiscussion;
                activeSystemPrompt += "\nUse the evidence already available to finish the conversation now. No more tool lookups.";
            }
            if (!readOnly && requestBudget.Trials.UseHostTrial && roundScope is StudioToolScope.Full or StudioToolScope.LocalAuthoring)
                roundScope = StudioToolScope.HostReview;
            int fixedChars = activeSystemPrompt.Length +
                             (useNativeTools ? StudioToolTransport.GetToolsByteCount(readOnly, roundScope) : 0) +
                             (tier2PrefixMessages is null ? 0 : EstimateStructuredTurnsChars(tier2PrefixMessages));
            int estimatedChars = fixedChars + wireUserPrompt.Length + EstimateStructuredTurnsChars(compactedTurns);
            int? knownLimit = owner._aiService.GetKnownContextTokens(roundResolved);
            activeBudget = AiContextBudgetResolver.Resolve(roundResolved, knownLimit, estimatedChars);
            if (AiContextBudgetResolver.NeedsProactiveCompaction(activeBudget, estimatedChars))
            {
                string compactPrompt = CompactPromptForRound();
                compactedTurns = StudioContextCompactor.CompactSupersededStructuredTurns(
                    structuredTurns, compactAllWriteBundles: true, forceCompactLatestForOverflow: true);
                if (hasInitialMultimodalTurn)
                    compactedTurns = StudioContextCompactor.ReplaceImagePrompt(compactedTurns, compactPrompt);
                else
                    wireUserPrompt = compactPrompt;
                int exchangeBudget = Math.Max(0, (activeBudget.EffectiveContextTokens - 1200 -
                    Math.Min(activeBudget.MaxStudioOutputTokens, 4096) - 512) * 3 - fixedChars - wireUserPrompt.Length);
                compactedTurns = StudioContextCompactor.FitRecentToolExchanges(compactedTurns, exchangeBudget);
                estimatedChars = fixedChars + wireUserPrompt.Length + EstimateStructuredTurnsChars(compactedTurns);
                activeBudget = AiContextBudgetResolver.Resolve(roundResolved, knownLimit, estimatedChars, forceCompact: true);
            }
            owner.OnRoundStructuredTurnsInspection?.Invoke(llmCallsUsed, compactedTurns);

            roundStartElapsedMs = sw.ElapsedMilliseconds;
            StudioStreamRoundOutcome round = await AiChatTransportClient.SendStudioStreamingRoundAsync(owner._aiService,
                roundResolved,
                activeSystemPrompt,
                GetBlockSystemPrompt(),
                wireUserPrompt,
                compactedTurns,
                includeStudioTools: useNativeTools,
                isRepairRound: repairRoundsUsed > 0,
                sw,
                roundProgress,
                cancellationToken,
                studioMaxTokensOverride: activeBudget.MaxStudioOutputTokens,
                compactUserPromptFactory: CompactPromptForRound,
                allowAutoSynthesisThinking: allowRoundSynthesisThinking,
                prefixMessages: tier2PrefixMessages,
                readOnlyStudioTools: readOnly,
                requestBudget: requestBudget, toolScope: roundScope);
            llmCallsUsed++;
            string stop = round.FinishReason is "length" or "stop" or "tool_calls" or "content_filter" ? round.FinishReason : "other";
            App.Log($"[StudioAI] Request turn={turnId} n={llmCallsUsed} limit={activeBudget.MaxStudioOutputTokens} elapsedMs={sw.ElapsedMilliseconds-roundStartElapsedMs} success={round.Success} stop={stop} prompt={round.PromptTokens} cached={round.CachedPromptTokens} output={round.CompletionTokens} tools={round.ToolCalls.Count} imageRejected={round.ImageRejected}");
            UpsertStep("connect", StudioStreamStepState.Completed, TranslateStep("CustomWidget.Workshop.Stream.StepConnect"));
            completedReasoningChars += round.ThinkingText.Length;
            int roundUiChars = round.VisibleContent.Length;
            int roundToolArgTokens = 0;
            for (int t = 0; t < round.ToolCalls.Count; t++)
            {
                roundUiChars += round.ToolCalls[t].ArgumentsJson.Length;
                roundToolArgTokens += StreamingTurnAccumulator.EstimateTokenCount(round.ToolCalls[t].ArgumentsJson);
            }
            completedContentChars += roundUiChars;

            int roundEstThinkTokens = StreamingTurnAccumulator.EstimateTokenCount(round.ThinkingText);
            if (allowRoundSynthesisThinking || roundEstThinkTokens >= 600)
            {
                synthesisThinkingConsumed = true;
            }
            int roundEstContentTokens = StreamingTurnAccumulator.EstimateTokenCount(round.VisibleContent) + roundToolArgTokens;
            int roundEstSum = roundEstThinkTokens + roundEstContentTokens;
            if (round.CompletionTokens > 0)
            {
                completedOutputTokens += round.CompletionTokens;
                if (roundEstSum > 0)
                {
                    int scaledThink = (int)Math.Round((double)round.CompletionTokens * roundEstThinkTokens / roundEstSum);
                    completedThinkingTokens += scaledThink;
                    completedContentTokens += Math.Max(0, round.CompletionTokens - scaledThink);
                }
                else
                {
                    completedContentTokens += round.CompletionTokens;
                }
            }
            else
            {
                completedThinkingTokens += roundEstThinkTokens;
                completedContentTokens += roundEstContentTokens;
                completedOutputTokens += roundEstSum;
            }

            if (round.RetriedWithoutTools)
            {
                useNativeTools = false;
            }

            if (!round.Success && allowRenderedImages && requestBudget.Remaining > 0 &&
                llmCallsUsed < requestBudget.Limit && round.ImageRejected &&
                StudioRenderEvidence.RemovePreviousImages(structuredTurns))
            {
                // A model override may advertise vision even when the endpoint rejects it.
                // Preserve the measured facts and user attachments, retry only our generated frames.
                allowRenderedImages = false;
                return null;
            }
            if (!round.Success)
            {
                recovery.Interrupted = !readOnly && workspaceMutated && !cancellationToken.IsCancellationRequested;
                if (recovery.Interrupted && round.ServiceUnavailable) interruptedServiceMessage = ResolveTurnErrorMessage(round.ErrorMessage,cancellationToken);
                bool sealedOnAbort = false;
                for (int s = 0; s < stepTrace.Count; s++)
                {
                    if (stepTrace[s].State == StudioStreamStepState.Running)
                    {
                        stepTrace[s] = stepTrace[s] with { State = StudioStreamStepState.Warning };
                        sealedOnAbort = true;
                    }
                }
                if (sealedOnAbort)
                {
                    EmitTrace(AiGenerationStage.Validating, string.Empty, round.VisibleContent, 0, 0, null);
                }

                if (candidateTracker?.SelectDeliverable(null) is not null ||
                    lastAttemptTurn is not null ||
                    (workspaceMutated && (interruptedServiceMessage is not null || !lastMutationRoundHadToolError) && workspace.HasManifest))
                {
                    return await FinishAsync();
                }

                return CompleteStudioTurn(
                    new StudioTurnResult(
                        Success: false,
                        Kind: "edit",
                        Reply: string.Empty,
                        ChangeSummary: string.Empty,
                        BriefUpdates: null,
                        Suggestions: [],
                        SampleDataJson: null,
                        ManifestJson: string.Empty,
                        ParseResult: null,
                        ErrorMessage: ResolveTurnErrorMessage(round.ErrorMessage, cancellationToken)
                            ?? Localized.T("CustomWidget.AiApi.Error.InvocationFailed"),
                        ProviderId: providerId,
                        EffectiveModel: resolved.Model));
            }

            assistantReply = round.VisibleContent;
            thinkingReply = round.ThinkingText;

            IReadOnlyList<AiToolCallSpec> activeCalls = round.ToolCalls;
            bool usedNativeCallArray = activeCalls.Count > 0;
            bool isTruncated = string.Equals(round.FinishReason, "length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(round.FinishReason, "max_tokens", StringComparison.OrdinalIgnoreCase);
            int beforeRound = StudioTurnRecovery.Stamp(workspace);

            if (!usedNativeCallArray && StudioToolTransport.TryExtractBlockToolCalls(assistantReply, out List<AiToolCallSpec> blockCalls, allowCompleteBundleBlocks: !isTruncated))
            {
                activeCalls = blockCalls;
            }

            if (activeCalls.Count > 1)
            {
                activeCalls = StudioToolTransport.NormalizeAndBoundRoundToolCalls(activeCalls, out int droppedToolCalls);
                if (droppedToolCalls > 0)
                {
                    App.Log($"[StudioAI] Bounded runaway tool calls in round={activeRoundIndex}: kept={activeCalls.Count}, dropped={droppedToolCalls}");
                }
            }

            long roundElapsedMs = Math.Max(0, sw.ElapsedMilliseconds - roundStartElapsedMs);
            string? explicitRoundThoughtTitle = null;
            for (int t = 0; t < activeCalls.Count; t++)
            {
                explicitRoundThoughtTitle = StudioToolTransport.TryExtractThoughtTitleFromToolArgs(activeCalls[t].ArgumentsJson);
                if (!string.IsNullOrWhiteSpace(explicitRoundThoughtTitle))
                {
                    break;
                }
            }

            CommitRoundThinkingStep(
                activeRoundIndex,
                explicitRoundThoughtTitle ?? latestLiveThoughtTitle,
                round.ThinkingText,
                ResolveRoundThinkPhase(activeToolName: null, activeCalls),
                roundThinkingElapsedMs ?? roundElapsedMs);
            latestLiveThoughtTitle = null;

            if (activeCalls.Count == 0)
            {
                string roundPrefix = $"r{activeRoundIndex}-";
                string nonCallReason = TranslateStep(isTruncated
                    ? "CustomWidget.Workshop.Stream.ReasonTruncatedRetry"
                    : "CustomWidget.Workshop.Stream.ReasonInvalidArgs");
                bool closedStreamingStep = false;
                for (int s = 0; s < stepTrace.Count; s++)
                {
                    if (stepTrace[s].Id.StartsWith(roundPrefix, StringComparison.Ordinal) &&
                        stepTrace[s].State == StudioStreamStepState.Running)
                    {
                        string label = stepTrace[s].Label.Contains(" · ", StringComparison.Ordinal)
                            ? stepTrace[s].Label
                            : $"{stepTrace[s].Label} · {nonCallReason}";
                        stepTrace[s] = stepTrace[s] with
                        {
                            State = StudioStreamStepState.Warning,
                            Label = label
                        };
                        closedStreamingStep = true;
                    }
                }
                if (closedStreamingStep)
                {
                    EmitTrace(AiGenerationStage.Validating, thinkingReply, assistantReply, 0, 0, null);
                }
            }

            // 1. Handle tool-based flow (OpenAI native tools OR block-based tools: deskbox-action / manifest-edit / script-patch)
            if (activeCalls.Count > 0)
            {
                return await ProcessToolCallsAsync(activeCalls, usedNativeCallArray, allowDiscoveryTools,
                    roundIdxForStreaming, isTruncated, beforeRound);
            }

            // 2. Model finished round with toolCalls.Count == 0 (finish_reason == "stop" or fenced-block fallback)
            EmitTrace(
                AiGenerationStage.Validating,
                thinkingReply,
                assistantReply,
                0,
                0,
                AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply));

            StudioTurnResult parsedTurn = StudioTurnResponseParser.ParseStudioTurnResponse(
                assistantReply,
                preferredEmoji: isInitialTurn ? preferredEmoji : null,
                providerId: providerId,
                effectiveModel: resolved.Model,
                isInitialCreation: isInitialTurn,
                currentLogicJs: workspace.LogicJs,
                currentLocales: workspace.Locales,
                fallbackCulture: effectiveLanguage,
                currentManifestJson: workspace.GetManifestJson(indented: false) ?? currentManifestJson,
                runOnInitDryRun: false);

            if (recovery.Parts.Pending)
            {
                recovery.Observe(workspace,beforeRound,isTruncated,true);
                if (recovery.Exhausted) return await FinishAsync();
                recovery.RestartContext(structuredTurns,workspace,hasInitialMultimodalTurn,recovery.Instruction(workspace,false));
                return null;
            }
            // Terminal gate validation + HTTP preflight when prior tool round(s) mutated workspace and model stopped with 0 tool calls
            if (!isTruncated &&
                workspaceMutated &&
                workspace.HasManifest &&
                string.IsNullOrWhiteSpace(parsedTurn.ManifestJson) &&
                parsedTurn.LogicJsPatchMode == StudioLogicJsPatchMode.KeepExisting)
            {
                var stopFinish = new StudioFinishTurnSpec(
                    Kind: "edit",
                    Reply: assistantReply.Trim(),
                    ChangeSummary: string.Empty,
                    DeleteScript: false,
                    SampleDataJson: capturedSampleDataJson,
                    Suggestions: [],
                    BriefUpdates: null);

                (TwoTierGateEvaluation stopRawGate, StudioTurnResult stopRawCandidate) =
                    await ValidateCurrentWorkspaceAsync(firstFinish ?? stopFinish, latestFinish ?? stopFinish);
                (StudioCandidateDecision stopDecision, bool stopNoOp) =
                    await EvaluateAndTrackCandidateAsync(stopRawGate, stopRawCandidate, firstFinish ?? stopFinish, latestFinish ?? stopFinish, allowMutation: true);
                TwoTierGateEvaluation stopGate = stopDecision.Gate;
                StudioTurnResult stopCandidate = stopDecision.Candidate;

                if (!stopDecision.RolledBack && stopGate.IsClean)
                {
                    if (stopNoOp && TryQueueChatNoOpRetry(
                            "No-op edit detected: your workspace mutations produced zero net change compared to the current widget. Apply the requested concrete change using edit_manifest / patch_script and call finish_turn, or call finish_turn(kind='answer') if no edit is needed."))
                    {
                        return null;
                    }

                    if (!stopNoOp && NewRevision(stopGate.Evidence))
                    {
                        structuredTurns.Add(new AiChatTurnMessage("assistant", assistantReply, thinkingReply));
                        ShareReview(stopGate.Evidence);
                        return null;
                    }
                    return CompleteCleanGateTurn(stopCandidate, stopNoOp);
                }

                bool canRepairStop = CanConsumeRepair(stopGate, out bool consumesSoftStop);
                if (!canRepairStop && stopDecision.RolledBack && llmCallsUsed < requestBudget.Limit && candidateTracker!.TryConsumeRegressionRetry())
                {
                    canRepairStop = true;
                    consumesSoftStop = false;
                }

                if (!canRepairStop)
                {
                    return await FinishAsync();
                }

                RecordGateRepair(consumesSoftStop);
                string stopRepairFeedback = BuildToolGateRepairFeedback(
                    stopCandidate,
                    stopGate,
                    currentLogicJs,
                    isChinese,
                    "Fix only the failing manifest element(s) or script line(s) using edit_manifest (upsertElements/removeElements/patchRoot) / patch_script, then call finish_turn.");

                structuredTurns.Add(new AiChatTurnMessage("assistant", assistantReply, thinkingReply));
                structuredTurns.Add(new AiChatTurnMessage("user", stopRepairFeedback));
                if (!stopDecision.RolledBack) ShareReview(stopGate.Evidence, repair:true);
                EmitRepairStepTrace(stopCandidate.ManifestJson);
                return null;
            }

            if (!readOnly && isTruncated && !parsedTurn.Success)
            {
                SalvageCompleteBlocksIntoWorkspace(assistantReply,workspace,ref workspaceMutated);
                recovery.Observe(workspace,beforeRound,true,false);
                if (recovery.Exhausted || requestBudget.Remaining==0) return await FinishAsync();
                recovery.RestartContext(structuredTurns,workspace,hasInitialMultimodalTurn,
                    BuildTruncatedContinuationPrompt(workspace.HasManifest, !string.IsNullOrWhiteSpace(workspace.LogicJs), isChinese) +
                    "\n" + recovery.Instruction(workspace,false));
                return null;
            }

            if (!string.Equals(parsedTurn.Kind, "edit", StringComparison.OrdinalIgnoreCase) && !workspaceMutated)
            {
                if (repairRoundsUsed == 0)
                {
                    if (repairing && parsedTurn.Kind=="answer" && TryQueueChatNoOpRetry(repairNoChange)) return null;
                    if (discussion)
                    {
                        App.Log($"[StudioAI] DiscussionReceived turn={turnId} source=text visibleChars={assistantReply.Length} replyChars={parsedTurn.Reply?.Length??0} options={StudioDiscussionTurn.Count(parsedTurn.ClarifyQuestions)}");
                        var delivery=await ReviewDiscussionAsync(parsedTurn,isTruncated);
                        parsedTurn=delivery.Turn;
                        if (delivery.Missing)
                        {
                            if (retriedDelivery || requestBudget.Remaining==0) return IncompleteDiscussion(parsedTurn);
                            retriedDelivery=true;
                            structuredTurns.Add(new AiChatTurnMessage("assistant",assistantReply));
                            structuredTurns.Add(new AiChatTurnMessage("user",StudioDiscussionDelivery.Correction));
                            return null;
                        }
                    }
                    return CompleteStudioTurn(parsedTurn);
                }

                return await FinishAsync();
            }

            // Single-Core Orchestrator: all structured Fenced-Block and JSON-envelope turns were already normalized
            // into standard tool calls (write_bundle / edit_manifest / patch_script / finish_turn) above. Reaching here
            // means the model emitted unparseable or plain non-structured text without tool calls.
            lastAttemptTurn ??= parsedTurn;
            if (llmCallsUsed < requestBudget.Limit && repairRoundsUsed < MaxHardRepairRounds)
            {
                RecordGateRepair(consumesSoft: false);
                structuredTurns.Add(new AiChatTurnMessage("assistant", assistantReply, thinkingReply));
                structuredTurns.Add(new AiChatTurnMessage(
                    "user",
                    discussion ? StudioDiscussionTurn.SystemPrompt(intent, effectiveLanguage, useNativeTools) :
                    requirePlanConfirmation
                        ? (isChinese
                            ? "当前处于阶段 1 方案确认门禁，请先调用只读发现工具或调用 `finish_turn(kind=\"clarify\", reply, planChecklist, questions?)`；也可在纯问答/超出范围时调用 `finish_turn(kind=\"answer\"|\"unsupported\", reply)`，不要修改工作区。"
                            : "Phase 1 plan confirmation gate is active. Call read-only discovery tools or `finish_turn(kind=\"clarify\", reply, planChecklist, questions?)` (or `finish_turn(kind=\"answer\"|\"unsupported\", reply)`), without mutating the workspace.")
                        : (isChinese
                            ? "未检测到有效的工具调用或结构化代码块。若需新建或修改组件，请调用 `edit_manifest` / `write_bundle` / `patch_script` + `finish_turn(kind=\"edit\")`；若仅解答问题或说明能力边界，请直接调用 `finish_turn(kind=\"answer\"|\"unsupported\", reply, suggestions?)`。"
                            : "No valid tool call or structured block was detected. Call `edit_manifest` / `write_bundle` / `patch_script` + `finish_turn(kind=\"edit\")` to create or modify the widget, or call `finish_turn(kind=\"answer\"|\"unsupported\", reply, suggestions?)` if no edit is needed.")));
                EmitRepairStepTrace(parsedTurn.ManifestJson);
                return null;
            }

            return await FinishAsync();
        }
    }
}
