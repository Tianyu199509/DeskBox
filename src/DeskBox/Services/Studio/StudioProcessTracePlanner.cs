using System.Text;

namespace DeskBox.Services.Studio;

public enum StudioProcessPhaseVisualState
{
    Pending = 0,
    Running = 1,
    AwaitingConfirmation = 2,
    Completed = 3,
    Warning = 4,
    Skipped = 5
}

public sealed record StudioProcessPhaseGroup(
    StudioProcessPhase Phase,
    StudioProcessPhaseVisualState VisualState,
    string Summary,
    long DurationMs,
    IReadOnlyList<StudioStreamStepItem> Steps,
    bool DefaultExpanded);

/// <summary>
/// Pure, UI-free planning and projection logic for the Custom Widget Workshop's
/// 4-phase process record (<c>1 · 理解需求</c> → <c>2 · 搭建结构</c> → <c>3 · 编写逻辑</c> → <c>4 · 校验修复</c>),
/// smart post-understanding confirmation gate routing, and one-line thought title normalization.
/// </summary>
public static class StudioProcessTracePlanner
{
    public const int MaxThoughtTitleChars = 48;
    public const int MaxChecklistItems = 5;
    public const int MaxChecklistItemChars = 72;
    public const int MaxPersistedStepDetailChars = 1200;

    private static readonly string[] SkipConfirmMarkers =
    [
        // zh-CN
        "直接生成",
        "直接做",
        "直接改",
        "不用确认",
        "无需确认",
        "不用问",
        "别问",
        "一步到位",
        "已确认方案",
        "- [x] ",
        "按所选方案",
        "直接开始",
        "开始构建",
        // zh-TW
        "直接產生",
        "不用確認",
        "無需確認",
        "不用問",
        "別問",
        "按所選方案",
        "直接開始",
        "開始建置",
        // en-US
        "confirmed plan:",
        "build directly",
        "just build",
        "skip confirm",
        "no questions",
        "without asking",
        // tr-TR
        "doğrudan oluştur",
        "direkt oluştur",
        "direkt yap",
        "hemen oluştur",
        "onay sorma",
        "sormadan oluştur",
        "sormadan yap",
        "onaysız oluştur",
        "onaylanan plan",
        // ja-JP
        "直接作成",
        "直接作って",
        "そのまま作成",
        "確認なし",
        "確認不要",
        "質問なし",
        // ko-KR
        "바로 생성",
        "바로 만들어",
        "직접 생성",
        "확인 없이",
        "묻지 말고",
        // de-DE
        "direkt erstellen",
        "direkt generieren",
        "ohne rückfrage",
        "ohne bestätigung",
        "ohne nachfragen",
        // fr-FR
        "générer directement",
        "créer directement",
        "sans demander",
        "sans confirmation",
        // es-ES
        "generar directamente",
        "crear directamente",
        "sin preguntar",
        "sin confirmación",
        // pt-BR
        "gerar diretamente",
        "criar diretamente",
        "sem perguntar",
        "sem confirmação",
        // ru-RU
        "сразу создай",
        "сразу сгенерируй",
        "без подтверждения",
        "без вопросов",
        // ar-SA
        "أنشئ مباشرة",
        "أنشئه مباشرة",
        "بدون تأكيد",
        "بدون أسئلة",
        // hi-IN
        "सीधे बनाएं",
        "बिना पूछे",
        "बिना पुष्टि",
        // bn-BD
        "সরাসরি তৈরি",
        "জিজ্ঞাসা না করে",
        "নিশ্চিতকরণ ছাড়া"
    ];

    private static readonly string[] PureConsultationPrefixes =
    [
        "有什么区别", "有什么用", "是什么作用", "干什么", "存在哪里", "是干嘛", "会同步吗",
        "怎么",
        "如何",
        "为什么",
        "能不能",
        "是否支持",
        "支持吗",
        "是什么",
        "在哪",
        "怎麼",
        "為什麼",
        "是否支援",
        "支援嗎",
        "是什麼",
        "how",
        "why",
        "what",
        "where",
        "can deskbox",
        "does deskbox",
        "is it possible",
        "nasıl",
        "neden",
        "nedir",
        "nerede",
        "どのように",
        "どうやって",
        "なぜ",
        "어떻게",
        "왜",
        "wie",
        "warum",
        "comment",
        "pourquoi",
        "cómo",
        "por qué",
        "como",
        "как",
        "почему",
        "كيف",
        "لماذا",
        "कैसे",
        "क्यों",
        "কিভাবে",
        "কেন"
    ];

