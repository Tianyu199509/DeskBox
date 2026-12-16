using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Rebase a cosmetic edit on the last host-owned graph. Model output never supplies data,
/// behavior, labels or identity in this mode. The normal compiler and user locks still run afterwards.</summary>
internal static class WidgetAppearanceEdit
{
    internal static bool Requested(string request)
    {
        bool Has(params string[] terms) => terms.Any(s=>request.Contains(s,StringComparison.OrdinalIgnoreCase));
        if (Has("新增","增加","加上","加入","添加","加个","加一","再加","改成每","改为每","每次","移除","删除","删掉","去掉","隐藏",
                "改名","改文案","换成","替换","改为","清空","重排","移动","移到","改尺寸","调整大小","调整尺寸","缩窄","加宽",
                "修复","改逻辑","接入","同步","导入","导出","绑定到","另做","同时","顺便","并且","还要","或者",
                "add ","remove ","delete ","rename ","replace ","move ","resize","reset the","set the count","connect ","fix ","also ")) return false;

        return Has("仅美化","只美化","只调整外观","只改外观","只改样式","只改颜色","只改配色","只调整配色","只调整颜色","只改排版","只改间距",
                   "只调整样式","只改视觉","只改字号","仅调整外观","style only","style-only","just restyle","only restyle",
                   "appearance only","only change the look") ||
            (Has("美化","排版","视觉","配色","更简洁","好看","清爽","太挤","紧凑","宽松","留白","圆角","更精致","间距","字号","restyle","cleaner","prettier","less cramped","more space") &&
             (Has("不变","不动","别动","不要动","不要改","保持原","保留原","保留数据","保留功能","都留着","别变","不改变","keep ","preserve ","without changing") ||
              request.Trim().TrimEnd('。','!','！','.').ToLowerInvariant() is "美化一下" or "美化" or "太挤了" or "好看一点" or "清爽一点"
                  or "make it cleaner" or "make it prettier"));
    }

    private static bool SafeScalar(JsonNode? value) => value is JsonValue v &&
        v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False &&
        !v.ToString().Contains("${",StringComparison.Ordinal);

    private static bool Visual(string key) => key is "style" or "tone" or "variant" or "color" or "foreground" or "textColor" or
        "fontWeight" or "fontSize" or "textAlignment" or "wrapText" or "horizontalAlignment" or "verticalAlignment" or
        "spacing" or "gap" or "padding" or "margin" or "rowSpacing" or "columnSpacing" or "cornerRadius" or "borderThickness";

    internal static string Apply(string baseline,string suggestion,string? accent=null,string? targetId=null)
    {
        if (JsonNode.Parse(baseline) is not JsonObject original || original["elements"] is not JsonObject elements ||
            JsonNode.Parse(suggestion) is not JsonObject proposed || proposed["elements"] is not JsonObject updates)
            throw new ArgumentException("Appearance edits require a flat widget graph. Refresh the draft before editing.");
        bool changed=false;
        void Put(JsonObject node, string field, JsonNode? value)
        {
            if (!SafeScalar(value) || (node[field] is not null && !SafeScalar(node[field])) ||
                JsonNode.DeepEquals(value,node[field])) return;
            node[field]=value!.DeepClone();
            changed=true;
        }

        if (targetId is null && proposed["design"] is JsonObject design && original["design"] is null or JsonObject)
        {
            var target=original["design"]?.AsObject()??new JsonObject();
            foreach(var (key,value) in design)
                if(key is "density" or "accent" or "surface" or "corners" or "motion" or "typography" or "icons" or "material")
                    Put(target,key,value);
            if (target.Parent is null && target.Count>0) original["design"]=target;
        }
        if (targetId is null && accent is not null && original["design"] is null or JsonObject)
        {
            original["design"]??=new JsonObject();
            Put(original["design"]!.AsObject(),"accent",JsonValue.Create(accent));
        }
        foreach(var (id,update) in updates)
        {
            if (targetId is not null && id != targetId) continue;
            if (elements[id] is not JsonObject prior || update is not JsonObject node ||
                prior["type"]?.ToString() is not { } type || node["type"]?.ToString()!=type || type=="Component") continue;
            foreach(var (field,value) in node)
            {
                if (!Visual(field)) continue;
                // Preserve the existing spelling of the spacing property and any expression attached to it.
                var name=field switch
                {
                    "gap" when prior.ContainsKey("spacing")=>"spacing",
                    "spacing" when prior.ContainsKey("gap") && !prior.ContainsKey("spacing")=>"gap",
                    _=>field
                };
                Put(prior,name,value);
            }
        }
        return changed ? original.ToJsonString() : baseline;
    }
}
