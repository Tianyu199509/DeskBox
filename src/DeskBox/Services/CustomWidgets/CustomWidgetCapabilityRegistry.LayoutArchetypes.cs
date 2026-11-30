using System.Text;

namespace DeskBox.Services;

public sealed record CustomWidgetLayoutArchetypeScaffold(
    string Id,
    string TitleZh,
    string TitleEn,
    string SummaryZh,
    string SummaryEn,
    IReadOnlyList<string> TriggerKeywords,
    string GoldenManifestJson);

public static partial class CustomWidgetCapabilityRegistry
{
    /// <summary>
    /// Canonical Schema v1 Flat Element Graph layout archetype scaffolds (multi-column dashboard, sidebar + content,
    /// and tabbed workbench). Every scaffold parses and validates with zero diagnostics.
    /// </summary>
    public static IReadOnlyList<CustomWidgetLayoutArchetypeScaffold> LayoutArchetypeScaffolds { get; } =
    [
        new(
            Id: "multi-column-dashboard",
            TitleZh: "多列工作台看板 (Header + N 列 + Footer 显式网格坐标)",
            TitleEn: "Multi-Column Dashboard (Header + N Columns + Footer Grid)",
            SummaryZh: "根 Grid 显式声明 rows=\"Auto,*,Auto\" 与 columns=\"*,*,*\"，顶栏与底栏设 columnSpan: 3，中间 N 列各自显式标注 row: 1 与 column: 0..N-1。",
            SummaryEn: "Root Grid declares explicit rows=\"Auto,*,Auto\" and columns=\"*,*,*\"; toolbar and footer span all columns via columnSpan: 3 while each column Card sets explicit row: 1 and column: 0..N-1.",
            TriggerKeywords: ["dashboard", "multi-column", "columns", "workbench", "three-column", "bento", "多列", "三栏", "分栏", "看板", "工作台"],
            GoldenManifestJson:
            """
            {
              "schemaVersion": 1,
              "id": "custom.multi-column-dashboard",
              "name": "Daily Operations Board",
              "icon": "📊",
              "defaultSize": { "width": 760, "height": 360 },
              "state": {
                "scope": "today",
                "syncCount": 3
              },
              "capsule": {
                "glyph": "📊",
                "title": "Ops Board",
                "summary": "Scope: ${state.scope}",
                "badge": "${state.syncCount}"
              },
              "root": "main",
              "elements": {
                "main": {
                  "type": "Grid",
                  "rows": "Auto,*,Auto",
                  "columns": "*,*,*",
                  "rowSpacing": 8,
                  "columnSpacing": 8,
                  "padding": "12,10,12,12",
                  "children": ["toolbar_row", "col_focus", "col_metrics", "col_schedule", "footer_bar"]
                },
                "toolbar_row": {
                  "type": "Grid",
                  "columns": "*,Auto",
                  "columnSpacing": 8,
                  "row": 0,
                  "column": 0,
                  "columnSpan": 3,
                  "children": ["seg_scope", "btn_refresh"]
                },
                "seg_scope": {
                  "type": "Segmented",
                  "column": 0,
                  "bind": "state.scope",
                  "options": [
                    { "value": "today", "label": "Today" },
                    { "value": "week", "label": "Week" }
                  ]
                },
                "btn_refresh": {
                  "type": "IconButton",
                  "column": 1,
                  "icon": "refresh",
                  "tooltip": "Sync metrics",
                  "onClick": [
                    { "type": "state.increment", "key": "syncCount", "value": "1" }
                  ]
                },
                "col_focus": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "10",
                  "row": 1,
                  "column": 0,
                  "children": ["focus_stack"]
                },
                "focus_stack": {
                  "type": "Stack",
                  "spacing": 6,
                  "children": ["focus_heading", "focus_row_a", "focus_row_b"]
                },
                "focus_heading": {
                  "type": "Text",
                  "text": "Priority Queue",
                  "style": "bodyStrong"
                },
                "focus_row_a": {
                  "type": "KeyValueRow",
                  "icon": "check",
                  "title": "Release checklist",
                  "value": "Done"
                },
                "focus_row_b": {
                  "type": "KeyValueRow",
                  "icon": "sparkles",
                  "title": "API contract review",
                  "value": "Active"
                },
                "col_metrics": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "10",
                  "row": 1,
                  "column": 1,
                  "children": ["metrics_stack"]
                },
                "metrics_stack": {
                  "type": "Stack",
                  "spacing": 6,
                  "children": ["metrics_heading", "metrics_latency", "metrics_budget"]
                },
                "metrics_heading": {
                  "type": "Text",
                  "text": "Service Health",
                  "style": "bodyStrong"
                },
                "metrics_latency": {
                  "type": "ProgressRow",
                  "title": "SLO Attainment",
                  "value": "99.4%",
                  "progress": 99
                },
                "metrics_budget": {
                  "type": "ProgressRow",
                  "title": "Cache Hit Ratio",
                  "value": "86%",
                  "progress": 86
                },
                "col_schedule": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "10",
                  "row": 1,
                  "column": 2,
                  "children": ["schedule_stack"]
                },
                "schedule_stack": {
                  "type": "Stack",
                  "spacing": 6,
                  "children": ["schedule_heading", "schedule_slot_a", "schedule_slot_b"]
                },
                "schedule_heading": {
                  "type": "Text",
                  "text": "Upcoming Windows",
                  "style": "bodyStrong"
                },
                "schedule_slot_a": {
                  "type": "KeyValueRow",
                  "icon": "clock",
                  "title": "Canary rollout",
                  "value": "14:00"
                },
                "schedule_slot_b": {
                  "type": "KeyValueRow",
                  "icon": "calendar",
                  "title": "Weekly retro",
                  "value": "16:30"
                },
                "footer_bar": {
                  "type": "Grid",
                  "columns": "*,Auto",
                  "row": 2,
                  "column": 0,
                  "columnSpan": 3,
                  "children": ["footer_note", "footer_badge"]
                },
                "footer_note": {
                  "type": "Text",
                  "column": 0,
                  "text": "Viewing ${state.scope} snapshot",
                  "style": "caption",
                  "color": "secondary"
                },
                "footer_badge": {
                  "type": "Badge",
                  "column": 1,
                  "text": "Sync #${state.syncCount}",
                  "tone": "accent"
                }
              }
            }
            """),
        new(
            Id: "sidebar-and-content",
            TitleZh: "侧边导航 + 主内容区 (Sidebar + Content 双栏 Grid)",
            TitleEn: "Sidebar + Content Split Layout",
            SummaryZh: "根 Grid 声明 rows=\"*\" 与 columns=\"148,*\"，左侧导航栏 (column: 0) 切换 state.section，右侧主面板 (column: 1) 响应式呈现。",
            SummaryEn: "Root Grid sets rows=\"*\" and columns=\"148,*\" with a fixed-width navigation rail at column: 0 updating state.section and a flexible detail stage at column: 1.",
            TriggerKeywords: ["sidebar", "split", "master-detail", "rail", "navigation", "侧边栏", "左右分栏", "左树右表", "导航栏"],
            GoldenManifestJson:
            """
            {
              "schemaVersion": 1,
              "id": "custom.sidebar-workspace",
              "name": "Project Navigator",
              "icon": "🗂️",
              "defaultSize": { "width": 520, "height": 340 },
              "state": {
                "section": "overview",
                "pinnedCount": 4
              },
              "capsule": {
                "glyph": "🗂️",
                "title": "Navigator",
                "summary": "Section: ${state.section}",
                "badge": "${state.pinnedCount}"
              },
              "root": "main",
              "elements": {
                "main": {
                  "type": "Grid",
                  "rows": "*",
                  "columns": "148,*",
                  "columnSpacing": 10,
                  "padding": "12,10,12,12",
                  "children": ["sidebar_rail", "content_stage"]
                },
                "sidebar_rail": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "8",
                  "row": 0,
                  "column": 0,
                  "children": ["rail_stack"]
                },
                "rail_stack": {
                  "type": "Stack",
                  "spacing": 6,
                  "children": ["btn_nav_overview", "btn_nav_files", "btn_nav_alerts"]
                },
                "btn_nav_overview": {
                  "type": "Button",
                  "icon": "sparkles",
                  "text": "Overview",
                  "variant": "${state.section == 'overview' ? 'accent' : 'subtle'}",
                  "onClick": [
                    { "type": "state.set", "key": "section", "value": "overview" }
                  ]
                },
                "btn_nav_files": {
                  "type": "Button",
                  "icon": "folder",
                  "text": "Artifacts",
                  "variant": "${state.section == 'files' ? 'accent' : 'subtle'}",
                  "onClick": [
                    { "type": "state.set", "key": "section", "value": "files" }
                  ]
                },
                "btn_nav_alerts": {
                  "type": "Button",
                  "icon": "bell",
                  "text": "Alerts",
                  "variant": "${state.section == 'alerts' ? 'accent' : 'subtle'}",
                  "onClick": [
                    { "type": "state.set", "key": "section", "value": "alerts" }
                  ]
                },
                "content_stage": {
                  "type": "Card",
                  "tone": "default",
                  "padding": "10",
                  "row": 0,
                  "column": 1,
                  "children": ["stage_stack"]
                },
                "stage_stack": {
                  "type": "Stack",
                  "spacing": 8,
                  "children": ["stage_header", "pane_overview", "pane_files", "pane_alerts"]
                },
                "stage_header": {
                  "type": "Grid",
                  "columns": "*,Auto",
                  "children": ["stage_title", "btn_pin"]
                },
                "stage_title": {
                  "type": "Text",
                  "column": 0,
                  "text": "Active view: ${state.section}",
                  "style": "subtitle"
                },
                "btn_pin": {
                  "type": "IconButton",
                  "column": 1,
                  "icon": "pin",
                  "tooltip": "Pin item",
                  "onClick": [
                    { "type": "state.increment", "key": "pinnedCount", "value": "1" }
                  ]
                },
                "pane_overview": {
                  "type": "Stack",
                  "spacing": 6,
                  "when": "${state.section == 'overview'}",
                  "children": ["ov_progress", "ov_kv"]
                },
                "ov_progress": {
                  "type": "ProgressRow",
                  "title": "Milestone readiness",
                  "value": "78%",
                  "progress": 78
                },
                "ov_kv": {
                  "type": "KeyValueRow",
                  "icon": "check",
                  "title": "Pinned items",
                  "value": "${state.pinnedCount}"
                },
                "pane_files": {
                  "type": "Stack",
                  "spacing": 6,
                  "when": "${state.section == 'files'}",
                  "children": ["files_kv"]
                },
                "files_kv": {
                  "type": "KeyValueRow",
                  "icon": "folder",
                  "title": "Build packages",
                  "value": "12 ready"
                },
                "pane_alerts": {
                  "type": "Stack",
                  "spacing": 6,
                  "when": "${state.section == 'alerts'}",
                  "children": ["alerts_kv"]
                },
                "alerts_kv": {
                  "type": "KeyValueRow",
                  "icon": "bell",
                  "title": "Open warnings",
                  "value": "0 blocking"
                }
              }
            }
            """),
        new(
            Id: "tabbed-workbench",
            TitleZh: "多页签紧凑工具台 (Tabs + 固定底栏)",
            TitleEn: "Tabbed Workbench (Tabs + Status Footer)",
            SummaryZh: "根 Grid (rows=\"*,Auto\") 承载绑定 state.activeTab 的 Tabs 容器（每个子页签均含 title、value、语义 icon 与非空 children）及底栏状态区。",
            SummaryEn: "Root Grid (rows=\"*,Auto\") hosts a Tabs container bound to state.activeTab (each tab child defines title, value, semantic icon, and populated children) plus a compact footer.",
            TriggerKeywords: ["tabs", "tabbed", "pages", "multi-page", "标签页", "页签", "分页", "多标签"],
            GoldenManifestJson:
            """
            {
              "schemaVersion": 1,
              "id": "custom.tabbed-workbench",
              "name": "Focus Workbench",
              "icon": "🧭",
              "defaultSize": { "width": 340, "height": 360 },
              "state": {
                "activeTab": "summary",
                "completedToday": 5,
                "quickNote": "Ship clean Grid topology"
              },
              "capsule": {
                "glyph": "🧭",
                "title": "Workbench",
                "summary": "${state.quickNote}",
                "badge": "${state.completedToday}"
              },
              "root": "main",
              "elements": {
                "main": {
                  "type": "Grid",
                  "rows": "*,Auto",
                  "rowSpacing": 8,
                  "padding": "12,10,12,12",
                  "children": ["main_tabs", "footer_row"]
                },
                "main_tabs": {
                  "type": "Tabs",
                  "row": 0,
                  "bind": "state.activeTab",
                  "children": ["tab_summary", "tab_tasks", "tab_memo"]
                },
                "tab_summary": {
                  "type": "Stack",
                  "title": "Summary",
                  "value": "summary",
                  "icon": "sparkles",
                  "spacing": 8,
                  "children": ["sum_card"]
                },
                "sum_card": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "10",
                  "children": ["sum_progress"]
                },
                "sum_progress": {
                  "type": "ProgressRow",
                  "title": "Daily target",
                  "value": "${state.completedToday} / 8",
                  "progress": "${state.completedToday * 12.5}"
                },
                "tab_tasks": {
                  "type": "Stack",
                  "title": "Tasks",
                  "value": "tasks",
                  "icon": "check",
                  "spacing": 8,
                  "children": ["tasks_card"]
                },
                "tasks_card": {
                  "type": "Card",
                  "tone": "subtle",
                  "padding": "10",
                  "children": ["btn_complete_one"]
                },
                "btn_complete_one": {
                  "type": "Button",
                  "icon": "add",
                  "text": "Log completed task",
                  "variant": "accent",
                  "onClick": [
                    { "type": "state.increment", "key": "completedToday", "value": "1" }
                  ]
                },
                "tab_memo": {
                  "type": "Stack",
                  "title": "Memo",
                  "value": "memo",
                  "icon": "edit",
                  "spacing": 8,
                  "children": ["inp_memo"]
                },
                "inp_memo": {
                  "type": "Input",
                  "placeholder": "Update quick note...",
                  "bind": "state.quickNote"
                },
                "footer_row": {
                  "type": "Grid",
                  "row": 1,
                  "columns": "*,Auto",
                  "children": ["footer_label", "footer_pill"]
                },
                "footer_label": {
                  "type": "Text",
                  "column": 0,
                  "text": "Tab: ${state.activeTab}",
                  "style": "caption",
                  "color": "secondary"
                },
                "footer_pill": {
                  "type": "Badge",
                  "column": 1,
                  "text": "${state.completedToday} done",
                  "tone": "emerald"
                }
              }
            }
            """)
    ];