    private static readonly string[] StartFromProposalMarkers =
    [
        "按这个做", "按這個做", "按第二个做", "按第一个做", "按第二個做", "开始做", "开始制作",
        "做出来", "生成预览", "生成格子", "开始生成", "build it", "build this", "build the", "go ahead", "start building"
    ];

    private static readonly string[] DiscussionOnlyMarkers =
    [
        "只回复", "只回答", "只解释", "不要改代码", "不用改代码", "不需要改代码", "先别改", "先别做", "先別做",
        "不要修改", "不要直接生成", "先回答", "先解释", "先不要生成", "先别生成", "先不生成", "just explain", "just answer", "don't edit", "do not modify"
    ];

    private static readonly string[] BuildIntentMarkers =
    [
        "按这个做", "按這個做", "按第二个做", "开始做", "开始制作", "build it", "go ahead",
        "做个",
        "做一个",
        "生成",
        "创建",
        "新建",
        "写一个",
        "帮我做",
        "改成",
        "重做",
        "增加",
        "添加",
        "做個",
        "做一個",
        "建立",
        "寫一個",
        "幫我做",
        "build",
        "create",
        "make",
        "design",
        "add",
        "rebuild",
        "oluştur",
        "tasarla",
        "ekle",
        "作成",
        "作って",
        "생성",
        "만들어",
        "erstellen",
        "créer",
        "crear",
        "criar",
        "создай",
        "أنشئ",
        "बनाएं",
        "তৈরি"
    ];

    private static readonly string[] MajorEditOverhaulMarkers =
    [
        // zh-CN / zh-TW
        "重做",
        "推翻",
        "彻底改",
        "整體改版",
        "彻底改版",
        "整体改版",
        "全部重写",
        "全部重寫",
        "徹底改",
        "换成另一个",
        "換成另一個",
        "改成一个",
        "改成一個",
        "新增一套",
        "加一个完整的",
        "加一個完整的",
        "接入接口",
        "接入实时",
        "接入即時",
        "数据源",
        "資料源",
        // en-US
        "rebuild",
        "from scratch",
        "overhaul",
        "redesign the whole",
        "replace the entire",
        // tr-TR
        "baştan yap",
        "sıfırdan yap",
        "sıfırdan oluştur",
        "tamamen yenile",
        "komple değiştir",
        "baştan tasarla",
        "canlı veri kaynağı",
        // ja-JP
        "作り直し",
        "全面改修",
        "最初から作り",
        "ライブデータ",
        // ko-KR
        "처음부터 다시",
        "전면 개편",
        "완전히 새로",
        "실시간 데이터",
        // de-DE
        "komplett neu",
        "von grund auf",
        "grundlegend überarbeiten",
        // fr-FR
        "refaire à zéro",
        "repenser entièrement",
        "refonte complète",
        // es-ES
        "rehacer desde cero",
        "rediseñar por completo",
        "reemplazar todo",
        // pt-BR
        "refazer do zero",
        "redesenhar tudo",
        "reformular completamente",
        // ru-RU
        "переделай с нуля",
        "полностью переработай",
        "полная переделка",
        // ar-SA
        "أعد البناء",
        "من الصفر",
        "إعادة تصميم كاملة",
        // hi-IN
        "नए सिरे से बनाएं",
        "पूरी तरह बदलें",
        // bn-BD
        "নতুন করে তৈরি",
        "সম্পূর্ণ নতুনভাবে"
    ];

    private static readonly string[] ExplicitPlanOrDivergenceMarkers =
    [
        "给个方案", "给我方案", "给我一个方案", "给我个方案", "提供两个方案", "出两种方案", "提供兩個方案",
        "规划一下", "先给思路", "出个方案", "出個方案", "只要方案", "先給我方案",
        "give me options", "two options", "two designs", "two approaches", "suggest a design", "just a plan",
        "先出方案",
        "先给方案",
        "先給方案",
        "先确认方案",
        "先確認方案",
        "先讨论",
        "先討論",
        "几个方案",
        "幾個方案",
        "几种方案",
        "幾種方案",
        "方案对比",
        "方案對比",
        "propose a plan",
        "show me a plan",
        "plan first",
        "confirm the plan",
        "a few options",
        "which layout",
        "önce plan",
        "plan öner",
        "まず案を",
        "先にプラン",
        "먼저 계획",
        "erst einen plan",
        "d'abord un plan",
        "primero un plan",
        "primeiro um plano",
        "сначала план",
        "خطة أولاً",
        "पहले योजना",
        "আগে পরিকল্পনা"
    ];

