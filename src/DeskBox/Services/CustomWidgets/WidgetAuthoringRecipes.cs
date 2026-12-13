using System.Text.Json.Nodes;
using DeskBox.Models;
using System.Text.Json;

namespace DeskBox.Services;

/// <summary>One intent and example index for agent discovery and Studio's first draft.</summary>
internal static class WidgetAuthoringRecipes
{
    internal const string TableId = "data-charts-and-tables";
    internal const string TableHelp = """
        Use Table for editable records and schedules, ItemsGrid for read-only timetables, Grid for static layout. Do not draw cells on Canvas.
        Table: collection = declared local name (or items = computed rows for read-only).
        columns = [{key,header,width:"*",align:"left|right|center",type,priority,editable,options,aggregate,color,format}].
        type: text|number|currency|percent (0..100)|date (yyyy-MM-dd)|status|checkbox|progress (0..100).
        status options are strings. aggregate: sum|avg|min|max|count over filtered records.
        Higher priority stays visible longer. sortable, striped, showHeader, searchable, allowAdd, allowImport,
        pageSize, maxHeight, filter, onRowClick are Table properties. searchable also enables combined range, text and status filters. Use editable:true on columns only.
        Only declared local collections accept edits/imports. For sample data use preview samples, not user data.
        """;

    internal static string? Choose(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return null;
        bool Has(params string[] words) => words.Any(x => request.Contains(x, StringComparison.OrdinalIgnoreCase));
        if (Has("不要表格", "不用表格", "without a table", "no table")) return null;
        if (Has("课表", "课程表", "排班", "值班表", "timetable", "class schedule", "shift schedule")) return "schedule";
        if (Has("记账", "账本", "账单", "支出", "流水账", "expense", "ledger")) return "ledger";
        if (Has("表格", "数据表", "明细表", "库存", "任务表", "进度表", "项目管理", "报价单", "排行榜",
            "datagrid", "data grid", "datatable", "spreadsheet", "inventory", "project tracker") ||
            request.Split([' ', '-', '_', '.', ',', '/', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Contains("table", StringComparer.OrdinalIgnoreCase))
            return "project";
        return null;
    }

    internal static string? Intent(string? request)
    {
        if (request is null) return null;
        return Choose(request) switch
        {
            "project" or "ledger" or "schedule" => TableId,
            _ when request.Contains("喝水打卡") || request.Contains("习惯打卡") => "collections-lists",
            _ when request.Contains("文件转换") => "file-transform",
            _ when request.Contains("待办清单") => "todo-progress-summary",
            _ when request.Contains("网速监控") => "system-metrics",
            _ => null
        };
    }

    internal static string? NodeName(string? query) =>
        CustomWidgetManifestParser.AllSupportedNodeTypes.FirstOrDefault(n => n.Equals(query?.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static string? ModuleForNode(string? node) => node switch
    {
        "Wrap" or "Scroll" or "Spacer" or "Divider" or "Expander" or "KeyValueRow" or "Stack" or "Grid" or "Card" or "Text" or "Badge" => "visual-containers",
        "RecycleBin" => "system-control",
        "Table" => TableId,
        _ => null
    };

    internal static string NodeHint(string? node) => node switch
    {
        "Wrap" or "Stack" or "Grid" or "Card" or "Expander" or "Scroll" => node + ": children is a static array of element IDs. Use ItemsGrid or List for repeated records.",
        "KeyValueRow" => "KeyValueRow: label and value, e.g. {\"type\":\"KeyValueRow\",\"label\":\"CPU\",\"value\":\"25%\"}.",
        "Divider" or "Spacer" => "{\"type\":\"" + node + "\"}",
        "TextArea" or "CheckBox" or "NumberBox" => node + ": bind to a declared state field using bind, e.g. state.input. Use onChange for live edits.",
        "EmptyState" => "EmptyState: title, subtitle, icon. Use emptyState on a List or Table with no matching records.",
        "RecycleBin" => "RecycleBin: native desktop recycle bin card. Do not call empty actions automatically.",
        "ProgressRow" => "ProgressRow: label and progress (0..100).",
        "FileChip" => "FileChip: compact file entry. Use the collection row context for file fields.",
        _ => node is null ? string.Empty : "Native node: " + node
    };


    internal static string Guide(string recipe) =>
        (recipe == "schedule" ? "Use a Table row per time slot, one editable column per weekday. " + TableHelp : TableHelp) +
        "\nAdapt labels to the user's language and fields to their data. Runnable example:\n```json\n" + Get(recipe) + "\n```";

    // Generate an editable, standalone example without passing official provenance to a model.
    internal static string Get(string name)
    {
        if (name is not ("project" or "ledger" or "schedule")) throw new ArgumentOutOfRangeException(nameof(name));
        var template = CustomWidgetTemplates.GetTemplateBundle(name);
        var root = JsonNode.Parse(template.ManifestJson)!.AsObject();
        root["id"] = "custom." + name;
        foreach (string field in new[] { "origin","author","version","isCustomized","capsule" }) root.Remove(field);
        string json = root.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        foreach (var (key,value) in template.Locales!.Locales["zh-CN"])
            json = json.Replace("\"${$i18n." + key + "}\"", JsonValue.Create(value)!.ToJsonString(), StringComparison.Ordinal);
        return json;
    }
}
