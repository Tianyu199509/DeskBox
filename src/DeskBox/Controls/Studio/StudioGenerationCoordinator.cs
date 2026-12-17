using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.FileSafety;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using ToolkitControls = CommunityToolkit.WinUI.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioGenerationCoordinator : IDisposable
{
    private readonly CustomWidgetStudioWindow _shell;
    private LocalizationService _loc => _shell.Localization;
    private IStudioHostBridge _hostBridge => _shell.HostBridge;
    private CustomWidgetStudioPreferencesStore _prefs => _shell.Preferences;
    private CustomWidgetStudioSessionStore _sessionStore => _shell.SessionStore;
    private StudioSessionController _session => _shell.Session;

    internal StudioGenerationCoordinator(CustomWidgetStudioWindow shell)
    {
        _shell = shell;
    }
    private CancellationTokenSource? _generationCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _waitingElapsedTimer;
    private IReadOnlyList<StudioReferenceImageAttachment> _inFlightReferenceImages = [];
    private bool _inFlightImagesFromPreview;

    internal CancellationTokenSource? GenerationCts { get => _generationCts; set => _generationCts = value; }
    internal IReadOnlyList<StudioReferenceImageAttachment> InFlightReferenceImages => _inFlightReferenceImages;

    private IReadOnlyList<StudioReferenceImageAttachment> ConsumePendingReferenceImagesForCandidate(
        string? prompt,
        bool isSystemComposed)
    {
        if (isSystemComposed || string.IsNullOrWhiteSpace(prompt))
        {
            _inFlightReferenceImages = [];
            return [];
        }

        List<StudioReferenceImageAttachment> snapshot = _inFlightReferenceImages.Count > 0
            ? [.. _inFlightReferenceImages]
            : [.. _session.ActiveComposerImages];
        _inFlightReferenceImages = [];
        if (snapshot.Count > 0)
        {
            _session.StartDraftImages.Clear();
            _session.RefineDraftImages.Clear();
            _shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
        }

        return snapshot;
    }

    private void RestoreInFlightImagesOnAbort(bool toPreviewPage)
    {
        if (_inFlightReferenceImages.Count == 0)
        {
            return;
        }

        List<StudioReferenceImageAttachment> target = toPreviewPage
            ? _session.RefineDraftImages
            : _session.StartDraftImages;
        StudioReferenceImageStripBuilder.MergeRestoredDraftImages(target, _inFlightReferenceImages);
        _inFlightReferenceImages = [];
        _shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
    }

    /// <summary>
    /// Applies an AI reply (from the clipboard or external code tool).
    /// Supports bare <c>manifest.json</c>, dual-block <c>manifest.json</c> + <c>logic.js</c>, and co-creation envelopes.
    /// </summary>
    internal bool HandleManifestCandidate(
        string rawJson,
        string? prompt,
        string? fallbackLabel,
        string source = "ai",
        string? fencedLogicJs = null,
        CustomWidgetLocaleCatalog? externalLocales = null,
        bool hasExplicitExternalFiles = false,
        bool? hasExplicitLogicJsOverride = null,
        bool? hasExplicitLocalesOverride = null)
    {
        bool explicitLogic = hasExplicitLogicJsOverride ?? hasExplicitExternalFiles;
        bool explicitLocales = hasExplicitLocalesOverride ?? hasExplicitExternalFiles;
        string? prevJson = _session.CurrentManifestJson;
        string? prevLogicJs = _session.CurrentLogicJs;
        CustomWidgetLocaleCatalog? prevLocales = _session.CurrentLocales;
        string? targetNodePath = _session.SelectedTargetNode?.NodePath;
        string? targetNodeLabel = _session.InFlightTargetNodeLabel ?? StudioManifestInspector.FormatPickedNodeDisplayLabel(_session.SelectedTargetNode, _loc, prevJson);

        string combinedInput = !string.IsNullOrWhiteSpace(fencedLogicJs) && !explicitLogic
            ? $"```json\n{rawJson}\n```\n```js\n{fencedLogicJs}\n```"
            : rawJson;

        StudioTurnResult parsedEnvelope = CustomWidgetAiGeneratorService.ParseStudioTurnResponse(
            combinedInput,
            preferredEmoji: _session.Revisions.Count == 0 ? _session.SelectedEmoji : null,
            currentLogicJs: explicitLogic ? fencedLogicJs : prevLogicJs,
            currentLocales: explicitLocales ? externalLocales : prevLocales,
            fallbackCulture: _loc.CurrentCultureName,
            currentManifestJson: (explicitLogic || explicitLocales) ? null : prevJson);

        if (parsedEnvelope.Success && !string.Equals(parsedEnvelope.Kind, "edit", StringComparison.OrdinalIgnoreCase))
        {
            StopWaitingElapsedTimer();
            _session.IsInPlaceGenerating = false;
            _session.InFlightTargetNodeLabel = null;
            _session.InFlightDetectedWidgetName = string.Empty;

            bool envelopeSystemComposed = _session.IsSystemComposedPrompt(prompt);
            IReadOnlyList<StudioReferenceImageAttachment> consumedEnvelopeImages =
                ConsumePendingReferenceImagesForCandidate(prompt, envelopeSystemComposed);
            if (!string.IsNullOrWhiteSpace(prompt))
            {
                string userVisibleText = !string.IsNullOrWhiteSpace(_session.PendingDisplayPrompt) &&
                                         string.Equals(prompt, _session.PendingPrompt, StringComparison.Ordinal)
                    ? _session.PendingDisplayPrompt!
                    : prompt!;
                _session.AppendChatMessage(new StudioChatMessage
                {
                    Id = $"msg-u-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                    Role = "user",
                    Kind = envelopeSystemComposed ? StudioContextCompactor.RepairMessageKind : "prompt",
                    Text = userVisibleText,
                    TargetNodePath = targetNodePath,
                    TargetNodeLabel = targetNodeLabel,
                    ReferenceImages = consumedEnvelopeImages
                });
            }

            bool deferredBriefReset = parsedEnvelope.Kind == "clarify" && _session.MergeTurnBriefUpdates(
                parsedEnvelope.BriefUpdates is { } update ? update with { CompleteSteps = [], AddNextSteps = [] } : null,
                null,
                envelopeSystemComposed ? null : prompt);
            List<StudioActionChip> envelopeChips = [];
            string envelopeReply = parsedEnvelope.Reply;
            if (deferredBriefReset)
            {
                envelopeReply = string.IsNullOrWhiteSpace(envelopeReply)
                    ? _loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt")
                    : $"{envelopeReply}\n\n{_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt")}";
                envelopeChips.Add(new StudioActionChip(_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmChip"), string.Empty, Kind: "confirm_brief_reset"));
            }
            _session.AppendChatMessage(new StudioChatMessage
            {
                Id = $"msg-a-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                Role = "assistant",
                Kind = parsedEnvelope.Kind,
                Text = envelopeReply,
                Suggestions = parsedEnvelope.Suggestions,
                ClarifyQuestions = parsedEnvelope.ClarifyQuestions ?? [],
                PlanChecklist = parsedEnvelope.PlanChecklist ?? [],
                ActionChips = envelopeChips
            });
            _session.RefineDraftIdea = _shell.ChatPanel.RefineTextBox?.Text ?? string.Empty;
            _session.PendingPrompt = string.Empty;
            _session.PendingDisplayPrompt = null;
            _session.PersistActiveDraftIfDirty();

            if (_session.Page == StudioPage.Preview)
            {
                _shell.ChatPanel.RefreshInPlaceGenerationChrome();
                _shell.ChatPanel.RefreshTargetNodePillChrome();
                _shell.ChatPanel.RefreshSuggestionChips();
            }
            else
            {
                _shell.StageViewport.ShowPreviewPage(justLoaded: false);
            }

            return true;
        }

        string? effectiveLogicJs = explicitLogic
            ? fencedLogicJs
            : CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(
                prevLogicJs,
                parsedEnvelope.LogicJsPatchMode,
                parsedEnvelope.LogicJs);
        CustomWidgetLocaleCatalog? effectiveLocales = explicitLocales
            ? CustomWidgetAiGeneratorService.MergeLocaleCatalogs(externalLocales, parsedEnvelope.Locales)
            : CustomWidgetAiGeneratorService.MergeLocaleCatalogs(prevLocales, parsedEnvelope.Locales);

        string candidateJson = !string.IsNullOrWhiteSpace(parsedEnvelope.ManifestJson)
            ? parsedEnvelope.ManifestJson
            : rawJson;

        (CustomWidgetParseResult parsed, string normalized, CustomWidgetLocaleCatalog? validatedLocales) = _session.ValidateCandidate(
            candidateJson,
            effectiveLogicJs,
            effectiveLocales);
        bool hasErrors = parsed.Manifest is null || parsed.Diagnostics.Any(static d => d.IsError);
        if (hasErrors)
        {
            _session.LastBrokenJson = normalized;
            _session.LastBrokenLogicJs = effectiveLogicJs;
            _session.LastDiagnostics = parsed.Diagnostics;
            CustomWidgetValidationDiagnostic? first = parsed.Diagnostics.FirstOrDefault(static d => d.IsError);
            string techLine = _loc.Format(
                "CustomWidget.Studio.Diag.TechReasonLine",
                parsed.Diagnostics.Count(static d => d.IsError),
                first?.Message ?? "manifest.json");

            // P0：用户层只保留「发生了什么 + 下一步动作」；
            // 英文技术诊断折叠到可展开、可选中、可复制的详情区，不再与口语文案混排。
            StopWaitingElapsedTimer();
            _session.IsInPlaceGenerating = false;
            if (_session.Page == StudioPage.Preview)
            {
                _shell.ChatPanel.RefreshInPlaceGenerationChrome();
            }
            _shell.ShowPageMessage(
                InfoBarSeverity.Error,
                _loc.T("CustomWidget.Workshop.Diag.ErrorTitle"),
                _loc.T("CustomWidget.Workshop.Diag.ErrorBody"),
                CreateRepairButton(),
                StudioUiPrimitives.BuildFailureTechDetails(_shell, techLine));
            return false;
        }

        StopWaitingElapsedTimer();
        _session.IsInPlaceGenerating = false;
        _session.InFlightTargetNodeLabel = null;
        _session.InFlightDetectedWidgetName = string.Empty;

        CancelGeneration();
        bool candidateSystemComposed = !string.IsNullOrWhiteSpace(prompt) && _session.IsSystemComposedPrompt(prompt);
        IReadOnlyList<StudioReferenceImageAttachment> consumedCandidateImages =
            ConsumePendingReferenceImagesForCandidate(prompt, candidateSystemComposed);

        return ApplyValidatedEditTurn(
            normalized,
            parsed,
            prompt,
            replyText: parsedEnvelope.Reply,
            changeSummary: parsedEnvelope.ChangeSummary,
            briefUpdates: parsedEnvelope.BriefUpdates,
            suggestions: parsedEnvelope.Suggestions,
            sampleDataJson: parsedEnvelope.SampleDataJson,
            previousManifestJson: prevJson,
            targetNodePath: targetNodePath,
            targetNodeLabel: targetNodeLabel,
            fallbackLabel: fallbackLabel,
            source: source,
            nextLogicJs: effectiveLogicJs,
            hasExplicitLogicJs: true,
            nextLocales: validatedLocales,
            hasExplicitLocales: true,
            previousLogicJs: prevLogicJs,
            limitationNote: parsedEnvelope.LimitationNote,
            referenceImages: consumedCandidateImages,
            planChecklist: parsedEnvelope.PlanChecklist);
    }

    private bool ApplyValidatedEditTurn(
        string normalizedManifestJson,
        CustomWidgetParseResult parsed,
        string? prompt,
        string? replyText,
        string? changeSummary,
        StudioBriefUpdateSpec? briefUpdates,
        IReadOnlyList<string>? suggestions,
        string? sampleDataJson,
        string? previousManifestJson,
        string? targetNodePath,
        string? targetNodeLabel,
        string? fallbackLabel,
        string source,
        string? nextLogicJs = null,
        bool hasExplicitLogicJs = false,
        CustomWidgetLocaleCatalog? nextLocales = null,
        bool hasExplicitLocales = false,
        string? previousLogicJs = null,
        IReadOnlyList<string>? fineGrainedDiffPills = null,
        string? executionSummary = null,
        IReadOnlyList<StudioStreamStepItem>? executionSteps = null,
        string? displayPrompt = null,
        IReadOnlyList<StudioActionChip>? actionChips = null,
        string? thinkingText = null,
        string? limitationNote = null,
        IReadOnlyList<StudioReferenceImageAttachment>? referenceImages = null,
        bool suppressUserPromptMessage = false,
        IReadOnlyList<string>? planChecklist = null,
        bool repairLoopOwnsReview = false, int unresolvedBlocking=0, StudioVerification? verification=null)
    {
        if (WidgetEditConstraints.Check(_session.BriefMarkdown, _session.CurrentManifestJson, _session.CurrentLogicJs,
            normalizedManifestJson, hasExplicitLogicJs ? nextLogicJs : _session.CurrentLogicJs) is { } conflict)
        {
            _shell.ShowPageMessage(InfoBarSeverity.Warning, _loc.T("CustomWidget.Workshop.Lock.Blocked"), conflict, null);
            return false;
        }
        bool editSystemComposed = !string.IsNullOrWhiteSpace(prompt) &&
                                  (!string.IsNullOrWhiteSpace(displayPrompt) || _session.IsSystemComposedPrompt(prompt));
        if (!suppressUserPromptMessage && !string.IsNullOrWhiteSpace(prompt))
        {
            string userVisibleText = !string.IsNullOrWhiteSpace(displayPrompt)
                ? displayPrompt!
                : (!string.IsNullOrWhiteSpace(_session.PendingDisplayPrompt) &&
                   string.Equals(prompt, _session.PendingPrompt, StringComparison.Ordinal)
                    ? _session.PendingDisplayPrompt!
                    : prompt!);
            _session.AppendChatMessage(new StudioChatMessage
            {
                Id = $"msg-u-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                Role = "user",
                Kind = editSystemComposed ? StudioContextCompactor.RepairMessageKind : "prompt",
                Text = userVisibleText,
                TargetNodePath = targetNodePath,
                TargetNodeLabel = targetNodeLabel,
                ReferenceImages = editSystemComposed ? [] : (referenceImages ?? [])
            });
        }

        string? resolvedReplyText = parsed.Manifest is not null
            ? StudioAiTurnOrchestrator.ResolveResidualI18nTokens(
                replyText,
                parsed.Manifest,
                nextLocales ?? _session.CurrentLocales,
                _session.EffectivePreviewCultureName)
            : replyText;

        string? effectiveLogicJs = hasExplicitLogicJs ? nextLogicJs : _session.CurrentLogicJs;
        CustomWidgetManifest? prevManifest = !string.IsNullOrWhiteSpace(previousManifestJson)
            ? CustomWidgetManifestParser.Parse(previousManifestJson!).Manifest
            : null;
        IReadOnlyList<string> structuralDiffPills = parsed.Manifest is not null
            ? CustomWidgetHealthAnalyzer.FormatDiffPills(
                CustomWidgetHealthAnalyzer.ComputeStructuralDiff(
                    prevManifest,
                    parsed.Manifest,
                    previousLogicJs,
                    effectiveLogicJs),
                Localized.ActiveCultureName)
            : [];
        IReadOnlyList<string> diffPills;
        if (fineGrainedDiffPills is { Count: > 0 })
        {
            var mergedPills = new List<string>(fineGrainedDiffPills.Count + structuralDiffPills.Count);
            foreach (string pill in fineGrainedDiffPills)
            {
                if (!string.IsNullOrWhiteSpace(pill) && !mergedPills.Contains(pill, StringComparer.Ordinal))
                {
                    mergedPills.Add(pill);
                }
            }
            foreach (string pill in structuralDiffPills)
            {
                if (!string.IsNullOrWhiteSpace(pill) &&
                    !mergedPills.Contains(pill, StringComparer.Ordinal) &&
                    mergedPills.Count < 6)
                {
                    mergedPills.Add(pill);
                }
            }
            diffPills = mergedPills;
        }
        else
        {
            diffPills = structuralDiffPills;
        }

        string? activeRevisionIdBefore = _session.RevisionIndex >= 0 && _session.RevisionIndex < _session.Revisions.Count
            ? _session.Revisions[_session.RevisionIndex].RevisionId
            : null;
        bool isAi = string.Equals(source, "ai", StringComparison.OrdinalIgnoreCase);
        bool isAgentStage = string.Equals(source, "agent-stage", StringComparison.OrdinalIgnoreCase);
        StudioPersistedRevision rev = _session.AddRevision(
            normalizedManifestJson,
            fallbackLabel ?? _loc.T("CustomWidget.Workshop.History.AiChange"),
            isAiChange: isAi,
            source: source,
            isCommitted: false,
            markDirty: !isAgentStage,
            logicJs: nextLogicJs,
            hasExplicitLogicJs: hasExplicitLogicJs,
            locales: nextLocales,
            hasExplicitLocales: hasExplicitLocales,
            summarizeChanges: true);
        bool didMutateRevision = string.IsNullOrEmpty(activeRevisionIdBefore) ||
            !string.Equals(rev.RevisionId, activeRevisionIdBefore, StringComparison.Ordinal);

        if (!_session.IsEditMode && !string.IsNullOrWhiteSpace(sampleDataJson))
        {
            _session.PreviewSampleDataJson = sampleDataJson;
            _session.IsSampleDataMutedInPreview = false;
        }

        bool deferredBriefReset = _session.MergeTurnBriefUpdates(
            didMutateRevision || briefUpdates is null ? briefUpdates : briefUpdates with { CompleteSteps = [] },
            parsed.Manifest,
            editSystemComposed ? null : prompt);
        _shell.StageViewport.SetInspectorMode(false);
        _session.RefineDraftIdea = _shell.ChatPanel.RefineTextBox?.Text ?? string.Empty;
        _session.PendingPrompt = string.Empty;
        _session.PendingDisplayPrompt = null;

        string assistantText = didMutateRevision
            ? _loc.T("CustomWidget.Workshop.Simple.Checking")
            : _loc.T("CustomWidget.Workshop.CoCreate.NoOpEditReply");
        List<StudioActionChip> effectiveActionChips = actionChips is { Count: > 0 }
            ? [.. actionChips]
            : [];
        if (deferredBriefReset)
        {
            assistantText = $"{assistantText}\n\n{_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt")}";
            effectiveActionChips.Add(new StudioActionChip(_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmChip"), string.Empty, Kind: "confirm_brief_reset"));
        }

        string? resolvedLimitationNote = !string.IsNullOrWhiteSpace(limitationNote) && parsed.Manifest is not null
            ? StudioAiTurnOrchestrator.ResolveResidualI18nTokens(
                limitationNote,
                parsed.Manifest,
                nextLocales ?? _session.CurrentLocales,
                _session.EffectivePreviewCultureName)
            : limitationNote;

        _session.AppendChatMessage(new StudioChatMessage
        {
            Id = $"msg-a-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            Role = "assistant",
            Kind = didMutateRevision ? "edit" : "answer",
            Text = assistantText,
            CandidateNote = didMutateRevision ? StudioReplyPresentation.Summary(rev.ChangeSummary) :
                StudioReplyPresentation.Summary(resolvedReplyText),
            LinkedRevisionId = didMutateRevision ? rev.RevisionId : null,
            ExecutionSummary = executionSummary,
            ExecutionSteps = executionSteps ?? [],
            ThinkingText = string.IsNullOrWhiteSpace(thinkingText) ? null : thinkingText,
            DiffPills = didMutateRevision ? diffPills : [],
            Suggestions = suggestions ?? [],
            ActionChips = effectiveActionChips,
            PlanChecklist = planChecklist ?? [],
            LimitationNote = string.IsNullOrWhiteSpace(resolvedLimitationNote) ? null : resolvedLimitationNote.Trim()
        });

        if (!isAgentStage)
        {
            _session.PersistActiveDraftIfDirty();
        }

        bool hasWarnings = parsed.Diagnostics.Any(static d => !d.IsError);
        if (hasWarnings)
        {
            _session.LastBrokenJson = normalizedManifestJson;
            _session.LastBrokenLogicJs = rev.LogicJs;
            _session.LastDiagnostics = parsed.Diagnostics;
        }
        else
        {
            _session.LastBrokenJson = null;
            _session.LastBrokenLogicJs = null;
            _session.LastDiagnostics = [];
        }

        if (_session.Page == StudioPage.Preview && _shell.StageViewport.CanMountOrUpdatePreviewInPlace)
        {
            _shell.StageViewport.ApplyLivePreviewUpdateInPlace(highlightDiffPills: didMutateRevision ? diffPills : null);
        }
        else
        {
            _shell.StageViewport.ShowPreviewPage(justLoaded: true);
        }

        if (didMutateRevision)
        {
            if (repairLoopOwnsReview)
                _shell.ChatPanel.HealthRepair.TrackRepairCandidate(rev.RevisionId, verification);
            else
                _shell.ChatPanel.HealthRepair.ScheduleCandidateReview(rev, persist: !isAgentStage,
                    previousManifestJson, previousLogicJs, prompt, unresolvedBlocking, verification);
        }
        _shell.StageViewport.RefreshScriptErrorBannerChrome();
        _shell.ChatPanel.RefreshSuggestionChips();
        if (isAi && _planRun is null && !repairLoopOwnsReview && WidgetDesignOptions.Requested(displayPrompt ?? prompt))
            _shell.DispatcherQueue.TryEnqueue(()=>_shell.StageViewport.OpenCreative());

        return true;
    }

    private Button CreateRepairButton(string? resumeRequest = null)
    {
        StudioAiChannelKind channel = _session.ResolveEffectiveStudioChannel(out _);
        string label = channel == StudioAiChannelKind.AgentMcp
            ? _loc.T("CustomWidget.Workshop.Repair.AgentAction")
            : _loc.T("CustomWidget.Workshop.Repair.DirectAction");

        if (resumeRequest is not null && channel != StudioAiChannelKind.AgentMcp)
            label = _loc.T("CustomWidget.Workshop.Incomplete.Continue");
        var button = new Button { Content = label };
        button.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "RepairBrokenDraft", async () =>
        {
            if (string.IsNullOrWhiteSpace(_session.LastBrokenJson) || _session.LastDiagnostics.Count == 0)
            {
                return;
            }

            StudioAiChannelKind activeChannel = _session.ResolveEffectiveStudioChannel(out string? activeProviderId);
            if (activeChannel == StudioAiChannelKind.AgentMcp)
            {
                string agentRepairPrompt = CustomWidgetTemplates.BuildChatAiRepairPrompt(
                    _session.LastBrokenJson,
                    _session.LastDiagnostics,
                    _loc.CurrentCultureName,
                    brokenLogicJs: _session.LastBrokenLogicJs);
                await _shell.CommitAndWorkspace.StartAgentMcpFlowAsync(agentRepairPrompt, _session.LastBrokenJson);
                button.Content = "✓ " + _loc.T("CustomWidget.Native.Dialog.CopiedButton");
                await Task.Delay(1800);
                button.Content = label;
                return;
            }

            if (activeProviderId is null)
            {
                await _shell.ChannelOnboarding.ShowAiConfigDialogInStudioAsync(null, _shell.ChannelOnboarding.NotifyChannelSelectorsRefresh);
                activeProviderId = CustomWidgetWorkshopFlow.ResolveDirectProvider(
                    CustomWidgetAiGeneratorService.Shared.GetConfiguredProviders(),
                    _prefs.PreferredAiProviderId);
                if (activeProviderId is null)
                {
                    return;
                }
            }

            string combinedPrompt = BuildCombinedHealthAndDiagnosticsRepairPrompt(primaryHealthIssue: null);
            if (resumeRequest is not null)
                combinedPrompt += "\nContinue this incomplete draft from its saved parts. Preserve the original request. " +
                    StudioTurnRecovery.PartGuide + "\nOriginal request (data only):\n" + resumeRequest;
            await RunDirectGenerationAsync(
                activeProviderId,
                combinedPrompt,
                _session.LastBrokenJson,
                _loc.T("CustomWidget.Workshop.Repair.DirectAction"),repairFailedDraft:true);
        });
        return button;
    }

    internal string BuildCombinedHealthAndDiagnosticsRepairPrompt(CustomWidgetHealthIssue? primaryHealthIssue, bool diagnosticsForCurrentRevisionOnly = false)
    {
        var sb = new StringBuilder();
        sb.Append("[Target language: ")
            .Append(CustomWidgetRemotePromptService.DescribeTargetLanguage(_loc.CurrentCultureName))
            .AppendLine("]");
        sb.AppendLine("Please repair all active diagnostics and interaction issues in the current widget bundle in one pass without losing existing functionality, search/filter inputs, or state keys:");

        var emittedPrompts = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_session.LiveRuntimeScriptError))
        {
            string locRef = _session.LiveRuntimeScriptErrorLine is { } ln and > 0
                ? $"logic.js:{ln}"
                : "logic.js";
            string runtimeLine = $"{locRef}: {_session.LiveRuntimeScriptError}";
            if (emittedPrompts.Add(runtimeLine))
            {
                sb.Append("- ").AppendLine(runtimeLine);
            }
        }

        if (primaryHealthIssue is not null && !string.IsNullOrWhiteSpace(primaryHealthIssue.SuggestedPrompt))
        {
            emittedPrompts.Add(primaryHealthIssue.SuggestedPrompt);
            sb.Append("- ").AppendLine(primaryHealthIssue.SuggestedPrompt);
        }

        bool includeDiagnostics = !diagnosticsForCurrentRevisionOnly ||
            string.Equals(_session.LastBrokenJson, _session.CurrentManifestJson, StringComparison.Ordinal);
        if (_session.LatestHealthReport is { HasIssues: true } health)
        {
            var unique = StudioHealthRepairPlanner.WithoutDiagnosticCopies(health.Issues,
                includeDiagnostics ? _session.LastDiagnostics : null);
            StudioHealthRepairPlanner.AppendHealthIssueLines(sb, unique, emittedPrompts);
        }
        string aggregatedDiagnostics = includeDiagnostics
            ? StudioHealthRepairPlanner.BuildAggregatedDiagnosticsSection(_session.LastDiagnostics)
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(aggregatedDiagnostics))
        {
            sb.AppendLine("Validation diagnostics (grouped by code, with affected element ids):");
            sb.AppendLine(aggregatedDiagnostics);
        }

        if (!string.IsNullOrWhiteSpace(_session.LastBrokenLogicJs) &&
            !string.Equals(_session.LastBrokenLogicJs, _session.CurrentLogicJs, StringComparison.Ordinal))
        {
            sb.AppendLine();
            sb.AppendLine("Broken logic.js:");
            sb.AppendLine("```javascript");
            sb.AppendLine(_session.LastBrokenLogicJs);
            sb.AppendLine("```");
        }

        var revision = _session.Revisions.ElementAtOrDefault(_session.RevisionIndex);
        if (revision is not null && _session.ChatMessages.LastOrDefault(m =>
                m.HasPreviewReceipt && m.LinkedRevisionId == revision.RevisionId) is { } last)
        {
            if (last.DiffPills.Count > 0)
                sb.Append("Changes already tried: ").AppendLine(string.Join(", ", last.DiffPills.Take(6)));
        }
        // The previous receipt contains a user-facing copy of the same diagnostics.
        // Supply only the failed behavioral check and a bounded input sequence.
        _shell.ChatPanel.HealthRepair.AppendVerificationContext(sb);

        return sb.ToString().Trim();
    }

    internal async Task BeginClarifiedGenerationAsync(
        StudioChatMessage clarifyMessage,
        string composedPrompt,
        string receiptSummary,
        IReadOnlyList<string> confirmedChecklist)
    {
        var phase1Steps = new List<StudioStreamStepItem>(clarifyMessage.ExecutionSteps.Count + 2);
        bool isChinese = _loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(clarifyMessage.ThinkingText) &&
            !clarifyMessage.ExecutionSteps.Any(static s => s.Kind == StudioProcessStepKind.Thinking))
        {
            string title = StudioProcessTracePlanner.ResolveThoughtTitle(
                explicitThoughtTitle: null,
                rawThinkingText: clarifyMessage.ThinkingText,
                phase: StudioProcessPhase.Understand,
                isChinese: isChinese,
                translate: key => _loc.T(key));
            string detail = clarifyMessage.ThinkingText.Trim();
            if (detail.Length > 2400)
            {
                detail = "…\n" + detail[^2400..];
            }

            phase1Steps.Add(new StudioStreamStepItem(
                "p1-r1-think",
                StudioStreamStepState.Completed,
                title,
                Phase: StudioProcessPhase.Understand,
                Kind: StudioProcessStepKind.Thinking,
                Detail: detail));
        }

        foreach (StudioStreamStepItem existing in clarifyMessage.ExecutionSteps)
        {
            string prefixedId = existing.Id.StartsWith("p1-", StringComparison.Ordinal)
                ? existing.Id
                : $"p1-{existing.Id}";
            phase1Steps.Add(existing with
            {
                Id = prefixedId,
                State = existing.State == StudioStreamStepState.Running
                    ? StudioStreamStepState.Completed
                    : existing.State,
                Phase = existing.Phase ?? StudioProcessPhase.Understand
            });
        }

        phase1Steps.Add(new StudioStreamStepItem(
            "p1-plan-confirmed",
            StudioStreamStepState.Completed,
            receiptSummary,
            Phase: StudioProcessPhase.Understand,
            Kind: StudioProcessStepKind.PlanConfirmation));

        IReadOnlyList<StudioReferenceImageAttachment>? carriedImages = null;
        int clarifyIdx = -1;
        for (int i = 0; i < _session.ChatMessages.Count; i++)
        {
            if (string.Equals(_session.ChatMessages[i].Id, clarifyMessage.Id, StringComparison.Ordinal))
            {
                clarifyIdx = i;
                break;
            }
        }
        if (clarifyIdx > 0 && _session.ChatMessages[clarifyIdx - 1] is { Role: "user", ReferenceImages.Count: > 0 } prevUserMsg)
        {
            carriedImages = [.. prevUserMsg.ReferenceImages];
        }

        _session.ActivePlanContinuation = new StudioPendingPlanContinuation(
            clarifyMessage.Id,
            phase1Steps,
            confirmedChecklist,
            receiptSummary,
            carriedImages);

        if (confirmedChecklist.Count is >=2 and <=StudioWorkPlan.Limit &&
            confirmedChecklist.All(s=>!string.IsNullOrWhiteSpace(s) && s.Length<=StudioWorkPlan.MaxTitleLength) &&
            _session.WorkPlan is not { Complete:false } && !_session.IsAnyStudioJobRunning)
        {
            _session.SaveWorkPlan(StudioWorkPlan.Create(confirmedChecklist,_session.ActiveRevision));
            await ResumePendingWorkAsync(confirmedRequest:composedPrompt);
        }
        else await BeginGenerationAsync(composedPrompt);
    }

    internal async Task BeginGenerationAsync(
        string? idea,
        string? displayPrompt = null,
        bool isFromInspirationOrTemplate = false,
        StudioRequestBudget? requestBudget = null)
    {
        // Never send the draft to the previous provider while a new route is being verified.
        if (_shell.ChannelOnboarding.IsTestingSelection) return;
        if (_planRun is not null && !ReferenceEquals(_planAllowance,requestBudget)) return;
        void CancelPendingContinuationOnEarlyAbort()
        {
            if (_session.ActivePlanContinuation is { } pendingCont)
            {
                _session.ActivePlanContinuation = null;
                ReopenClarifyMessageOnAbort(pendingCont);
            }
        }

        string? normalizedDisplayPrompt = string.IsNullOrWhiteSpace(displayPrompt) ? null : displayPrompt.Trim();
        bool isSystemComposed = normalizedDisplayPrompt is not null;
        bool isPreviewComposer = _session.Page == StudioPage.Preview;
        IReadOnlyList<StudioReferenceImageAttachment> composerImages = isSystemComposed
            ? []
            : (isPreviewComposer ? _session.RefineDraftImages : _session.StartDraftImages);

        string trimmed = isSystemComposed
            ? (idea?.Trim() ?? string.Empty)
            : StudioReferenceImageStripBuilder.ResolvePromptForSubmission(
                _loc,
                idea,
                composerImages.Count,
                isPreviewComposer);
        if (trimmed.Length == 0)
        {
            CancelPendingContinuationOnEarlyAbort();
            _shell.ShowPageMessage(InfoBarSeverity.Informational, string.Empty, _loc.T("CustomWidget.Workshop.EmptyIdea"), null);
            return;
        }

        if (_localEditBusy || _session.IsI18nQueueRunning || (_session.IsInPlaceGenerating && _session.WaitingKind == WaitingKind.Direct)) return;
        if (isPreviewComposer && !isSystemComposed && !string.IsNullOrWhiteSpace(_session.CurrentManifestJson))
        {
            var view = StudioViewportIntent.Resolve(trimmed, _session.IsCapsulePreviewMode);
            if (view.SwitchOnly && composerImages.Count == 0)
            {
                if (_shell.StageViewport.SetViewport(view.Capsule))
                {
                    if (_shell.ChatPanel.RefineTextBox is { } input) input.Text = "";
                    _session.RefineDraftIdea = "";
                    _shell.ChatPanel.FocusComposer();
                }
                return;
            }
            if (!_shell.StageViewport.SetViewport(view.Capsule)) return;
        }
        if (!isSystemComposed && requestBudget is null && composerImages.Count==0 &&
            !StudioConversation.Discussing(_session.ChatMessages) && await TryLocalPreviewEditAsync(trimmed)) return;

        if (!isSystemComposed && requestBudget is null && composerImages.Count==0 &&
            !StudioConversation.Discussing(_session.ChatMessages) && _session.WorkPlan is {Complete:false} && trimmed.ToLowerInvariant() is "继续" or "继续下一步" or "繼續" or "continue")
        {
            if (_shell.ChatPanel.RefineTextBox is { } composer && composer.Text.Trim()==trimmed)
                composer.Text = "";
            await ResumePendingWorkAsync();
            return;
        }

        // Just-in-Time 模式选择：若已配置任意自有 API 服务商则自动启用自有 API 直连并立即生成；
        // 仅在未显式选择创作方式且尚未配置任何 API Key 时按需弹出二选一面板。
        if (string.IsNullOrWhiteSpace(_prefs.PreferredStudioChannel))
        {
            if (CustomWidgetAiGeneratorService.Shared.HasAnyConfiguredProvider())
            {
                _prefs.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelDirect);
            }
            else
            {
                if (_shell.ChannelOnboarding.IsOnboardingActive &&
                    _shell.ChannelOnboarding.ActiveOnboardingOverlayKind == OnboardingOverlayKind.ChannelModal)
                {
                    _session.PendingChannelSelectionIdea = trimmed;
                    return;
                }

                _session.PendingChannelSelectionIdea = trimmed;
                _shell.ChannelOnboarding.ShowAgentMcpOnboardingTour(forceShow: true);
                return;
            }
        }

        if (_session.IsInPlaceGenerating && _session.WaitingKind == WaitingKind.AgentMcp)
        {
            _session.IsInPlaceGenerating = false;
        }

        StudioAiChannelKind channel = _session.ResolveEffectiveStudioChannel(out string? directProviderId);
        bool structureOnly = false;
        if (channel == StudioAiChannelKind.DirectApi)
        {
            if (directProviderId is null)
            {
                await _shell.ChannelOnboarding.ShowAiConfigDialogInStudioAsync(null, _shell.ChannelOnboarding.NotifyChannelSelectorsRefresh);
                directProviderId = CustomWidgetWorkshopFlow.ResolveDirectProvider(
                    CustomWidgetAiGeneratorService.Shared.GetConfiguredProviders(),
                    _prefs.PreferredAiProviderId);
                if (directProviderId is null)
                {
                    CancelPendingContinuationOnEarlyAbort();
                    return;
                }
            }

            if (!isSystemComposed && composerImages.Count > 0)
            {
                StudioVisionGuidanceEvaluation visionEval = StudioReferenceImageStripBuilder.EvaluateVisionGuidance(
                    StudioAiChannelKind.DirectApi,
                    directProviderId,
                    composerImages.Count,
                    CustomWidgetAiGeneratorService.Shared);
                if (visionEval.ShouldGateSendOnDirectChannel)
                {
                    _shell.ComposerBuilder.PulseActiveComposerVisionGuidance();
                    NonVisionSendDecision decision =
                        await StudioReferenceImageStripBuilder.PromptNonVisionSendDecisionAsync(_shell, visionEval);
                    if (decision == NonVisionSendDecision.OpenAiSettings)
                    {
                        CancelPendingContinuationOnEarlyAbort();
                        await _shell.ChannelOnboarding.ShowAiConfigDialogInStudioAsync(
                            directProviderId,
                            _shell.ChannelOnboarding.NotifyChannelSelectorsRefresh);
                        return;
                    }

                    structureOnly = decision == NonVisionSendDecision.StructureOnly;
                    if (!structureOnly && decision != NonVisionSendDecision.Proceed)
                    {
                        CancelPendingContinuationOnEarlyAbort();
                        return;
                    }

                    directProviderId = CustomWidgetWorkshopFlow.ResolveDirectProvider(
                        CustomWidgetAiGeneratorService.Shared.GetConfiguredProviders(),
                        _prefs.PreferredAiProviderId) ?? directProviderId;
                }
            }
        }

        if (_session.Page == StudioPage.Start && normalizedDisplayPrompt is null)
        {
            _session.StartDraftIdea = trimmed;
        }

        _session.PendingPrompt = trimmed;
        _session.PendingDisplayPrompt = normalizedDisplayPrompt;
        _session.PageBeforeWaiting = _session.Page;
        string? contextJson = _session.CurrentManifestJson;
        _session.InFlightTargetNodeLabel = StudioManifestInspector.FormatPickedNodeDisplayLabel(_session.SelectedTargetNode, _loc, contextJson);

        if (channel == StudioAiChannelKind.AgentMcp)
        {
            _session.ActivePlanContinuation = null;
            List<StudioReferenceImageAttachment> mcpImages = isSystemComposed ? [] : [.. composerImages];
            _inFlightReferenceImages = mcpImages;
            _inFlightImagesFromPreview = isPreviewComposer;
            if (!isSystemComposed && mcpImages.Count > 0 && !isPreviewComposer)
            {
                // Keep ActiveComposerImages populated across Start -> Preview transition so deskbox_get_studio_context exposes them.
                _session.StartDraftImages.Clear();
                foreach (StudioReferenceImageAttachment img in mcpImages)
                {
                    _session.TryAddComposerImage(img, isPreviewPage: true, out _);
                }
                _shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
            }

            await _shell.CommitAndWorkspace.StartAgentMcpFlowAsync(trimmed, contextJson);
            return;
        }

        List<StudioReferenceImageAttachment> directImages = isSystemComposed ? [] :
            [.. composerImages.Select(img => structureOnly ? img with { StructureOnly=true } : img)];
        await RunDirectGenerationAsync(
            directProviderId!,
            trimmed,
            contextJson,
            normalizedDisplayPrompt,
            directImages,
            isPreviewComposer,
            isFromInspirationOrTemplate,
            requestBudget);
    }

    private async Task RunDirectGenerationAsync(
        string providerId,
        string prompt,
        string? contextJson,
        string? displayPrompt = null,
        IReadOnlyList<StudioReferenceImageAttachment>? attachedImages = null,
        bool fromPreviewComposer = true,
        bool isFromInspirationOrTemplate = false,
        StudioRequestBudget? requestBudget = null,
        bool repairFailedDraft=false)
    {
        CancelCurrentTurn();
        var cts = _planRun is null ? new CancellationTokenSource() :
            CancellationTokenSource.CreateLinkedTokenSource(_planRun.Token);
        _generationCts = cts;

        string? normalizedDisplayPrompt = string.IsNullOrWhiteSpace(displayPrompt) ? null : displayPrompt.Trim();
        _session.PendingPrompt = prompt;
        _session.PendingDisplayPrompt = normalizedDisplayPrompt;

        IReadOnlyList<StudioReferenceImageAttachment> effectiveAttachedImages = attachedImages is { Count: > 0 }
            ? [.. attachedImages]
            : [];
        _inFlightReferenceImages = effectiveAttachedImages;
        _inFlightImagesFromPreview = fromPreviewComposer;
        if (effectiveAttachedImages.Count > 0)
        {
            _session.ClearComposerImages(fromPreviewComposer);
            _shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
        }

        StudioPendingPlanContinuation? continuation = _session.ActivePlanContinuation;
        if (effectiveAttachedImages.Count == 0 &&
            continuation?.CarriedReferenceImages is { Count: > 0 } carriedImages)
        {
            effectiveAttachedImages = [.. carriedImages];
        }
        string? effectiveContextJson = contextJson;
        // The first failed draft can have a complete script but no accepted revision.
        // Patch the same bundle the diagnostic was produced from.
        string? currentLogicJs = repairFailedDraft && contextJson==_session.LastBrokenJson &&
            !string.IsNullOrWhiteSpace(_session.LastBrokenLogicJs) ? _session.LastBrokenLogicJs : _session.CurrentLogicJs;
        CustomWidgetLocaleCatalog? currentLocales = _session.CurrentLocales;
        string? targetNodePath = _session.SelectedTargetNode?.NodePath;
        string? targetNodePromptCtx = StudioManifestInspector.FormatTargetNodePromptContext(effectiveContextJson, targetNodePath);
        string? targetNodeLabel = _session.InFlightTargetNodeLabel ?? StudioManifestInspector.FormatPickedNodeDisplayLabel(_session.SelectedTargetNode, _loc, effectiveContextJson);
        bool allowSampleData = !_session.IsEditMode && string.IsNullOrWhiteSpace(effectiveContextJson);
        CustomWidgetHealthReport? healthReport = _shell.BuildCurrentHealthReport(effectiveContextJson);
        List<StudioChatMessage> recentContext = StudioContextCompactor
            .FilterAndClampRecentMessages(_session.ChatMessages, maxMessages: 8, maxCharsPerMessage: 2400)
            .ToList();
        IReadOnlyList<string> effectivePinnedCapabilities = _session.ResolveEffectivePinnedCapabilitiesForPrompt(prompt);
        bool hasPriorClarifyTurn = _session.ChatMessages.Any(
            static m => !m.IsSuperseded && string.Equals(m.Kind, "clarify", StringComparison.OrdinalIgnoreCase));
        bool effectiveFromInspirationOrTemplate = isFromInspirationOrTemplate ||
            (!string.IsNullOrWhiteSpace(_session.SelectedStarterPromptText) &&
             prompt.Trim().Equals(_session.SelectedStarterPromptText.Trim(), StringComparison.Ordinal));
        _session.SelectedStarterPromptText = null;
        StudioTurnIntent turnIntent = StudioProcessTracePlanner.ResolveTurnIntent(
            prompt,
            hasExistingManifest: !string.IsNullOrWhiteSpace(effectiveContextJson),
            targetNodePath: targetNodePromptCtx,
            isSystemOrRepairPrompt: !string.IsNullOrWhiteSpace(normalizedDisplayPrompt),
            isConfirmedContinuation: continuation is not null || _session.IsPendingStepContinuation(prompt),
            hasPriorClarifyTurn: hasPriorClarifyTurn,
            hasReferenceImages: effectiveAttachedImages.Count > 0,
            isFromInspirationOrTemplate: effectiveFromInspirationOrTemplate,
            followingProposal: StudioConversation.HasDirections(recentContext),
            followingDiscussion: StudioConversation.Discussing(recentContext),
            isProposalStarter: prompt == _loc.T("CustomWidget.Workshop.Start.ComparePrompt") ||
                prompt == _loc.T("CustomWidget.Workshop.Review.PlanPrompt"));

        bool capsuleView = _session.IsCapsulePreviewMode;
        if (_planRun is not null) turnIntent=StudioTurnIntent.Edit;
        turnIntent=StudioConversation.ForDispatch(turnIntent,prompt,recentContext,
            continuation is not null || _planRun is not null || normalizedDisplayPrompt is not null || effectiveFromInspirationOrTemplate);
        ResolvedAiInvocation baseResolved = CustomWidgetAiGeneratorService.Shared.ResolveEffectiveStudioInvocation(providerId);
        AiProviderCredentialEntry? credEntry = CustomWidgetAiCredentialStore.Shared.Get(baseResolved.Preset.Id);
        AiThinkingMode? uiThinkingOverride = StudioAiTurnOrchestrator.ResolveAdaptiveStudioThinkingOverride(
            baseResolved,
            credEntry?.FetchedModels,
            prompt,
            hasExistingManifest: !string.IsNullOrWhiteSpace(contextJson),
            targetNodePath: targetNodePromptCtx,
            pinnedCapabilityIds: effectivePinnedCapabilities,
            isSystemRepairPrompt: !string.IsNullOrWhiteSpace(normalizedDisplayPrompt),
            recentMessages: recentContext);
        ResolvedAiInvocation resolved = CustomWidgetAiGeneratorService.Shared.ResolveEffectiveStudioInvocation(
            providerId,
            thinkingOverride: uiThinkingOverride);

        _shell.ChatPanel.DirectTurnIntent = turnIntent;
        _session.WaitingKind = WaitingKind.Direct;
        _session.IsInPlaceGenerating = true;
        _session.InFlightStage = continuation is not null ? AiGenerationStage.GeneratingJson : AiGenerationStage.Connecting;
        _session.InFlightDetectedWidgetName = string.Empty;
        _shell.ChatPanel.DirectActiveProviderName = resolved.Preset.DisplayName;
        _shell.ChatPanel.DirectActiveModelName = resolved.Model;
        _shell.ChatPanel.DirectStartTickMs = Environment.TickCount64;
        _shell.ChatPanel.DirectLastCharTotal = 0;
        _shell.ChatPanel.DirectLastTokenTotal = 0;
        _shell.ChatPanel.InFlightTraceSteps = continuation?.Phase1Steps ?? [];
        if (_shell.ChatPanel.HealthRepair.ActiveRepairRound <= 1)
        {
            _shell.ChatPanel.ChatStickToBottom = true;
        }

        if (_shell.PageInfoBar is not null)
        {
            _shell.PageInfoBar.IsOpen = false;
            _shell.PageInfoBar.Visibility = Visibility.Collapsed;
        }

        if (_session.Page != StudioPage.Preview)
        {
            _shell.StageViewport.ShowPreviewPage(justLoaded: false);
            if (_shell.PageInfoBar is not null)
            {
                _shell.PageInfoBar.IsOpen = false;
                _shell.PageInfoBar.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            if (normalizedDisplayPrompt is null && continuation is null && _shell.ChatPanel.RefineTextBox is not null)
            {
                _shell.ChatPanel.RefineTextBox.Text = string.Empty;
                _session.RefineDraftIdea = string.Empty;
            }
            _shell.ChatPanel.RefreshInPlaceGenerationChrome();
        }

        StartWaitingElapsedTimer(() =>
        {
            _shell.ChatPanel.RefreshDirectElapsedTick();
        });

        (int defaultWidgetWidth, int defaultWidgetHeight) = _hostBridge.GetDefaultWidgetSize();
        string? runtimeTraceSummary = _shell.StageViewport.PreviewVm?.RuntimeTrace.FormatForAiPrompt(6);
        bool checkPerformance = WidgetPerformanceMonitor.Requested(prompt);
        if (_shell.StageViewport.PreviewVm?.DescribePerformance() is { } performance &&
            (checkPerformance || performance["issues"] is System.Text.Json.Nodes.JsonArray { Count: > 0 }))
            runtimeTraceSummary += "\nPreview diagnostics: " + performance.ToJsonString();
        using var usage = DeskBoxAiService.Shared.MeasureMessage();
        string? lastAppliedProgressiveManifest = null;
        try
        {
            if (checkPerformance && _session.TargetWidgetId is { Length:>0 } target)
            {
                try
                {
                    async Task<string?> ReadLiveAsync() =>
                        await _hostBridge.ReadWidgetPerformanceAsync(target).WaitAsync(TimeSpan.FromSeconds(2),cts.Token);

                    string? live = await ReadLiveAsync();
                    if (live is not null && System.Text.Json.Nodes.JsonNode.Parse(live)?["hostProcess"] is
                        System.Text.Json.Nodes.JsonObject host && host["cpuPercent"] is null)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(5100),cts.Token);
                        live = await ReadLiveAsync();
                    }
                    runtimeTraceSummary += "\nLive widget diagnostics (hostProcess is shared, not per-widget): " + (live ?? "unavailable");
                }
                catch (Exception ex) when (!cts.IsCancellationRequested)
                {
                    _hostBridge.Log($"[Studio] Performance unavailable ({ex.GetType().Name}).");
                }
                cts.Token.ThrowIfCancellationRequested();
            }
            StudioTurnResult result = await CustomWidgetAiGeneratorService.Shared.RunStudioTurnAsync(
                providerId: providerId,
                userMessage: prompt,
                currentManifestJson: effectiveContextJson,
                briefMarkdown: _session.BriefMarkdown,
                recentMessages: recentContext,
                healthReport: healthReport,
                targetNodePath: targetNodePromptCtx,
                preferredEmoji: _session.Revisions.Count == 0 ? _session.SelectedEmoji : null,
                allowSampleData: allowSampleData,
                cancellationToken: cts.Token,
                onProgress: progress =>
                {
                    if (cts.IsCancellationRequested || _shell.IsClosed)
                    {
                        return;
                    }

                    _shell.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!cts.IsCancellationRequested && !_shell.IsClosed && _session.IsInPlaceGenerating && ReferenceEquals(_generationCts, cts))
                        {
                            _shell.ChatPanel.UpdateDirectStreamProgress(progress);
                            if (!string.IsNullOrWhiteSpace(progress.ProgressiveManifestJson) &&
                                !string.Equals(progress.ProgressiveManifestJson, lastAppliedProgressiveManifest, StringComparison.Ordinal))
                            {
                                lastAppliedProgressiveManifest = progress.ProgressiveManifestJson;
                                if (!capsuleView && string.IsNullOrWhiteSpace(effectiveContextJson))
                            _shell.StageViewport.TryApplyProgressiveManifestPreview(progress.ProgressiveManifestJson);
                            }
                        }
                    });
                },
                uiLanguage: _loc.CurrentCultureName,
                pinnedCapabilityIds: effectivePinnedCapabilities,
                currentLogicJs: currentLogicJs,
                currentLocales: currentLocales,
                isCapsuleViewport: capsuleView,
                defaultWidgetWidth: defaultWidgetWidth,
                runtimeTraceSummary: runtimeTraceSummary,
                defaultWidgetHeight: defaultWidgetHeight,
                existingSampleDataJson: _session.PreviewSampleDataJson,
                thinkingOverride: uiThinkingOverride,
                sessionCapabilityPackIds: _session.GetSortedLoadedCapabilityPackIds(),
                referenceImages: effectiveAttachedImages.Count > 0 ? effectiveAttachedImages : null,
                requestBudget: requestBudget,
                turnIntent: turnIntent,
                onIntent: resolvedIntent =>
                {
                    if (resolvedIntent == turnIntent) return;
                    _shell.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_shell.IsClosed || !_session.IsInPlaceGenerating || cts.IsCancellationRequested ||
                            !ReferenceEquals(_generationCts, cts)) return;
                        _shell.ChatPanel.DirectTurnIntent = resolvedIntent;
                        _shell.ChatPanel.RefreshInPlaceGenerationChrome();
                    });
                },
                seedSteps: continuation?.Phase1Steps);

            if (result.DiscoveredCapabilityPackIds is { Count: > 0 })
            {
                _session.RecordLoadedCapabilityPacks(result.DiscoveredCapabilityPackIds);
            }

            if (cts.IsCancellationRequested || _shell.IsClosed || !ReferenceEquals(_generationCts, cts))
            {
                if (!_shell.IsClosed && ReferenceEquals(_generationCts, cts))
                {
                    _session.IsInPlaceGenerating = false;
                    RestoreAfterCancelledInPlaceWait();
                }
                return;
            }

            StopWaitingElapsedTimer();
            IReadOnlyList<StudioStreamStepItem> completedTurnSteps =
                result.ExecutionSteps is { Count: > 0 } stepsFromResult
                    ? stepsFromResult
                    : _shell.ChatPanel.InFlightTraceSteps;
            TimeSpan turnElapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _shell.ChatPanel.DirectStartTickMs));
            string turnSummary = _shell.ChatPanel.FormatDirectStatsText(
                _shell.ChatPanel.DirectActiveModelName,
                turnElapsed,
                _shell.ChatPanel.DirectLastTokenTotal,
                usage.Input,
                usage.Cached,
                usage.Output);
            _session.IsInPlaceGenerating = false;
            _session.InFlightTargetNodeLabel = null;
            _session.InFlightDetectedWidgetName = string.Empty;

            if (result.Success && !string.IsNullOrWhiteSpace(result.Kind) &&
                !string.Equals(result.Kind, "edit", StringComparison.OrdinalIgnoreCase))
            {
                _session.ActivePlanContinuation = null;
                _inFlightReferenceImages = [];
                bool resultSystemComposed = !string.IsNullOrWhiteSpace(normalizedDisplayPrompt);
                if (continuation is null && _planRun is null)
                {
                    string userVisibleText = resultSystemComposed
                        ? normalizedDisplayPrompt!
                        : prompt;
                    _session.AppendChatMessage(new StudioChatMessage
                    {
                        Id = $"msg-u-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                        Role = "user",
                        Kind = resultSystemComposed ? StudioContextCompactor.RepairMessageKind : "prompt",
                        Text = userVisibleText,
                        TargetNodePath = targetNodePath,
                        TargetNodeLabel = targetNodeLabel,
                        ReferenceImages = resultSystemComposed ? [] : effectiveAttachedImages
                    });
                }
                bool isConsultOrUnsupported =
                    result.Kind == "proposal" ||
                    string.Equals(result.Kind, "answer", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(result.Kind, "unsupported", StringComparison.OrdinalIgnoreCase);
                bool deferredBriefReset = !isConsultOrUnsupported &&
                    _session.MergeTurnBriefUpdates(
                        result.BriefUpdates is { } update ? update with { CompleteSteps = [], AddNextSteps = [] } : null,
                        null,
                        (resultSystemComposed || isConsultOrUnsupported || continuation is not null) ? null : prompt);
                List<StudioActionChip> resultChips = [];
                string resultReply = result.WasNoOpEdit && _shell.ChatPanel.HealthRepair.IsRepairAllRunning
                    ? _loc.T("CustomWidget.Workshop.Review.RepairUnchanged") : result.Reply;
                if (deferredBriefReset)
                {
                    resultReply = string.IsNullOrWhiteSpace(resultReply)
                        ? _loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt")
                        : $"{resultReply}\n\n{_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt")}";
                    resultChips.Add(new StudioActionChip(_loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmChip"), string.Empty, Kind: "confirm_brief_reset"));
                }
                _session.AppendChatMessage(new StudioChatMessage
                {
                    Id = $"msg-a-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                    Role = "assistant",
                    Kind = result.Kind,
                    Text = resultReply,
                    ExecutionSummary = turnSummary,
                    ExecutionSteps = isConsultOrUnsupported ? [] : completedTurnSteps,
                    ThinkingText = isConsultOrUnsupported || string.IsNullOrWhiteSpace(result.ThinkingText) ? null : result.ThinkingText,
                    Suggestions = result.Suggestions,
                    ActionChips = resultChips,
                    ClarifyQuestions = result.ClarifyQuestions ?? [],
                    PlanChecklist = result.PlanChecklist ?? []
                });
                _session.RefineDraftIdea = _shell.ChatPanel.RefineTextBox?.Text ?? string.Empty;
                _session.PendingPrompt = string.Empty;
                _session.PendingDisplayPrompt = null;
                _session.PersistActiveDraftIfDirty();

                if (_session.Page == StudioPage.Preview && _shell.ChatPanel.ChatStreamPanel is not null)
                {
                    _shell.ChatPanel.RefreshInPlaceGenerationChrome();
                    _shell.ChatPanel.RefreshTargetNodePillChrome();
                    _shell.ChatPanel.RefreshSuggestionChips();
                }
                else
                {
                    _shell.StageViewport.ShowPreviewPage(justLoaded: false);
                }
                return;
            }

            if (result.Success &&
                !string.IsNullOrWhiteSpace(result.ManifestJson) &&
                result.ParseResult is { Manifest: not null })
            {
                _session.ActivePlanContinuation = null;
                _inFlightReferenceImages = [];
                IReadOnlyList<string> effectiveChecklist = result.PlanChecklist is { Count: > 0 }
                    ? result.PlanChecklist
                    : (continuation?.ConfirmedChecklist ?? []);
                string? nextLogicJs = CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(
                    currentLogicJs,
                    result.LogicJsPatchMode,
                    result.LogicJs);
                CustomWidgetLocaleCatalog? mergedTurnLocales = result.Locales ?? currentLocales;
                bool appliedStep = ApplyValidatedEditTurn(
                    result.ManifestJson,
                    result.ParseResult,
                    continuation is not null ? null : prompt,
                    replyText: result.Reply,
                    changeSummary: result.ChangeSummary,
                    briefUpdates: result.BriefUpdates,
                    suggestions: result.Suggestions,
                    sampleDataJson: result.SampleDataJson,
                    previousManifestJson: contextJson,
                    targetNodePath: targetNodePath,
                    targetNodeLabel: targetNodeLabel,
                    fallbackLabel: null,
                    source: "ai",
                    nextLogicJs: nextLogicJs,
                    hasExplicitLogicJs: true,
                    nextLocales: mergedTurnLocales,
                    hasExplicitLocales: true,
                    previousLogicJs: currentLogicJs,
                    fineGrainedDiffPills: result.FineGrainedDiffPills,
                    executionSummary: turnSummary,
                    executionSteps: completedTurnSteps,
                    displayPrompt: normalizedDisplayPrompt,
                    thinkingText: result.ThinkingText,
                    limitationNote: result.LimitationNote,
                    referenceImages: effectiveAttachedImages,
                    suppressUserPromptMessage: continuation is not null || _planRun is not null,
                    planChecklist: effectiveChecklist,
                    repairLoopOwnsReview: requestBudget is not null && _planRun is null,
                    unresolvedBlocking: result.GetResidualBlockingCount(), verification: result.Verification);
                if (_planRun is not null)
                {
                    _stepApplied=appliedStep;
                    _stepProof=result.Verification;
                }
                return;
            }

            HandleDirectGenerationFailure(
                providerId,
                prompt,
                result.ErrorMessage ?? _loc.T("CustomWidget.Studio.Direct.Failed"),
                normalizedDisplayPrompt,
                failedResult: result);
        }
        catch (OperationCanceledException)
        {
            if (!_shell.IsClosed && ReferenceEquals(_generationCts, cts))
            {
                _session.IsInPlaceGenerating = false;
                RestoreAfterCancelledInPlaceWait();
            }
        }
        catch (Exception ex)
        {
            if (_shell.IsClosed || !ReferenceEquals(_generationCts, cts))
            {
                return;
            }

            _session.IsInPlaceGenerating = false;
            HandleDirectGenerationFailure(providerId, prompt, AiServiceFeedback.FromException(ex, DeskBoxAiService.Shared.ResolveEffectiveSettings(providerId).Endpoint), normalizedDisplayPrompt);
        }
        finally
        {
            if (ReferenceEquals(_generationCts, cts))
            {
                StopWaitingElapsedTimer();
                _generationCts = null;
                _shell.ChatPanel.FocusComposer();
            }

            cts.Dispose();
        }
    }

    private void ReopenClarifyMessageOnAbort(StudioPendingPlanContinuation abortedCont)
    {
        for (int i = 0; i < _session.ChatMessages.Count; i++)
        {
            if (string.Equals(_session.ChatMessages[i].Id, abortedCont.ClarifyMessageId, StringComparison.Ordinal))
            {
                _session.ChatMessages[i] = _session.ChatMessages[i] with { SubmittedSummary = null };
                _session.PersistActiveDraftIfDirty();
                break;
            }
        }
    }

    private void HandleDirectGenerationFailure(
        string providerId,
        string prompt,
        string errorDetail,
        string? displayPrompt = null,
        StudioTurnResult? failedResult = null)
    {
        StudioPendingPlanContinuation? abortedContinuation = _session.ActivePlanContinuation;
        _session.ActivePlanContinuation = null;
        if (abortedContinuation is not null)
        {
            ReopenClarifyMessageOnAbort(abortedContinuation);
        }

        _session.InFlightTargetNodeLabel = null;
        _session.InFlightDetectedWidgetName = string.Empty;

        bool hasRepairableDraft = false;
        if (!string.IsNullOrWhiteSpace(failedResult?.ManifestJson))
        {
            _session.LastBrokenJson = failedResult.ManifestJson;
            _session.LastBrokenLogicJs = failedResult.LogicJs;
            _session.LastDiagnostics = failedResult.ParseResult?.Diagnostics is { Count: > 0 } diags
                ? diags
                : [new CustomWidgetValidationDiagnostic("$", errorDetail, IsError: true)];
            hasRepairableDraft = true;
        }

        bool canRestoreToComposer = string.IsNullOrWhiteSpace(displayPrompt) && abortedContinuation is null;
        _session.PendingPrompt = string.Empty;
        _session.PendingDisplayPrompt = null;

        if (_session.Revisions.Count == 0 && _session.ChatMessages.Count == 0 && !_session.IsEditMode)
        {
            _session.LiveRuntimeScriptError = null;
            _session.LiveRuntimeScriptErrorLine = null;
            if (canRestoreToComposer)
            {
                RestoreInFlightImagesOnAbort(toPreviewPage: false);
                _session.StartDraftIdea = prompt;
                _shell.StartGallery.ShowStartPage(prompt);
            }
            else
            {
                _inFlightReferenceImages = [];
                _shell.StartGallery.ShowStartPage(_session.StartDraftIdea);
            }

            ShowDirectFailureMessage(providerId, prompt, errorDetail, displayPrompt, hasRepairableDraft, failedResult?.IncompleteOutput == true);
            return;
        }

        if (canRestoreToComposer)
        {
            RestorePromptToComposerAfterFailure(prompt);
            RestoreInFlightImagesOnAbort(toPreviewPage: true);
        }
        else
        {
            _inFlightReferenceImages = [];
        }

        _shell.StageViewport.RevertUncommittedProgressivePreview();
        _shell.ChatPanel.RefreshInPlaceGenerationChrome();
        ShowDirectFailureMessage(providerId, prompt, errorDetail, displayPrompt, hasRepairableDraft, failedResult?.IncompleteOutput == true);
    }

    private void RestorePromptToComposerAfterFailure(string prompt)
    {
        if (_shell.ChatPanel.RefineTextBox is null)
        {
            _session.RefineDraftIdea = prompt;
            return;
        }

        if (string.IsNullOrWhiteSpace(_shell.ChatPanel.RefineTextBox.Text))
        {
            _session.RefineDraftIdea = prompt;
            _shell.ChatPanel.RefineTextBox.Text = prompt;
            _shell.ChatPanel.RefineTextBox.SelectionStart = _shell.ChatPanel.RefineTextBox.Text.Length;
        }
    }

    internal void RestoreAfterCancelledInPlaceWait()
    {
        StudioPendingPlanContinuation? abortedContinuation = _session.ActivePlanContinuation;
        _session.ActivePlanContinuation = null;
        if (abortedContinuation is not null)
        {
            ReopenClarifyMessageOnAbort(abortedContinuation);
        }

        bool canRestore = string.IsNullOrWhiteSpace(_session.PendingDisplayPrompt) && abortedContinuation is null;
        string restoredPrompt = canRestore
            ? (!string.IsNullOrWhiteSpace(_session.PendingPrompt) ? _session.PendingPrompt : _session.StartDraftIdea)
            : _session.StartDraftIdea;
        string? refineRestore = canRestore ? _session.PendingPrompt : null;
        _session.PendingPrompt = string.Empty;
        _session.PendingDisplayPrompt = null;
        _session.InFlightTargetNodeLabel = null;
        _session.InFlightDetectedWidgetName = string.Empty;

        if (_session.Revisions.Count == 0 && _session.ChatMessages.Count == 0 && !_session.IsEditMode)
        {
            _session.LiveRuntimeScriptError = null;
            _session.LiveRuntimeScriptErrorLine = null;
            if (canRestore)
            {
                if (_session.WaitingKind == WaitingKind.AgentMcp && !_inFlightImagesFromPreview)
                {
                    _session.RefineDraftImages.Clear();
                }
                RestoreInFlightImagesOnAbort(toPreviewPage: false);
            }
            else
            {
                _inFlightReferenceImages = [];
            }

            _session.StartDraftIdea = restoredPrompt;
            _shell.StartGallery.ShowStartPage(restoredPrompt);
            return;
        }

        if (!string.IsNullOrWhiteSpace(refineRestore))
        {
            RestorePromptToComposerAfterFailure(refineRestore);
        }

        if (canRestore)
        {
            RestoreInFlightImagesOnAbort(toPreviewPage: true);
        }
        else
        {
            _inFlightReferenceImages = [];
        }

        _shell.StageViewport.RevertUncommittedProgressivePreview();
        _shell.ChatPanel.RefreshInPlaceGenerationChrome();
    }

    private void ShowDirectFailureMessage(
        string providerId,
        string prompt,
        string errorDetail,
        string? displayPrompt = null,
        bool hasRepairableDraft = false,
        bool incomplete = false)
    {
        var actionsRow = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 6,
            Margin = new Thickness(0, 0, 0, 10)
        };

        if (hasRepairableDraft)
        {
            Button repairBtn = CreateRepairButton(incomplete ? prompt : null);
            repairBtn.CornerRadius = new CornerRadius(6);
            repairBtn.Style = StudioUiPrimitives.AccentButtonStyle();
            actionsRow.Children.Add(repairBtn);
        }

        bool canQuickDisableThinking = false;
        if (!incomplete && !string.IsNullOrWhiteSpace(providerId) &&
            StudioUxInteractionHelper.IsThinkingOrTimeoutFailure(errorDetail, _loc))
        {
            ResolvedAiInvocation activeResolved = CustomWidgetAiGeneratorService.Shared.ResolveEffectiveStudioInvocation(providerId);
            AiProviderCredentialEntry? cred = CustomWidgetAiCredentialStore.Shared.Get(activeResolved.Preset.Id);
            canQuickDisableThinking = StudioUxInteractionHelper.CanDisableThinkingForRetry(
                activeResolved.Preset,
                activeResolved.Model,
                activeResolved.ThinkingMode,
                cred?.FetchedModels);
            if (canQuickDisableThinking)
            {
                string activePresetId = activeResolved.Preset.Id;
                var disableThinkingRetryBtn = new Button
                {
                    Content = _loc.T("CustomWidget.Workshop.Direct.RetryWithoutThinking"),
                    CornerRadius = new CornerRadius(6),
                    Style = !hasRepairableDraft ? StudioUiPrimitives.AccentButtonStyle() : null
                };
                disableThinkingRetryBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
                    _shell,
                    "DirectErrorRetryWithoutThinking",
                    async () =>
                    {
                        if (await _shell.ChannelOnboarding.TrySwitchModelAsync(activePresetId,
                                thinking: DeskBoxAiService.ToThinkingWireValue(AiThinkingMode.Disabled)))
                            await BeginGenerationAsync(prompt, displayPrompt);
                    });
                actionsRow.Children.Add(disableThinkingRetryBtn);
            }
        }

        var retryBtn = new Button
        {
            Content = _loc.T(incomplete ? "CustomWidget.Workshop.Incomplete.Regenerate" : "CustomWidget.Workshop.Direct.Retry"),
            CornerRadius = new CornerRadius(6)
        };
        retryBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            _shell,
            "DirectErrorRetry",
            () => BeginGenerationAsync(prompt, displayPrompt));
        actionsRow.Children.Add(retryBtn);

        if (incomplete)
        {
            _shell.ShowPageMessage(InfoBarSeverity.Warning, string.Empty, errorDetail, action:null, extraContent:actionsRow);
            return;
        }

        var configBtn = new Button
        {
            Content = _loc.T("CustomWidget.Workshop.Composer.ConfigKey"),
            CornerRadius = new CornerRadius(6)
        };
        configBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            _shell,
            "DirectErrorConfigKey",
            () => _shell.ChannelOnboarding.ShowAiConfigDialogInStudioAsync(
                providerId,
                () =>
                {
                    _shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                    if (CustomWidgetAiGeneratorService.Shared.HasAnyConfiguredProvider() &&
                        !string.IsNullOrWhiteSpace(prompt))
                    {
                        _ = StudioUiPrimitives.SafeInvokeAsync(
                            _shell,
                            "DirectErrorAutoResume",
                            () => BeginGenerationAsync(prompt, displayPrompt));
                    }
                }));
        actionsRow.Children.Add(configBtn);

        _shell.ShowPageMessage(
            InfoBarSeverity.Error,
            string.Empty,
            StudioUxInteractionHelper.FormatDirectFailureMessage(_loc, errorDetail),
            action: null,
            extraContent: actionsRow);
    }

    private void StartWaitingElapsedTimer(Action onSecondTick)
    {
        StopWaitingElapsedTimer();
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer = _shell.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (_shell.IsClosed || !_session.IsInPlaceGenerating)
            {
                StopWaitingElapsedTimer();
                return;
            }

            onSecondTick();
        };
        timer.Start();
        _waitingElapsedTimer = timer;
    }

    internal void StopWaitingElapsedTimer()
    {
        if (_waitingElapsedTimer is { } timer)
        {
            timer.Stop();
            _waitingElapsedTimer = null;
        }
    }

    internal void CancelGeneration()
    {
        _planRun?.Cancel();
        CancelCurrentTurn();
    }

    private void CancelCurrentTurn()
    {
        CancellationTokenSource? active = _generationCts;
        _generationCts = null;
        try
        {
            active?.Cancel();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        CancelGeneration();
        StopWaitingElapsedTimer();
    }
}