    /// <summary>
    /// Decides whether a Studio turn should pause at the end of Phase 1 (<c>理解需求</c>)
    /// to present the inline Plan Confirmation Card before mutating the workspace:
    /// <list type="bullet">
    /// <item>Turn-0 new widget creation pauses for confirmation unless the user explicitly asks to build directly, starts from an inspiration/template seed or attached reference images without asking for plan divergence, or only asks a pure question.</item>
    /// <item>Targeted node tweaks, minor refinements, system auto-repairs, and continuations from a confirmed plan run straight through Phases 1–4.</item>
    /// <item>Existing-widget requests pause only when asking for a full overhaul or brand-new live data integration.</item>
    /// </list>
    /// </summary>
    public static bool ShouldRequestPlanConfirmation(
        string? prompt,
        bool hasExistingManifest,
        string? targetNodePath = null,
        bool isSystemOrRepairPrompt = false,
        bool isConfirmedContinuation = false,
        bool hasPriorClarifyTurn = false,
        bool hasReferenceImages = false,
        bool isFromInspirationOrTemplate = false) =>
        ResolveTurnIntent(prompt, hasExistingManifest, targetNodePath, isSystemOrRepairPrompt,
            isConfirmedContinuation, hasPriorClarifyTurn, hasReferenceImages, isFromInspirationOrTemplate)
            is StudioTurnIntent.Confirm or StudioTurnIntent.Propose;

    public static StudioTurnIntent ResolveTurnIntent(
        string? prompt,
        bool hasExistingManifest,
        string? targetNodePath = null,
        bool isSystemOrRepairPrompt = false,
        bool isConfirmedContinuation = false,
        bool hasPriorClarifyTurn = false,
        bool hasReferenceImages = false,
        bool isFromInspirationOrTemplate = false,
        bool followingProposal = false,
        bool isProposalStarter = false)
    {
        string trimmed = NormalizeForMarkerMatch(prompt);
        if (trimmed.Length == 0 || isSystemOrRepairPrompt || isConfirmedContinuation)
        {
            return StudioTurnIntent.Edit;
        }

        if (followingProposal && !isProposalStarter &&
            (trimmed.Contains("有什么区别", StringComparison.Ordinal) || ContainsMarker(trimmed, "how do they differ")))
        {
            return StudioTurnIntent.Answer;
        }

        if (isProposalStarter || HasExplicitPlanOrDivergenceRequest(trimmed))
        {
            return StudioTurnIntent.Propose;
        }

        if (DiscussionOnlyMarkers.Any(marker => ContainsMarker(trimmed, marker)))
        {
            return StudioTurnIntent.Answer;
        }

        if (SkipConfirmMarkers.Any(marker => ContainsMarker(trimmed, marker)))
        {
            return StudioTurnIntent.Edit;
        }

        if (LooksLikePureConsultationQuestion(trimmed))
        {
            return StudioTurnIntent.Answer;
        }

        if (followingProposal)
        {
            return StartFromProposalMarkers.Any(marker => ContainsMarker(trimmed, marker))
                ? StudioTurnIntent.Edit : StudioTurnIntent.Propose;
        }

        if (!string.IsNullOrWhiteSpace(targetNodePath))
        {
            return StudioTurnIntent.Edit;
        }

        if (!hasExistingManifest)
        {
            return hasPriorClarifyTurn || isFromInspirationOrTemplate || hasReferenceImages ||
                IsConcreteLocalBuild(trimmed) || !StudioTurnStageRouter.ShouldPreferInitialClarification(trimmed, false, null)
                ? StudioTurnIntent.Edit : StudioTurnIntent.Confirm;
        }

        return MajorEditOverhaulMarkers.Any(marker => ContainsMarker(trimmed, marker))
            ? StudioTurnIntent.Confirm : StudioTurnIntent.Edit;
    }

    private static bool IsConcreteLocalBuild(string prompt) =>
        BuildIntentMarkers.Any(marker => ContainsMarker(prompt, marker)) &&
        !StudioTurnStageRouter.MentionsOpenScopeDomain(prompt) &&
        (prompt.Contains("点一下", StringComparison.Ordinal) || prompt.Contains("点一次", StringComparison.Ordinal) ||
         prompt.Contains("点击", StringComparison.Ordinal) || ContainsMarker(prompt, "on click"));

