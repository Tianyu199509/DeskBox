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
    private readonly DeskBoxAiService _aiService;
    private readonly CustomWidgetNetworkSourceEngine? _networkSourceEngine;
    private readonly CustomWidgetDiagnosticArchive? _diagnosticArchive;
    private readonly StudioPreFlightProbeService _preFlightProbe;

    internal Action<int, IReadOnlyList<AiChatTurnMessage>>? OnRoundStructuredTurnsInspection { get; set; }

    internal StudioAiTurnOrchestrator(
        DeskBoxAiService aiService,
        CustomWidgetNetworkSourceEngine? networkSourceEngine,
        CustomWidgetDiagnosticArchive? diagnosticArchive,
        StudioPreFlightProbeService preFlightProbe)
    {
        _aiService = aiService;
        _networkSourceEngine = networkSourceEngine;
        _diagnosticArchive = diagnosticArchive;
        _preFlightProbe = preFlightProbe;
    }

    internal StudioTurnResult FinalizeStudioTurnResult(
        StudioTurnResult result,
        ResolvedAiInvocation resolved,
        long elapsedMs,
        string userMessage,
        int llmCallsUsed,
        int toolRoundsUsed,
        int repairRoundsUsed,
        StudioTurnGateOutcome? gateOutcome = null,
        string? turnId = null)
    {
        IReadOnlyList<CustomWidgetValidationDiagnostic> rawDiags = result.ParseResult?.Diagnostics ?? [];
        string? manifestId = result.ParseResult?.Manifest?.Id;
        bool shouldArchive = !result.Success || string.Equals(result.Kind, "edit", StringComparison.OrdinalIgnoreCase);
        RecordAndLogTurnExit(
            mode: "studio",
            kind: result.Kind,
            recordToArchive: shouldArchive,
            success: result.Success,
            wasAutoRepaired: result.WasAutoRepaired,
            manifestId: manifestId,
            resolved: resolved,
            llmCallsUsed: llmCallsUsed,
            toolRoundsUsed: toolRoundsUsed,
            repairRoundsUsed: repairRoundsUsed,
            elapsedMs: elapsedMs,
            userPrompt: userMessage,
            summaryOrError: result.Success ? result.ChangeSummary : (result.ErrorMessage ?? result.Reply),
            rawDiags: rawDiags,
            manifestJson: result.ManifestJson,
            logicJs: result.LogicJs,
            errorForLog: result.ErrorMessage,
            gateOutcome: gateOutcome,
            turnId: turnId);
        return result.AttachGateOutcome(gateOutcome);
    }

    internal void RecordAndLogTurnExit(
        string mode,
        string kind,
        bool recordToArchive,
        bool success,
        bool wasAutoRepaired,
        string? manifestId,
        ResolvedAiInvocation resolved,
        int llmCallsUsed,
        int toolRoundsUsed,
        int repairRoundsUsed,
        long elapsedMs,
        string? userPrompt,
        string? summaryOrError,
        IReadOnlyList<CustomWidgetValidationDiagnostic> rawDiags,
        string? manifestJson,
        string? logicJs,
        string? errorForLog,
        StudioTurnGateOutcome? gateOutcome = null,
        string? turnId = null)
    {
        var diagMessages = new List<string>(Math.Min(rawDiags.Count, 8));
        foreach (CustomWidgetValidationDiagnostic d in rawDiags)
        {
            if (diagMessages.Count >= 8)
            {
                break;
            }

            diagMessages.Add($"{(d.IsError ? "ERR" : "WARN")} {d.Code} {d.Path}: {d.Message}");
        }

        string safeErr = CustomWidgetDiagnosticArchive.ScrubSensitiveText(errorForLog, 160);
        App.Log(
            $"[StudioAI] TurnDone mode={mode} kind={kind} ok={success} provider={resolved.Preset.Id} model={resolved.Model} thinking={resolved.ThinkingMode} llm={llmCallsUsed} tools={toolRoundsUsed} repairs={repairRoundsUsed} autoRepaired={wasAutoRepaired} widgetId={manifestId ?? "(none)"} elapsedMs={elapsedMs} diags={diagMessages.Count} err={safeErr}{FormatTurnDoneQualitySuffix(gateOutcome)} turn={turnId}");

        if (!recordToArchive || _diagnosticArchive is null)
        {
            return;
        }

        string eventKind = string.Equals(mode, "studio", StringComparison.Ordinal)
            ? $"studio-{kind}"
            : mode;
        _diagnosticArchive.Record(new StudioDiagnosticArchiveEntry(
            EntryId: string.Empty,
            CreatedAtUtc: string.Empty,
            EventKind: eventKind,
            WidgetId: null,
            ManifestId: manifestId,
            ProviderId: resolved.Preset.Id,
            Model: resolved.Model,
            ThinkingMode: resolved.ThinkingMode.ToString(),
            Success: success,
            WasAutoRepaired: wasAutoRepaired,
            LlmCalls: llmCallsUsed,
            ToolRounds: toolRoundsUsed,
            RepairRounds: repairRoundsUsed,
            ElapsedMs: elapsedMs,
            UserPrompt: userPrompt ?? string.Empty,
            SummaryOrError: summaryOrError ?? string.Empty,
            Diagnostics: diagMessages,
            ManifestJson: manifestJson ?? string.Empty,
            LogicJs: logicJs));
    }


    public ResolvedAiInvocation ResolveEffectiveSettings(
        string providerId,
        string? endpointOverride = null,
        string? modelOverride = null,
        string? apiKeyOverride = null,
        AiThinkingMode? thinkingOverride = null) =>
        _aiService.ResolveEffectiveSettings(
            providerId,
            endpointOverride,
            modelOverride,
            apiKeyOverride,
            thinkingOverride);

    public ResolvedAiInvocation ResolveEffectiveStudioInvocation(
        string providerId,
        string? endpointOverride = null,
        string? modelOverride = null,
        string? apiKeyOverride = null,
        AiThinkingMode? thinkingOverride = null) =>
        _aiService.CoerceSafeStudioAuthoringInvocation(ResolveEffectiveSettings(
            providerId,
            endpointOverride,
            modelOverride,
            apiKeyOverride,
            thinkingOverride));

    internal static string? ResolveTurnErrorMessage(
        string? transportError,
        CancellationToken userCancellationToken) =>
        userCancellationToken.IsCancellationRequested
            ? Localized.T("CustomWidget.AiApi.Error.GenerationCancelled")
            : transportError;

    internal static string BuildProbeHttpCacheKey(StudioAgenticActionRequest req)
    {
        string method = (req.Method ?? "GET").Trim().ToUpperInvariant();
        string url = (req.Url ?? string.Empty).Trim();
        string headers = req.Headers is { Count: > 0 }
            ? string.Join("&", req.Headers
                .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static kv => $"{kv.Key.Trim().ToLowerInvariant()}={kv.Value}"))
            : string.Empty;
        return $"{method}|{url}|{headers}|{req.Body ?? string.Empty}";
    }

    internal static int EstimateStructuredTurnsChars(IReadOnlyList<AiChatTurnMessage> turns)
    {
        int total = 0;
        foreach (AiChatTurnMessage message in turns) total += EstimateMessageChars(message);
        return total;
    }

    internal static int EstimateMessageChars(AiChatTurnMessage message)
    {
        int total = 48 + (message.Content?.Length ?? 0) + (message.ReasoningContent?.Length ?? 0) +
                    (message.Images?.Count ?? 0) * 4000;
        if (message.ToolCalls is not null)
            foreach (AiToolCallSpec call in message.ToolCalls) total += 32 + call.Name.Length + call.ArgumentsJson.Length;
        return total;
    }

    internal static List<AiChatImagePart> LoadTurnReferenceImageParts(
        IReadOnlyList<StudioReferenceImageAttachment>? referenceImages,
        string? fallbackDataDirectory = null)
    {
        var loadedParts = new List<AiChatImagePart>();
        if (referenceImages is not { Count: > 0 })
        {
            return loadedParts;
        }

        string? widgetsRoot = null;
        string? defaultDraftAttachmentsDir = null;
        try
        {
            string baseDataDir = !string.IsNullOrWhiteSpace(fallbackDataDirectory)
                ? fallbackDataDirectory
                : DeskBoxDataPathService.Current.DataDirectory;
            if (!string.IsNullOrWhiteSpace(baseDataDir))
            {
                widgetsRoot = Path.Combine(baseDataDir, CustomWidgetDataStore.SubdirectoryName);
                defaultDraftAttachmentsDir = Path.Combine(
                    widgetsRoot,
                    CustomWidgetStudioSessionStore.CreateDraftFolderName,
                    StudioReferenceImageAttachment.SubdirectoryName);
            }
        }
        catch
        {
        }

        foreach (StudioReferenceImageAttachment att in referenceImages)
        {
            if (loadedParts.Count >= StudioReferenceImageAttachment.MaxAttachmentsPerTurn)
            {
                break;
            }

            if (att is null)
            {
                continue;
            }

            AiChatImagePart? part = StudioImageAttachmentProcessor.TryLoadAsChatImagePart(att, defaultDraftAttachmentsDir);
            if (part is null && !string.IsNullOrWhiteSpace(widgetsRoot) && Directory.Exists(widgetsRoot))
            {
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(widgetsRoot))
                    {
                        string candidateAttachmentsDir = Path.Combine(dir, StudioReferenceImageAttachment.SubdirectoryName);
                        part = StudioImageAttachmentProcessor.TryLoadAsChatImagePart(att, candidateAttachmentsDir);
                        if (part is not null)
                        {
                            break;
                        }
                    }
                }
                catch
                {
                }
            }

            if (part is not null)
            {
                loadedParts.Add(part);
            }
        }

        return loadedParts;
    }

    internal static (int Width, int Height) ResolveHostDefaultWidgetSize(int? widthOverride, int? heightOverride)
    {
        double rawW = widthOverride ?? SettingsService.DefaultWidgetWidth;
        double rawH = heightOverride ?? SettingsService.DefaultWidgetHeight;
        int w = Math.Clamp((int)Math.Round(double.IsFinite(rawW) && rawW > 0 ? rawW : SettingsService.DefaultWidgetWidth), 180, 1200);
        int h = Math.Clamp((int)Math.Round(double.IsFinite(rawH) && rawH > 0 ? rawH : SettingsService.DefaultWidgetHeight), 80, 1200);
        return (w, h);
    }

    public Task<StudioTurnResult> RunStudioTurnAsync(
        string providerId,
        string userMessage,
        string? currentManifestJson = null,
        string? briefMarkdown = null,
        IReadOnlyList<StudioChatMessage>? recentMessages = null,
        CustomWidgetHealthReport? healthReport = null,
        string? targetNodePath = null,
        string? preferredEmoji = null,
        bool allowSampleData = false,
        CancellationToken cancellationToken = default,
        Action<AiGenerationStreamProgress>? onProgress = null,
        string? uiLanguage = null,
        CustomWidgetEffectivePromptPack? promptPackOverride = null,
        IReadOnlyList<string>? pinnedCapabilityIds = null,
        string? currentLogicJs = null,
        CustomWidgetLocaleCatalog? currentLocales = null,
        bool isCapsuleViewport = false,
        int? defaultWidgetWidth = null,
        int? defaultWidgetHeight = null,
        string? existingSampleDataJson = null,
        AiThinkingMode? thinkingOverride = null,
        string? runtimeTraceSummary = null,
        IReadOnlyList<string>? sessionCapabilityPackIds = null,
        IReadOnlyList<StudioReferenceImageAttachment>? referenceImages = null,
        bool requirePlanConfirmation = false,
        IReadOnlyList<StudioStreamStepItem>? seedSteps = null,
        StudioTurnIntent? turnIntent = null,
        StudioRequestBudget? requestBudget = null,
        Action<StudioTurnIntent>? onIntent = null) =>
        new TurnExecution(
            this,
            providerId,
            userMessage,
            currentManifestJson,
            briefMarkdown,
            recentMessages,
            healthReport,
            targetNodePath,
            preferredEmoji,
            allowSampleData,
            cancellationToken,
            onProgress,
            uiLanguage,
            promptPackOverride,
            pinnedCapabilityIds,
            currentLogicJs,
            currentLocales,
            isCapsuleViewport,
            defaultWidgetWidth,
            defaultWidgetHeight,
            existingSampleDataJson,
            thinkingOverride,
            runtimeTraceSummary,
            sessionCapabilityPackIds,
            referenceImages,
            requirePlanConfirmation,
            seedSteps,
            turnIntent,
            requestBudget ?? new StudioRequestBudget(),
            onIntent).RunAsync();

    private static string CompactOneLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return CustomWidgetDiagnosticArchive.ScrubSensitiveText(singleLine, maxLength);
    }

    internal static bool IsTruncatedJsonError(string? err)
    {
        if (string.IsNullOrWhiteSpace(err))
        {
            return false;
        }

        // Extra tokens after a complete JSON object are malformed syntax, not a cut-off response.
        if (err.Contains("after a single JSON value", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("Expected end of data.",StringComparison.OrdinalIgnoreCase) &&
            !err.Contains("reached end of data",StringComparison.OrdinalIgnoreCase)) return false;
        return err.Contains("end of data", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("end of the json payload", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("unterminated", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("unexpected end", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("incomplete", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("unclosed", StringComparison.OrdinalIgnoreCase);
    }

    internal static void UpdateToolResultContent(
        List<(string Id, string Name, string Content, bool TruncatedArgs)> results,
        string? callId,
        string newContent)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return;
        }

        for (int i = 0; i < results.Count; i++)
        {
            if (string.Equals(results[i].Id, callId, StringComparison.Ordinal))
            {
                results[i] = (results[i].Id, results[i].Name, newContent, false);
                return;
            }
        }
    }

    internal static void AppendToolTurnMessages(
        List<AiChatTurnMessage> structuredTurns,
        bool usedNativeCallArray,
        string assistantReply,
        string thinkingReply,
        IReadOnlyList<AiToolCallSpec> activeCalls,
        List<(string Id, string Name, string Content, bool TruncatedArgs)> toolResults,
        string? extraHint = null)
    {
        var broken = toolResults.Where(result => result.TruncatedArgs ||
            result.Content.StartsWith("Tool error",StringComparison.OrdinalIgnoreCase) ||
            result.Content.StartsWith("Preview unavailable:",StringComparison.OrdinalIgnoreCase) ||
            result.Content.Contains("from incomplete write_bundle.",StringComparison.Ordinal))
            .Select(result=>result.Id).ToHashSet(StringComparer.Ordinal);
        if (broken.Count > 0)
        {
            activeCalls = activeCalls.Select(call=>broken.Contains(call.Id)
                ? call with { ArgumentsJson = "{\"_incomplete\":true}" } : call).ToArray();
            assistantReply = "[Incomplete tool payload omitted. Use the host receipt.]";
            thinkingReply = string.Empty;
        }
        if (usedNativeCallArray)
        {
            structuredTurns.Add(new AiChatTurnMessage(
                "assistant",
                string.IsNullOrWhiteSpace(assistantReply) ? null : assistantReply,
                string.IsNullOrWhiteSpace(thinkingReply) ? null : thinkingReply,
                activeCalls));
            for (int i = 0; i < toolResults.Count; i++)
            {
                var res = toolResults[i];
                string content = extraHint is null || i != toolResults.Count - 1 ? res.Content : $"{res.Content}\n{extraHint}";
                structuredTurns.Add(new AiChatTurnMessage("tool", content, ToolCallId: res.Id, ToolName: res.Name));
            }
            return;
        }

        structuredTurns.Add(new AiChatTurnMessage("assistant", assistantReply, thinkingReply));
        var sb = new StringBuilder();
        foreach (var res in toolResults)
        {
            sb.AppendLine(res.Content);
        }
        if (extraHint is not null)
        {
            sb.AppendLine(extraHint);
        }
        structuredTurns.Add(new AiChatTurnMessage("user", sb.ToString().TrimEnd()));
    }

    internal static void SalvageCompleteBlocksIntoWorkspace(
        string partialVisibleReply,
        StudioWorkspaceEngine workspace,
        ref bool workspaceMutated)
    {
        Dictionary<string, List<string>> blocks = StudioTurnResponseParser.ExtractTaggedFencedBlocks(partialVisibleReply, out _);
        if (blocks.TryGetValue("deskbox-manifest", out List<string>? manifestBlocks) && manifestBlocks.Count > 0)
        {
            string candidate = manifestBlocks[^1].Trim();
            if (workspace.ReplaceManifestJson(candidate).Succeeded)
            {
                workspaceMutated = true;
            }
        }

        if (blocks.TryGetValue("deskbox-script", out List<string>? scriptBlocks) && scriptBlocks.Count > 0)
        {
            string js = scriptBlocks[^1];
            if (!string.IsNullOrWhiteSpace(js) && CustomWidgetScriptEngine.Compile(js).IsSuccess)
            {
                workspace.SetLogicJs(js);
                workspaceMutated = true;
            }
        }
    }

    internal static string BuildTruncatedContinuationPrompt(bool hasManifest, bool hasScript, bool isChinese)
    {
        if (isChinese)
        {
            return $"你的上一条回复在输出中途达到长度上限（finish_reason=length）被截断。工作区现状：manifest={hasManifest}, script={hasScript}。请**不要从头重写已保存部分**，优先用 `edit_manifest` / `patch_script` / `finish_turn`（或仅补全缺失的代码块）接续完成剩余内容。";
        }

        return $"Your previous response was truncated at max_tokens (finish_reason=length). Current workspace state: manifest={hasManifest}, script={hasScript}. Do NOT regenerate completed sections from scratch; continue incrementally using `edit_manifest` / `patch_script` / `finish_turn` (or emit only the missing blocks).";
    }

    private static string ExtractProbeFailureSummary(string probeResultText)
    {
        foreach (string rawLine in probeResultText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("- Error:", StringComparison.Ordinal) ||
                line.StartsWith("- Status:", StringComparison.Ordinal))
            {
                return line.TrimStart('-', ' ');
            }
        }

        return "probe_http returned ok=false";
    }

    public static AiThinkingMode? ResolveAdaptiveStudioThinkingOverride(
        ResolvedAiInvocation baseResolved,
        IReadOnlyList<string>? fetchedModels,
        string? userPrompt,
        bool hasExistingManifest,
        string? targetNodePath,
        IReadOnlyCollection<string>? pinnedCapabilityIds,
        bool isSystemRepairPrompt = false,
        IReadOnlyList<StudioChatMessage>? recentMessages = null)
    {
        _ = pinnedCapabilityIds;
        bool canSwapDeepSeek = AiProviderCatalog.SupportsClassicDeepSeekModelSwap(baseResolved.Preset, fetchedModels) &&
                               (string.Equals(baseResolved.Model, "deepseek-chat", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(baseResolved.Model, "deepseek-reasoner", StringComparison.OrdinalIgnoreCase));
        if (!canSwapDeepSeek && AiProviderCatalog.IsReasoningOnlyModel(baseResolved.Model))
        {
            return null;
        }

        if (isSystemRepairPrompt || baseResolved.ThinkingMode == AiThinkingMode.Disabled)
        {
            return AiThinkingMode.Disabled;
        }

        if (baseResolved.ThinkingMode == AiThinkingMode.Enabled)
        {
            return AiThinkingMode.Enabled;
        }

        return StudioTurnStageRouter.ResolveAdaptiveStudioThinkingMode(
            baseResolved with { ThinkingMode = AiThinkingMode.Auto },
            userPrompt,
            hasExistingManifest,
            targetNodePath,
            recentMessages,
            isPostMutationRound: false,
            thinkingParamsUnsupportedOnRoute: DeskBoxAiService.Shared.IsThinkingParamsUnsupportedRoute(baseResolved),
            thinkingExhaustedOnRoute: DeskBoxAiService.Shared.IsThinkingExhaustedRoute(baseResolved));
    }
}
