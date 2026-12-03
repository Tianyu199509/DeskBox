using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Synthetic replica of the "three-column workbench" widget that lost container children/columns in the field
/// (root Grid with header + 3 columns + footer, ~86 elements, folded in the Studio prompt).
/// </summary>
internal static class StudioReproManifestFixture
{
    public static JsonObject BuildWorkbenchManifest()
    {
        var elements = new JsonObject
        {
            ["main"] = new JsonObject
            {
                ["type"] = "Grid",
                ["rows"] = "Auto,*,Auto",
                ["columns"] = "*,*,*",
                ["rowSpacing"] = 4,
                ["columnSpacing"] = 8,
                ["padding"] = "8",
                ["children"] = new JsonArray("header_bar", "col_tasks", "col_metrics", "col_world", "footer_bar")
            },
            ["header_bar"] = new JsonObject
            {
                ["type"] = "Grid",
                ["columns"] = "*,Auto",
                ["row"] = 0,
                ["column"] = 0,
                ["columnSpan"] = 3,
                ["children"] = new JsonArray("hdr_title", "hdr_refresh")
            },
            ["hdr_title"] = new JsonObject
            {
                ["type"] = "Text",
                ["text"] = "今日工作台 · Daily Workbench Overview",
                ["style"] = "subtitle",
                ["column"] = 0
            },
            ["hdr_refresh"] = new JsonObject
            {
                ["type"] = "Button",
                ["icon"] = "refresh",
                ["text"] = "刷新",
                ["column"] = 1,
                ["onClick"] = new JsonArray(new JsonObject { ["type"] = "script.run", ["fn"] = "refreshAll" })
            },
            ["footer_bar"] = new JsonObject
            {
                ["type"] = "Stack",
                ["orientation"] = "horizontal",
                ["row"] = 2,
                ["column"] = 0,
                ["columnSpan"] = 3,
                ["spacing"] = 8,
                ["children"] = new JsonArray("footer_text")
            },
            ["footer_text"] = new JsonObject
            {
                ["type"] = "Text",
                ["text"] = "${$computed.footerSummary}",
                ["style"] = "caption",
                ["color"] = "secondary"
            }
        };

        string[] columns = ["tasks", "metrics", "world"];
        for (int c = 0; c < columns.Length; c++)
        {
            string col = columns[c];
            var colChildren = new JsonArray($"{col}_title");
            elements[$"{col}_title"] = new JsonObject
            {
                ["type"] = "Text",
                ["text"] = $"Section {col} heading with descriptive copy",
                ["style"] = "bodyStrong",
                ["maxLines"] = 1
            };

            for (int r = 0; r < 6; r++)
            {
                string rowId = $"{col}_row{r}";
                colChildren.Add(rowId);
                elements[rowId] = new JsonObject
                {
                    ["type"] = "Stack",
                    ["orientation"] = "horizontal",
                    ["spacing"] = 6,
                    ["padding"] = "4,2,4,2",
                    ["children"] = new JsonArray($"{rowId}_label", $"{rowId}_value", $"{rowId}_badge")
                };
                elements[$"{rowId}_label"] = new JsonObject
                {
                    ["type"] = "Text",
                    ["text"] = $"Metric label number {r} for {col}",
                    ["style"] = "caption",
                    ["color"] = "secondary",
                    ["maxLines"] = 1,
                    ["width"] = 120
                };
                elements[$"{rowId}_value"] = new JsonObject
                {
                    ["type"] = "Text",
                    ["text"] = $"${{$computed.{col}Value{r}}}",
                    ["style"] = "body",
                    ["fontFamily"] = "mono",
                    ["horizontalAlignment"] = "right"
                };
                elements[$"{rowId}_badge"] = new JsonObject
                {
                    ["type"] = "Badge",
                    ["text"] = $"${{$computed.{col}Trend{r}}}",
                    ["tone"] = "accent",
                    ["when"] = $"${{$computed.{col}Trend{r} != ''}}"
                };
            }

            elements[$"col_{col}"] = new JsonObject
            {
                ["type"] = "Card",
                ["row"] = 1,
                ["column"] = c,
                ["padding"] = "10",
                ["tone"] = "subtle",
                ["children"] = colChildren
            };
        }

        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["id"] = "custom.workbench-repro",
            ["name"] = "Workbench Repro",
            ["icon"] = "📊",
            ["defaultSize"] = new JsonObject { ["width"] = 1080, ["height"] = 800 },
            ["state"] = new JsonObject { ["filter"] = "all" },
            ["root"] = "main",
            ["elements"] = elements
        };
    }

    public static string BuildWorkbenchManifestJson() =>
        BuildWorkbenchManifest().ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
}
