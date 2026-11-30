using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Controls.Studio;

/// <summary>
/// Pure, testable UX state helpers for Studio chat sticky-scroll stability and actionable direct-AI error guidance.
/// Kept separate from <see cref="StudioCoCreationChatPanel"/> and <see cref="StudioGenerationCoordinator"/> to keep
/// control files well under anti-mud line limits.
/// </summary>
internal static class StudioUxInteractionHelper
{
    internal const double ChatBottomSnapThresholdPx = 24.0;

    /// <summary>
    /// Computes the next sticky-to-bottom state when <c>ScrollViewer.ViewChanged</c> fires.
    /// Prevents false re-anchoring to bottom when the user has scrolled up to read earlier messages and
    /// <c>ScrollableHeight</c> temporarily shrinks during stream reconciliation or card replacement.
    /// </summary>
    internal static bool ComputeNextChatStickToBottom(
        bool wasStickingToBottom,
        double previousVerticalOffset,
        double previousScrollableHeight,
        double currentVerticalOffset,
        double currentScrollableHeight)
    {
        if (currentScrollableHeight <= 0.5)
        {
            return true;
        }

        double distanceFromBottom = currentScrollableHeight - currentVerticalOffset;
        bool isNearBottom = distanceFromBottom <= ChatBottomSnapThresholdPx;
        if (wasStickingToBottom)
        {
            // If scrollable height grew faster than layout scrolled (before queued ScrollToBottom runs),
            // only disengage when the viewport actually moved upward rather than content growing below it.
            bool scrolledUpward = currentVerticalOffset + 1.0 < previousVerticalOffset;
            if (!isNearBottom && scrolledUpward)
            {
                return false;
            }

            // Also disengage if user dragged scrollbar / PageUp while scrollable height stayed steady.
            bool extentGrew = currentScrollableHeight > previousScrollableHeight + 1.0;
            return isNearBottom || extentGrew;
        }

        // User had explicitly scrolled up: only re-engage sticky scroll if the user scrolled downward
        // into the bottom threshold (not because content shrank toward their static offset).
        bool userMovedDown = currentVerticalOffset > previousVerticalOffset + 0.5;
        bool extentShrank = currentScrollableHeight + 1.0 < previousScrollableHeight;
        return isNearBottom && userMovedDown && !extentShrank;
    }

    /// <summary>
    /// Detects whether a direct AI failure was caused by thinking/output token exhaustion or stream timeout,
    /// where disabling Deep Thinking is a high-value 1-click recovery action.
    /// </summary>
    internal static bool IsThinkingOrTimeoutFailure(string? errorDetail, LocalizationService? loc = null)
    {
        if (string.IsNullOrWhiteSpace(errorDetail))
        {
            return false;
        }

        string trimmed = errorDetail.Trim();
        if (loc is not null)
        {
            string emptyContentMsg = loc.T("CustomWidget.AiApi.Error.EmptyContent");
            string streamTimeoutMsg = loc.T("CustomWidget.AiApi.Error.StreamTimeout");
            if (string.Equals(trimmed, emptyContentMsg, StringComparison.Ordinal) ||
                string.Equals(trimmed, streamTimeoutMsg, StringComparison.Ordinal))
            {
                return true;
            }
        }

        string lower = trimmed.ToLowerInvariant();
        if (lower.Contains("max_tokens", StringComparison.Ordinal) ||
            lower.Contains("finish_reason=length", StringComparison.Ordinal) ||
            lower.Contains("finish_reason\":\"length", StringComparison.Ordinal) ||
            lower.Contains("reasoning may have exhausted", StringComparison.Ordinal) ||
            lower.Contains("disabling deep thinking", StringComparison.Ordinal) ||
            lower.Contains("65s", StringComparison.Ordinal) ||
            lower.Contains("65 秒", StringComparison.Ordinal) ||
            lower.Contains("65秒", StringComparison.Ordinal) ||
            lower.Contains("思考消耗", StringComparison.Ordinal) ||
            lower.Contains("关闭深度思考", StringComparison.Ordinal) ||
            lower.Contains("关闭思考模式", StringComparison.Ordinal) ||
            lower.Contains("關閉深度思考", StringComparison.Ordinal) ||
            lower.Contains("關閉思考模式", StringComparison.Ordinal))
        {
            return true;
        }

        return lower.Contains("timeout", StringComparison.Ordinal) ||
               lower.Contains("timed out", StringComparison.Ordinal) ||
               lower.Contains("超时", StringComparison.Ordinal) ||
               lower.Contains("逾時", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <c>true</c> when the active provider/model can switch ThinkingMode to <see cref="AiThinkingMode.Disabled"/>
    /// (i.e. thinking is not already disabled and the model is not locked to reasoning-only).
    /// </summary>
    internal static bool CanDisableThinkingForRetry(
        CustomWidgetAiProviderPreset preset,
        string activeModel,
        AiThinkingMode effectiveThinkingMode,
        IReadOnlyList<string>? fetchedModels)
    {
        if (effectiveThinkingMode == AiThinkingMode.Disabled)
        {
            return false;
        }

        bool canSwapDeepSeek = AiProviderCatalog.SupportsClassicDeepSeekModelSwap(preset, fetchedModels) &&
                               (string.Equals(activeModel, "deepseek-chat", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(activeModel, "deepseek-reasoner", StringComparison.OrdinalIgnoreCase));
        bool lockedReasoningOnly = !canSwapDeepSeek && AiProviderCatalog.IsReasoningOnlyModel(activeModel);
        return !lockedReasoningOnly;
    }

    /// <summary>
    /// Avoids double-wrapping already-complete localized <c>CustomWidget.AiApi.Error.*</c> sentences inside
    /// contradictory outer templates (such as wrapping a 65s thinking stall inside a proxy/network error template).
    /// </summary>
    internal static string FormatDirectFailureMessage(LocalizationService loc, string errorDetail)
    {
        if (string.IsNullOrWhiteSpace(errorDetail))
        {
            return loc.Format("CustomWidget.Workshop.Direct.Failed", string.Empty);
        }

        string trimmed = errorDetail.Trim();
        string[] selfContainedKeys =
        [
            "CustomWidget.AiApi.Error.EmptyContent",
            "CustomWidget.AiApi.Error.StreamTimeout",
            "CustomWidget.AiApi.Error.AutoRepairStillInvalid",
            "CustomWidget.AiApi.Error.NoJsonBlockReturned",
            "CustomWidget.AiApi.Error.MissingConfiguredApiKey"
        ];
        foreach (string key in selfContainedKeys)
        {
            string candidate = loc.T(key);
            if (!string.Equals(candidate, key, StringComparison.Ordinal) &&
                string.Equals(trimmed, candidate, StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        string messageKey = StudioManifestInspector.ClassifyDirectErrorMessageKey(trimmed);
        return loc.Format(messageKey, trimmed);
    }
}
