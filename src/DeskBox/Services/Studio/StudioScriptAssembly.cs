using System.Text;
using DeskBox.Models;

namespace DeskBox.Services;

internal readonly record struct StudioScriptPart(string Name, string Content, bool Final);

/// <summary>One turn's ordered, in-memory replacement module. Nothing runs until the normal validation gate.</summary>
internal sealed class StudioScriptAssembly
{
    private const int MaxParts = 32;
    private readonly List<StudioScriptPart> _parts = [];
    internal bool Pending => _parts.Count != 0;
    internal string? Draft { get; private set; }
    internal int Version { get; private set; }
    internal string Names => string.Join(", ", _parts.Select(p => p.Name));

    internal void Reset()
    {
        _parts.Clear();
        Draft = null;
    }

    internal static string[] MissingExports(StudioWorkspaceEngine workspace, CustomWidgetCompiledScript? compiled = null)
    {
        if (!workspace.HasManifest || CustomWidgetManifestParser.Parse(workspace.GetManifestJson(false)!).Manifest is not {} manifest)
            return [];
        var calls = new List<(string ActionType, string Fn, string PropName, string Path)>();
        bool computed = CustomWidgetScriptValidator.ManifestReferencesComputed(manifest, calls);
        IEnumerable<string> expected = calls.Select(call => call.Fn);
        if (computed) expected = expected.Append("onInit");
        return expected.Where(name => !string.IsNullOrWhiteSpace(name) && compiled?.ExportedFunctions.Contains(name) != true)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    internal StudioWorkspaceOpResult Stage(StudioWorkspaceEngine workspace, StudioScriptPart part)
    {
        static StudioWorkspaceOpResult Reject(string detail) => new(false, "Part rejected", detail);
        if (!workspace.HasManifest) return Reject("Create the manifest before sending script parts.");
        if (string.IsNullOrWhiteSpace(part.Content) || !ValidName(part.Name))
            return Reject("Supply nonempty content and a stable part name (1-64 letters, digits, '.', '_' or '-').");
        int index = _parts.FindIndex(p => p.Name == part.Name);
        if (index < 0 && _parts.Count >= MaxParts) return Reject("Too many parts. Combine related declarations.");
        if (Encoding.UTF8.GetByteCount(part.Content) > CustomWidgetScriptValidator.MaxLogicJsBytes)
            return Reject("Part exceeds the script size limit.");
        var next = new List<StudioScriptPart>(_parts);
        if (index < 0) next.Add(part);
        else next[index] = part;
        string source = string.Join("\n;\n", next.Select(p => p.Content));
        if (Encoding.UTF8.GetByteCount(source) > CustomWidgetScriptValidator.MaxLogicJsBytes)
            return Reject("Combined script exceeds the normal logic.js limit. Simplify the module.");

        // QuickJS parses complete top-level declarations. No brace scanning, eval or partial invocation.
        var result = CustomWidgetScriptEngine.Compile(source);
        if (!result.IsSuccess || result.Compiled is not {} compiled)
            return Reject($"Part '{part.Name}' did not compile. Previously accepted parts unchanged. {result.ErrorMessage}");
        string[] missing = MissingExports(workspace, compiled);
        if (Draft != source)
        {
            _parts.Clear();
            _parts.AddRange(next);
            Draft = source;
            Version++;
        }
        if (part.Final && missing.Length == 0)
        {
            workspace.SetLogicJs(source);
            Reset();
            return new(true, "Assembled logic.js. Run preview checks and finish.", TouchedPaths:["logic.js"]);
        }
        string status = missing.Length == 0
            ? "If complete, resend the last part with final=true."
            : "Still needed: " + string.Join(", ", missing.Take(32)) + ".";
        return new(true, $"Staged parts: {Names}. {status} Send the next complete declaration via patch_script(part, content, final). The previous module is unchanged.");
    }

    private static bool ValidName(string value) => value.Length is >= 1 and <= 64 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}
