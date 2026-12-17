using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Stage-aware routing heuristics for DeskBox Studio Agent 2.0:
/// classifies Turn-0 clarification vs direct synthesis, distinguishes localized visual micro-edits
/// from cross-node/behavioral bug reports, routes per-round thinking mode, and builds compact
/// <c>#id</c> view outlines and dataflow spotlights.
/// </summary>
public static partial class StudioTurnStageRouter
{
    private static readonly JsonDocumentOptions PermissiveDocOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly string[] PureComplaintKeywords =
    [
        "没有任何数据", "没有数据", "没数据", "无数据", "数据为空",
        "一直在加载", "一直加载", "加载不出来",
        "搜索没生效", "搜索不生效", "筛选没生效", "没生效", "不生效", "没反应", "点不动",
        "看不到文字", "看不到", "不显示", "空白",
        "报错了", "出错了", "还是不行", "有问题",
        "nothing shows", "no data", "stuck loading", "search not working", "not working", "doesn't work", "still broken"
    ];

    private static readonly string[] FeatureAdditionVerbs =
    [
        "增加", "加上", "添加", "新增", "支持", "改成", "改为", "换成", "加入",
        "add ", "support ", "change to ", "replace with ", "include "
    ];

    public static bool IsDiagnosticComplaintOnly(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return false;
        }

        string trimmed = prompt.Trim();
        if (trimmed.Length > 48)
        {
            return false;
        }

        if (ContainsAny(trimmed, FeatureAdditionVerbs))
        {
            return false;
        }