    private static bool HasExplicitPlanOrDivergenceRequest(string normalizedPrompt)
    {
        if (normalizedPrompt.Contains("方案", StringComparison.Ordinal) &&
            (normalizedPrompt.Contains("给我", StringComparison.Ordinal) ||
             normalizedPrompt.Contains("給我", StringComparison.Ordinal)) &&
            !SkipConfirmMarkers.Any(marker => ContainsMarker(normalizedPrompt, marker)))
        {
            return true;
        }

        foreach (string marker in ExplicitPlanOrDivergenceMarkers)
        {
            if (ContainsMarker(normalizedPrompt, marker))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikePureConsultationQuestion(string normalizedPrompt)
    {
        bool endsWithQuestion = normalizedPrompt.EndsWith('?') || normalizedPrompt.EndsWith('？') || normalizedPrompt.EndsWith('؟');
        bool startsWithConsult = false;
        foreach (string prefix in PureConsultationPrefixes)
        {
            if (ContainsMarker(normalizedPrompt, prefix))
            {
                startsWithConsult = true;
                break;
            }
        }

        if (!endsWithQuestion && !startsWithConsult)
        {
            return false;
        }

        if (normalizedPrompt.StartsWith("怎么", StringComparison.Ordinal) ||
            normalizedPrompt.StartsWith("如何", StringComparison.Ordinal) ||
            normalizedPrompt.StartsWith("how do i ", StringComparison.Ordinal))
        {
            return !normalizedPrompt.Contains("帮我", StringComparison.Ordinal);
        }

        foreach (string buildVerb in BuildIntentMarkers)
        {
            if (ContainsMarker(normalizedPrompt, buildVerb))
            {
                return false;
            }
        }

        return endsWithQuestion || startsWithConsult;
    }

    private static string NormalizeForMarkerMatch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string lower = input.Trim().ToLowerInvariant();
        // Turkish capital İ folds via ToLowerInvariant() to 'i' + U+0307; strip combining dot so markers match uniformly.
        return lower.IndexOf('\u0307') >= 0
            ? lower.Replace("\u0307", string.Empty, StringComparison.Ordinal)
            : lower;
    }

    private static bool IsLatinLetterOrDigit(char ch) =>
        (ch <= '\u024F' && char.IsLetterOrDigit(ch));

    private static bool ContainsMarker(string normalizedText, string marker)
    {
        string normalizedMarker = NormalizeForMarkerMatch(marker);
        if (normalizedMarker.Length == 0 || normalizedText.Length < normalizedMarker.Length)
        {
            return false;
        }

        bool checkLeftBoundary = normalizedMarker[0] <= '\u024F' && char.IsLetter(normalizedMarker[0]);
        bool checkRightBoundary = normalizedMarker[^1] <= '\u024F' && char.IsLetter(normalizedMarker[^1]);

        int searchFrom = 0;
        while (searchFrom <= normalizedText.Length - normalizedMarker.Length)
        {
            int idx = normalizedText.IndexOf(normalizedMarker, searchFrom, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            bool leftOk = !checkLeftBoundary ||
                          idx == 0 ||
                          !IsLatinLetterOrDigit(normalizedText[idx - 1]);
            int afterIdx = idx + normalizedMarker.Length;
            bool rightOk = !checkRightBoundary ||
                           afterIdx >= normalizedText.Length ||
                           !IsLatinLetterOrDigit(normalizedText[afterIdx]);

            if (leftOk && rightOk)
            {
                return true;
            }

            searchFrom = idx + 1;
        }

        return false;
    }

    public static string BuildPhaseConfirmationPromptDirective(bool isChinese, string targetLanguage)
    {
        if (isChinese)
        {
            return
                """
                ## 【本轮阶段门禁：仅执行「1 · 理解需求」并输出方案确认单】
                本轮必须先向用户确认设计方案，**严禁在本轮调用 `write_bundle`、`edit_manifest` 或 `patch_script` 修改工作区**：
                1. 如需核实组件能力或测试公开 URL，可先调用只读工具（`inspect_capabilities` / `probe_http` / `read_workspace`），并附带 `thoughtTitle`。
                2. 若需求明显超出 DeskBox 原生卡片能力边界，调用 `finish_turn(kind="unsupported", ...)`；若仅为纯原理咨询，调用 `finish_turn(kind="answer", ...)`。
                3. 正常新建或改版需求：调用 `finish_turn(kind="clarify", thoughtTitle="一句中文概括设计切入点", reply="1-2 句亲切说明", planChecklist=[3-5 条清晰可勾选的中文制作清单，覆盖尺寸布局、核心交互、数据/统计、个性化设置], questions=[如有 1-3 个关键设计/数据源分歧则提供选项并标 recommended:true；需求已明确时可传空数组], briefPurpose="一句话组件目标")`。
                """;
        }

        return
            $"""
            ## [Turn Gate: Complete Phase 1 (Understand Requirements) & Present Plan Confirmation]
            Pause for user confirmation before building — **DO NOT call `write_bundle`, `edit_manifest`, or `patch_script` in this turn**:
            1. Optionally run read-only discovery (`inspect_capabilities` / `probe_http` / `read_workspace`) with `thoughtTitle`.
            2. If the request is out-of-scope, call `finish_turn(kind="unsupported", ...)`; if pure Q&A, call `finish_turn(kind="answer", ...)`.
            3. Otherwise call `finish_turn(kind="clarify", thoughtTitle="concise 1-line design angle in {targetLanguage}", reply="friendly 1-2 sentence overview in {targetLanguage}", planChecklist=[3-5 concrete user-readable checklist items covering layout/size, core interaction, data/metrics, and settings in {targetLanguage}], questions=[optional 1-3 key choices with recommended:true, or empty array when unambiguous], briefPurpose="1-line widget purpose")`.
            """;
    }

    public static StudioProcessPhase ClassifyStepPhase(StudioStreamStepItem step)
    {
        if (step.Phase is { } explicitPhase)
        {
            return explicitPhase;
        }

        if (step.Kind == StudioProcessStepKind.PlanConfirmation)
        {
            return StudioProcessPhase.Understand;
        }

        if (step.Kind is StudioProcessStepKind.Validation or StudioProcessStepKind.Repair)
        {
            return StudioProcessPhase.Validate;
        }

        string id = step.Id ?? string.Empty;
        if (id.Equals("validate", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("repair-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("noop-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("autofix-", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("gate", StringComparison.OrdinalIgnoreCase))
        {
            return StudioProcessPhase.Validate;
        }

        if (id.Contains("patch_script", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("bundle_script", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("logic", StringComparison.OrdinalIgnoreCase))
        {
            return StudioProcessPhase.Script;
        }

        if (id.Contains("write_bundle", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("edit_manifest", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("patch_manifest", StringComparison.OrdinalIgnoreCase))
        {
            return StudioProcessPhase.Assemble;
        }

        return StudioProcessPhase.Understand;
    }

    public static StudioProcessPhase MapGenerationStageToPhase(AiGenerationStage stage, string? activeToolName = null)
    {
        if (!string.IsNullOrWhiteSpace(activeToolName))
        {
            string norm = StudioToolTransport.NormalizeToolName(activeToolName);
            if (string.Equals(norm, StudioToolTransport.ToolPatchScript, StringComparison.Ordinal))
            {
                return StudioProcessPhase.Script;
            }
            if (string.Equals(norm, StudioToolTransport.ToolWriteBundle, StringComparison.Ordinal) ||
                string.Equals(norm, StudioToolTransport.ToolEditManifest, StringComparison.Ordinal))
            {
                return StudioProcessPhase.Assemble;
            }
            if (string.Equals(norm, StudioToolTransport.ToolReadWorkspace, StringComparison.Ordinal) ||
                string.Equals(norm, StudioToolTransport.ToolInspectCapabilities, StringComparison.Ordinal) ||
                string.Equals(norm, StudioToolTransport.ToolProbeHttp, StringComparison.Ordinal))
            {
                return StudioProcessPhase.Understand;
            }
        }

        return stage switch
        {
            AiGenerationStage.Connecting or
            AiGenerationStage.Thinking or
            AiGenerationStage.ReadingWorkspace or
            AiGenerationStage.InspectingCapabilities or
            AiGenerationStage.ProbingApi => StudioProcessPhase.Understand,
            AiGenerationStage.GeneratingJson or
            AiGenerationStage.PatchingWorkspace => StudioProcessPhase.Assemble,
            AiGenerationStage.Validating or
            AiGenerationStage.AutoRepairing => StudioProcessPhase.Validate,
            _ => StudioProcessPhase.Understand
        };
    }

    public static string? NormalizeThoughtTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return null;
        }

        string cleaned = rawTitle
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim()
            .Trim('"', '\'', '“', '”', '【', '】', '[', ']', '•', '-', '*');

        foreach (string prefix in (ReadOnlySpan<string>)["思路：", "思路:", "思考：", "思考:", "Thought:", "Intent:"])
        {
            if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[prefix.Length..].Trim();
            }
        }

        if (cleaned.Length < 2)
        {
            return null;
        }

        return cleaned.Length > MaxThoughtTitleChars
            ? cleaned[..(MaxThoughtTitleChars - 1)].TrimEnd() + "…"
            : cleaned;
    }

    /// <summary>
    /// Produces a user-friendly one-line thought title: prefers the model-emitted
    /// <paramref name="explicitThoughtTitle"/>; if omitted by a third-party model,
    /// extracts a clean summary line (never dumping raw English chain-of-thought onto a Chinese UI).
    /// </summary>
    public static string ResolveThoughtTitle(
        string? explicitThoughtTitle,
        string? rawThinkingText,
        StudioProcessPhase phase,
        bool isChinese,
        Func<string, string>? translate = null)
    {
        if (NormalizeThoughtTitle(explicitThoughtTitle) is { } direct)
        {
            return direct;
        }

        if (!string.IsNullOrWhiteSpace(rawThinkingText))
        {
            foreach (string rawLine in rawThinkingText.Split('\n'))
            {
                string line = rawLine.Trim().TrimStart('-', '*', '#', '>', ' ');
                if (line.Length < 4 || line.StartsWith('{') || line.StartsWith('`'))
                {
                    continue;
                }

                // On Chinese UI, avoid promoting raw English reasoning lines as the visible L2 title.
                if (isChinese && !ContainsCjk(line))
                {
                    continue;
                }

                int stopIdx = line.IndexOfAny(['。', '！', '？', ';', '；']);
                if (stopIdx >= 4)
                {
                    line = line[..stopIdx];
                }
                else if (!isChinese)
                {
                    int dotIdx = line.IndexOf(". ", StringComparison.Ordinal);
                    if (dotIdx >= 6)
                    {
                        line = line[..dotIdx];
                    }
                }

                if (NormalizeThoughtTitle(line) is { } extracted)
                {
                    return extracted;
                }
            }
        }

        string fallbackKey = phase switch
        {
            StudioProcessPhase.Understand => "CustomWidget.Workshop.Process.FallbackThoughtUnderstand",
            StudioProcessPhase.Assemble => "CustomWidget.Workshop.Process.FallbackThoughtAssemble",
            StudioProcessPhase.Script => "CustomWidget.Workshop.Process.FallbackThoughtScript",
            _ => "CustomWidget.Workshop.Process.FallbackThoughtValidate"
        };
        if (translate is not null)
        {
            return translate(fallbackKey);
        }

        return isChinese
            ? phase switch
            {
                StudioProcessPhase.Understand => "梳理功能边界与卡片分区方案",
                StudioProcessPhase.Assemble => "组织界面层级与组件布局结构",
                StudioProcessPhase.Script => "推演状态流转与交互计算逻辑",
                _ => "核对结构完整性与运行表现"
            }
            : phase switch
            {
                StudioProcessPhase.Understand => "Analyzed requirements and card layout structure",
                StudioProcessPhase.Assemble => "Planned component hierarchy and visual layout",
                StudioProcessPhase.Script => "Designed state transitions and script logic",
                _ => "Verified structure and runtime behavior"
            };
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF')
            {
                return true;
            }
        }

        return false;
    }

    public static List<string> NormalizeChecklistItems(
        IReadOnlyList<string>? explicitItems,
        StudioBriefUpdateSpec? briefUpdates = null,
        string? fallbackPrompt = null)
    {
        var result = new List<string>(MaxChecklistItems);
        void AppendCandidates(IEnumerable<string>? candidates)
        {
            if (candidates is null)
            {
                return;
            }

            foreach (string raw in candidates)
            {
                if (result.Count >= MaxChecklistItems)
                {
                    break;
                }

                string item = (raw ?? string.Empty)
                    .Replace("\r\n", " ", StringComparison.Ordinal)
                    .Replace('\r', ' ')
                    .Replace('\n', ' ')
                    .Trim()
                    .TrimStart('-', '*', '•', '☑', '✓', ' ');
                if (item.Length < 2)
                {
                    continue;
                }

                if (item.Length > MaxChecklistItemChars)
                {
                    item = item[..(MaxChecklistItemChars - 1)].TrimEnd() + "…";
                }

                if (!result.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(item);
                }
            }
        }

        AppendCandidates(explicitItems);
        if (result.Count == 0 && briefUpdates is not null)
        {
            AppendCandidates(briefUpdates.AddConfirmed);
            AppendCandidates(briefUpdates.AddStylePreferences);
            if (result.Count == 0 && !string.IsNullOrWhiteSpace(briefUpdates.Purpose))
            {
                AppendCandidates([briefUpdates.Purpose!]);
            }
        }

        if (result.Count == 0 && !string.IsNullOrWhiteSpace(fallbackPrompt))
        {
            string[] clauses = fallbackPrompt.Split(
                ['；', ';', '。', '\n', '，'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            AppendCandidates(clauses.Where(static c => c.Length >= 4));
        }

        return result;
    }

    /// <summary>
    /// Projects flat execution steps into the fixed 4-phase skeleton with automatic
    /// collapse rules and graceful skipped-phase summaries.
    /// </summary>
    public static IReadOnlyList<StudioProcessPhaseGroup> BuildPhaseGroups(
        IReadOnlyList<StudioStreamStepItem> steps,
        bool isInFlight,
        AiGenerationStage currentStage,
        string? activeToolName,
        string? turnKind,
        Func<string, string> translate,
        Func<string, object[], string> format)
    {
        var buckets = new Dictionary<StudioProcessPhase, List<StudioStreamStepItem>>(4)
        {
            [StudioProcessPhase.Understand] = [],
            [StudioProcessPhase.Assemble] = [],
            [StudioProcessPhase.Script] = [],
            [StudioProcessPhase.Validate] = []
        };

        foreach (StudioStreamStepItem step in steps)
        {
            StudioProcessPhase phase = ClassifyStepPhase(step);
            if (buckets.TryGetValue(phase, out List<StudioStreamStepItem>? bucket))
            {
                bucket.Add(step);
            }
        }

        bool isClarifyTurn = !isInFlight && string.Equals(turnKind, "clarify", StringComparison.OrdinalIgnoreCase);
        bool isNonEditConsult = !isInFlight &&
                                (turnKind == "proposal" || string.Equals(turnKind, "answer", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(turnKind, "unsupported", StringComparison.OrdinalIgnoreCase));

        StudioProcessPhase activeInFlightPhase = StudioProcessPhase.Understand;
        if (isInFlight)
        {
            StudioStreamStepItem? runningStep = steps.LastOrDefault(static s => s.State == StudioStreamStepState.Running);
            if (runningStep is not null)
            {
                activeInFlightPhase = ClassifyStepPhase(runningStep);
            }
            else
            {
                activeInFlightPhase = MapGenerationStageToPhase(currentStage, activeToolName);
                for (int p = 4; p >= 1; p--)
                {
                    var candidate = (StudioProcessPhase)p;
                    if (buckets.TryGetValue(candidate, out List<StudioStreamStepItem>? phaseBucket) &&
                        phaseBucket.Count > 0 &&
                        candidate > activeInFlightPhase)
                    {
                        activeInFlightPhase = candidate;
                        break;
                    }
                }
            }
        }

        StudioProcessPhase highestTouchedPhase = StudioProcessPhase.Understand;
        for (int p = 4; p >= 1; p--)
        {
            if (buckets[(StudioProcessPhase)p].Count > 0)
            {
                highestTouchedPhase = (StudioProcessPhase)p;
                break;
            }
        }

        var groups = new List<StudioProcessPhaseGroup>(4);
        foreach (StudioProcessPhase phase in (ReadOnlySpan<StudioProcessPhase>)
                 [StudioProcessPhase.Understand, StudioProcessPhase.Assemble, StudioProcessPhase.Script, StudioProcessPhase.Validate])
        {
            List<StudioStreamStepItem> phaseSteps = buckets[phase];
            long durationMs = 0;
            bool anyRunning = false;
            bool anyWarning = false;
            foreach (StudioStreamStepItem s in phaseSteps)
            {
                durationMs += Math.Max(0, s.DurationMs);
                if (s.State == StudioStreamStepState.Running)
                {
                    anyRunning = true;
                }
                else if (s.State == StudioStreamStepState.Warning)
                {
                    anyWarning = true;
                }
            }

            StudioProcessPhaseVisualState visualState;
            bool defaultExpanded = false;

            if (isClarifyTurn)
            {
                if (phase == StudioProcessPhase.Understand)
                {
                    visualState = StudioProcessPhaseVisualState.AwaitingConfirmation;
                    defaultExpanded = true;
                }
                else
                {
                    visualState = StudioProcessPhaseVisualState.Pending;
                }
            }
            else if (isInFlight)
            {
                if (phase == activeInFlightPhase || anyRunning)
                {
                    visualState = StudioProcessPhaseVisualState.Running;
                    defaultExpanded = true;
                }
                else if (phase < activeInFlightPhase)
                {
                    visualState = phaseSteps.Count == 0
                        ? StudioProcessPhaseVisualState.Skipped
                        : (anyWarning ? StudioProcessPhaseVisualState.Warning : StudioProcessPhaseVisualState.Completed);
                }
                else
                {
                    visualState = phaseSteps.Count > 0
                        ? (anyWarning ? StudioProcessPhaseVisualState.Warning : StudioProcessPhaseVisualState.Completed)
                        : StudioProcessPhaseVisualState.Pending;
                }
            }
            else if (isNonEditConsult)
            {
                if (phase == StudioProcessPhase.Understand || phaseSteps.Count > 0)
                {
                    visualState = anyWarning ? StudioProcessPhaseVisualState.Warning : StudioProcessPhaseVisualState.Completed;
                }
                else
                {
                    visualState = StudioProcessPhaseVisualState.Skipped;
                }
            }
            else
            {
                if (phaseSteps.Count > 0)
                {
                    visualState = anyWarning ? StudioProcessPhaseVisualState.Warning : StudioProcessPhaseVisualState.Completed;
                }
                else if (phase == StudioProcessPhase.Understand && highestTouchedPhase > StudioProcessPhase.Understand)
                {
                    visualState = StudioProcessPhaseVisualState.Completed;
                }
                else
                {
                    visualState = StudioProcessPhaseVisualState.Skipped;
                }
            }

            string summary = BuildPhaseSummary(phase, visualState, phaseSteps, translate, format);
            groups.Add(new StudioProcessPhaseGroup(
                phase,
                visualState,
                summary,
                durationMs,
                phaseSteps,
                defaultExpanded));
        }

        return groups;
    }

    private static string BuildPhaseSummary(
        StudioProcessPhase phase,
        StudioProcessPhaseVisualState state,
        IReadOnlyList<StudioStreamStepItem> steps,
        Func<string, string> translate,
        Func<string, object[], string> format)
    {
        if (state == StudioProcessPhaseVisualState.Pending)
        {
            return translate("CustomWidget.Workshop.Process.PhasePending");
        }

        if (state == StudioProcessPhaseVisualState.Skipped)
        {
            return phase switch
            {
                StudioProcessPhase.Assemble => translate("CustomWidget.Workshop.Process.SkipAssemble"),
                StudioProcessPhase.Script => translate("CustomWidget.Workshop.Process.SkipScript"),
                StudioProcessPhase.Validate => translate("CustomWidget.Workshop.Process.SkipValidate"),
                _ => translate("CustomWidget.Workshop.Process.SkipDefault")
            };
        }

        if (state == StudioProcessPhaseVisualState.AwaitingConfirmation)
        {
            return translate("CustomWidget.Workshop.Process.AwaitingConfirmSummary");
        }

        StudioStreamStepItem? confirmStep = steps.LastOrDefault(static s => s.Kind == StudioProcessStepKind.PlanConfirmation);
        if (confirmStep is not null && !string.IsNullOrWhiteSpace(confirmStep.Label))
        {
            return confirmStep.Label;
        }

        StudioStreamStepItem? lastMeaningful = steps.LastOrDefault(static s =>
            s.Kind != StudioProcessStepKind.Thinking && !string.Equals(s.Id, "connect", StringComparison.Ordinal));
        lastMeaningful ??= steps.LastOrDefault();

        if (lastMeaningful is null)
        {
            return translate("CustomWidget.Workshop.Process.PhaseCompleted");
        }

        if (steps.Count <= 1)
        {
            return lastMeaningful.Label;
        }

        int actionCount = steps.Count(static s => s.Kind != StudioProcessStepKind.Thinking);
        return actionCount > 1
            ? format("CustomWidget.Workshop.Process.PhaseSummaryWithCount", [lastMeaningful.Label, actionCount])
            : lastMeaningful.Label;
    }
}
