using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Provides deterministic multi-turn and intra-turn context compaction for Studio AI sessions:
/// filters superseded/synthetic turns, bounds chat messages and locale dictionaries,
/// compacts superseded <c>write_bundle</c> tool arguments, and keeps <c>brief.md</c> clean.
/// </summary>
public static class StudioContextCompactor
{
    public const int DefaultMaxCharsPerMessage = 700;
    private const int CompactableWriteBundleMinChars = 1_400;

    /// <summary>
    /// <see cref="StudioChatMessage.Kind"/> for system-composed repair / fix prompts (validation repair,
    /// script-error fix, health auto-fix). Structured tag: works in every UI language.
    /// </summary>
    public const string RepairMessageKind = "repair";

    public static bool IsRepairMessage(StudioChatMessage? message) =>
        message is not null &&
        (string.Equals(message.Kind, RepairMessageKind, StringComparison.OrdinalIgnoreCase) ||
         IsSyntheticRepairOrSystemPrompt(message.Text));

    public static bool IsSyntheticRepairOrSystemPrompt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        if (trimmed.StartsWith("[Target language:", StringComparison.OrdinalIgnoreCase) &&
            (trimmed.Contains("Please repair all validation diagnostics", StringComparison.OrdinalIgnoreCase) ||
             trimmed.Contains("Please repair all active diagnostics", StringComparison.OrdinalIgnoreCase) ||
             trimmed.Contains("Please repair all ", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return trimmed.StartsWith("Please repair all validation diagnostics", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Please repair all active diagnostics", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Please repair all ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("请修复校验提示：", StringComparison.Ordinal) ||
               trimmed.StartsWith("一键修复体验诊断问题：", StringComparison.Ordinal) ||
               trimmed.StartsWith("一键修复全部", StringComparison.Ordinal) ||
               trimmed.StartsWith("修复全部诊断", StringComparison.Ordinal) ||
               trimmed.StartsWith("组件运行时脚本逻辑报错", StringComparison.Ordinal) ||
               trimmed.StartsWith("Please repair validation prompt:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Auto-fix layout/health issue:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("The widget runtime script encountered an error", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "让 AI 自动修复", StringComparison.Ordinal) ||
               string.Equals(trimmed, "一键自适应修复", StringComparison.Ordinal) ||
               string.Equals(trimmed, "Auto-fix with AI", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts the most recent non-superseded, non-repair assistant summary for slim repair turns.
    /// </summary>
    public static string? ExtractLastAssistantSummary(
        IReadOnlyList<StudioChatMessage>? messages,
        int maxChars = 320)
    {
        if (messages is null || messages.Count == 0 || maxChars <= 0)
        {
            return null;
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            StudioChatMessage msg = messages[i];
            if (msg.IsSuperseded ||
                string.IsNullOrWhiteSpace(msg.Text) ||
                IsRepairMessage(msg) ||
                !string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return NormalizeSingleLine(msg.Text, maxChars);
        }

        return null;
    }

    /// <summary>
    /// Slims chat history for the active turn: system repair prompts receive at most the last assistant summary
    /// instead of replaying multi-turn conversation history.
    /// </summary>
    public static IReadOnlyList<StudioChatMessage> SlimMessagesForTurn(
        IReadOnlyList<StudioChatMessage>? messages,
        string? currentUserPrompt,
        int maxMessages = 6,
        int maxCharsPerMessage = DefaultMaxCharsPerMessage,
        string? uiLanguage = null)
    {
        if (!IsSyntheticRepairOrSystemPrompt(currentUserPrompt))
        {
            return FilterAndClampRecentMessages(messages, maxMessages, maxCharsPerMessage, uiLanguage);
        }

        if (messages is null || messages.Count == 0)
        {
            return [];
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            StudioChatMessage msg = messages[i];
            if (msg.IsSuperseded ||
                string.IsNullOrWhiteSpace(msg.Text) ||
                IsRepairMessage(msg) ||
                !string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string summary = NormalizeSingleLine(msg.Text, Math.Min(320, Math.Max(120, maxCharsPerMessage)));
            return [ReferenceEquals(summary, msg.Text) ? msg : msg with { Text = summary }];
        }

        return [];
    }

    /// <summary>
    /// Builds a slim, high-signal user prompt for system repair turns (P2-3 / item 8):
    /// brief + current workspace + aggregated diagnostics + last assistant summary, omitting
    /// full conversation history, archetype blueprints, and unpinned capability catalogs.
    /// </summary>
    public static string BuildSlimRepairUserPrompt(
        string userMessage,
        string currentManifestJson,
        string? briefMarkdown = null,
        IReadOnlyList<StudioChatMessage>? recentMessages = null,
        CustomWidgetHealthReport? healthReport = null,
        string? targetNodePath = null,
        string? uiLanguage = null,
        string? currentLogicJs = null,
        CustomWidgetLocaleCatalog? currentLocales = null,
        int defaultWidgetWidth = 280,
        int defaultWidgetHeight = 400,
        string? sampleDataJson = null,
        AiContextBudget? contextBudget = null,
        string? runtimeTraceSummary = null)
    {
        int clampedWidth = Math.Clamp(defaultWidgetWidth, 180, 1200);
        int clampedHeight = Math.Clamp(defaultWidgetHeight, 80, 1200);
        bool isChinese = CustomWidgetRemotePromptService.IsChineseCulture(uiLanguage);
        string targetLanguage = CustomWidgetRemotePromptService.DescribeTargetLanguage(uiLanguage);

        var sb = new StringBuilder(3072);
        sb.AppendLine(isChinese
            ? $"## 一键修复精简模式（目标语言：`{targetLanguage}` | 尺寸锚点：`{clampedWidth} × {clampedHeight}` px）"
            : $"## Slim Repair Mode (Target language: `{targetLanguage}` | Size baseline: `{clampedWidth} × {clampedHeight}` px)");
        sb.AppendLine(isChinese
            ? "请用最小范围的 `edit_manifest` / `patch_script` 一次性修完下方全部诊断并调用 `finish_turn(kind=\"edit\")`：保留已有容器的 `children`/`rows`/`columns`、状态键、数据源与功能，禁止通过调大 `defaultSize`/`minSize` 刷掉溢出。"
            : "Resolve ALL diagnostics below in one pass via targeted `edit_manifest` / `patch_script` + `finish_turn(kind=\"edit\")`: preserve existing container `children`/`rows`/`columns`, state keys, sources, and features; never enlarge `defaultSize`/`minSize` to mask overflow.");

        if (!string.IsNullOrWhiteSpace(briefMarkdown))
        {
            sb.AppendLine();
            sb.AppendLine(isChinese
                ? "## 当前组件设计简报 (`brief.md`) — 严格遵守约束"
                : "## Current Widget Design Brief (`brief.md`) — Honor All Constraints");
            sb.AppendLine(briefMarkdown.Trim());
        }

        (string aggregatedDiags, IReadOnlyList<CustomWidgetValidationDiagnostic> activeDiags) =
            BuildAggregatedRepairDiagnosticsSection(
                currentManifestJson,
                currentLogicJs,
                currentLocales,
                sampleDataJson,
                uiLanguage,
                healthReport);

        string manifestSection = StudioWorkspaceEngine.BuildManifestPromptSection(
            currentManifestJson,
            isChinese,
            targetNodePath,
            userMessage,
            forceExpanded: false,
            contextBudget,
            activeDiagnostics: activeDiags,
            healthReport: healthReport);
        if (!string.IsNullOrWhiteSpace(manifestSection))
        {
            sb.AppendLine();
            sb.AppendLine(manifestSection);
        }

        string scriptSection = StudioWorkspaceEngine.BuildScriptPromptSection(
            currentLogicJs,
            isChinese,
            targetNodePath,
            userMessage,
            forceExpanded: false,
            currentManifestJson,
            contextBudget);
        if (!string.IsNullOrWhiteSpace(scriptSection))
        {
            sb.AppendLine();
            sb.AppendLine(scriptSection);
        }

        if (!StudioWorkspaceEngine.IsWorkspaceFolded(currentManifestJson, currentLogicJs, targetNodePath, contextBudget))
        {
            sb.AppendLine();
            sb.AppendLine(isChinese
                ? "> 注：`manifest.json` 与 `logic.js` 已完整内联，**不要**调用 `read_workspace`，直接输出修改调用。"
                : "> Note: Full `manifest.json` and `logic.js` are shown inline above; do NOT call `read_workspace`.");
        }
        else
        {
            string foldedOutline = StudioWorkspaceEngine.BuildCompactViewOutline(currentManifestJson, maxLines: 24);
            if (!string.IsNullOrWhiteSpace(foldedOutline))
            {
                sb.AppendLine();
                sb.AppendLine(isChinese
                    ? "## 扁平元素图 `#id` 拓扑大纲"
                    : "## Flat Element Graph `#id` Topology Outline");
                sb.AppendLine("```text");
                sb.AppendLine(foldedOutline);
                sb.AppendLine("```");
            }
        }

        if (currentLocales is { HasAnyLocale: true })
        {
            int maxLocaleKeys = Math.Min(24, contextBudget?.MaxBaseLocaleKeys ?? 24);
            int maxLocaleChars = Math.Min(1_200, contextBudget?.MaxBaseLocaleChars ?? 1_200);
            string compactLocales = FormatBoundedBaseLocaleBlock(currentLocales, isChinese, uiLanguage, maxLocaleKeys, maxLocaleChars);
            if (!string.IsNullOrWhiteSpace(compactLocales))
            {
                sb.AppendLine();
                sb.AppendLine(compactLocales);
            }
        }

        if (!string.IsNullOrWhiteSpace(aggregatedDiags))
        {
            sb.AppendLine();
            sb.AppendLine(isChinese
                ? "## 聚合诊断全集（按代码合并并列出全部受影响元素 ID）"
                : "## Aggregated Diagnostics (Grouped by Code with Affected Element IDs)");
            sb.AppendLine(aggregatedDiags);
        }

        if (!string.IsNullOrWhiteSpace(runtimeTraceSummary))
        {
            sb.AppendLine();
            sb.AppendLine(isChinese ? "## 运行时最近报错追踪" : "## Recent Runtime Trace");
            sb.AppendLine(runtimeTraceSummary.Trim());
        }

        string? lastAssistantSummary = ExtractLastAssistantSummary(recentMessages);
        int recentReferenceImageCount = CountLatestHistoricalUserReferenceImages(recentMessages);
        if (!string.IsNullOrWhiteSpace(lastAssistantSummary) || recentReferenceImageCount > 0)
        {
            sb.AppendLine();
            sb.AppendLine(isChinese ? "## 上一轮助手摘要" : "## Last Assistant Summary");
            if (!string.IsNullOrWhiteSpace(lastAssistantSummary))
            {
                sb.Append("- ").AppendLine(lastAssistantSummary);
            }
            if (recentReferenceImageCount > 0)
            {
                sb.Append("- ").AppendLine(FormatHistoricalReferenceImagesMarker(recentReferenceImageCount, isChinese));
            }
        }

        string compactDirective = CompactSyntheticRepairDirective(userMessage);
        if (!string.IsNullOrWhiteSpace(compactDirective))
        {
            sb.AppendLine();
            sb.AppendLine(isChinese ? "## 本轮修复指令" : "## Active Repair Request");
            sb.AppendLine(compactDirective);
        }

        return sb.ToString().Trim();
    }

    private static (string Formatted, IReadOnlyList<CustomWidgetValidationDiagnostic> ActiveDiagnostics) BuildAggregatedRepairDiagnosticsSection(
        string currentManifestJson,
        string? currentLogicJs,
        CustomWidgetLocaleCatalog? currentLocales,
        string? sampleDataJson,
        string? uiLanguage,
        CustomWidgetHealthReport? healthReport)
    {
        var items = new List<(string? Code, string? Path, string? Message, string? SuggestedPrompt)>();
        var activeDiagnostics = new List<CustomWidgetValidationDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddItem(string? code, string? path, string? msg, string? suggested, bool isError = false)
        {
            string normCode = string.IsNullOrWhiteSpace(code) ? "validation.issue" : code.Trim();
            string normPath = string.IsNullOrWhiteSpace(path) ? "$.root" : path;
            string key = $"{normCode}|{normPath}|{msg}";
            if (seen.Add(key))
            {
                items.Add((normCode, normPath, msg, suggested));
                activeDiagnostics.Add(new CustomWidgetValidationDiagnostic(normPath, msg ?? string.Empty, IsError: isError, Code: normCode));
            }
        }

        try
        {
            CustomWidgetCompilerResult compiled = CustomWidgetCompilerPipeline.Compile(
                currentManifestJson,
                currentLogicJs,
                currentLocales,
                sampleDataJson: sampleDataJson,
                cultureName: uiLanguage,
                runOnInitDryRun: true,
                normalizeDom: false,
                autoWireCapabilities: false);
            foreach (CustomWidgetValidationDiagnostic hard in compiled.HardDiagnostics)
            {
                AddItem(hard.Code ?? "validation.error", hard.Path, hard.Message, null, isError: true);
            }

            foreach (CustomWidgetCompilerDiagnostic soft in compiled.ActionableSoftDiagnostics)
            {
                AddItem(soft.Code, soft.Path, soft.Message, soft.SuggestedPrompt);
            }

            foreach (CustomWidgetCompilerDiagnostic soft in compiled.SoftDiagnostics)
            {
                if (StudioGateDiagnosticPolicy.IsBlocking(soft.Code) || StudioGateDiagnosticPolicy.IsAdditionalSoft(soft.Code))
                {
                    AddItem(soft.Code, soft.Path, soft.Message, soft.SuggestedPrompt);
                }
            }
        }
        catch
        {
            CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(currentManifestJson);
            foreach (CustomWidgetValidationDiagnostic d in parsed.Diagnostics)
            {
                AddItem(d.Code ?? (d.IsError ? "validation.error" : "validation.warning"), d.Path, d.Message, null, isError: d.IsError);
            }
        }

        if (healthReport is { HasIssues: true })
        {
            foreach (CustomWidgetHealthIssue issue in healthReport.Issues)
            {
                AddItem(issue.Code, string.IsNullOrWhiteSpace(issue.Path) ? "$.root" : issue.Path, issue.Message, issue.SuggestedPrompt);
            }
        }

        string formatted = items.Count == 0
            ? string.Empty
            : StudioDiagnosticAggregator.Format(StudioDiagnosticAggregator.Aggregate(items));
        return (formatted, activeDiagnostics);
    }

    private static string CompactSyntheticRepairDirective(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            return string.Empty;
        }

        string normalized = userMessage.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        int brokenJsIdx = normalized.IndexOf("Broken logic.js:", StringComparison.Ordinal);
        string head = brokenJsIdx >= 0 ? normalized[..brokenJsIdx].TrimEnd() : normalized;
        string tail = brokenJsIdx >= 0 ? "\n\n" + normalized[brokenJsIdx..].Trim() : string.Empty;

        string[] lines = head.Split('\n');
        var kept = new List<string>(Math.Min(lines.Length, 16));
        var seenLines = new HashSet<string>(StringComparer.Ordinal);
        int omitted = 0;
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!seenLines.Add(line))
            {
                omitted++;
                continue;
            }

            if (kept.Count >= 14)
            {
                omitted++;
                continue;
            }

            kept.Add(line.Length <= 260 ? line : line[..259] + "…");
        }

        if (omitted > 0)
        {
            kept.Add($"… (+{omitted} duplicate/detail line(s) consolidated into Aggregated Diagnostics above)");
        }

        return string.Join("\n", kept) + tail;
    }

    public static string FormatHistoricalReferenceImagesMarker(int count, bool isChinese)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        return isChinese
            ? $"[附带参考图 ×{count}，布局结构已合入当前组件与 brief.md]"
            : $"[Attached {count} reference image(s); layout structure recorded in brief.md & manifest]";
    }

    private static int CountLatestHistoricalUserReferenceImages(IReadOnlyList<StudioChatMessage>? messages)
    {
        if (messages is null || messages.Count == 0)
        {
            return 0;
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            StudioChatMessage msg = messages[i];
            if (!msg.IsSuperseded &&
                !IsRepairMessage(msg) &&
                string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                msg.ReferenceImages.Count > 0)
            {
                return msg.ReferenceImages.Count;
            }
        }

        return 0;
    }

    private static bool ResolveHistoricalMarkerChinese(string? uiLanguage, string? messageText)
    {
        if (!string.IsNullOrWhiteSpace(uiLanguage))
        {
            return CustomWidgetRemotePromptService.IsChineseCulture(uiLanguage);
        }

        if (!string.IsNullOrWhiteSpace(messageText))
        {
            foreach (char ch in messageText)
            {
                if (ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'))
                {
                    return true;
                }
            }

            bool hasAsciiLetters = false;
            foreach (char ch in messageText)
            {
                if (char.IsAsciiLetter(ch))
                {
                    hasAsciiLetters = true;
                    break;
                }
            }
            if (hasAsciiLetters)
            {
                return false;
            }
        }

        return Localized.IsActiveChinese;
    }

    public static IReadOnlyList<StudioChatMessage> FilterAndClampRecentMessages(
        IReadOnlyList<StudioChatMessage>? messages,
        int maxMessages = 6,
        int maxCharsPerMessage = DefaultMaxCharsPerMessage,
        string? uiLanguage = null)
    {
        if (messages is null || messages.Count == 0 || maxMessages <= 0)
        {
            return [];
        }

        var eligible = new List<StudioChatMessage>(Math.Min(messages.Count, maxMessages * 2));
        foreach (StudioChatMessage msg in messages)
        {
            if (msg.IsSuperseded ||
                (string.IsNullOrWhiteSpace(msg.Text) && msg.ReferenceImages.Count == 0 && !StudioDiscussionTurn.HasOptions(msg)) ||
                IsRepairMessage(msg))
            {
                continue;
            }

            eligible.Add(msg);
        }

        if (eligible.Count == 0)
        {
            return [];
        }

        int startIdx = Math.Max(0, eligible.Count - maxMessages);
        var result = new List<StudioChatMessage>(eligible.Count - startIdx);
        for (int i = startIdx; i < eligible.Count; i++)
        {
            StudioChatMessage msg = eligible[i];
            string trimmed = msg.Kind is "clarify" or "proposal" && !string.IsNullOrWhiteSpace(msg.SubmittedSummary)
                ? msg.SubmittedSummary.Trim()
                : msg.Text.Trim();
            if (maxCharsPerMessage > 120 && trimmed.Length > maxCharsPerMessage)
            {
                int headLen = Math.Max(80, (maxCharsPerMessage * 2) / 3);
                int tailLen = Math.Max(40, maxCharsPerMessage - headLen - 8);
                if (headLen + tailLen < trimmed.Length)
                {
                    trimmed = $"{trimmed[..headLen].TrimEnd()} … {trimmed[^tailLen..].TrimStart()}";
                }
                else
                {
                    trimmed = trimmed[..maxCharsPerMessage];
                }
            }

            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                msg.ReferenceImages.Count > 0)
            {
                bool markerZh = ResolveHistoricalMarkerChinese(uiLanguage, trimmed);
                string marker = FormatHistoricalReferenceImagesMarker(msg.ReferenceImages.Count, markerZh);
                if (!trimmed.Contains(marker, StringComparison.Ordinal))
                {
                    trimmed = string.IsNullOrEmpty(trimmed) ? marker : $"{trimmed} {marker}";
                }

                // Strip historical attachment references on compacted prompt copies so historical turns remain pure text.
                result.Add(msg with { Text = trimmed, ReferenceImages = [] });
                continue;
            }

            result.Add(ReferenceEquals(trimmed, msg.Text) ? msg : msg with { Text = trimmed });
        }

        return result;
    }

    public static string FormatBoundedBaseLocaleBlock(
        CustomWidgetLocaleCatalog? locales,
        bool isChinese,
        string? fallbackCulture,
        int maxKeys = 80,
        int maxChars = 4_500)
    {
        if (locales is not { HasAnyLocale: true })
        {
            return string.Empty;
        }

        string? selectedCulture = ResolveBaseLocaleCulture(locales, fallbackCulture);
        if (string.IsNullOrWhiteSpace(selectedCulture) ||
            !locales.Locales.TryGetValue(selectedCulture, out IReadOnlyDictionary<string, string>? dict) ||
            dict.Count == 0)
        {
            return string.Empty;
        }

        List<KeyValuePair<string, string>> sorted = dict
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .ToList();
        int totalCount = sorted.Count;
        int effectiveMaxKeys = Math.Max(1, maxKeys);
        int effectiveMaxChars = Math.Max(256, maxChars);

        int includedCount = 0;
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
                   ms,
                   new JsonWriterOptions
                   {
                       Indented = true,
                       Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                   }))
        {
            writer.WriteStartObject();
            foreach ((string key, string val) in sorted)
            {
                if (includedCount >= effectiveMaxKeys)
                {
                    break;
                }

                if (includedCount > 0)
                {
                    writer.Flush();
                    if (ms.Length >= effectiveMaxChars - 128)
                    {
                        break;
                    }
                }

                writer.WriteString(key, val);
                includedCount++;
            }
            writer.WriteEndObject();
        }

        string dictJson = Encoding.UTF8.GetString(ms.ToArray());
        var sb = new StringBuilder(dictJson.Length + 512);
        if (isChinese)
        {
            sb.Append("## 当前格子的基准语言词典 (`locales/")
              .Append(selectedCulture)
              .AppendLine(".json`)");
            sb.AppendLine("当前 `manifest.json` 中的 `${$i18n.*}` / `${t(...)}` 键对应以下真实界面文案；未改动的文案请保持原 `${$i18n.*}` 绑定不变，新增或修改文案时直接在 `manifest.json` 对应字段写入明文字符串即可（工坊会自动增量同步词典）：");
        }
        else
        {
            sb.Append("## Current Base Locale Dictionary (`locales/")
              .Append(selectedCulture)
              .AppendLine(".json`)");
            sb.AppendLine("Existing `${$i18n.*}` / `${t(...)}` bindings in `manifest.json` resolve to these texts. Preserve untouched `${$i18n.*}` tokens as-is; for any newly added or modified UI copy, write the plain text directly on that property in `manifest.json` (Studio's compiler updates `locales/` automatically):");
        }

        sb.AppendLine("```json");
        sb.AppendLine(dictJson);
        sb.Append("```");

        if (includedCount < totalCount)
        {
            int omitted = totalCount - includedCount;
            sb.AppendLine();
            sb.Append(isChinese
                ? $"> 注：词典共 {totalCount} 项，已展示前 {includedCount} 项以节省上下文；其余 {omitted} 项可用 `read_workspace(section=\"locales\")` 按需读取。"
                : $"> Note: {totalCount} total locale keys; showing first {includedCount} to save context. Inspect the remaining {omitted} keys via `read_workspace(section=\"locales\")`.");
        }

        return sb.ToString();
    }

    internal static IReadOnlyList<AiChatTurnMessage> FitRecentToolExchanges(IReadOnlyList<AiChatTurnMessage> turns, int charBudget)
    {
        // Keep the latest assistant exchange and its matching tool replies intact. A multimodal
        // first user message owns the current request, so it can never be evicted.
        int protectedPrefix = turns.Count > 0 && turns[0].Role == "user" && turns[0].Images is { Count: > 0 } ? 1 : 0;
        int end = turns.Count;
        int keepFrom = end;
        int total = protectedPrefix == 0 ? 0 : StudioAiTurnOrchestrator.EstimateMessageChars(turns[0]);
        for (int i = end - 1; i >= protectedPrefix; i--)
        {
            if (turns[i].Role != "assistant") continue;
            for (int j = i; j < end; j++)
                total += StudioAiTurnOrchestrator.EstimateMessageChars(turns[j]);
            if (keepFrom < turns.Count && total > charBudget) break;
            keepFrom = i;
            end = i;
        }
        if (keepFrom == turns.Count || keepFrom <= protectedPrefix) return turns;
        var recent = new List<AiChatTurnMessage>(turns.Count - keepFrom + protectedPrefix);
        if (protectedPrefix == 1) recent.Add(turns[0]);
        for (int i = keepFrom; i < turns.Count; i++) recent.Add(turns[i]);
        return recent;
    }

    internal static IReadOnlyList<AiChatTurnMessage> ReplaceImagePrompt(IReadOnlyList<AiChatTurnMessage> turns, string prompt)
    {
        if (turns.Count == 0 || turns[0].Role != "user" || turns[0].Images is not { Count: > 0 }) return turns;
        var updated = turns.ToArray();
        updated[0] = updated[0] with { Content = prompt };
        return updated;
    }

    public static IReadOnlyList<AiChatTurnMessage> CompactSupersededStructuredTurns(
        IReadOnlyList<AiChatTurnMessage> turns,
        bool compactAllWriteBundles = false,
        bool forceCompactLatestForOverflow = false)
    {
        if (turns is null || turns.Count == 0)
        {
            return [];
        }

        int lastLargeWriteBundleTurnIdx = -1;
        int lastWorkspaceMutationTurnIdx = -1;
        for (int i = 0; i < turns.Count; i++)
        {
            if (ContainsLargeWriteBundleCall(turns[i]))
            {
                lastLargeWriteBundleTurnIdx = i;
            }
            if (ContainsAnyWorkspaceMutationCall(turns[i]))
            {
                lastWorkspaceMutationTurnIdx = i;
            }
        }

        bool canElideStaleToolOutputs = forceCompactLatestForOverflow || (lastWorkspaceMutationTurnIdx >= 0 && turns.Count >= 6);
        if (lastLargeWriteBundleTurnIdx < 0 && !canElideStaleToolOutputs)
        {
            return turns;
        }

        var result = new List<AiChatTurnMessage>(turns.Count);
        const string CompactedPlaceholder = "{\"_compacted\":\"superseded write_bundle omitted; workspace holds latest state\"}";
        const string CompactedDiscoveryResultPlaceholder = "{\"_compacted\":\"reference contract applied; consult current workspace if needed\"}";

        for (int i = 0; i < turns.Count; i++)
        {
            AiChatTurnMessage turn = turns[i];
            // Never wipe the latest active write_bundle during normal repair rounds so the LLM sees the exact JSON/JS
            // it must fix (and intra-turn KV cache stays append-only). Only compact the latest bundle on HTTP 400 overflow.
            bool isOlderWriteBundleTurn = lastLargeWriteBundleTurnIdx >= 0 &&
                (i < lastLargeWriteBundleTurnIdx || (forceCompactLatestForOverflow && i == lastLargeWriteBundleTurnIdx));
            if (isOlderWriteBundleTurn && turn.ToolCalls is { Count: > 0 })
            {
                bool changedAnyCall = false;
                var compactedCalls = new List<AiToolCallSpec>(turn.ToolCalls.Count);
                foreach (AiToolCallSpec tc in turn.ToolCalls)
                {
                    if (string.Equals(tc.Name, StudioToolTransport.ToolWriteBundle, StringComparison.Ordinal) &&
                        tc.ArgumentsJson.Length > CompactableWriteBundleMinChars)
                    {
                        compactedCalls.Add(tc with { ArgumentsJson = CompactedPlaceholder });
                        changedAnyCall = true;
                    }
                    else
                    {
                        compactedCalls.Add(tc);
                    }
                }

                string? compactedReasoning = forceCompactLatestForOverflow &&
                                             !string.IsNullOrEmpty(turn.ReasoningContent) &&
                                             turn.ReasoningContent.Length > 600
                    ? "… " + turn.ReasoningContent[^400..]
                    : turn.ReasoningContent;

                result.Add(changedAnyCall || !ReferenceEquals(compactedReasoning, turn.ReasoningContent)
                    ? turn with { ToolCalls = compactedCalls, ReasoningContent = compactedReasoning }
                    : turn);
            }
            else if (canElideStaleToolOutputs &&
                     string.Equals(turn.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrEmpty(turn.Content) &&
                     turn.Content.Length > 1_200 &&
                     (forceCompactLatestForOverflow ? i < turns.Count - 2 : i < lastWorkspaceMutationTurnIdx && i < turns.Count - 4) &&
                     turn.ToolName is StudioToolTransport.ToolInspectCapabilities
                         or StudioToolTransport.ToolTestWidget
                         or StudioToolTransport.ToolReadWorkspace
                         or StudioToolTransport.ToolProbeHttp)
            {
                result.Add(turn with { Content = CompactedDiscoveryResultPlaceholder });
            }
            else if (forceCompactLatestForOverflow &&
                     string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrEmpty(turn.ReasoningContent) &&
                     turn.ReasoningContent.Length > 600 &&
                     i < turns.Count - 2)
            {
                result.Add(turn with { ReasoningContent = "… " + turn.ReasoningContent[^400..] });
            }
            else
            {
                result.Add(turn);
            }
        }

        _ = compactAllWriteBundles;
        return result;
    }

    public static CustomWidgetDesignBrief SanitizeAndRollBrief(
        CustomWidgetDesignBrief current,
        StudioBriefUpdateSpec? updates,
        CustomWidgetManifest? newManifest,
        string? rawUserPrompt,
        string? startDraftIdea,
        bool isInitialOrEmptyBrief)
    {
        ArgumentNullException.ThrowIfNull(current);

        CustomWidgetDesignBrief sanitized = current;
        if (IsSyntheticRepairOrSystemPrompt(sanitized.Purpose))
        {
            sanitized = sanitized with { Purpose = string.Empty };
        }

        if (sanitized.ConfirmedRequirements.Any(IsSyntheticRepairOrSystemPrompt))
        {
            sanitized = sanitized with
            {
                ConfirmedRequirements = sanitized.ConfirmedRequirements
                    .Where(static r => !IsSyntheticRepairOrSystemPrompt(r))
                    .ToList()
            };
        }

        bool effectivelyEmpty = sanitized.IsEmpty || string.IsNullOrWhiteSpace(sanitized.Purpose);
        string normalizedStartIdea = !string.IsNullOrWhiteSpace(startDraftIdea) && !IsSyntheticRepairOrSystemPrompt(startDraftIdea)
            ? NormalizeSingleLine(startDraftIdea, 240)
            : string.Empty;
        string normalizedRawPrompt = !string.IsNullOrWhiteSpace(rawUserPrompt) && !IsSyntheticRepairOrSystemPrompt(rawUserPrompt)
            ? NormalizeSingleLine(rawUserPrompt, 240)
            : string.Empty;

        if (updates is { HasAnyChange: true })
        {
            CustomWidgetDesignBrief applied = CustomWidgetStudioSessionStore.ApplyBriefUpdates(sanitized, updates);
            string anchorPurpose = !effectivelyEmpty ? sanitized.Purpose : normalizedStartIdea;
            if (updates.Reset != true &&
                !string.IsNullOrWhiteSpace(anchorPurpose) &&
                !string.IsNullOrWhiteSpace(normalizedRawPrompt) &&
                !string.Equals(anchorPurpose, normalizedRawPrompt, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(applied.Purpose) ||
                 string.Equals(NormalizeSingleLine(applied.Purpose, 240), normalizedRawPrompt, StringComparison.OrdinalIgnoreCase)))
            {
                applied = applied with { Purpose = anchorPurpose };
                applied = RollPromptLineIntoConfirmed(applied, rawUserPrompt!);
            }
            else if (string.IsNullOrWhiteSpace(applied.Purpose))
            {
                string fallback = ResolveCleanPurposeFallback(newManifest, rawUserPrompt, startDraftIdea);
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    applied = applied with { Purpose = fallback };
                }
            }

            return applied;
        }

        if (effectivelyEmpty)
        {
            string seedPurpose = ResolveCleanPurposeFallback(newManifest, rawUserPrompt, startDraftIdea);
            if (!string.IsNullOrWhiteSpace(seedPurpose))
            {
                return sanitized with { Purpose = seedPurpose };
            }
        }

        // Never auto-roll raw user prompts or bug complaints into ConfirmedRequirements without structured updates.
        _ = isInitialOrEmptyBrief;
        return sanitized;
    }

    private static CustomWidgetDesignBrief RollPromptLineIntoConfirmed(
        CustomWidgetDesignBrief brief,
        string rawUserPrompt)
    {
        string rolledLine = NormalizeSingleLine(rawUserPrompt, 120);
        if (rolledLine.Length < 2 ||
            StudioTurnStageRouter.IsDiagnosticComplaintOnly(rolledLine) ||
            string.Equals(rolledLine, brief.Purpose, StringComparison.OrdinalIgnoreCase) ||
            brief.ConfirmedRequirements.Any(r => string.Equals(r, rolledLine, StringComparison.OrdinalIgnoreCase)))
        {
            return brief;
        }

        var updatedConfirmed = new List<string>(brief.ConfirmedRequirements) { rolledLine };
        while (updatedConfirmed.Count > CustomWidgetStudioSessionStore.MaxDurableDecisionsPerSection)
        {
            updatedConfirmed.RemoveAt(0);
        }

        return brief with { ConfirmedRequirements = updatedConfirmed };
    }

    private static string ResolveCleanPurposeFallback(
        CustomWidgetManifest? newManifest,
        string? rawUserPrompt,
        string? startDraftIdea)
    {
        if (!string.IsNullOrWhiteSpace(startDraftIdea) &&
            !IsSyntheticRepairOrSystemPrompt(startDraftIdea))
        {
            return NormalizeSingleLine(startDraftIdea, 240);
        }

        if (newManifest is not null &&
            !string.IsNullOrWhiteSpace(newManifest.Description) &&
            !IsSyntheticRepairOrSystemPrompt(newManifest.Description))
        {
            return NormalizeSingleLine(newManifest.Description, 240);
        }

        if (!string.IsNullOrWhiteSpace(rawUserPrompt) &&
            !IsSyntheticRepairOrSystemPrompt(rawUserPrompt))
        {
            return NormalizeSingleLine(rawUserPrompt, 240);
        }

        if (newManifest is not null && !string.IsNullOrWhiteSpace(newManifest.Name))
        {
            return NormalizeSingleLine(newManifest.Name, 240);
        }

        return string.Empty;
    }

    private static bool ContainsLargeWriteBundleCall(AiChatTurnMessage turn)
    {
        if (!string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ||
            turn.ToolCalls is not { Count: > 0 })
        {
            return false;
        }

        foreach (AiToolCallSpec tc in turn.ToolCalls)
        {
            if (string.Equals(tc.Name, StudioToolTransport.ToolWriteBundle, StringComparison.Ordinal) &&
                tc.ArgumentsJson.Length > CompactableWriteBundleMinChars)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyWorkspaceMutationCall(AiChatTurnMessage turn)
    {
        if (!string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ||
            turn.ToolCalls is not { Count: > 0 })
        {
            return false;
        }

        foreach (AiToolCallSpec tc in turn.ToolCalls)
        {
            if (tc.Name is StudioToolTransport.ToolWriteBundle
                or StudioToolTransport.ToolEditManifest
                or StudioToolTransport.ToolPatchScript)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeSingleLine(string text, int maxChars)
    {
        string singleLine = text.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return singleLine.Length <= maxChars ? singleLine : singleLine[..maxChars].TrimEnd();
    }

    private static string? ResolveBaseLocaleCulture(CustomWidgetLocaleCatalog locales, string? fallbackCulture)
    {
        string? normalizedFallback = !string.IsNullOrWhiteSpace(fallbackCulture)
            ? CustomWidgetLocaleCatalog.NormalizeLocaleFileCode(fallbackCulture)
            : null;
        string? metaBase = locales.Meta?.BaseLocale;
        if (!string.IsNullOrWhiteSpace(normalizedFallback) && locales.Locales.ContainsKey(normalizedFallback))
        {
            return normalizedFallback;
        }
        if (!string.IsNullOrWhiteSpace(fallbackCulture) && locales.Locales.ContainsKey(fallbackCulture))
        {
            return fallbackCulture;
        }
        if (!string.IsNullOrWhiteSpace(metaBase) && locales.Locales.ContainsKey(metaBase))
        {
            return metaBase;
        }
        if (locales.Locales.ContainsKey("zh-CN"))
        {
            return "zh-CN";
        }
        return locales.Locales.Keys.FirstOrDefault();
    }
}
