using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// Size-intent guard (root cause E / P1-3): a candidate may not "fix" overflow by silently growing
/// <c>defaultSize</c>/<c>minSize</c> unless the user explicitly asked for a size change or the turn is a
/// substantial rebuild. Reverted growth is fed back as "fix the layout instead".
/// </summary>
internal static partial class StudioSizeIntentGuard
{
    private static readonly string[] SizeKeywordsZh =
    [
        "尺寸", "大小", "高度", "宽度", "放大", "缩小", "变大", "变小", "加高", "加宽", "拉高", "拉宽", "调大", "调小",
        "调高", "调宽", "更大", "更宽", "更高", "大一点", "宽一点", "高一点", "大一些", "宽一些", "高一些", "全屏", "宽屏",
        "横屏", "竖屏", "像素", "分辨率", "大屏",
    ];

    private static readonly string[] RebuildKeywords =
    [
        "做一个", "做个", "创建", "新建", "生成一个", "重做", "重新设计", "重写", "改成", "改造成", "做成", "改为", "换成",
        "build ", "create ", "make a", "make an", "redesign", "rebuild", "rewrite", "turn this into", "convert this",
    ];

    private static readonly string[] OneScreenKeywords =
    [
        "一屏", "单屏", "不滚动", "无需滚动", "不要滚动", "不出现滚动", "no scroll", "without scrolling", "single screen",
        "one screen", "fit on screen", "fits on screen", "fit the screen",
    ];

    [GeneratedRegex(@"(?:不要|不许|禁止|别|不可|勿|无需|不用)(?:调整|修改|更改|改变|改|放大|缩小|变大|变小|调大|调小|加高|拉高|加宽|拉宽|增加|扩大)?(?:组件|格子|卡片|当前|原有|原)?(?:的)?(?:尺寸|大小|高度|宽度|宽高)|(?:不要|不许|禁止|别|不可|勿)(?:放大|变大|调大|加高|拉高|加宽|拉宽)|(?:保持|维持|固定)(?:组件|格子|卡片|当前|原有|原)?(?:的)?(?:尺寸|大小|高度|宽度|宽高)(?:不变)?|(?:尺寸|大小|高度|宽度|宽高)(?:保持)?不变")]
    private static partial Regex SizeLockZhRegex();

