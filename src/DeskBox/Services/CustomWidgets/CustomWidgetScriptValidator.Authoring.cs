using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

public static partial class CustomWidgetScriptValidator
{
    // A named collection and a JS array may legitimately share a name. Only flag
    // conflicts with concrete cold-start evidence. Never redirect a writable collection.
    private static void CheckEmptyCollectionBindings(CustomWidgetManifest manifest,
        CustomWidgetScriptExecutionResult init, string script, List<CustomWidgetValidationDiagnostic> diagnostics)
    {
        if (manifest.Collections.Count == 0 || manifest.Sources.Count != 0 ||
            script.Contains("collections", StringComparison.Ordinal)) return;
        foreach (var node in manifest.EnumerateAllNodes())
        {
            if (node.Type is not ("ItemsGrid" or "ItemsWrap" or "List") || node.ItemTemplate is null ||
                (node.Items ?? node.Collection) is not { Length: > 0 } key ||
                !manifest.Collections.TryGetValue(key, out var def) || def.SeedItems is { Count: > 0 } ||
                init.DirtyCollections.ContainsKey(key) || manifest.EnumerateAllActions().Any(a => a.Collection == key)) continue;
            string? path = init.StateSetJson.TryGetValue(key, out var stored) && Populated(stored)
                ? "state." + key : init.Computed.TryGetValue(key, out var derived) && Populated(derived)
                    ? "$computed." + key : null;
            if (path is null) continue;
            diagnostics.Add(new CustomWidgetValidationDiagnostic(node.NodePath ?? "$.elements",
                $"The item template reads empty collection '{key}', while onInit populates array '{path}'. " +
                $"For repeated controls bind items to '${{{path}}}' and read scalar entries via ${{$item.value}}. " +
                "For editable records populate the named collection instead. Verify the initial controls and their effects.",
                IsError: false, Code: "script.empty_collection_binding"));
        }
        static bool Populated(System.Text.Json.JsonElement element) =>
            element.ValueKind == System.Text.Json.JsonValueKind.Array && element.GetArrayLength() > 0;
    }

    // Restrict recovery to newly authored, local callbacks. Never rewrite user text, executable
    // code or records. Ambiguous handlers go back through the normal diagnostic/repair round.
    internal static bool AlignGeneratedArguments(JsonObject manifest, string? script)
    {
        if (manifest["elements"] is not JsonObject elements || string.IsNullOrWhiteSpace(script) ||
            !script.Contains("arg", StringComparison.Ordinal) || script.Length > MaxLogicJsBytes) return false;
        var code = MaskJsCommentsAndStringsPreservingLines(script, maskStrings: true);
        var commentsMasked = MaskJsCommentsAndStringsPreservingLines(script, maskStrings: false);
        var changes = new List<(JsonObject Action, string Key)>();
        var byName = new Dictionary<string, string?>(StringComparer.Ordinal);
        var scalarAliases = new List<(JsonObject Action, JsonValue Value)>();
        var scalarReaders = new Dictionary<string, bool>(StringComparer.Ordinal);

        string? SingleRead(string fn)
        {
            if (!TryExtractJsFunctionBodySlice(code, code, fn, out string body, out _) ||
                !TryExtractJsFunctionBodySlice(code, commentsMasked, fn, out string source, out _) ||
                ScriptArgsDynamicAccessRegex().IsMatch(body) || ScalarEventAccess().IsMatch(body))
                return null;
            var keys = ExtractReadArgsKeysFromSlice(source);
            if (keys.Count != 1 || !ScriptArgsDotKeyRegex().IsMatch(body)) return null;
            string key = keys.Single();
            return key is "constructor" or "prototype" or "__proto__" or "get" or "set" ? null : key;
        }

        void Check(JsonNode? value)
        {
            if (value is JsonArray actions)
            {
                foreach (var child in actions) Check(child);
                return;
            }
            if (value is not JsonObject action) return;
            if (action["type"]?.ToString() == "script.run" && action["arg"] is JsonValue &&
                !action.ContainsKey("args") && action["fn"]?.ToString() is {Length: > 0} fn &&
                WidgetComposition.Identifier(fn))
            {
                if (!byName.TryGetValue(fn, out string? key))
                    byName[fn] = key = SingleRead(fn);
                if (key is not null) changes.Add((action, key));
            }
            else if (action["type"]?.ToString() == "script.run" && !action.ContainsKey("arg") &&
                action["args"] is JsonObject { Count: 1 } named && named.First().Value is JsonValue valueNode &&
                valueNode.GetValueKind() is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number or
                    System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False &&
                action["fn"]?.ToString() is { Length: > 0 } handler && WidgetComposition.Identifier(handler))
            {
                if (!scalarReaders.TryGetValue(handler, out bool scalarOnly))
                {
                    scalarReaders[handler] = scalarOnly =
                        TryExtractJsFunctionBodySlice(code, code, handler, out var body, out _) &&
                        ScalarArgumentRead().IsMatch(body) && !OtherArgumentRead().IsMatch(body);
                }
                if (scalarOnly) scalarAliases.Add((action, valueNode));
            }
            Check(action["then"]);
        }

        try
        {
            foreach (var element in elements.Select(n => n.Value).OfType<JsonObject>())
                foreach (var (property, action) in element)
                    if (property.StartsWith("on", StringComparison.Ordinal) && property.Length > 2 && char.IsUpper(property[2]))
                        Check(action);
        }
        catch (RegexMatchTimeoutException) { return false; }

        foreach (var (action, key) in changes)
        {
            action["args"] = new JsonObject { [key] = action["arg"]!.DeepClone() };
            action.Remove("arg");
        }
        // A single named scalar can also supply event.arg. Retain the named map for
        // delegated calls. Never guess between keys or replace an explicit argument.
        foreach (var (action, value) in scalarAliases)
            action["arg"] = value.DeepClone();
        return changes.Count > 0 || scalarAliases.Count > 0;
    }

