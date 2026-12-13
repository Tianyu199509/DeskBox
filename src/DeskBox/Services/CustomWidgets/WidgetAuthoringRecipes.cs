using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

/// <summary>One intent and example index for agent discovery and Studio's first draft.</summary>
internal static class WidgetAuthoringRecipes
{
    internal const string TableId = "data-charts-and-tables";
    internal const string TableHelp = """
        Use native Table for records, ItemsGrid for timetables, Grid for static layout. Do not draw cells on Canvas.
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
            "project" or "ledger" => TableId,
            "schedule" => "rich-controls-and-shells",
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

    internal static string Get(string name) => name switch
    {
        "ledger" => """
            {"schemaVersion":1,"id":"custom.ledger","name":"记账明细","defaultSize":{"width":360,"height":380},
            "collections":{"bills":{"maxItems":1000}},"root":"ledger","elements":{"ledger":{
            "type":"Table","collection":"bills","searchable":true,"allowImport":true,"allowAdd":true,"pageSize":5,
            "columns":[{"key":"name","header":"项目","editable":true,"priority":10,"width":"2*"},
            {"key":"day","header":"日期","type":"date","editable":true,"priority":1},
            {"key":"amount","header":"金额","type":"currency","editable":true,"align":"right","priority":9,"aggregate":"sum"}]}}}
            """,
        "project" => """
            {"schemaVersion":1,"id":"custom.project","name":"项目进度","defaultSize":{"width":460,"height":410},
            "collections":{"tasks":{"maxItems":1000}},"root":"project","elements":{"project":{
            "type":"Table","collection":"tasks","searchable":true,"allowAdd":true,"allowImport":true,"pageSize":5,
            "columns":[{"key":"task","header":"任务","editable":true,"priority":10,"width":"2*"},
            {"key":"owner","header":"负责人","editable":true,"priority":2},
            {"key":"hours","header":"工时","type":"number","align":"right","editable":true,"aggregate":"sum","priority":4},
            {"key":"status","header":"状态","type":"status","options":["待开始","进行中","已完成"],"color":"${$item.status == '已完成' ? 'success' : ($item.status == '进行中' ? 'accent' : 'secondary')}","editable":true,"priority":9}]}}}
            """,
        "schedule" => """
            {"schemaVersion":1,"id":"custom.schedule","name":"课程表 · 示例","defaultSize":{"width":480,"height":240},
            "collections":{"cells":{"maxItems":64,"seedItems":[{"title":"周一"},{"title":"周二"},{"title":"周三"},{"title":"周四"},{"title":"周五"},
            {"title":"语文"},{"title":"数学"},{"title":"体育"},{"title":"物理"},{"title":"英语"},
            {"title":"数学"},{"title":"美术"},{"title":"英语"},{"title":"化学"},{"title":"历史"}]}},
            "root":"week","elements":{"week":{"type":"ItemsGrid","columns":5,"items":"cells","spacing":4,"itemTemplate":"cell"},
            "cell":{"type":"Card","padding":"4,3,4,3","children":["subject"]},"subject":{"type":"Text","text":"${$item.title}"}}}
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    internal static IEnumerable<WorkshopCardSpec> Gallery(LocalizationService loc)
    {
        foreach (var (recipe, emoji, label, description) in new[]
        {
            ("project", "📋", "CustomWidget.Table.Project", "CustomWidget.Table.ProjectDescription"),
            ("ledger", "🧾", "CustomWidget.Studio.Starter.Expense.Label", "CustomWidget.Table.LedgerDescription"),
            ("schedule", "📅", "CustomWidget.Studio.Starter.Schedule.Label", "CustomWidget.Table.ScheduleDescription")
        })
        {
            var manifest = JsonNode.Parse(Get(recipe))!.AsObject();
            manifest["name"] = loc.T(label);
            if (recipe == "schedule")
            {
                var days = LocalizationService.GetGregorianCulture(loc.CurrentCultureName).DateTimeFormat;
                var cells = manifest["collections"]!["cells"]!["seedItems"]!.AsArray();
                for (int i = 0; i < cells.Count; i++)
                    cells[i]!["title"] = i < 5 ? days.GetAbbreviatedDayName((DayOfWeek)(i + 1)) :
                        $"{(i < 10 ? "A" : "B")}{i % 5 + 1}";
            }
            else
            {
                foreach (var column in manifest["elements"]![recipe]!["columns"]!.AsArray())
                {
                    var field = column!["key"]!.GetValue<string>();
                    column["header"] = loc.T("CustomWidget.Table." + char.ToUpperInvariant(field[0]) + field[1..]);
                    if (field == "status")
                    {
                        var options = new JsonArray();
                        foreach (var key in new[] { "Waiting", "Active", "Done" })
                            options.Add((JsonNode?)JsonValue.Create(loc.T("CustomWidget.Table." + key)));
                        column["options"] = options;
                        string active = loc.T("CustomWidget.Table.Active").Replace("'", "\\'");
                        string done = loc.T("CustomWidget.Table.Done").Replace("'", "\\'");
                        column["color"] = "${$item.status == '" + done + "' ? 'success' : ($item.status == '" + active + "' ? 'accent' : 'secondary')}";
                    }
                }
            }
            yield return new("custom." + recipe, emoji, label, description, string.Empty,
                manifest.ToJsonString(), TemplateGalleryCategory.Tools);
        }
    }

    internal static string Guide(string recipe) =>
        (recipe == "schedule" ? "Use ItemsGrid with one itemTemplate and row-major records. Replace the example lessons." : TableHelp) +
        "\nAdapt labels to the user's language and fields to their data. Runnable example:\n```json\n" + Get(recipe) + "\n```";
}