    [GeneratedRegex(@"\b(do\s+not|don't|dont|never|no|without)\s+(resize|resizing|enlarge|enlarging|grow|growing|change\s+(?:the\s+)?size|increase\s+(?:the\s+)?(?:size|height|width)|make\s+(?:it\s+)?(?:bigger|larger|taller|wider))(?:\s+(?:the\s+)?(?:widget(?:'s)?\s+|card(?:'s)?\s+|current\s+|existing\s+)?(?:size|dimensions?|height|width))?\b|\b(keep|maintain|preserve|same|fixed)\s+(?:the\s+)?(?:current\s+|existing\s+|original\s+)?(size|dimensions?|height|width)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizeLockEnRegex();

    [GeneratedRegex(@"\b(size|resize|resizing|height|width|bigger|larger|taller|wider|smaller|shrink|enlarge|dimensions?|fullscreen|full-screen)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizeKeywordEnRegex();

    [GeneratedRegex(@"\d{2,4}\s*[x×*]\s*\d{2,4}|\d{2,4}\s*px\b|(宽|高)(度)?\s*[:：为是到改]?\s*\d{2,4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DimensionRegex();

    public static bool HasSizeLockConstraint(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        (SizeLockZhRegex().IsMatch(text) || SizeLockEnRegex().IsMatch(text));

    public static bool RequestsSizeChange(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage) || StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
        {
            return false;
        }

        string scrubbed = StripSizeLockPhrases(userMessage);
        if (string.IsNullOrWhiteSpace(scrubbed))
        {
            return false;
        }

        foreach (string kw in SizeKeywordsZh)
        {
            if (scrubbed.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return SizeKeywordEnRegex().IsMatch(scrubbed) || DimensionRegex().IsMatch(scrubbed);
    }

    private static string StripSizeLockPhrases(string text) =>
        SizeLockEnRegex().Replace(SizeLockZhRegex().Replace(text, " "), " ");

    public static bool RequestsRebuild(string? userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage) || StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
        {
            return false;
        }

        foreach (string kw in RebuildKeywords)
        {
            if (userMessage.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool BriefRequiresOneScreen(string? briefMarkdown)
    {
        if (string.IsNullOrWhiteSpace(briefMarkdown))
        {
            return false;
        }

        foreach (string kw in OneScreenKeywords)
        {
            if (briefMarkdown.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether unrequested size growth should be reverted for this turn. Off for initial creation, explicit
    /// size requests and genuine rebuilds (rebuild intent or the element count grows by ≥50% + 8).
    /// Synthetic repair prompts and one-screen/size-lock constraints are guarded unless the active prompt explicitly requests a size change.
    /// </summary>
    public static bool ShouldGuard(
        string? userMessage,
        bool isInitialTurn,
        int baselineElementCount,
        int candidateElementCount,
        string? briefMarkdown = null)
    {
        if (isInitialTurn)
        {
            return false;
        }

        if (StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(userMessage))
        {
            return true;
        }

        if (HasSizeLockConstraint(userMessage) && !RequestsSizeChange(userMessage))
        {
            return true;
        }

        if (RequestsSizeChange(userMessage))
        {
            return false;
        }

        if (BriefRequiresOneScreen(userMessage) || BriefRequiresOneScreen(briefMarkdown) || HasSizeLockConstraint(briefMarkdown))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(briefMarkdown) && RequestsSizeChange(briefMarkdown))
        {
            return false;
        }

        if (RequestsRebuild(userMessage))
        {
            return false;
        }

        return candidateElementCount < (baselineElementCount * 3 / 2) + 8;
    }

    public static int CountElements(JsonObject? manifestRoot) =>
        manifestRoot?["elements"] is JsonObject elements ? elements.Count : 0;

    /// <summary>Reverts every defaultSize/minSize dimension that grew relative to the baseline. Returns "key.dim cand→base" entries.</summary>
    public static IReadOnlyList<string> RevertGrowth(JsonObject candidateRoot, JsonObject baselineRoot)
    {
        var reverted = new List<string>();
        foreach (string sizeKey in (string[])["defaultSize", "minSize"])
        {
            if (candidateRoot[sizeKey] is not JsonObject candObj)
            {
                continue;
            }

            JsonObject? baseObj = baselineRoot[sizeKey] as JsonObject
                ?? (string.Equals(sizeKey, "minSize", StringComparison.Ordinal) ? baselineRoot["defaultSize"] as JsonObject : null);
            if (baseObj is null)
            {
                continue;
            }

            foreach (string dim in (string[])["width", "height"])
            {
                if (TryReadNumber(baseObj[dim], out double baseVal) &&
                    TryReadNumber(candObj[dim], out double candVal) &&
                    candVal > baseVal + 0.5)
                {
                    candObj[dim] = baseObj[dim]!.DeepClone();
                    reverted.Add(string.Create(CultureInfo.InvariantCulture, $"{sizeKey}.{dim} {candVal:0}→{baseVal:0}"));
                }
            }
        }

        return reverted;
    }

    public static string BuildFeedback(IReadOnlyList<string> reverted, bool oneScreenConstraint, bool isChinese)
    {
        var sb = new StringBuilder();
        if (isChinese)
        {
            sb.Append("### 尺寸放大已被撤销（用户没有要求调整尺寸）：").AppendLine(string.Join("，", reverted));
            sb.Append("请不要通过加大 defaultSize/minSize 来消除溢出；改为修布局：压缩间距/字号层级、合并或折叠次要模块、把长列表放进 Scroll 或用 Grid 行 `*` 分配剩余空间。");
            if (oneScreenConstraint)
            {
                sb.Append("简报要求一屏内展示，必须在当前尺寸内完成。");
            }
        }
        else
        {
            sb.Append("### Size growth reverted (no size change was requested): ").AppendLine(string.Join(", ", reverted));
            sb.Append("Do not resolve overflow by enlarging defaultSize/minSize; fix the layout instead: tighten spacing/type ramp, merge or collapse secondary modules, move long lists into a Scroll or give a Grid row `*` to absorb remaining space.");
            if (oneScreenConstraint)
            {
                sb.Append(" The brief requires everything to fit on one screen at the current size.");
            }
        }

        return sb.ToString();
    }

    private static bool TryReadNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue(out double d)) { value = d; return true; }
        if (v.TryGetValue(out int i)) { value = i; return true; }
        if (v.TryGetValue(out long l)) { value = l; return true; }
        return v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
