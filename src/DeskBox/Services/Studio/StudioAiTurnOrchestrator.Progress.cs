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
        private string TranslateStep(string key, params object[] args)
        {
            string template = LocalizationService.TranslateForCulture(effectiveLanguage, key);
            return args.Length == 0
                ? template
                : string.Format(CultureInfo.InvariantCulture, template, args);
        }

        private void ResetConsecutiveToolWarnings()
        {
            consecutiveWarnCount = 0;
            lastWarnToolName = null;
            lastWarnStepId = null;
            lastWarnBaseLabel = null;
        }

        private void UpsertStep(
            string id,
            StudioStreamStepState state,
            string label,
            StudioProcessPhase? phase = null,
            StudioProcessStepKind kind = StudioProcessStepKind.ToolCall,
            string? detail = null,
            IReadOnlyList<string>? targetNodes = null,
            long durationMs = 0)
        {
            if ((state == StudioStreamStepState.Completed && !string.Equals(id, "connect", StringComparison.Ordinal)) ||
                id.StartsWith("repair-", StringComparison.Ordinal) ||
                id.StartsWith("noop-", StringComparison.Ordinal))
            {
                ResetConsecutiveToolWarnings();
            }

            for (int s = 0; s < stepTrace.Count; s++)
            {
                if (string.Equals(stepTrace[s].Id, id, StringComparison.Ordinal))
                {
                    StudioStreamStepItem prev = stepTrace[s];
                    stepTrace[s] = new StudioStreamStepItem(
                        id,
                        state,
                        label,
                        Phase: phase ?? prev.Phase,
                        Kind: kind != StudioProcessStepKind.ToolCall ? kind : prev.Kind,
                        Detail: detail ?? prev.Detail,
                        TargetNodes: targetNodes ?? prev.TargetNodes,
                        DurationMs: durationMs > 0 ? durationMs : prev.DurationMs);
                    return;
                }
            }

            stepTrace.Add(new StudioStreamStepItem(
                id,
                state,
                label,
                Phase: phase,
                Kind: kind,
                Detail: detail,
                TargetNodes: targetNodes,
                DurationMs: durationMs));
        }

        private void InsertStepBeforePrefix(string prefix, StudioStreamStepItem item)
        {
            for (int s = 0; s < stepTrace.Count; s++)
            {
                if (string.Equals(stepTrace[s].Id, item.Id, StringComparison.Ordinal))
                {
                    stepTrace[s] = item;
                    return;
                }
            }

            for (int s = 0; s < stepTrace.Count; s++)
            {
                if (stepTrace[s].Id.StartsWith(prefix, StringComparison.Ordinal))
                {
                    stepTrace.Insert(s, item);
                    return;
                }
            }

            stepTrace.Add(item);
        }

        private static IReadOnlyList<string>? NormalizeStepTargetNodes(IEnumerable<string>? rawPaths)
        {
            if (rawPaths is null)
            {
                return null;
            }

            var list = new List<string>(5);
            foreach (string raw in rawPaths)
            {
                if (list.Count >= 5)
                {
                    break;
                }

                string p = (raw ?? string.Empty).Trim();
                if (p.Length == 0)
                {
                    continue;
                }

                if (p.StartsWith("$.elements.", StringComparison.Ordinal))
                {
                    string rest = p["$.elements.".Length..];
                    int dot = rest.IndexOf('.');
                    p = "#" + (dot > 0 ? rest[..dot] : rest);
                }
                else if (p.StartsWith("elements.", StringComparison.Ordinal))
                {
                    string rest = p["elements.".Length..];
                    int dot = rest.IndexOf('.');
                    p = "#" + (dot > 0 ? rest[..dot] : rest);
                }

                if (!list.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(p);
                }
            }

            return list.Count > 0 ? list : null;
        }

        private void EmitTrace(
            AiGenerationStage stage,
            string thinkingText,
            string contentText,
            int roundReasoningChars,
            int roundContentChars,
            string? detectedWidgetName,
            string? activeToolName = null,
            string? streamingHint = null,
            string? progressiveManifestJson = null,
            int roundThinkingTokens = 0,
            int roundContentTokens = 0,
            int roundOutputTokens = 0,
            string? liveThoughtTitle = null,
            string? replyPreview = null)
        {
            bool isLiveThinkingStage = stage == AiGenerationStage.Thinking;
            int effectiveRoundOut = roundOutputTokens > 0
                ? roundOutputTokens
                : roundThinkingTokens + roundContentTokens;
            onProgress?.Invoke(new AiGenerationStreamProgress(
                stage,
                resolved.Preset.DisplayName,
                resolved.Model,
                isLiveThinkingStage ? thinkingText : string.Empty,
                contentText,
                completedReasoningChars + roundReasoningChars,
                completedContentChars + roundContentChars,
                detectedWidgetName,
                sw.Elapsed,
                Steps: stepTrace.ToArray(),
                ActiveToolName: activeToolName,
                StreamingHint: streamingHint,
                ProgressiveManifestJson: progressiveManifestJson,
                ThinkingTokens: completedThinkingTokens + roundThinkingTokens,
                ContentTokens: completedContentTokens + roundContentTokens,
                TotalOutputTokens: completedOutputTokens + effectiveRoundOut,
                LiveThoughtTitle: isLiveThinkingStage ? (liveThoughtTitle ?? latestLiveThoughtTitle) : null,
                ReplyPreview: replyPreview));
        }

        private void RecordToolWarningStep(
            string stepId,
            string toolName,
            string baseLabel,
            string reason,
            bool isTruncatedArg,
            string? rawErrorForLog,
            string? detectedWidgetNameOverride = null)
        {
            App.Log(
                $"[StudioAI] ToolWarn turn={turnId} round={activeRoundIndex+1} tool={toolName} truncated={isTruncatedArg} err={CompactOneLine(rawErrorForLog, 180)}");

            string formattedReason = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" · {reason}";
            if (string.Equals(lastWarnToolName, toolName, StringComparison.Ordinal) &&
                lastWarnStepId is not null)
            {
                if (!string.Equals(stepId, lastWarnStepId, StringComparison.Ordinal))
                {
                    for (int s = stepTrace.Count - 1; s >= 0; s--)
                    {
                        if (string.Equals(stepTrace[s].Id, stepId, StringComparison.Ordinal))
                        {
                            stepTrace.RemoveAt(s);
                            break;
                        }
                    }
                }

                consecutiveWarnCount++;
                string badged = TranslateStep(
                    "CustomWidget.Workshop.Stream.StepRetryBadgeFormat",
                    lastWarnBaseLabel ?? baseLabel,
                    consecutiveWarnCount);
                UpsertStep(lastWarnStepId, StudioStreamStepState.Warning, $"{badged}{formattedReason}");
            }
            else
            {
                consecutiveWarnCount = 1;
                lastWarnStepId = stepId;
                lastWarnToolName = toolName;
                lastWarnBaseLabel = baseLabel;
                UpsertStep(stepId, StudioStreamStepState.Warning, $"{baseLabel}{formattedReason}");
            }

            EmitTrace(
                AiGenerationStage.PatchingWorkspace,
                thinkingReply,
                assistantReply,
                0,
                0,
                detectedWidgetNameOverride ?? AiChatTransportClient.TryExtractStreamingWidgetName(assistantReply),
                toolName);
        }
    }
}
