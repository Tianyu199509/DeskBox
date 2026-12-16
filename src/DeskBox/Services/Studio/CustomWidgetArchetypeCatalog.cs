using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// Token-compact structural archetypes and layout laws injected only on initial creation
/// or explicit layout/tab refactors (skipped on routine iterative refinement turns and Remix).
/// </summary>
public static class CustomWidgetArchetypeCatalog
{
    public static string SelectPromptBlueprintBlock(
        string? currentManifestJson,
        string? userMessage,
        bool isChinese) => SelectPromptBlueprintBlock(currentManifestJson, userMessage, isChinese, out _);

    internal static string SelectPromptBlueprintBlock(
        string? currentManifestJson, string? userMessage, bool isChinese, out bool isRecording)
    {
        isRecording = false;
        bool isBlankCreation = string.IsNullOrWhiteSpace(currentManifestJson);
        bool isExplicitLayoutRefactor = !isBlankCreation && RequestsStructuralRebuild(userMessage);
        if (!isBlankCreation && !isExplicitLayoutRefactor)
        {
            return string.Empty;
        }

        if (WidgetAuthoringRecipes.Choose(userMessage) is { } recipe)
            return recipe == "schedule"
                ? MatrixGuidance(isChinese) + "\n" + WidgetAuthoringRecipes.Guide(recipe)
                : WidgetAuthoringRecipes.Guide(recipe);
        FocusedArchetype? focused = SelectFocusedArchetype(userMessage);
        isRecording = focused?.Template == CustomWidgetTemplates.HydrationStarterId;
        return focused is null
            ? string.Empty
            : BuildFocusedBlock(focused, isChinese);
    }

    private sealed record FocusedArchetype(string Template, string[] Keywords, string[] ElementIds,
        string ChineseGuidance, string EnglishGuidance)
    {
        public Lazy<string> Excerpt { get; } = new(() => TemplateExcerpt(Template, ElementIds));
    }

    private static readonly FocusedArchetype[] FocusedArchetypes =
    [
        new(CustomWidgetTemplates.HydrationStarterId,
            ["打卡", "喝水", "饮水", "记录一次", "散步记录", "阅读进度", "已读页数", "water tracker",
             "habit tracker", "check-in", "reading progress", "log a walk"],
            [],
            "首屏按“当前值 → 一个写明动作的原生 Button”排列。按钮文字用用户的动词和单位（如“起身一次”“记一杯”“读一页”），与当前值同时可见。除非用户指定其他交互，不把主动作藏在整卡点击、纯图标、弹层或滚动区。只做请求中需要的功能：有目标才显示目标，有历史需求才增加记录列表。没有记录时从零开始；需要书名等初始信息时先收集，保存后同屏提供记录按钮。",
            "Keep the current value and a native Button visible together. Label the button with a specific verb and unit, such as “Log a cup” or “Add one page”. Unless explicitly requested, do not hide the main action in a clickable card, icon, popover or scroll region. Show goals and history only when requested. Start at zero. If a title is needed, collect it first, then show the logging button."),
        new(CustomWidgetTemplates.SystemPulseTemplateId,
            ["cpu", "gpu", "内存占用", "内存使用", "memory usage", "memory utilization"],
            ["txt_cpu_percent", "spark_cpu_history"],
            "突出一个带单位的实时值，补充一行必要背景。仅在需要变化趋势时加一条小图。优先使用宿主 systemMetrics 和对应指标字段；没有读数时显示原因或等待状态。",
            "Lead with one live value and unit and a short secondary detail. Include a sparkline only for a trend. Bind the requested native systemMetrics field. Show an unavailable or waiting state when readings are missing."),
        new(CustomWidgetTemplates.SystemPulseTemplateId,
            ["下载速率", "上传速率", "网络速度", "网速", "network speed", "download rate", "upload rate", "network throughput"],
            ["txt_network_down_rate", "txt_network_up_rate"],
            "首屏直接显示宿主提供的下载和上传速率。$sys.net.downText 和 $sys.net.upText 已带单位，脚本 ctx.env.sys.netDown / netUp 也是格式化字符串。直接绑定这两个字段即可，不要把字符串当成字节数换算，也不要在缺读数时推断网络负载。",
            "Display native download and upload rates directly. $sys.net.downText and $sys.net.upText already include units. Script ctx.env.sys.netDown and netUp are also formatted strings. Do not convert them as byte counts or infer a load level from missing readings."),
        new(CustomWidgetTemplates.NewsRssStarterId,
            ["rss", "atom feed", "news feed", "新闻列表", "资讯列表", "资讯格子", "新闻订阅", "阅读订阅"],
            ["txt_lead_title", "btn_open_lead_article", "btn_refresh_feed"],
            "优先让读者看清标题，来源或日期用次级文字。列表点击打开相应条目的真实链接。沿用指定订阅地址；需要用户配置时提供设置入口。真实结果、示例、加载及失败分别呈现，不用示例冒充已联网。",
            "Prioritize legible titles, with secondary source or date. Open the selected record's actual link. Honor the requested feed. Provide a setup path for a missing URL. Distinguish real results, examples, loading and failure.")
    ];

