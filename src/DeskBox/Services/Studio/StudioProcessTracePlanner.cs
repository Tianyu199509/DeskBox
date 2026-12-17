using System.Text;

namespace DeskBox.Services.Studio;

/// <summary>Route a user request and normalize internal generation metadata.</summary>
public static class StudioProcessTracePlanner
{
    public const int MaxThoughtTitleChars = 48;
    public const int MaxPersistedStepDetailChars = 1200;

    // High confidence shortcuts only. Words mentioned in a question are not an instruction.
    private static bool Matches(string message, string pattern) =>
        System.Text.RegularExpressions.Regex.IsMatch(message, pattern,
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(150));

    private static bool DiscussionOnly(string text) => Matches(text,
        @"(?:先|暂时|暫時|现在|目前|这次|本轮)?(?:不要|別|别|不必|不用|无需|先不|暫不|暂不|不需要)(?:直接|马上|现在|真的|实际|动手)?(?:做|改|创建|制作|生成|开始|执行|动|写|应用|調整|调整)|(?:先|只)(?:回答|回复|解释|聊|讨论|讨论一下|分析|说说|看看|了解|商量)|\b(?:just (?:explain|discuss|answer)|(?:don['’]t|do not|no need to) (?:\w+ )?(?:edit|change|make|build|generate|create|start|apply))\b");

    private static bool Exploration(string text) => Matches(text,
        @"(?:有(?:没有|沒有|什么|哪些)|推荐|想听|来点|来几个|帮我想|能做哪些).{0,28}(?:点子|创意|灵感|想法|有趣|好玩|有意思|格子|小组件|方向|方案)|(?:再|多)(?:给我|推荐|来|说|换|想).{0,6}(?:几个|一些|幾個|几种|几个方向)|\b(?:suggest|brainstorm|recommend|give me|any)\b.{0,48}\b(?:ideas?|inspiration|options?|concepts?)\b");

    private static bool Question(string text) => Matches(text,
        @"^(?:如果|假如|假设|要是|怎么|如何|为什么|怎样|能否介绍|请问|有没有|有沒有|你.*(?:什么|哪些|干嘛)|what\b|how\b|why\b|where\b|which\b|is it possible\b|what if\b)|(?:吗|呢|怎样|怎么样|如何|什么区别|什么用|是什么|干什么|存在哪里|能做什么|怎么用|支持吗|会不会|能否实现|可不可以|能不能|是否支持|[?？؟])[\s。？?!！]*$|(?:会怎样|会怎么样|是否支持|有什么区别|怎么实现|为什么|能不能|可不可以|what happens if|can deskbox|does deskbox)");

    private static bool Instructs(string text) => Matches(text,
        @"^(?:请|麻烦|那就|现在|好[，, ]*|就|嗯[，, ]*)*(?:帮我|给我|替我|直接|马上|开始|再|先|继续|去|重新|随便|自由发挥[，, ]*)*(?:做[个一成出下]|构建|制作|生成|创建|新建|重做|修改|改成|换成|调整|移除|删掉|去掉|加上|增加|添加|修复|优化|设计一|画一|开始做|(?:把|将|用|根据|按照).{0,70}(?:改|换|变|画|做|设|调|放|删|加|去|移|缩|挪|合并|修|处理|生成|创建))|^(?:please\s+)?(?:build|make|create|generate|implement|add|remove|change|replace|fix|design|update|move|resize|turn|rename|increase|decrease|keep|repair|track|record|display|show me a preview)\b|(?:^|[，,。！!：: ]+)(?:就|那就|现在|请)?(?:帮我|给我|直接|按.{0,22}|开始|就这么|照.{0,22})(?:做|制作|生成|创建|改|调整|实现|修复|出预览)|\b(?:go ahead|build it|make it|start building)\b");

