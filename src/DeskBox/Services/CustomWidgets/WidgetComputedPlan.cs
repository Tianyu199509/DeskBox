using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Ordered, pure scalar expressions evaluated against the current state, data and script output.</summary>
internal sealed partial class WidgetComputedPlan
{
    internal static WidgetComputedPlan Empty { get; } = new();
    private readonly Dictionary<string,string> _formulas = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    internal bool IsEmpty => _order.Count == 0;
    internal bool Cacheable { get; private set; } = true;
    internal bool Contains(string key) => _formulas.ContainsKey(key);
    internal IEnumerable<string> Formulas => _formulas.Values;
    internal IEnumerable<KeyValuePair<string,string>> Entries => _formulas;

    [GeneratedRegex(@"(?:\$|\b)computed\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex DependencyPattern();
    [GeneratedRegex("""\b(sum|avg|countIf|count|min|max)\s*\(\s*['"]?(?:\$?collections\.)?([a-zA-Z_][a-zA-Z0-9_-]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AggregatePattern();

    [GeneratedRegex(@"\.\s*([A-Za-z_][A-Za-z_0-9]*)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex MemberCall();

    // Only authoring rejects syntax the native expression engine cannot execute.
    // Literal fragments in interpolated labels and quoted arguments are not code.
    internal void CheckAuthoring(List<CustomWidgetValidationDiagnostic> diagnostics)
    {
        foreach (var (key,formula) in _formulas)
        {
            foreach (string expression in CustomWidgetExpressionEvaluator.FormulaExpressions(formula))
            {
                if (!expression.Contains('(') || !expression.Contains('.')) continue;
                var methods = MemberCall().Matches(CustomWidgetScriptValidator.MaskFormulaText(expression));
                string? unknown = methods.Select(m => m.Groups[1].Value)
                    .FirstOrDefault(name => !CustomWidgetExpressionEvaluator.SupportsMember(name));
                if (unknown is null) continue;
                diagnostics.Add(new("$.computed."+key,
                    $"Unsupported native formula method '{unknown}'. Move the calculation to logic.js, write the result to ctx.computed and remove that formula. Do not leave empty display values.",
                    true,"computed.unsupported_method"));
                break;
            }
        }
    }

    internal static WidgetComputedPlan Parse(JsonElement root, bool hasScript,
        IReadOnlyDictionary<string,CustomWidgetCollectionSchema> collections, List<CustomWidgetValidationDiagnostic> diagnostics)
    {
        if (!root.TryGetProperty("computed", out var map)) return Empty;
        if (map.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new("$.computed","Use an object of name to expression.",true,"computed.invalid"));
            return Empty;
        }
        var plan = new WidgetComputedPlan();
        foreach (var property in map.EnumerateObject())
        {
            string key = property.Name;
            string? raw = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()?.Trim() : null;
            if (plan._formulas.Count >= 48 || !WidgetComposition.Identifier(key) || string.IsNullOrEmpty(raw) ||
                raw.Length > 1024 || !plan._formulas.TryAdd(key,raw))
            {
                diagnostics.Add(new("$.computed."+key,"Use at most 48 unique scalar formulas, up to 1024 characters each.",true,"computed.invalid"));
                return Empty;
            }
            if (!Balanced(raw))
            {
                diagnostics.Add(new("$.computed."+key,"Unbalanced quotes or delimiters in formula.",true,"computed.invalid"));
                return Empty;
            }
            if (raw.Contains("$secrets",StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("$item",StringComparison.Ordinal) || raw.Contains("$value",StringComparison.Ordinal) ||
                raw.Contains("$event",StringComparison.Ordinal) || raw.Contains("$local",StringComparison.Ordinal))
            {
                diagnostics.Add(new("$.computed."+key,"Formula scope excludes secrets, rows, event values and component-local variables.",true,"computed.scope"));
                return Empty;
            }
            foreach (Match m in AggregatePattern().Matches(raw))
                if (!collections.ContainsKey(m.Groups[2].Value))
                    diagnostics.Add(new("$.computed."+key,"Unknown aggregate collection '"+m.Groups[2].Value+"'.",true,"computed.collection"));
            // Host tokens (time, weather, settings etc.) can change without a state version bump.
            string plain = raw.Replace("$computed.","",StringComparison.Ordinal).Replace("$collections.","",StringComparison.Ordinal)
                .Replace("$state.","",StringComparison.Ordinal);
            if (plain.Contains('$') || plain.Contains("settings.",StringComparison.Ordinal) ||
                plain.Contains("todayCount",StringComparison.Ordinal) || plain.Contains("tz(",StringComparison.Ordinal))
                plan.Cacheable = false;
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(string key)
        {
            if (done.Contains(key)) return true;
            if (!visiting.Add(key))
            {
                diagnostics.Add(new("$.computed."+key,"Circular computed dependency involving '"+key+"'.",true,"computed.cycle"));
                return false;
            }
            foreach (Match m in DependencyPattern().Matches(plan._formulas[key]))
            {
                string input = m.Groups[1].Value;
                if (plan._formulas.ContainsKey(input))
                {
                    if (!Visit(input)) return false;
                }
                else if (!hasScript)
                {
                    diagnostics.Add(new("$.computed."+key,"Undeclared computed input '"+input+"'.",true,"computed.missing"));
                    return false;
                }
            }
            visiting.Remove(key);
            done.Add(key);
            plan._order.Add(key);
            return true;
        }
        foreach (string key in plan._formulas.Keys) if (!Visit(key)) return Empty;
        return plan;
    }

    private static bool Balanced(string formula)
    {
        Span<char> stack = stackalloc char[64];
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < formula.Length; i++)
        {
            char c = formula[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '\'' or '"') quote = c;
            else if (c is '(' or '[' or '{')
            {
                if (depth == stack.Length) return false;
                stack[depth++] = c switch { '(' => ')', '[' => ']', _ => '}' };
            }
            else if (c is ')' or ']' or '}' && (depth == 0 || c != stack[--depth])) return false;
        }
        return depth == 0 && quote == '\0';
    }

    internal CustomWidgetEvaluationContext Apply(CustomWidgetEvaluationContext context)
    {
        if (IsEmpty) return context;
        var values = new Dictionary<string,JsonElement>(context.Computed,StringComparer.Ordinal);
        var evaluating = context with { Computed = values, AllowSecrets = false };
        foreach (string key in _order)
        {
            string formula = _formulas[key];
            string result = formula.Contains("${",StringComparison.Ordinal)
                ? CustomWidgetExpressionEvaluator.Interpolate(formula,evaluating)
                : CustomWidgetExpressionEvaluator.EvaluateExpression(formula,evaluating);
            values[key] = CustomWidgetScriptEngine.CreateStringJsonElement(result.Length <= 4096 ? result : "");
        }
        return context with { Computed = values };
    }
}

public static partial class CustomWidgetExpressionEvaluator
{
    // Probe the same pure string dispatcher using an empty literal. No script or widget data is evaluated.
    internal static bool SupportsMember(string name) =>
        TryDispatchStringMethod("''",name,"",new CustomWidgetEvaluationContext(),0,out _);

    internal static IEnumerable<string> FormulaExpressions(string text)
    {
        if (!text.Contains("${",StringComparison.Ordinal)) { yield return text; yield break; }
        int start = 0;
        while (start < text.Length)
        {
            int open = text.IndexOf("${",start,StringComparison.Ordinal);
            if (open < 0) yield break;
            int end = FindMatchingBrace(text,open+2);
            if (end < 0) yield break;
            yield return text[(open+2)..end];
            start = end+1;
        }
    }

    private static bool TryAggregate(string name,string expression,int paren,CustomWidgetEvaluationContext ctx,int depth,out string value)
    {
        value = "";
        string fn = name.ToLowerInvariant();
        if (fn is not ("sum" or "avg" or "count" or "countif" or "min" or "max" or "round")) return false;
        if (!HasOuterBalancedParentheses(expression[paren..])) return false;
        var args = SplitTopLevelArguments(expression[(paren+1)..^1]);
        if (fn == "round")
        {
            if (args.Count is not (1 or 2) || !decimal.TryParse(EvaluateExpressionCore(args[0],ctx,depth+1),
                NumberStyles.Float,CultureInfo.InvariantCulture,out var number)) return true;
            int places = 0;
            if (args.Count == 2 && (!int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture,out places) ||
                places is < 0 or > 12)) return true;
            value = Math.Round(number,places,MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (args.Count < 1 || args.Count > 3 || (fn == "count" && args.Count != 1) ||
            (fn != "count" && args.Count < 2) || (fn != "countif" && args.Count == 3)) return true;
        string collection = args[0].Trim().Trim('\'','"').TrimStart('$');
        if (collection.StartsWith("collections.",StringComparison.Ordinal)) collection = collection[12..];
        if (!ctx.Collections.TryGetValue(collection,out var records))
        {
            value = fn is "count" or "countif" or "sum" ? "0" : "";
            return true;
        }
        string field = args.Count >= 2 ? args[1].Trim().Trim('\'','"') : "";
        string? match = args.Count == 3 ? EvaluateFunctionArgument(args[2],ctx,depth+1) : null;
        decimal total = 0;
        int count = 0;
        foreach (var record in records)
        {
            if (record.IsDeleted) continue;
            if (fn == "count") { count++; continue; }
            string raw = record.GetField(field);
            if (fn == "countif")
            {
                if (match is null ? IsTruthy(raw) : string.Equals(raw,match,StringComparison.OrdinalIgnoreCase)) count++;
                continue;
            }
            if (!decimal.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)) continue;
            try
            {
                total = fn switch
                {
                    "min" => count == 0 ? n : Math.Min(total,n),
                    "max" => count == 0 ? n : Math.Max(total,n),
                    _ => total + n
                };
            }
            catch (OverflowException) { return true; }
            count++;
        }
        if (count == 0 && fn is "avg" or "min" or "max") return true;
        value = fn is "count" or "countif" ? count.ToString(CultureInfo.InvariantCulture) :
            (fn == "avg" ? total / count : total).ToString("G29",CultureInfo.InvariantCulture);
        return true;
    }
}
