using System.Globalization;
using DeskBox.Models;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

internal sealed partial record WidgetNativeAuthoring
{
    internal bool NonNegative { get; private set; }
    internal bool NewDay { get; private set; }
    internal int NumberedRows { get; private set; }

    [GeneratedRegex(@"(?:第\s*1\s*(?:至|到|[-–~])\s*(\d{1,2})\s*(?:节|節|行)|(?:periods?|rows?)\s*1\s*(?:to|[-–])\s*(\d{1,2}))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RowRange();

    private void ReadConstraints(string prompt)
    {
        bool Has(params string[] words) => words.Any(s => prompt.Contains(s, StringComparison.OrdinalIgnoreCase));
        NonNegative = Has("最低为 0", "最低为0", "不低于", "减到 0 就停", "不能为负", "不出现负数",
            "不小于零", "不能低于零", "不能小于0", "最低為 0", "below zero", "minimum of zero", "non-negative");
        NewDay = Has("跨天重新", "跨天清零", "每天清零", "每天重置", "每日重置", "自动跨天", "隔日重新",
            "start fresh each day", "reset each day", "reset daily") && !Has("不要重置","不用重置","不要每天","不要清零","不要跨天","do not reset");
        if (Sheet && RowRange().Match(prompt) is { Success: true } match &&
            int.TryParse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, out int count) &&
            count is > 0 and <= 24) NumberedRows = count;
    }

    internal static bool HasDateDependency(string json) =>
        json.Contains("$time.date", StringComparison.Ordinal) || json.Contains("tz(", StringComparison.Ordinal) ||
        json.Contains("$clock.iso", StringComparison.Ordinal) || json.Contains("$clock.unix", StringComparison.Ordinal) ||
        json.Contains("$calendar.", StringComparison.Ordinal);

    internal const string DayRule = """A day literal does not reset a counter. Use a clock source, $time.date (local yyyy-MM-dd), separate state.day and the counter. Compute today's displayed amount as state.day == $time.date ? state.n : 0 for ALL outputs. On the first add after midnight set the amount to one portion, then update state.day to ${$time.date}. Subtraction cannot spend yesterday's balance. Keep the same day's count after reopening. A fixed date or a manual reset button alone is insufficient.""";

    // Only apply reversible, explicitly requested constraints to new declarative drafts.
    // Do not change supplied actions with guards, scripts, custom schedules or existing records.
    internal bool ApplyConstraints(JsonObject root)
    {
        if (root["script"] != null || root["elements"] is not JsonObject graph) return false;
        bool changed = false;
        if (NonNegative && root["state"] is JsonObject state)
        {
            var increments = graph.Select(n => n.Value).OfType<JsonObject>()
                .Where(n => n["type"]?.ToString() is "Button" or "IconButton")
                .Select(n => n["onClick"]).OfType<JsonObject>()
                .Where(a => a["type"]?.ToString() == "state.increment" && a["then"] is null)
                .ToList();
            foreach (var action in increments)
            {
                if (action["guard"] is not null || action["$when"] is not null ||
                    action["key"]?.ToString() is not { Length: > 0 } key ||
                    !int.TryParse(action["value"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int step) ||
                    step >= 0 || step == int.MinValue ||
                    !increments.Any(a => a["key"]?.ToString()==key && (a["value"]?.ToString() ?? "1")==(-step).ToString(CultureInfo.InvariantCulture)))
                    continue;
                if (key.StartsWith("state.",StringComparison.Ordinal)) key = key[6..];
                if (!WidgetComposition.Identifier(key) || state[key]?.ToString() != "0") continue;
                action["guard"] = "${state." + key + " >= " + (-step).ToString(CultureInfo.InvariantCulture) + "}";
                changed = true;
            }
        }
        if (NumberedRows > 0 && root["collections"] is JsonObject collections)
        {
            var tables = graph.Select(e => e.Value).OfType<JsonObject>().Where(n => n["type"]?.ToString() == "Table").ToArray();
            if (tables.Length != 1 || tables[0]["columns"] is not JsonArray {Count:>0} cols ||
                cols[0] is not JsonObject label || (label["key"] ?? label["field"])?.ToString() is not {Length:>0} field ||
                (label["type"]?.ToString() ?? "text") != "text" ||
                tables[0]["collection"]?.ToString() is not { Length:>0 } id || collections[id] is not JsonObject collection ||
                collection["seedItems"] is not (null or JsonArray {Count:0}) ||
                collection["sort"]?.ToString() is "newestFirst" ||
                (root["sources"] is JsonArray sources && sources.Any(s => s?["targetCollection"]?.ToString()==id)) ||
                (int.TryParse(collection["maxItems"]?.ToString(), out int max) && max < NumberedRows))
                return changed;
            var seed = new JsonArray();
            for (int i=1; i<=NumberedRows; i++)
                seed.Add((JsonNode)new JsonObject { [field] = i.ToString(CultureInfo.InvariantCulture) });
            collection["seedItems"] = seed;
            changed = true;
        }
        return changed;
    }
}