    private static FocusedArchetype? SelectFocusedArchetype(string? request)
    {
        if (string.IsNullOrWhiteSpace(request))
            return null;

        // Keep specialized topology guidance for explicit matrix / multi-pane requests.
        string[] complexLayouts = ["课表", "排班", "矩阵", "棋盘", "分栏", "多栏", "多列看板", "侧边栏", "timetable", "matrix", "sidebar", "multi-column", "bento"];
        if (complexLayouts.Any(term => request.Contains(term, StringComparison.OrdinalIgnoreCase)))
            return null;

        FocusedArchetype? match = null;
        foreach (FocusedArchetype archetype in FocusedArchetypes)
        {
            if (!archetype.Keywords.Any(term => request.Contains(term, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (match is not null)
                return null;
            match = archetype;
        }
        return match;
    }

    // Small, executable example with no dependency on a template-specific handler or popover.
    internal const string RecordingExample = """
        {"schemaVersion":1,"id":"custom.record-example","name":"Counter","state":{"count":0},"root":"main","elements":{
          "main":{"type":"Stack","children":["value","record"]},
          "value":{"type":"Text","style":"hero","text":"${state.count}"},
          "record":{"type":"Button","text":"Record +1","variant":"accent","onClick":{"type":"state.increment","key":"count","value":"1"}}
        }}
        """;

    private static string BuildFocusedBlock(FocusedArchetype archetype, bool isChinese)
    {
        string heading = isChinese
            ? "## 首版设计参考（以用户选定的方案、布局和参考图为准）"
            : "## First-preview design reference (honor the selected plan, layout and reference images)";
        string guidance = isChinese ? archetype.ChineseGuidance : archetype.EnglishGuidance;
        if (archetype.Template == CustomWidgetTemplates.HydrationStarterId)
        {
            string behavior = isChinese
                ? "下面是可运行的累计计数片段，替换按钮文案和单位。累计页数用持久 state 即可；每日打卡按本地日期初始化和跨日归零，最近记录时间只在点击时更新。需要脚本时把 manifest 与 logic.js 一起交付。"
                : "Adapt this cumulative counter to the requested label and unit. Persist cumulative pages in state. For daily logs initialize and roll over on the local date; update the last-recorded time only on a click. Deliver the manifest and any needed script together.";
            return $"{heading}\n{guidance}\n{behavior}\n{RecordingExample}";
        }
        string example = isChinese
            ? "内置模板节点摘录。只借用相关的层级和动作，按本次需求绑定真实存在的字段、子节点与函数："
            : "Built-in node excerpts. Adapt the hierarchy and actions to actual fields, children and handlers in this widget:";
        return $"{heading}\n{guidance}\n{example}\n{archetype.Template}\n{archetype.Excerpt.Value}";
    }

    private static string TemplateExcerpt(string templateId, string[] elementIds)
    {
        // Extract from the shipped template so binding and action examples follow its schema.
        try
        {
            CustomWidgetTemplateBundle template = CustomWidgetTemplates.GetTemplateBundle(templateId, "zh-CN");
            using var doc = JsonDocument.Parse(template.ManifestJson);
            if (!doc.RootElement.TryGetProperty("elements", out JsonElement elements))
                return string.Empty;
            return string.Join("\n", elementIds
                .Where(id => elements.TryGetProperty(id, out _))
                .Select(id => id + ": " + elements.GetProperty(id).GetRawText()));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static bool RequestsStructuralRebuild(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            return false;
        }

        string[] keywords =
        [
            "重构", "重做", "重排", "推翻", "重新布局", "改成标签页", "分页", "分栏",
            "课表", "课程表", "排班", "矩阵", "棋盘", "宫格",
            "rebuild", "redesign", "refactor layout", "switch to tabs", "split layout", "bento",
            "timetable", "schedule", "matrix"
        ];
        foreach (string keyword in keywords)
        {
            if (userMessage.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // The general prompt leaves composition open. Only the matrix recipe needs this host contract.
    private static string MatrixGuidance(bool chinese) => chinese
        ? """
          需要二维矩阵时可用 ItemsGrid、整数 columns 和 itemTemplate。动态列表用 items 指向集合或计算结果。children 为固定 ID 数组，严禁写 `"children": "${$computed.xxx}"`。空格可以用 ${$item.isEmpty == true}。如用户指定联动系统待办，使用 todo 数据源和 todo.add、todo.toggle。
          """
        : """
          For a matrix consider ItemsGrid with integer columns and itemTemplate. Bind items to a collection or computed array. children takes static IDs, never an expression. Empty cell condition: ${$item.isEmpty == true}. If the user requests host Todo integration use the todo source with todo.add and todo.toggle.
          """;
}