        return ContainsAny(trimmed, PureComplaintKeywords);
    }

    // Unambiguous cosmetic requests can be projected onto one selected element. An action
    // repair or combined request may also need to change a script, binding or sibling.
    [GeneratedRegex(@"^(?:(?:请|帮我|把|让|将|这个|这段|这里|选中的|按钮|文字|文本|数字|标题|卡片|字体|字号|字|颜色|背景|间距|再|稍微|改成|改为|换成|改|调成|调|变|设为|调整为|更)\s*)*(?:加粗|变细|大一点|小一点|大一些|小一些|突出一点|紧凑一点|宽松一点|居中|左对齐|右对齐|放大|缩小|[红橙黄绿蓝紫灰黑白粉青]色|\d{2}(?:px|号))$|^(?:please )?(?:make (?:it|this) |change (?:it|this) to )?(?:bold|larger|smaller|bigger|red|blue|green|centered|more prominent)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalAppearance();

    public static bool ShouldEnforceHardSubtreeGuard(string? targetNodePath, string? userPrompt)
    {
        if (StudioWorkspaceEngine.ExtractCleanNodeSelector(targetNodePath) is not { Length: > 1 } path ||
            !path.StartsWith('#') || string.IsNullOrWhiteSpace(userPrompt)) return false;
        string text = userPrompt.Trim().TrimEnd('。', '.', '!', '！');
        if (text.Length > 100 || ContainsAny(text, ["整体", "全局", "所有", "全部", "整个", "全局配色",
            "主题", "全都", "一起", "whole", "all ", "theme", "global", "entire"])) return false;
        return LocalAppearance().IsMatch(text) || WidgetAppearanceEdit.Requested(text);
    }

    public static bool ShouldPreferInitialClarification(
        string? userPrompt,
        bool hasExistingManifest,
        IReadOnlyList<StudioChatMessage>? recentMessages)
    {
        if (hasExistingManifest || string.IsNullOrWhiteSpace(userPrompt))
        {
            return false;
        }

        // Never clarify twice or after conversation history already exists
        if (recentMessages is { Count: > 0 })
        {
            foreach (StudioChatMessage msg in recentMessages)
            {
                if (!msg.IsSuperseded &&
                    (string.Equals(msg.Kind, "clarify", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        return WidgetCreationIntent.NeedsDecision(userPrompt,false);
    }

    public static AiThinkingMode ResolveAdaptiveStudioThinkingMode(
        ResolvedAiInvocation baseInvocation,
        string? userPrompt,
        bool hasExistingManifest,
        string? targetNodePath,
        IReadOnlyList<StudioChatMessage>? recentMessages,
        bool isPostMutationRound,
        bool thinkingParamsUnsupportedOnRoute,
        bool thinkingExhaustedOnRoute = false)
    {
        _ = targetNodePath;
        if (thinkingParamsUnsupportedOnRoute)
        {
            return AiThinkingMode.Auto;
        }

        if (AiProviderCatalog.IsReasoningOnlyModel(baseInvocation.Model))
        {
            if (!isPostMutationRound &&
                !thinkingExhaustedOnRoute &&
                baseInvocation.Preset.ThinkingProtocol == AiThinkingProtocol.DeepSeekModelSwap &&
                baseInvocation.ThinkingMode == AiThinkingMode.Enabled)
            {
                return AiThinkingMode.Enabled;
            }

            return AiThinkingMode.Auto;
        }

        AiThinkingProtocol protocol = AiChatTransportClient.ResolveEffectiveThinkingProtocol(
            baseInvocation.Preset.ThinkingProtocol,
            baseInvocation.Model);

        if (thinkingExhaustedOnRoute)
        {
            if (protocol == AiThinkingProtocol.DeepSeekModelSwap &&
                !baseInvocation.Model.Contains("reasoner", StringComparison.OrdinalIgnoreCase))
            {
                return AiThinkingMode.Auto;
            }

            return protocol == AiThinkingProtocol.None ? AiThinkingMode.Auto : AiThinkingMode.Disabled;
        }

        // Preserve explicit user-configured Enabled/Disabled on Round 0 (adaptive routing applies when user configured Auto)
        if (!isPostMutationRound && baseInvocation.ThinkingMode != AiThinkingMode.Auto)
        {
            return baseInvocation.ThinkingMode;
        }

        // Custom 3rd-party relay endpoints in Auto mode omit unsolicited vendor thinking params on Round 0
        if (!isPostMutationRound &&
            baseInvocation.UsesCustomEndpoint &&
            string.Equals(baseInvocation.Preset.Id, CustomWidgetAiGeneratorService.CustomProviderId, StringComparison.OrdinalIgnoreCase))
        {
            return AiThinkingMode.Auto;
        }

        // Auto mode defaults to fast non-thinking tool flow (no fragile keyword-triggered
        // forced thinking that causes slow CoT hangs on GLM/DeepSeek). Explicit user Enabled is honored above.
        _ = userPrompt;
        _ = hasExistingManifest;
        _ = recentMessages;
        if (protocol == AiThinkingProtocol.DeepSeekModelSwap &&
            !baseInvocation.Model.Contains("reasoner", StringComparison.OrdinalIgnoreCase))
        {
            return AiThinkingMode.Auto;
        }

        return protocol == AiThinkingProtocol.None ? AiThinkingMode.Auto : AiThinkingMode.Disabled;
    }

    public static ResolvedAiInvocation DowngradeToFastNonThinkingInvocation(
        ResolvedAiInvocation current,
        bool thinkingParamsUnsupportedOnRoute,
        IReadOnlyList<string>? fetchedModels = null)
    {
        if (string.Equals(current.Model, "deepseek-reasoner", StringComparison.OrdinalIgnoreCase) &&
            AiProviderCatalog.SupportsClassicDeepSeekModelSwap(current.Preset, fetchedModels))
        {
            return current with
            {
                Model = "deepseek-chat",
                ThinkingMode = AiThinkingMode.Disabled
            };
        }

        if (current.ThinkingMode != AiThinkingMode.Disabled &&
            !AiProviderCatalog.IsReasoningOnlyModel(current.Model) &&
            !thinkingParamsUnsupportedOnRoute)
        {
            return current with { ThinkingMode = AiThinkingMode.Disabled };
        }

        return current;
    }

    public static ResolvedAiInvocation ResolveRoundInvocation(
        ResolvedAiInvocation turnInvocation,
        int structuredTurnCount,
        bool workspaceMutated,
        bool isRepairRound,
        bool synthesisThinkingConsumed,
        bool thinkingParamsUnsupportedOnRoute,
        out bool allowAutoSynthesisThinking) =>
        ResolveRoundInvocation(
            turnInvocation,
            structuredTurnCount,
            workspaceMutated,
            isRepairRound,
            synthesisThinkingConsumed,
            thinkingParamsUnsupportedOnRoute,
            fetchedModels: null,
            out allowAutoSynthesisThinking);

    public static ResolvedAiInvocation ResolveRoundInvocation(
        ResolvedAiInvocation turnInvocation,
        int structuredTurnCount,
        bool workspaceMutated,
        bool isRepairRound,
        bool synthesisThinkingConsumed,
        bool thinkingParamsUnsupportedOnRoute,
        IReadOnlyList<string>? fetchedModels,
        out bool allowAutoSynthesisThinking)
    {
        allowAutoSynthesisThinking =
            !isRepairRound &&
            !workspaceMutated &&
            !synthesisThinkingConsumed &&
            structuredTurnCount > 0;

        bool shouldDowngrade = isRepairRound || (structuredTurnCount > 0 && !allowAutoSynthesisThinking);
        return shouldDowngrade
            ? DowngradeToFastNonThinkingInvocation(turnInvocation, thinkingParamsUnsupportedOnRoute, fetchedModels)
            : turnInvocation;
    }

    public static string BuildDataflowSpotlightHint(
        string? manifestJson,
        string? targetNodePath,
        string? userPrompt,
        bool isChinese)
    {
        if (string.IsNullOrWhiteSpace(manifestJson) || string.IsNullOrWhiteSpace(targetNodePath))
        {
            return string.Empty;
        }

        _ = userPrompt;
        string cleanSelector = StudioWorkspaceEngine.ExtractCleanNodeSelector(targetNodePath) ?? targetNodePath.Trim();

        var sb = new StringBuilder(512);
        if (isChinese)
        {
            sb.AppendLine($"- 用户点选的关注元素：`{cleanSelector}`（软聚焦线索：优先检查该元素及其关联的 `state`/`sources`/`logic.js` 或相邻元素，用 `edit_manifest` 精准修改，跨元素联动问题可一并修复）。");
        }
        else
        {
            sb.AppendLine($"- User-clicked focus element: `{cleanSelector}` (soft focus hint: prioritize inspecting this element and any linked `state`/`sources`/`logic.js` or sibling elements via `edit_manifest`; cross-element fixes are allowed).");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(manifestJson, PermissiveDocOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("sources", out JsonElement sourcesEl))
            {
                if ((sourcesEl.ValueKind == JsonValueKind.Array && sourcesEl.GetArrayLength() > 0) ||
                    (sourcesEl.ValueKind == JsonValueKind.Object && sourcesEl.EnumerateObject().Any()))
                {
                    sb.AppendLine(isChinese
                        ? "- 数据源状态契约：`sources` 网络引擎会自动维护 `state.sourceStatus`（`'loading'` | `'ok'` | `'error'`）；切勿自定义死锁的 `state.loading = true` 而不复位。"
                        : "- Source status contract: `sources` engine automatically updates `state.sourceStatus` (`'loading'` | `'ok'` | `'error'`); never leave a custom `state.loading = true` un-cleared.");
                }
            }
        }
        catch
        {
        }

        return sb.ToString().TrimEnd();
    }

    private static bool ContainsAny(string text, ReadOnlySpan<string> terms)
    {
        foreach (string term in terms)
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
