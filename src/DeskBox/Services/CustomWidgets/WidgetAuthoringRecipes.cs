using System.Text.Json.Nodes;
using DeskBox.Models;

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
        "RangeSlider" or "XYPad" => "advanced-inputs-and-styling",
        "AdaptiveRow" or "Caption" or "Icon" or "ItemsWrap" or
        "Rectangle" or "Ellipse" or "Circle" or "Line" or "Arc" or "Path" or "Polygon" or "Polyline" or
        "Wrap" or "Scroll" or "Spacer" or "Divider" or "Expander" or "KeyValueRow" or "Stack" or "Grid" or "Card" or "Text" or "Badge" => "visual-containers",
        "RecycleBin" => "system-control",
        "Table" => TableId,
        _ => null
    };

    internal static string NodeHint(string? node) => node switch
    {
        "RangeSlider" or "XYPad" => node + ": two writable numeric state fields bind and bindEnd. min/max/step default 0/100/1. RangeSlider orders the endpoints. XYPad uses X right, Y down. onChange has event.x/y and normX/normY.",
        "AdaptiveRow" => "AdaptiveRow: children are IDs. Weighted input columns stack vertically when the parent cannot fit them. Optional collapseBelow in DIP.",
        "ItemsWrap" => "ItemsWrap: items, itemTemplate and spacing. Wraps records to available width without fixed columns.",
        "Caption" => "Caption: text or children over a Canvas, Image or MediaPlayer. Uses a contrasting system surface.",
        "Icon" => "Icon: semantic icon or emoji in icon, optional fontSize and color.",
        "Rectangle" or "Ellipse" or "Circle" or "Line" or "Arc" or "Path" or "Polygon" or "Polyline" =>
            node + ": native vector. Choose width, height, fill and stroke. Use d for Path, points for Polygon/Polyline and startAngle/sweepAngle for Arc.",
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

    // Runnable examples for the model are deliberately independent of the installable catalog.
    internal static string Get(string name)
    {
        var (title, collection, columns) = name switch
        {
            "ledger" => ("支出记录", "bills", """
                [{"key":"name","header":"用途","editable":true,"width":"2*"},
                 {"key":"day","header":"日期","type":"date","editable":true,"priority":1},
                 {"key":"amount","header":"金额","type":"currency","editable":true,"align":"right","aggregate":"sum"}]
                """),
            "project" => ("任务清单", "tasks", """
                [{"key":"task","header":"任务","editable":true,"width":"2*"},
                 {"key":"owner","header":"负责人","editable":true,"priority":1},
                 {"key":"hours","header":"工时","type":"number","editable":true,"aggregate":"sum"},
                 {"key":"status","header":"状态","type":"status","editable":true,"options":["待办","进行中","完成"]}]
                """),
            "schedule" => ("工作日安排", "cells", """
                [{"key":"slot","header":"节次","editable":true,"width":64},
                 {"key":"mon","header":"周一","editable":true},{"key":"tue","header":"周二","editable":true},
                 {"key":"wed","header":"周三","editable":true},{"key":"thu","header":"周四","editable":true},
                 {"key":"fri","header":"周五","editable":true}]
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var table = new JsonObject
        {
            ["type"] = "Table", ["collection"] = collection, ["allowAdd"] = true, ["allowImport"] = true,
            ["pageSize"] = 5, ["columns"] = JsonNode.Parse(columns)
        };
        if (name != "schedule") table["searchable"] = true;
        var root = new JsonObject
        {
            ["schemaVersion"] = 1, ["id"] = "custom." + name, ["name"] = title,
            ["defaultSize"] = new JsonObject { ["width"] = name == "schedule" ? 560 : 420, ["height"] = 360 },
            ["collections"] = new JsonObject { [collection] = new JsonObject { ["maxItems"] = 500 } },
            ["root"] = name, ["elements"] = new JsonObject { [name] = table }
        };
        return WidgetFeatureRequirements.Stamp(root.ToJsonString());
    }
}
