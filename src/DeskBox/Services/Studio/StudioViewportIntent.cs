using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>The selected surface is a conversation target, independent of the desktop's collapsed state.</summary>
internal readonly partial record struct StudioViewportIntent(bool Capsule, bool Both, bool SwitchOnly)
{
    internal bool CapsuleOnly => Capsule && !Both;

    // Only exact navigation commands are handled locally. Content requests and questions
    // always reach the model. Do not treat “加一个预览效果” as a navigation command.
    [GeneratedRegex(@"^(?:(?:请|帮我|切换到|切到|切换|查看|看一下|看看|显示|预览|打开|回到|返回|给我看看|請|幫我|切換到|顯示|預覽|打開)\s*)*(?:桌面)?(?<view>胶囊|膠囊|展开|展開)(?:视图|視圖|模式|状态|狀態|态|態)?(?:的)?(?:预览|預覽|效果|预览效果|預覽效果)?$|^(?:(?:please |switch to |show |show me |preview |open |the )+)(?<view>capsule|expanded)(?: mode| view| preview)?$", RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex Navigate();

    internal static StudioViewportIntent Resolve(string text, bool current)
    {
        var request=text.Trim().TrimEnd('。','！','!','.').ToLowerInvariant();
        var navigation=Navigate().Match(request);
        if (navigation.Success)
            return new(navigation.Groups["view"].Value is "胶囊" or "膠囊" or "capsule",false,true);
        bool Has(params string[] terms)=>terms.Any(t=>request.Contains(t,StringComparison.Ordinal));
        bool capsule=Has("胶囊","膠囊","capsule");
        bool expanded=Has("展开模式","展开视图","展开态","展开状态","展開模式","展開視圖","展開狀態","expanded view","expanded mode");
        bool both=Has("两种模式","两个视图","两种状态都","兩種模式","兩個視圖","both views","both modes") ||
            capsule && Has("展开和胶囊","胶囊和展开","展开与胶囊","胶囊与展开","展开、胶囊","胶囊、展开",
                "展開和膠囊","膠囊和展開","capsule and expanded","expanded and capsule") ||
            capsule && expanded && Has("同时","一起","都改","都要","同步修改","同時","一起改"," and ");
        if (Has("只改胶囊","仅改胶囊","不要改展开","别动展开","不改展开","only the capsule","capsule only"))
            return new(true,false,false);
        if (Has("只改展开","只修改展开","仅改展开","不要改胶囊","别动胶囊","不改胶囊","expanded only"))
            return new(false,false,false);
        return new(both ? current : capsule || !expanded && current, both, false);
    }

    internal const string Instruction = """
        Edit the actual top-level capsule of this existing widget. Use edit_manifest with patchRoot.capsule containing the complete capsule object. Supported fields are title, summary, glyph, badge, badgeIsWarning, progress, enableBounceOnUpdate and primaryAction with icon, tooltip and onClick. Reuse existing bindings, collections and exported handlers. Keep the rest of the bundle unchanged, including elements and scripts. Never draw a mock capsule in the body. If a new capability or shared logic is necessary, explain why and ask whether both views should change. For test_widget the host renders the capsule, id "primaryAction" denotes its action. Only claim the outcome you checked.
        """;

    internal static string Project(string original,string candidate)
    {
        var baseline=JsonNode.Parse(original)!.AsObject();
        var next=JsonNode.Parse(candidate)!.AsObject();
        if (next["capsule"] is JsonObject capsule)
            baseline["capsule"]=capsule.DeepClone();
        return baseline.ToJsonString();
    }

    internal static bool Preserved(string original,string candidate)
    {
        try
        {
            var baseline=JsonNode.Parse(original)!.AsObject();
            var next=JsonNode.Parse(candidate)!.AsObject();
            baseline.Remove("capsule");
            next.Remove("capsule");
            return JsonNode.DeepEquals(baseline,next);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }
}