    [GeneratedRegex(@"\bevent\s*(?:\?\.|\.)\s*arg\b", RegexOptions.CultureInvariant)]
    private static partial Regex ScalarArgumentRead();

    [GeneratedRegex(@"\bargs\b|\bevent\s*(?:\?\.|\.)\s*value\b|\bevent\s*\[", RegexOptions.CultureInvariant)]
    private static partial Regex OtherArgumentRead();

    [GeneratedRegex(@"\b(?:ctx\s*(?:\?\.|\.)\s*)?event\s*(?:\?\.|\.)\s*(?:arg|value)\b|\b(?:arg|value)\s*:\s*[^,}]+\}\s*=\s*(?:ctx\.)?event\b", RegexOptions.CultureInvariant)]
    private static partial Regex ScalarEventAccess();

    // Only collapse byte-for-byte identical, complete module-level declarations. Different
    // implementations are never chosen by position. Show both locations for a targeted repair.
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:(?:async\s+)?function|class|const|let|var)\s+(?<name>[a-zA-Z_$][a-zA-Z0-9_$]*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Declaration();

    private static IEnumerable<(string Name, int Start, int End)> TopLevelDeclarations(string script)
    {
        string masked = MaskJsCommentsAndStringsPreservingLines(script, maskStrings: true);
        int pos = 0, depth = 0;
        foreach (Match item in Declaration().Matches(masked))
        {
            if (item.Index < pos) continue;
            while (pos < item.Index)
            {
                if (masked[pos] == '{') depth++;
                else if (masked[pos] == '}') depth--;
                pos++;
            }
            if (depth != 0) continue;
            string name = item.Groups["name"].Value;
            int end = item.Index;
            if (item.Value.Contains("function", StringComparison.Ordinal))
            {
                int open = masked.IndexOf('{', item.Index + item.Length);
                int close = masked.IndexOf(')', item.Index + item.Length);
                if (open > close && close > 0)
                {
                    int braces = 1;
                    int i = open + 1;
                    while (i < masked.Length && braces > 0)
                    {
                        if (masked[i] == '{') braces++;
                        else if (masked[i] == '}') braces--;
                        i++;
                    }
                    if (braces == 0 && (i == masked.Length || masked[i] is '\r' or '\n' or ';'))
                        end = i;
                }
            }
            yield return (name, item.Index, end);
        }
    }

    internal static string DescribeDuplicateDeclarations(string source, string? error)
    {
        if (!IsDuplicate(error)) return "";
        var duplicates = TopLevelDeclarations(source).GroupBy(x => x.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Take(6).Select(g => g.Key + " at lines " +
                string.Join(", ", g.Select(item => GetOneBasedLineNumber(source, item.Start)).Take(4)));
        string locations = string.Join("; ", duplicates);
        return "\nDuplicate top-level declarations. " + locations +
            ". Consolidate each definition once. Replace the conflicting declarations with patch_script hunks; do not append another definition.";
    }

    private static bool IsDuplicate(string? error) => error is not null &&
        (error.Contains("redefinition", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("already been declared", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("duplicate", StringComparison.OrdinalIgnoreCase));

    internal static string? RemoveIdenticalDefinitions(string? script)
    {
        if (string.IsNullOrWhiteSpace(script) || script.Length > MaxLogicJsBytes) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        char[]? fixedSource = null;
        foreach (var item in TopLevelDeclarations(script))
        {
            if (item.End <= item.Start || !script.AsSpan(item.Start, item.End - item.Start).TrimStart()
                .StartsWith("export function ", StringComparison.Ordinal)) continue;
            if (seen.Add(script[item.Start..item.End])) continue;
            fixedSource ??= script.ToCharArray();
            for (int i = item.Start; i < item.End; i++)
                if (fixedSource[i] is not ('\n' or '\r')) fixedSource[i] = ' ';
        }
        if (fixedSource is null || !IsDuplicate(CustomWidgetScriptEngine.Compile(script).ErrorMessage)) return null;
        string candidate = new(fixedSource);
        return CustomWidgetScriptEngine.Compile(candidate).IsSuccess ? candidate : null;
    }
}