    public static string FormatMatchingLayoutArchetypesBlock(
        IReadOnlyList<string>? requestedIds,
        string? query,
        bool isChinese = false)
    {
        bool includeAllLayout =
            requestedIds is not null &&
            requestedIds.Any(static id =>
                string.Equals(id, "layout-and-overlays", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "visual-containers", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "rich-controls-and-shells", StringComparison.OrdinalIgnoreCase));

        var matches = new List<CustomWidgetLayoutArchetypeScaffold>();
        if (includeAllLayout)
        {
            matches.AddRange(LayoutArchetypeScaffolds);
        }
        else if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (CustomWidgetLayoutArchetypeScaffold arch in LayoutArchetypeScaffolds)
            {
                if (arch.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    arch.TriggerKeywords.Any(kw => query.Contains(kw, StringComparison.OrdinalIgnoreCase) || kw.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(arch);
                }
            }
        }

        if (matches.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(2048);
        sb.AppendLine(isChinese
            ? "### 黄金布局骨架参考 (Golden Layout Archetype Scaffolds — 0 诊断标准范式)"
            : "### Golden Layout Archetype Scaffolds (Zero-Diagnostic Canonical Patterns)");
        foreach (CustomWidgetLayoutArchetypeScaffold arch in matches)
        {
            sb.Append("#### `").Append(arch.Id).Append("` — ")
              .AppendLine(isChinese ? arch.TitleZh : arch.TitleEn);
            sb.AppendLine(isChinese ? arch.SummaryZh : arch.SummaryEn);
            sb.AppendLine("```json");
            sb.AppendLine(arch.GoldenManifestJson.Trim());
            sb.AppendLine("```");
        }

        return sb.ToString().TrimEnd();
    }
}
