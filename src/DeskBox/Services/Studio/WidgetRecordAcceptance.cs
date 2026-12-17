using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Replay an unambiguous local form. A row count alone cannot prove that its fields were saved.</summary>
internal static partial class WidgetRecordAcceptance
{
    [GeneratedRegex(@"^\$\{\s*\$?state\.([A-Za-z_][A-Za-z0-9_-]*)(?:\.trim\(\))?\s*(?:\|\|\s*'[^']*'|!=\s*''\s*\?\s*\$?state\.\1(?:\.trim\(\))?\s*:\s*'[^']*')?\s*\}$", RegexOptions.CultureInvariant)]
    private static partial Regex StateValue();

    internal static bool IsSave(CustomWidgetNodeSpec n) =>
        n.Type is "Button" or "IconButton" && n.OnClick.Count > 0 &&
        n.OnClick[0].Type is "collection.append" or "collection.prepend";

    internal static WidgetCreationIntent.Checks Plan(CustomWidgetManifest manifest, CustomWidgetNodeSpec[] nodes,
        Func<string, bool> empty)
    {
        var unverified = new WidgetCreationIntent.Checks([], [], ["record_entry"]);
        var saves = nodes.Where(IsSave).Take(2).ToList();
        if (saves.Count != 1 || saves[0].OnClick[0] is not
            { Collection: { Length: > 0 } collection, ItemFields: { Count: > 0 } fields } ||
            !CustomWidgetTableValidation.CanWrite(manifest, collection) || !empty(collection) ||
            (saves[0].OnClick[0].Guard is { Length: > 0 } guard && !guard.Contains("state.", StringComparison.Ordinal)))
            return unverified;

        var inputs = nodes.Where(n => n.Type is "Input" or "NumberBox" or "TextArea" &&
            n.Bind?.StartsWith("state.", StringComparison.Ordinal) == true && n.OnChange.Count == 0).ToList();
        if (inputs.Count is 0 or > 4) return unverified;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var steps = new List<PreviewStep>();
        void Step(JsonObject args) => steps.Add(WidgetPreviewAcceptance.ToStep(args));
        foreach (var input in inputs)
        {
            // Distinct inputs make a crossed title/body binding observable.
            string sample = input.Type == "NumberBox" ? (17 + values.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "Check" + (values.Count + 1);
            if (!values.TryAdd(CustomWidgetViewModel.NormalizeStateKey(input.Bind!), sample)) return unverified;
            Step(new JsonObject { ["op"] = "input", ["id"] = input.Id, ["value"] = sample });
        }
        Step(new JsonObject { ["op"] = "click", ["id"] = saves[0].Id });
        Step(new JsonObject { ["op"] = "assert", ["collection"] = collection, ["count"] = 1 });
        var checks = new List<string> { "record_add" };
        var missing = new List<string>();
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        var expressions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, expression) in fields)
        {
            var match = StateValue().Match(expression.Trim());
            if (!match.Success || !values.TryGetValue(match.Groups[1].Value, out var expected)) continue;
            checkedKeys.Add(match.Groups[1].Value);
            expressions[field] = expected;
            Step(new JsonObject { ["op"] = "assert", ["collection"] = collection, ["index"] = 0,
                ["field"] = field, ["value"] = expected });
            if (expressions.Count == 6) break;
        }
        if (expressions.Count == 0) return unverified;
        checks.Add("record_fields");
        if (checkedKeys.Count < inputs.Count) missing.Add("record_fields");
        var history = manifest.EnumerateAllNodes().FirstOrDefault(n => n.Type is "List" or "ItemsGrid" or "ItemsWrap" &&
            (n.Items ?? n.Collection) == collection && n.ItemTemplate is not null);
        if (history?.ItemTemplate is { } template)
        {
            int rendered = 0;
            foreach (var (field, expected) in expressions)
            {
                var label = template.EnumerateAllNodes().FirstOrDefault(n =>
                    n.Type == "Text" && n.Id is { Length: > 0 } && n.Text is { } text &&
                    (text.Contains("$item." + field + "}", StringComparison.Ordinal) ||
                     text.Contains("$item." + field + " ", StringComparison.Ordinal)));
                if (label is null) continue;
                Step(new JsonObject { ["op"] = "assert", ["id"] = label.Id, ["containsText"] = expected });
                rendered++;
            }
            if (rendered > 0) checks.Add("record_visible");
            else missing.Add("record_visible");
        }
        // Use a different second record. Reload checks stored fields, not just a label
        // that might coincidentally still show the input value. Leave single-slot stores alone.
        if (manifest.Collections.TryGetValue(collection, out var schema) && schema.MaxItems >= 2 &&
            steps.Count + inputs.Count + 3 + expressions.Count * 2 <= WidgetPreviewPlan.StepLimit)
        {
            var changed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                var old = values[CustomWidgetViewModel.NormalizeStateKey(input.Bind!)];
                var next = input.Type == "NumberBox" ? (37 + changed.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : "Repeat" + (changed.Count + 1);
                changed[old] = next;
                Step(new JsonObject { ["op"]="input", ["id"]=input.Id, ["value"]=next });
            }
            Step(new JsonObject { ["op"]="click", ["id"]=saves[0].Id });
            Step(new JsonObject { ["op"]="reload" });
            Step(new JsonObject { ["op"]="assert", ["collection"]=collection, ["count"]=2 });
            int newest = saves[0].OnClick[0].Type == "collection.prepend" ? 0 : 1;
            foreach (var (field, original) in expressions)
            {
                Step(new JsonObject { ["op"]="assert", ["collection"]=collection, ["index"]=1-newest,
                    ["field"]=field, ["value"]=original });
                Step(new JsonObject { ["op"]="assert", ["collection"]=collection, ["index"]=newest,
                    ["field"]=field, ["value"]=changed[original] });
            }
            checks.Add("record_reload");
        }
        return new(steps, checks, missing);
    }
}