    private static readonly string[] ExplicitPlanOrDivergenceMarkers =
    [
        "不同的设计", "多个设计方向", "几个设计方案", "给个方案", "给我方案", "给我一个方案", "给我个方案", "提供两个方案", "出两种方案", "提供兩個方案",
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
    /// Clarify material decisions, not ordinary presentation choices. Explicit proposals stay read-only.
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
        bool isProposalStarter = false,
        bool followingDiscussion = false)
    {
        string text = NormalizeForMarkerMatch(prompt);
        if (isSystemOrRepairPrompt || isConfirmedContinuation) return StudioTurnIntent.Edit;
        if (text.Length < 2) return StudioTurnIntent.Answer;
        if (text.Length > 6000) return StudioTurnIntent.Interpret;
        bool discuss = DiscussionOnly(text);
        bool ask = Question(text);
        bool explore = isProposalStarter || HasExplicitPlanOrDivergenceRequest(text) || Exploration(text);
        if (explore && !Matches(text, @"不要.{0,4}(?:方案|推荐|建议)|(?:按|用|照).{0,10}方案.{0,6}(?:做|制作|生成)"))
            return StudioTurnIntent.Propose;
        if (discuss) return StudioTurnIntent.Answer;
        if (followingDiscussion && Matches(text, @"^(?:好[啊吧的]?|嗯|可以|继续|不错|详细点|第.{1,4}个|ok|yes|continue|sounds good)[。!！ ]*$"))
            return StudioTurnIntent.Answer;
        if (WidgetNativeAuthoring.ExplicitQuestion(text)) return StudioTurnIntent.Confirm;
        bool direct = Instructs(text);
        if (ask && !Matches(text, @"^(?:帮我|给我|把|做个|做一个|生成|创建|请帮我|build |make |create )") &&
            !Matches(text, @"^(?:能不能|可不可以|可以|能否)(?:请)?(?:你)?帮我(?:做|改|创建|生成|调整|修复)"))
            return StudioTurnIntent.Answer;
        if (direct && Matches(text, @"^(?:随便|自由发挥[，, ]*)做一?个[。！! ]*$")) return StudioTurnIntent.Edit;
        bool hasContext = hasExistingManifest || hasPriorClarifyTurn || isFromInspirationOrTemplate || hasReferenceImages;
        if (WidgetCreationIntent.NeedsDecision(text, hasContext)) return StudioTurnIntent.Confirm;
        if (direct || isFromInspirationOrTemplate) return StudioTurnIntent.Edit;
        if (followingDiscussion && Matches(text, @"^(?:开工|开始吧|proceed|start now|let.s build it)[。！!. ]*$")) return StudioTurnIntent.Edit;
        if (followingProposal && Matches(text, @"^(?:第.{1,5}个|更喜欢|我喜欢|比较喜欢|继续|再说|再来|那就|不错|好|可以|就这个)"))
            return Matches(text, "展开|解释|说说|细节") ? StudioTurnIntent.Answer : StudioTurnIntent.Propose;
        // A standalone interaction brief can start an immediate preview. During a conversation
        // the same sentence might only refine an idea, so interpret it in context first.
        if (!followingDiscussion && !hasExistingManifest && !ask &&
            Matches(text, @"^(?:想要|我要|想养成|记个|click to\b)|(?:^|[，,。；;])\s*(?:点一下|每次|每点|输入.{0,15}(?:后|自动)|点击|按下)"))
            return StudioTurnIntent.Edit;
        return StudioTurnIntent.Interpret;
    }

    private static bool HasExplicitPlanOrDivergenceRequest(string normalizedPrompt)
    {
        // The requested deliverable must be a plan. A mention in a separate clause
        // can be content the user wants to work with inside a widget.
        if (normalizedPrompt.Contains("方案", StringComparison.Ordinal) &&
            !normalizedPrompt.Contains("直接做", StringComparison.Ordinal))
        {
            foreach (string clause in normalizedPrompt.Split(['，', ',', '。', '！', '？', '\n', '；'], StringSplitOptions.RemoveEmptyEntries))
            {
                int request = clause.IndexOf("给我", StringComparison.Ordinal);
                if (request < 0) request = clause.IndexOf("給我", StringComparison.Ordinal);
                if (request >= 0 && Matches(clause[request..], @"^(?:给我|給我)(?:几|幾|多|[一二三两兩四五六七八九0-9]+)?(?:个|個|套|种|種|份)?(?:不同的?|备选|设计|制作|可行|[一-龥]{1,8})?方案") && !Instructs(clause))
                    return true;
            }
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
                3. 正常新建或改版需求：调用 `finish_turn(kind="clarify", thoughtTitle="一句中文概括设计切入点", reply="1-2 句亲切说明", planChecklist=[复杂需求可附内部实现安排。只包含用户所要求的内容，不代表用户授权。正文中不要展示步骤或要求管理清单], questions=[如有 1-3 个关键设计/数据源分歧则提供选项并标 recommended:true；需求已明确时可传空数组], briefPurpose="一句话组件目标")`。
                """;
        }

        return
            $"""
            ## [Turn Gate: Complete Phase 1 (Understand Requirements) & Present Plan Confirmation]
            Pause for user confirmation before building — **DO NOT call `write_bundle`, `edit_manifest`, or `patch_script` in this turn**:
            1. Optionally run read-only discovery (`inspect_capabilities` / `probe_http` / `read_workspace`) with `thoughtTitle`.
            2. If the request is out-of-scope, call `finish_turn(kind="unsupported", ...)`; if pure Q&A, call `finish_turn(kind="answer", ...)`.
            3. Otherwise call `finish_turn(kind="clarify", thoughtTitle="concise 1-line design angle in {targetLanguage}", reply="friendly 1-2 sentence overview in {targetLanguage}", planChecklist=[optional internal implementation sequence within the user request, never additional authorization. Do not present numbered steps in the reply], questions=[optional 1-3 key choices with recommended:true, or empty array when unambiguous], briefPurpose="1-line widget purpose")`.
            """;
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

    // Only an explicit model sequence can drive the internal runner. A preference,
    // a style choice or a sentence fragment must never turn into a separate edit.
    public static List<string> NormalizeChecklistItems(IReadOnlyList<string>? explicitItems)
    {
        if (explicitItems is not { Count: > 0 and <= StudioWorkPlan.Limit }) return [];
        var result = new List<string>(explicitItems.Count);
        foreach (string raw in explicitItems)
        {
            string item = raw.Replace('\r', ' ').Replace('\n', ' ').Trim()
                .TrimStart('-', '*', '•', '☑', '✓', ' ');
            // Fall back to one ordinary generation rather than executing a partial instruction.
            if (item.Length is 0 or > StudioWorkPlan.MaxTitleLength) return [];
            if (!result.Contains(item, StringComparer.OrdinalIgnoreCase)) result.Add(item);
        }
        return result;
    }
}
