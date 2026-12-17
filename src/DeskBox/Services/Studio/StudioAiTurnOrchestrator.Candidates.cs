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
        private bool IsCandidateNoOp(StudioTurnResult candidate) =>
            !isInitialTurn && IsUnchangedFromBaseline(candidate, baselineCanonicalNode, currentManifestJson, currentLogicJs, baselineLocaleSha);

        private StudioTurnResult CreateNoOpResult(StudioTurnResult candidate) => new(
            Success: true,
            Kind: "answer",
            Reply: TranslateStep("CustomWidget.Workshop.CoCreate.NoOpEditReply"),
            ChangeSummary: string.Empty,
            BriefUpdates: candidate.BriefUpdates,
            Suggestions: candidate.Suggestions,
            SampleDataJson: null,
            ManifestJson: string.Empty,
            ParseResult: null,
            ErrorMessage: null,
            ProviderId: providerId,
            WasAutoRepaired: false,
            EffectiveModel: resolved.Model,
            FineGrainedDiffPills: [],
            WasNoOpEdit: true);
        private bool CanConsumeRepair(in TwoTierGateEvaluation gate, out bool consumesSoft)
        {
            if (llmCallsUsed >= requestBudget.Limit)
            {
                consumesSoft = false;
                return false;
            }

            if (gate.HasBlockingFailure)
            {
                consumesSoft = false;
                return hardRepairRoundsUsed < MaxHardRepairRounds;
            }

            if (gate.HasSoftFailure)
            {
                consumesSoft = true;
                return softRepairRoundsUsed < MaxSoftPreflightRepairRounds;
            }

            consumesSoft = false;
            return false;
        }

        private void RecordGateRepair(bool consumesSoft)
        {
            if (consumesSoft)
            {
                softRepairRoundsUsed++;
            }
            else
            {
                hardRepairRoundsUsed++;
            }

            repairRoundsUsed = hardRepairRoundsUsed + softRepairRoundsUsed;
            wasAutoRepaired = true;
        }

        private bool CanObserve() => !readOnly && !discussion && reviewsSent < 3 &&
            llmCallsUsed < requestBudget.Limit && requestBudget.Remaining > 0 &&
            DeskBox.Platform.UiDispatch.Phase == DeskBox.Platform.UiDispatch.PhaseKind.Ready;
        private bool NewRevision(StudioRenderEvidence? evidence) =>
            evidence is { Measured:true, Revision:{ Length:>0 } revision } &&
            voluntaryReviews < 2 && !seenRevisions.Contains(revision) && CanObserve();
        private bool ShareReview(StudioRenderEvidence? evidence, bool repair = false)
        {
            if (evidence is not { Measured:true } || !CanObserve() || (!repair && !NewRevision(evidence)))
                return false;
            StudioRenderEvidence.RemovePreviousImages(structuredTurns);
            var message = evidence.Message(allowRenderedImages);
            structuredTurns.Add(message);
            if (!repair) voluntaryReviews++;
            if (evidence.Revision is { } hash) seenRevisions.Add(hash);
            reviewsSent++;
            string id = "preview-" + reviewsSent;
            UpsertStep(id, StudioStreamStepState.Completed, TranslateStep("CustomWidget.AgentHub.Tool.TestWidget"),
                phase: StudioProcessPhase.Validate, kind: StudioProcessStepKind.Repair);
            EmitTrace(AiGenerationStage.Validating, thinkingReply, assistantReply, 0, 0, null);
            return true;
        }

        private StudioTurnResult CompleteStudioTurn(StudioTurnResult turn, StudioCandidateEvaluation? knownEval = null)
        {
            if (discussion)
            {
                turn = StudioDiscussionTurn.Complete(intent, turn);
                App.Log($"[StudioAI] DiscussionDelivered turn={turnId} kind={turn.Kind} chars={turn.Reply?.Length??0} options={StudioDiscussionTurn.Count(turn.ClarifyQuestions)} checks={deliveryChecks} retried={retriedDelivery} ok={turn.Success}");
            }
            if (capsuleOnly && turn is {Success:true, Kind:"edit", WasNoOpEdit:false} &&
                (string.IsNullOrWhiteSpace(turn.ManifestJson) ||
                 !StudioViewportIntent.Preserved(currentManifestJson!,turn.ManifestJson) ||
                 StudioTurnResponseParser.ResolveEffectiveLogicJs(currentLogicJs,turn.LogicJsPatchMode,turn.LogicJs) != currentLogicJs))
                turn = turn with { Success=false, ErrorMessage=TranslateStep("CustomWidget.Workshop.UX.ScopeBlocked"), Reply="" };
            if (turn is { Success:true, Kind:"edit", WasNoOpEdit:false } && !string.IsNullOrEmpty(turn.ManifestJson))
            {
                var normalized = StudioTitlePolicy.Normalize(turn.ManifestJson, currentManifestJson,
                    turn.Locales ?? currentLocales, workspace.TitlePreference, out bool unsafeHeading);
                if (unsafeHeading)
                    turn = turn with { Success=false, ErrorMessage=TranslateStep("CustomWidget.Health.DupHeaderMessage"),
                        ManifestJson="", ParseResult=null, Reply="", Verification=null };
                else if (normalized != turn.ManifestJson)
                {
                    var parsed = CustomWidgetManifestParser.Parse(normalized);
                    turn = turn with { ManifestJson=normalized, ParseResult=parsed, Verification=null,
                        WasAutoRepaired=true, Success=parsed.Manifest is not null };
                }
            }
            StudioTurnGateOutcome? gateOutcome =
                candidateTracker is not null &&
                !turn.WasNoOpEdit &&
                string.Equals(turn.Kind, "edit", StringComparison.OrdinalIgnoreCase)
                    ? candidateTracker.BuildOutcome(turn, knownEval)
                    : null;
            if (turn.Success && !isInitialTurn && gateOutcome is { WorseThanBaseline: true, ResidualBlocking: > 0 })
            {
                // Keep the candidate on the editable failure path, never replace a better working preview.
                turn = turn with { Success = false, ErrorMessage = TranslateStep("CustomWidget.Workshop.Review.KeptOriginal"),
                    Reply = string.Empty };
            }
            string interruptedReason = TranslateStep("CustomWidget.Workshop.Stream.ReasonTruncatedRetry");
            for (int s = 0; s < stepTrace.Count; s++)
            {
                if (stepTrace[s].State == StudioStreamStepState.Running)
                {
                    if (string.Equals(stepTrace[s].Id, "connect", StringComparison.Ordinal))
                    {
                        stepTrace[s] = stepTrace[s] with
                        {
                            State = turn.Success ? StudioStreamStepState.Completed : StudioStreamStepState.Warning
                        };
                    }
                    else
                    {
                        string sealedLabel = stepTrace[s].Label.Contains(" · ", StringComparison.Ordinal)
                            ? stepTrace[s].Label
                            : $"{stepTrace[s].Label} · {interruptedReason}";
                        stepTrace[s] = stepTrace[s] with
                        {
                            State = StudioStreamStepState.Warning,
                            Label = sealedLabel
                        };
                    }
                }
            }

            StudioStreamStepItem[] finalSteps = stepTrace.ToArray();
            string? persistedThinking = string.IsNullOrWhiteSpace(thinkingReply)
                ? null
                : (thinkingReply.Length > 4000 ? "…\n" + thinkingReply[^4000..] : thinkingReply);
            if (!string.IsNullOrWhiteSpace(turn.ManifestJson))
            {
                (IReadOnlyList<CustomWidgetCapabilitySpec> usedPinned, IReadOnlyList<CustomWidgetCapabilitySpec> usedAuto) =
                    CustomWidgetCapabilityRegistry.SelectCapabilitiesForTurn(
                        turn.ManifestJson,
                        userMessage,
                        briefMarkdown,
                        pinnedCapabilityIds,
                        maxAutoCaps: 4,
                        compositionQuota: 0);
                foreach (string packId in CustomWidgetCapabilityRegistry.ResolveDomainPackIdsForCapabilities(
                             usedPinned.Concat(usedAuto).Select(static s => s.Id)))
                {
                    turnDiscoveredPackIds.Add(packId);
                }
            }
            turn = turn with
            {
                ExecutionSteps = discussion ? [] : finalSteps,
                ProposedChecks = turn.Success && turn.Kind == "edit"
                    ? turn.Verification?.Replay is { Count: > 0 } finalStepsToCheck ? finalStepsToCheck : proposedChecks
                    : null,
                ThinkingText = discussion ? null : persistedThinking,
                DiscoveredCapabilityPackIds = turnDiscoveredPackIds.Count > 0 ? [.. turnDiscoveredPackIds] : null
            };
            if (!turn.Success)
                turn = StudioTurnRecovery.NormalizeResult(turn, (string.IsNullOrWhiteSpace(interruptedServiceMessage)
                    ? "" : interruptedServiceMessage + " ") + TranslateStep(
                    string.IsNullOrWhiteSpace(turn.ManifestJson) ? "CustomWidget.Workshop.Incomplete.Retry" :
                    "CustomWidget.Workshop.Incomplete.Draft"), !readOnly && !cancellationToken.IsCancellationRequested &&
                    (recovery.Incomplete || turn.ParseResult?.Diagnostics.Any(d=>d.IsError &&
                        d.Code is "MissingLogicJs" or "UnknownScriptFunction")==true));
            App.Log($"[StudioAI] Budget turn={turnId} truncated={recovery.Truncations} stalls={recovery.Stalls} incomplete={turn.IncompleteOutput} delivery={StudioTurnRecovery.Delivery(turn)} allowance={requestBudget.Limit} remaining={requestBudget.Remaining} modelRounds={llmCallsUsed} routing={routingCalls} pending={requestBudget.Trials.HasPending}");
            if (turn.Verification is { } proof)
                App.Log($"[StudioAI] FinalProof revision={proof.Revision[..12]} behavior={proof.Behavior} reason={proof.Reason} actions={proof.Actions} assertions={proof.Assertions} effects={proof.Effects} simulated={proof.Simulated} turn={turnId}");
            EmitTrace(
                turn.Success ? AiGenerationStage.Validating : AiGenerationStage.AutoRepairing,
                thinkingReply,
                assistantReply,
                0,
                0,
                ResolveHumanWidgetTitle(turn.ParseResult?.Manifest, turn.Locales, effectiveLanguage));
            return owner.FinalizeStudioTurnResult(
                turn,
                resolved,
                sw.ElapsedMilliseconds,
                userMessage,
                llmCallsUsed + routingCalls + deliveryChecks,
                toolRoundsUsed,
                repairRoundsUsed,
                gateOutcome,
                turnId);
        }

        private bool IsSizeGrowthForbidden() =>
            capsuleOnly || !isInitialTurn &&
            StudioSizeIntentGuard.ShouldGuard(
                userMessage,
                isInitialTurn: false,
                StudioSizeIntentGuard.CountElements(baselineCanonicalNode as JsonObject),
                StudioSizeIntentGuard.CountElements(workspace.ManifestRoot),
                briefMarkdown);

        private Task<(TwoTierGateEvaluation Gate, StudioTurnResult CandidateTurn)> ValidateCurrentWorkspaceAsync(
            StudioFinishTurnSpec? effectiveFirstFinish,
            StudioFinishTurnSpec? effectiveLatestFinish) =>
            owner.TryValidateAndPreflightWorkspaceTurnAsync(
                workspace,
                effectiveFirstFinish,
                effectiveLatestFinish,
                capturedSampleDataJson,
                existingSampleDataJson: existingSampleDataJson,
                originalManifestJson: currentManifestJson,
                originalLogicJs: currentLogicJs,
                originalLocales: currentLocales,
                effectiveLanguage: effectiveLanguage,
                preferredEmoji: isInitialTurn ? preferredEmoji : null,
                isInitialCreation: isInitialTurn,
                wasAutoRepaired: wasAutoRepaired,
                providerId: providerId,
                effectiveModel: resolved.Model,
                repairRoundsUsed: repairRoundsUsed,
                cancellationToken: cancellationToken,
                failedProbeHosts: failedProbeHosts,
                forbidSizeGrowth: IsSizeGrowthForbidden(), requiredIds: requestedIds,
                replay: requestBudget.Trials.ForReview(replay, proposedChecks, isInitialTurn ? null : existingSampleDataJson, reference?.Dark == true),
                goal: goal, allowVisualRefinement: !capsuleOnly && !readOnly && (isInitialTurn || goal.Styling ||
                        referenceImages is { Count:>0 } && WidgetVisualPlanner.IsDesignTarget(userMessage) ||
                        StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage)) && string.IsNullOrWhiteSpace(targetNodePath) &&
                    (referenceImages is not { Count: > 0 } || (reference is { HasSignal:true } && WidgetVisualPlanner.IsDesignTarget(userMessage))) &&
                    !WidgetVisualPlanner.PreserveExplicitStyle(userMessage,briefMarkdown), reference: reference, briefMarkdown: briefMarkdown,
                observe: CanObserve() && (voluntaryReviews<2 || repairRoundsUsed>0),
                includeImages:allowRenderedImages, structureOnly:structureOnly);
        private async Task<(StudioCandidateDecision Decision, bool IsNoOp)> EvaluateAndTrackCandidateAsync(
            TwoTierGateEvaluation rawGate,
            StudioTurnResult rawCandidate,
            StudioFinishTurnSpec? effectiveFirstFinish,
            StudioFinishTurnSpec? effectiveLatestFinish,
            bool allowMutation,
            bool onlyTrackAttemptWhenNonBlocking = false)
        {
            bool rawNoOp = IsCandidateNoOp(rawCandidate);
            StudioCandidateDecision decision = await candidateTracker!.ConsiderAsync(
                rawGate,
                rawCandidate,
                rawNoOp,
                allowMutation,
                () => ValidateCurrentWorkspaceAsync(effectiveFirstFinish, effectiveLatestFinish));
            StudioTurnResult candidate = decision.Candidate;
            if (!decision.Gate.IsClean && !readOnly)
                requestBudget.Observe(workspace.ManifestRoot,workspace.LogicJs,true);
            TwoTierGateEvaluation gate = decision.Gate;
            bool isNoOp = IsCandidateNoOp(candidate);
            bool isNonBlockingStructurallyValid = !gate.HasBlockingFailure && IsStructurallyValidEdit(candidate);
            if (!isNoOp && (!onlyTrackAttemptWhenNonBlocking || isNonBlockingStructurallyValid))
            {
                firstParsedEdit ??= candidate;
                lastAttemptTurn = candidate;
            }
            else if (!rawNoOp && lastAttemptTurn is null && !onlyTrackAttemptWhenNonBlocking)
            {
                lastAttemptTurn = rawCandidate;
            }

            if (candidate.WasAutoRepaired)
            {
                wasAutoRepaired = true;
            }

            return (decision, isNoOp);
        }

        private StudioTurnResult CompleteCleanGateTurn(
            StudioTurnResult candidate,
            bool isNoOp,
            string? widgetNameOverride = null)
        {
            UpsertStep(
                "validate",
                StudioStreamStepState.Completed,
                TranslateStep("CustomWidget.Workshop.Stream.StepValidatePass"),
                phase: StudioProcessPhase.Validate,
                kind: StudioProcessStepKind.Validation);
            if (isNoOp)
            {
                EmitTrace(AiGenerationStage.Validating, thinkingReply, assistantReply, 0, 0, null);
                return CompleteStudioTurn(CreateNoOpResult(candidate));
            }

            string? resolvedTitle = widgetNameOverride
                ?? ResolveHumanWidgetTitle(candidate.ParseResult?.Manifest, candidate.Locales, effectiveLanguage);
            EmitTrace(AiGenerationStage.Validating, thinkingReply, assistantReply, 0, 0, resolvedTitle);
            return CompleteStudioTurn(candidate);
        }

        private async Task<(bool Missing,StudioTurnResult Turn)> ReviewDiscussionAsync(StudioTurnResult candidate,bool truncated,string? finalReply=null)
        {
            if (!discussion || !candidate.Success) return (false,candidate);
            if (truncated || string.IsNullOrWhiteSpace(candidate.Reply) &&
                StudioDiscussionTurn.Count(candidate.ClarifyQuestions)==0) return (true,candidate);
            if (finalReply is null && !StudioDiscussionDelivery.NeedsReview(candidate)) return (false,candidate);
            if (requestBudget.Remaining < (retriedDelivery ? 1 : 2) || !requestBudget.TrySpend()) return (false,candidate);
            deliveryChecks++;
            var review=await StudioDiscussionDelivery.ReviewAsync(owner._aiService,providerId,userMessage,candidate,
                TranslateStep("CustomWidget.Workshop.CoCreate.KindProposal"),finalReply,cancellationToken);
            App.Log($"[StudioAI] DiscussionCheck turn={turnId} result={(review.Missing is true ? "missing" : review.Missing is false ? "present" : "unavailable")} options={StudioDiscussionTurn.Count(review.Turn.ClarifyQuestions)}");
            return (review.Missing==true,review.Turn);
        }

        private StudioTurnResult IncompleteDiscussion(StudioTurnResult candidate) => CompleteStudioTurn(candidate with
        {
            Success=false, Reply="", ClarifyQuestions=null,
            ErrorMessage=TranslateStep("CustomWidget.Workshop.Discussion.Incomplete")
        });

        private bool TryQueueChatNoOpRetry(string noOpPrompt)
        {
            if (retriedNoOpEdit || llmCallsUsed >= requestBudget.Limit)
            {
                return false;
            }

            retriedNoOpEdit = true;
            UpsertStep(
                $"noop-{llmCallsUsed}",
                StudioStreamStepState.Warning,
                TranslateStep("CustomWidget.Workshop.Stream.StepRepairing"),
                phase: StudioProcessPhase.Validate,
                kind: StudioProcessStepKind.Repair);
            EmitTrace(AiGenerationStage.AutoRepairing, thinkingReply, assistantReply, 0, 0, null);
            structuredTurns.Add(new AiChatTurnMessage("assistant", assistantReply, thinkingReply));
            structuredTurns.Add(new AiChatTurnMessage("user", noOpPrompt));
            return true;
        }

        private void EmitRepairStepTrace(string candidateManifestJson)
        {
            UpsertStep(
                $"repair-{repairRoundsUsed}",
                StudioStreamStepState.Warning,
                TranslateStep("CustomWidget.Workshop.Stream.StepRepairing"),
                phase: StudioProcessPhase.Validate,
                kind: StudioProcessStepKind.Repair);
            EmitTrace(
                AiGenerationStage.AutoRepairing,
                thinkingReply,
                candidateManifestJson,
                0,
                0,
                AiChatTransportClient.TryExtractStreamingWidgetName(candidateManifestJson));
        }
    }
}
