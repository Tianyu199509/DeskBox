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
    // One instance per request. The orchestrator is shared, but workspace, retry
    // counters, streamed progress and candidate selection must never cross turns.
    private sealed partial class TurnExecution(
        StudioAiTurnOrchestrator owner,
        string providerId,
        string userMessage,
        string? currentManifestJson,
        string? briefMarkdown,
        IReadOnlyList<StudioChatMessage>? recentMessages,
        CustomWidgetHealthReport? healthReport,
        string? targetNodePath,
        string? preferredEmoji,
        bool allowSampleData,
        CancellationToken cancellationToken,
        Action<AiGenerationStreamProgress>? onProgress,
        string? uiLanguage,
        CustomWidgetEffectivePromptPack? promptPackOverride,
        IReadOnlyList<string>? pinnedCapabilityIds,
        string? currentLogicJs,
        CustomWidgetLocaleCatalog? currentLocales,
        bool isCapsuleViewport,
        int? defaultWidgetWidth,
        int? defaultWidgetHeight,
        string? existingSampleDataJson,
        AiThinkingMode? thinkingOverride,
        string? runtimeTraceSummary,
        IReadOnlyList<string>? sessionCapabilityPackIds,
        IReadOnlyList<StudioReferenceImageAttachment>? referenceImages,
        bool requirePlanConfirmation,
        IReadOnlyList<StudioStreamStepItem>? seedSteps,
        StudioTurnIntent? turnIntent,
        StudioRequestBudget requestBudget,
        Action<StudioTurnIntent>? onIntent)
    {
        private readonly string turnId = Guid.NewGuid().ToString("N")[..10];
        private ResolvedAiInvocation resolved = null!;
        private string effectiveLanguage = null!;
        private bool isChinese;

        private Stopwatch sw = null!;
        private readonly List<StudioStreamStepItem> stepTrace = new(12);
        private int completedReasoningChars;
        private int completedContentChars;
        private int completedThinkingTokens;
        private int completedContentTokens;
        private int completedOutputTokens;
        private string? latestLiveThoughtTitle;
        private string? lastWarnStepId;
        private string? lastWarnToolName;
        private string? lastWarnBaseLabel;
        private int consecutiveWarnCount;

        private CustomWidgetEffectivePromptPack promptPack = null!;
        private int resolvedDefaultWidth;
        private int resolvedDefaultHeight;
        private StudioTurnIntent intent;
        private int routingCalls;
        private bool discussion;
        private bool readOnly;
        private bool useNativeTools;
        private WidgetCreationIntent goal = null!;
        private bool directLocal;
        private StudioToolScope scope;
        private bool capsuleOnly;
        private string[] requestedIds = null!;
        private InnerTitlePreference titlePreference;
        private string? cachedNativeSystemPrompt;
        private string? cachedBlockSystemPrompt;
        private readonly SortedSet<string> turnDiscoveredPackIds = new(StringComparer.Ordinal);
        private IReadOnlyList<AiChatTurnMessage>? tier2PrefixMessages;
        private List<AiChatImagePart> imageParts = null!;
        private bool structureOnly;
        private WidgetReferenceProfile? reference;
        private bool hasInitialMultimodalTurn;
        private AiContextBudget activeBudget = null!;
        private string? promptBrief;
        private string userPrompt = null!;
        private Func<string> buildCompactUserPrompt = null!;

        private const int MaxDiscoveryRounds = 2;
        private const int MaxHardRepairRounds = 3;
        private const int MaxSoftPreflightRepairRounds = 2;
        private StudioWorkspaceEngine workspace = null!;
        private readonly List<AiChatTurnMessage> structuredTurns = new();
        private bool isInitialTurn;
        private JsonNode? baselineCanonicalNode;
        private string baselineLocaleSha = null!;

        private bool workspaceMutated;
        private bool wasAutoRepaired;
        private bool retriedNoOpEdit;
        private bool repairing;
        private const string repairNoChange = "The requested repair has not changed the stored configuration. Inspect the actual diagnostic path, apply a concrete minimal correction and verify the affected action. Preserve existing settings and behaviors. If the issue cannot be repaired, explain the missing dependency.";
        private bool lastMutationRoundHadToolError;
        private bool allowLocalProbe;
        private int deliveryChecks;
        private bool retriedDelivery;
        private int llmCallsUsed;
        private int toolRoundsUsed;
        private int discoveryRoundsUsed;
        private int hardRepairRoundsUsed;
        private int softRepairRoundsUsed;
        private int repairRoundsUsed;
        private readonly StudioTurnRecovery recovery = new();
        private string? interruptedServiceMessage;

        private StudioFinishTurnSpec? firstFinish;
        private StudioFinishTurnSpec? latestFinish;
        private string? capturedSampleDataJson;
        private string assistantReply = string.Empty;
        private string thinkingReply = string.Empty;
        private int previewChecks;
        private int reviewsSent;
        private int voluntaryReviews;
        private readonly HashSet<string> seenRevisions = new(StringComparer.Ordinal);
        private bool allowRenderedImages;
        private WidgetPreviewPlan? replay;
        private IReadOnlyList<PreviewStep>? proposedChecks;
        private StudioTurnResult? firstParsedEdit;
        private StudioTurnResult? lastAttemptTurn;
        private StudioCandidateTracker? candidateTracker;
        private int activeRoundIndex;

        private readonly Dictionary<string, string> probeHttpCache = new(StringComparer.Ordinal);
        private readonly HashSet<string> suppliedContracts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> failedProbeHosts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> succeededProbeHosts = new(StringComparer.OrdinalIgnoreCase);
        private bool synthesisThinkingConsumed;

        internal async Task<StudioTurnResult> RunAsync()
        {
            resolved = owner.ResolveEffectiveStudioInvocation(providerId, thinkingOverride: thinkingOverride);
            if (thinkingOverride is null)
            {
                AiThinkingMode stageThinking = StudioTurnStageRouter.ResolveAdaptiveStudioThinkingMode(
                    resolved,
                    userMessage,
                    hasExistingManifest: !string.IsNullOrWhiteSpace(currentManifestJson),
                    targetNodePath: targetNodePath,
                    recentMessages: recentMessages,
                    isPostMutationRound: false,
                    thinkingParamsUnsupportedOnRoute: owner._aiService.IsThinkingParamsUnsupportedRoute(resolved),
                    thinkingExhaustedOnRoute: owner._aiService.IsThinkingExhaustedRoute(resolved));
                if (stageThinking != resolved.ThinkingMode)
                {
                    resolved = owner.ResolveEffectiveStudioInvocation(providerId, thinkingOverride: stageThinking);
                }
            }
            if (resolved.Preset.RequiresApiKey && string.IsNullOrWhiteSpace(resolved.ApiKey))
            {
                return owner.FinalizeStudioTurnResult(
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
                        ErrorMessage: AiServiceFeedback.Text("Missing"),
                        ProviderId: providerId,
                        EffectiveModel: resolved.Model),
                    resolved,
                    elapsedMs: 0,
                    userMessage,
                    llmCallsUsed: 0,
                    toolRoundsUsed: 0,
                    repairRoundsUsed: 0, turnId:turnId);
            }

            App.Log(
                $"[StudioAI] TurnStart mode=studio provider={resolved.Preset.Id} model={resolved.Model} thinking={resolved.ThinkingMode} edit={!string.IsNullOrWhiteSpace(currentManifestJson)} promptChars={(userMessage ??= string.Empty).Length} targetNode={targetNodePath ?? "(none)"} capsule={isCapsuleViewport} turn={turnId}");

            effectiveLanguage = string.IsNullOrWhiteSpace(uiLanguage)
                ? Localized.ActiveCultureName
                : uiLanguage;
            isChinese = CustomWidgetRemotePromptService.IsChineseCulture(effectiveLanguage);

            sw = Stopwatch.StartNew();
            if (seedSteps is { Count: > 0 })
            {
                foreach (StudioStreamStepItem seeded in seedSteps)
                {
                    stepTrace.Add(seeded.State == StudioStreamStepState.Running
                        ? seeded with { State = StudioStreamStepState.Completed }
                        : seeded);
                }
            }
            else
            {
                stepTrace.Add(new StudioStreamStepItem(
                    "connect",
                    StudioStreamStepState.Running,
                    TranslateStep("CustomWidget.Workshop.Stream.StepConnect"),
                    Phase: StudioProcessPhase.Understand));
            }

            EmitTrace(
                AiGenerationStage.Connecting,
                string.Empty,
                string.Empty,
                roundReasoningChars: 0,
                roundContentChars: 0,
                detectedWidgetName: null);

            promptPack = promptPackOverride
                ?? CustomWidgetRemotePromptService.Shared.GetEffectivePromptPack();

            (resolvedDefaultWidth, resolvedDefaultHeight) = ResolveHostDefaultWidgetSize(
                defaultWidgetWidth,
                defaultWidgetHeight);

            // Existing non-UI callers opt into a plan gate. The Studio UI provides its complete routing decision.
            intent = turnIntent ?? (requirePlanConfirmation ? StudioTurnIntent.Confirm :
                StudioProcessTracePlanner.ResolveTurnIntent(userMessage, !string.IsNullOrWhiteSpace(currentManifestJson),
                    targetNodePath, isSystemOrRepairPrompt: StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage),
                    isConfirmedContinuation: seedSteps?.Any(step=>step.Kind==StudioProcessStepKind.PlanConfirmation)==true,
                    followingProposal: StudioConversation.HasDirections(recentMessages),
                    followingDiscussion: StudioConversation.Discussing(recentMessages)));
            if (turnIntent is null)
                intent=StudioConversation.ForDispatch(intent,userMessage,recentMessages,
                    requirePlanConfirmation || seedSteps?.Any(step=>step.Kind==StudioProcessStepKind.PlanConfirmation)==true ||
                    StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage));
            if (intent == StudioTurnIntent.Interpret)
            {
                intent = StudioTurnIntent.Answer;
                if (requestBudget.Remaining >= 2 && requestBudget.TrySpend())
                {
                    routingCalls++;
                    intent = await StudioConversation.InterpretAsync(owner._aiService, providerId, userMessage, recentMessages,
                        !string.IsNullOrWhiteSpace(currentManifestJson), !string.IsNullOrWhiteSpace(targetNodePath),
                        referenceImages is { Count: > 0 }, cancellationToken);
                }
            }
            App.Log($"[StudioAI] Intent resolved={intent} semantic={routingCalls} priorDiscussion={StudioConversation.Discussing(recentMessages)} turn={turnId}");
            onIntent?.Invoke(intent);
            requirePlanConfirmation = intent == StudioTurnIntent.Confirm;
            discussion = intent is StudioTurnIntent.Answer or StudioTurnIntent.Propose;
            readOnly = requirePlanConfirmation || discussion;
            bool supportsOverrideEnvelope = !string.IsNullOrWhiteSpace(promptPack.SystemPromptOverride) &&
                                            promptPack.SystemPromptOverride.Contains("\"kind\"", StringComparison.Ordinal) &&
                                            !promptPack.SystemPromptOverride.Contains("write_bundle", StringComparison.Ordinal) &&
                                            !promptPack.SystemPromptOverride.Contains("finish_turn", StringComparison.Ordinal);
            useNativeTools = !owner._aiService.IsToolsUnsupportedRoute(resolved) && !supportsOverrideEnvelope;

            goal = WidgetCreationIntent.Read(userMessage);
            if (!readOnly && !string.IsNullOrWhiteSpace(currentManifestJson) &&
                StudioTurnStageRouter.ShouldEnforceHardSubtreeGuard(targetNodePath, userMessage))
                goal = goal with
                {
                    AppearanceOnly = true,
                    AppearanceTargetId = StudioWorkspaceEngine.ExtractCleanNodeSelector(targetNodePath)![1..]
                };
            if (!readOnly && string.IsNullOrWhiteSpace(currentManifestJson))
                (resolvedDefaultWidth, resolvedDefaultHeight) = goal.Native.InitialSize(
                    userMessage, resolvedDefaultWidth, resolvedDefaultHeight);
            directLocal = !readOnly && goal.UseLocalCreation(userMessage, currentManifestJson, currentLogicJs,
                referenceImages is { Count: > 0 }, briefMarkdown, recentMessages is { Count: > 0 },
                pinnedCapabilityIds is { Count: > 0 });
            scope = goal.ToolScope(userMessage, currentManifestJson, currentLogicJs, readOnly,
                !string.IsNullOrWhiteSpace(promptPack.ResolveSystemPromptOverride(effectiveLanguage)),
                referenceImages is { Count: > 0 }, pinnedCapabilityIds is { Count: > 0 }, isCapsuleViewport);
            var viewport = StudioViewportIntent.Resolve(userMessage, isCapsuleViewport);
            capsuleOnly = !readOnly && !string.IsNullOrWhiteSpace(currentManifestJson) && viewport.CapsuleOnly;
            if (capsuleOnly)
            {
                goal = goal with { CapsuleOnly = true, AppearanceOnly = false, AppearanceTargetId = null };
                scope = StudioToolScope.Full;
            }
            requestedIds = readOnly || capsuleOnly ? [] : WidgetElementRequirements.ReadPrompt(userMessage);
            titlePreference = StudioTitlePolicy.ForTurn(userMessage, recentMessages, currentManifestJson);

            foreach (string seedPack in CustomWidgetCapabilityRegistry.ResolveDomainPackIdsForCapabilities(sessionCapabilityPackIds))
            {
                turnDiscoveredPackIds.Add(seedPack);
            }
            foreach (string pinPack in CustomWidgetCapabilityRegistry.ResolveDomainPackIdsForCapabilities(pinnedCapabilityIds))
            {
                turnDiscoveredPackIds.Add(pinPack);
            }

            if (sessionCapabilityPackIds is { Count: > 0 } && turnDiscoveredPackIds.Count > 0)
            {
                string ids = string.Join(", ", turnDiscoveredPackIds.Select(id => $"`{id}`"));
                tier2PrefixMessages =
                [
                    new AiChatTurnMessage("user", $"Previously consulted DeskBox capability packs (index only): {ids}"),
                    new AiChatTurnMessage("assistant", "I will use this turn's selected contracts and inspect a pack if details are needed.")
                ];
            }

            imageParts = LoadTurnReferenceImageParts(referenceImages);
            structureOnly = referenceImages?.Any(att => att is {StructureOnly:true}) == true;
            if (imageParts.Count > 0 && (!readOnly || structureOnly))
            {
                try
                {
                    reference = await StudioImageAttachmentProcessor.AnalyzeReferenceAsync(imageParts[0].Base64Data, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    App.Log($"[StudioAI] Layout extraction unavailable ({ex.GetType().Name}).");
                }
            }
            if (structureOnly) imageParts.Clear();
            hasInitialMultimodalTurn = imageParts.Count > 0;

            int estimatedWorkspacePromptChars =
                (currentManifestJson?.Length ?? 0) +
                (currentLogicJs?.Length ?? 0) +
                (briefMarkdown?.Length ?? 0) +
                (imageParts.Count * 4_000) +
                18_000;
            activeBudget = AiContextBudgetResolver.Resolve(
                resolved,
                owner._aiService.GetKnownContextTokens(resolved),
                estimatedPromptChars: estimatedWorkspacePromptChars);
            promptBrief = CustomWidgetStudioSessionStore.CompactBriefForTurn(briefMarkdown, isChinese);
            userPrompt = BuildCoCreationUserPromptForBudget(activeBudget);
            if (!readOnly && StudioConversation.Discussing(recentMessages))
                userPrompt += "\nUse the chosen direction, preferences and exclusions from this discussion. History is context only. The current user request takes precedence.\n" +
                    StudioConversation.Context(recentMessages);
            if (!string.IsNullOrWhiteSpace(currentManifestJson) &&
                StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
            {
                App.Log($"[StudioAI] RepairContextSlimmed promptChars={userPrompt.Length} recentMsgs={recentMessages?.Count ?? 0}");
            }
            string? compactUserPrompt = null;
            buildCompactUserPrompt = () => compactUserPrompt ??= BuildCoCreationUserPromptForBudget(
                AiContextBudgetResolver.Resolve(
                    resolved,
                    owner._aiService.GetKnownContextTokens(resolved),
                    estimatedPromptChars: estimatedWorkspacePromptChars,
                    forceCompact: true));

            string? effectiveLockedTargetPath = goal.AppearanceTargetId is null ? null : targetNodePath;
            workspace = new StudioWorkspaceEngine(currentManifestJson, currentLogicJs, currentLocales, effectiveLockedTargetPath)
            {
                TitlePreference = titlePreference
            };
            if (!readOnly) requestBudget.Observe(workspace.ManifestRoot,workspace.LogicJs,
                StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage));
            if (hasInitialMultimodalTurn)
            {
                structuredTurns.Add(new AiChatTurnMessage("user", userPrompt, Images: imageParts));
            }

            isInitialTurn = string.IsNullOrWhiteSpace(currentManifestJson);
            baselineLocaleSha = currentLocales is { HasAnyLocale: true } baseLoc
                ? baseLoc.ComputeSha256()
                : string.Empty;
            if (!isInitialTurn && !readOnly)
            {
                var baselineWorkspace = new StudioWorkspaceEngine(currentManifestJson, currentLogicJs, currentLocales, effectiveLockedTargetPath);
                (StudioTurnResult baselineSnapshot, _) = BuildWorkspaceTurnResult(
                    baselineWorkspace,
                    firstFinish: null,
                    latestFinish: null,
                    capturedSampleDataJson: null,
                    existingSampleDataJson: null,
                    originalManifestJson: currentManifestJson,
                    originalLogicJs: currentLogicJs,
                    originalLocales: currentLocales,
                    effectiveLanguage: effectiveLanguage,
                    preferredEmoji: null,
                    isInitialCreation: false,
                    wasAutoRepaired: false,
                    providerId: providerId,
                    effectiveModel: resolved.Model,
                    runCompilerPipeline: false);
                string baselineJsonToParse = !string.IsNullOrWhiteSpace(baselineSnapshot.ManifestJson)
                    ? baselineSnapshot.ManifestJson
                    : currentManifestJson!;
                try
                {
                    baselineCanonicalNode = StudioWorkspaceEngine.ParsePermissiveJsonNode(baselineJsonToParse);
                }
                catch
                {
                    try { baselineCanonicalNode = StudioWorkspaceEngine.ParsePermissiveJsonNode(currentManifestJson!); } catch { }
                }

                baselineLocaleSha = baselineSnapshot.Locales is { HasAnyLocale: true } normLoc
                    ? normLoc.ComputeSha256()
                    : string.Empty;
            }

            repairing = !readOnly && !isInitialTurn && StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage);
            allowLocalProbe = StudioTurnResponseParser.ContainsExplicitLocalNetworkIntent(userMessage, currentManifestJson, briefMarkdown);

            // Review a usable draft and at most one changed revision. An explicit trial
            // may reuse the same revision. All reviews share the existing transport budget.
            allowRenderedImages = !readOnly && !structureOnly && isInitialTurn &&
                owner._aiService.ResolveVisionCapability(providerId, resolved.Model, resolved.Endpoint).SupportsVision;

            candidateTracker = readOnly ? null : new StudioCandidateTracker(
                workspace,
                baselineManifestJson: currentManifestJson,
                baselineLogicJs: currentLogicJs,
                baselineLocales: currentLocales,
                existingSampleDataJson: existingSampleDataJson,
                userMessage: userMessage,
                briefMarkdown: briefMarkdown,
                isInitialTurn: isInitialTurn,
                language: effectiveLanguage,
                isChinese: isChinese,
                onStep: (id, state, label) =>
                {
                    UpsertStep(id, state, label, phase: StudioProcessPhase.Validate, kind: StudioProcessStepKind.Repair);
                    EmitTrace(AiGenerationStage.Validating, thinkingReply, assistantReply, 0, 0, null);
                },
                translate: TranslateStep);

            while (llmCallsUsed < requestBudget.Limit && requestBudget.Remaining > 0)
            {
                var completed = await RunRoundAsync();
                if (completed is not null) return completed;
            }
            return await FinishAsync();
        }

        private async Task<StudioTurnResult> FinishAsync()
        {
            // If mutations landed in workspace without an explicit final validation pass (e.g., max rounds reached right after edit_manifest), validate once now.
            if (!readOnly && (interruptedServiceMessage is not null || recovery.Exhausted || recovery.Parts.Pending || recovery.Truncations > 0 && recovery.Incomplete && lastMutationRoundHadToolError) &&
                workspace.HasManifest && !cancellationToken.IsCancellationRequested &&
                (workspaceMutated || recovery.Parts.Pending) && (interruptedServiceMessage is not null || candidateTracker?.SelectDeliverable(null) is null))
            {
                // A resumable draft is never a completed revision. Keep the accepted module separate
                // from the staged declarations until the ordinary compiler validates the entire candidate.
                var draft = workspace.CloneForCandidateCompilation();
                if (recovery.Parts.Draft is { } parts && string.IsNullOrWhiteSpace(draft.LogicJs)) draft.SetLogicJs(parts);
                var (unfinished, _) = BuildWorkspaceTurnResult(draft, firstFinish, latestFinish, capturedSampleDataJson,
                    existingSampleDataJson,currentManifestJson,currentLogicJs,currentLocales,effectiveLanguage,preferredEmoji,
                    isInitialTurn,wasAutoRepaired,providerId,resolved.Model,runCompilerPipeline:false);
                return CompleteStudioTurn(unfinished with { Success=false });
            }

            if (workspaceMutated && !lastMutationRoundHadToolError && workspace.HasManifest && !cancellationToken.IsCancellationRequested &&
                (candidateTracker?.BestTurn is null || candidateTracker.BestTurn.ManifestJson != workspace.GetManifestJson(indented:true) ||
                 candidateTracker.BestTurn.LogicJs != workspace.LogicJs))
            {
                (TwoTierGateEvaluation residualRawGate, StudioTurnResult residualRaw) =
                    await ValidateCurrentWorkspaceAsync(firstFinish, latestFinish);
                (StudioCandidateDecision residualDecision, bool residualNoOp) =
                    await EvaluateAndTrackCandidateAsync(residualRawGate, residualRaw, firstFinish, latestFinish, allowMutation: true);
                StudioTurnResult residual = residualDecision.Candidate;
                if (candidateTracker?.SelectDeliverable(null) is null && IsStructurallyValidEdit(residual) && residualNoOp)
                {
                    return CompleteStudioTurn(CreateNoOpResult(residual));
                }
            }

            StudioTurnResult? bestDeliverable = candidateTracker?.SelectDeliverable(null);
            if (bestDeliverable is not null)
            {
                StudioCandidateEvaluation? bestEval = candidateTracker!.FindEvaluation(bestDeliverable);
                bestDeliverable = ApplyExhaustionFallbacks(
                    bestDeliverable,
                    existingSampleDataJson,
                    currentLogicJs,
                    effectiveLanguage,
                    allowSizeGrowth: !IsSizeGrowthForbidden());
                if (repairRoundsUsed > 0 && !bestDeliverable.WasAutoRepaired)
                {
                    bestDeliverable = bestDeliverable with { WasAutoRepaired = true };
                }

                return CompleteStudioTurn(bestDeliverable, bestEval);
            }

            if (lastAttemptTurn is not null)
            {
                StudioCandidateEvaluation? failedEval = candidateTracker?.FindEvaluation(lastAttemptTurn);
                IReadOnlyList<CustomWidgetValidationDiagnostic> finalDiags = lastAttemptTurn.ParseResult?.Diagnostics ?? [];
                return CompleteStudioTurn(
                    lastAttemptTurn with
                    {
                        Success = false,
                        ErrorMessage = finalDiags.FirstOrDefault(d => d.IsError)?.Message ??
                                       (repairRoundsUsed > 0
                                           ? Localized.T("CustomWidget.AiApi.Error.AutoRepairStillInvalid")
                                           : Localized.T("CustomWidget.AiApi.Error.ValidationFailed")),
                        WasAutoRepaired = wasAutoRepaired || repairRoundsUsed > 0
                    },
                    failedEval);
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
                    ErrorMessage: Localized.T("CustomWidget.AiApi.Error.ValidationFailed"),
                    ProviderId: providerId,
                    EffectiveModel: resolved.Model));
        }
    }
}
