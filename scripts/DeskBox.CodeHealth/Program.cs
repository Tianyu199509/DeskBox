using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args is ["--self-test"])
{
    SelfTest();
    return 0;
}

if (!File.Exists("DeskBox.sln")) throw new InvalidOperationException("Run from the DeskBox repository root.");
string revision = args.Length == 0 ? "HEAD" : args.Single();
if (revision.StartsWith('-')) throw new ArgumentException("Expected a Git revision.");
var before = new Inventory();
var after = new Inventory();
using (var git = Git("archive", "--format=tar", revision, "--", "src"))
{
    using var reader = new TarReader(git.StandardOutput.BaseStream);
    while (reader.GetNextEntry() is { } entry)
    {
        if (entry.DataStream is null || !IsSource(entry.Name)) continue;
        using var content = new StreamReader(entry.DataStream, leaveOpen: true);
        before.Add(entry.Name, content.ReadToEnd());
    }
    git.StandardOutput.BaseStream.CopyTo(Stream.Null);
    CheckExit(git);
}
using (var git = Git("ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "src"))
{
    foreach (string file in git.StandardOutput.ReadToEnd().Split('\0').Distinct())
        if (IsSource(file) && File.Exists(file)) after.Add(file, File.ReadAllText(file));
    CheckExit(git);
}

if (before.Types.Count == 0 || after.Types.Count == 0)
    throw new InvalidOperationException("No product types found. Check the base revision.");
Directory.CreateDirectory("artifacts");
using var report = File.CreateText("artifacts/code-health.md");
report.WriteLine($"# DeskBox code health vs `{revision}`\n");
var changes = after.ChangesFrom(before).ToList();
int errors = changes.Count(c => c.Block);
report.WriteLine($"## Changes ({changes.Count})\n");
foreach (var change in changes)
{
    string level = change.Block ? "error" : "warning";
    Console.WriteLine($"::{level}::{change.Message}");
    report.WriteLine($"- {level}  {change.Message}");
}
report.WriteLine("\n## Large types\n\n|Type|Lines|Mutable fields|Files|\n|---|---:|---:|---:|");
foreach (var (name, type) in after.Types.OrderByDescending(kv => kv.Value.Lines).Where(kv => kv.Value.Lines > 3500))
    report.WriteLine($"|{name}|{type.Lines}|{type.Fields}|{type.Files.Count}|");
var candidates = after.Candidates().ToArray();
report.WriteLine($"\n## Private declarations to review ({candidates.Length})\n");
report.WriteLine("Single name occurrence in product C# and XAML. Check generators, reflection, tests and all build variants before removal.\n");
foreach (var entry in candidates.Order()) report.WriteLine($"- {entry}");
Console.WriteLine($"Scanned {after.Types.Count} types. {changes.Count - errors} warnings, {errors} errors. See artifacts/code-health.md.");
return errors == 0 ? 0 : 1;

static bool IsSource(string path) => path.EndsWith(".cs") || path.EndsWith(".xaml");

static Process Git(params string[] args)
{
    var info = new ProcessStartInfo("git") { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
    foreach (string arg in args) info.ArgumentList.Add(arg);
    return Process.Start(info) ?? throw new InvalidOperationException("Cannot run Git.");
}

static void CheckExit(Process process)
{
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException("Unable to enumerate Git sources.");
}

static void SelfTest()
{
    var old = new Inventory();
    var next = new Inventory();
    string fragment = "namespace A; partial class View { private int _a;\n" + new string('\n', 1800) + "}";
    string method = "private void Run() {" + new string('\n', 1000) + "}";
    string copy = " {" + string.Concat(Enumerable.Repeat("Tick(1);", 20)) + "}";
    foreach (var inventory in new[] { old, next })
    {
        inventory.Add("one.cs", fragment);
        inventory.Add("two.cs", fragment.Replace("_a", "_b"));
        inventory.Add("large.cs", "class Controller {" + method + " void Original()" + copy + "}");
    }
    next.Add("extra.cs", "namespace A; partial class View { private int _newField; [RelayCommand] private void Launch(){} private void OnClick(){} }");
    next.Add("view.xaml", "<Button Click=\"OnClick\" />");
    next.Add("new.cs", "class Other {" + method + " void Copy()" + copy + "}");
    var changes = next.ChangesFrom(old).ToArray();
    if (changes.Count(c => c.Block) != 1 || changes.Length != 3 ||
        next.Types["A.View"].Fields != 3 || next.Types["A.View"].Files.Count != 3 ||
        next.Candidates().Any(x => x.Contains("Launch") || x.Contains("OnClick")) ||
        !next.Candidates().Any(x => x.Contains("_newField")) || old.ChangesFrom(old).Any())
        throw new InvalidOperationException("Code health regression check failed.");
    // By-value and by-reference overloads can coexist. A later declaration
    // must never mask the growth of an earlier overload with the same name.
    var baseline = new Inventory();
    var proposed = new Inventory();
    static string Overloads(int lines) =>
        "class Reader { void Read(ref int x) {" + new string('\n', lines) +
        "} void Read(int x) {" + new string('\n', 220) + "} }";
    baseline.Add("reader.cs", Overloads(210));
    proposed.Add("reader.cs", Overloads(1000));
    if (proposed.ChangesFrom(baseline).Count(change => change.Block) != 1)
        throw new InvalidOperationException("Missed growth in a by-reference overload.");
    var distinctTypes = new Inventory();
    distinctTypes.Add("a.cs", "class View_1 {} class View<T> {} file class Helper {}");
    distinctTypes.Add("b.cs", "file class Helper {}");
    if (distinctTypes.Types.Count != 4)
        throw new InvalidOperationException("Merged distinct generic or file-local types.");
    Console.WriteLine("Code health self-test passed.");
}

sealed class Inventory
{
    internal sealed class TypeSize
    {
        internal int Lines, Fields;
        internal readonly HashSet<string> Files = [];
    }

    internal readonly Dictionary<string, TypeSize> Types = [];
    private readonly Dictionary<string, (int Lines, string Location)> _methods = [];
    private readonly Dictionary<string, List<string>> _copies = [];
    private readonly Dictionary<string, int> _names = [];
    private readonly List<(string Name, string Location)> _private = [];
    private static readonly Regex Identifier = new(@"\b[\p{L}_][\p{L}\p{Nd}_]*\b", RegexOptions.Compiled);
    private static readonly CSharpParseOptions Options = new(
        LanguageVersion.Latest, preprocessorSymbols: ["NET", "NET10_0", "WINDOWS", "RELEASE", "DISABLE_XAML_GENERATED_MAIN"]);

    internal void Add(string file, string source)
    {
        foreach (var match in Identifier.EnumerateMatches(source))
        {
            string name = source.Substring(match.Index, match.Length);
            _names[name] = _names.GetValueOrDefault(name) + 1;
        }
        if (!file.EndsWith(".cs")) return;
        var root = CSharpSyntaxTree.ParseText(source, Options).GetRoot();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var parents = type.AncestorsAndSelf().Reverse().Select(n => n switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                TypeDeclarationSyntax t => (t.Modifiers.Any(SyntaxKind.FileKeyword) ? $"[{file}]" : "") +
                    t.Identifier.ValueText + Arity(t.Arity),
                _ => null
            });
            string id = string.Join(".", parents.OfType<string>());
            if (!Types.TryGetValue(id, out var size)) Types.Add(id, size = new());
            size.Files.Add(file);
            size.Lines += Lines(type);
            foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
            {
                if (!field.Modifiers.Any(SyntaxKind.StaticKeyword) && !field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) &&
                    !field.Modifiers.Any(SyntaxKind.ConstKeyword)) size.Fields += field.Declaration.Variables.Count;
                if (field.Modifiers.Any(SyntaxKind.PrivateKeyword) && field.AttributeLists.Count == 0)
                    foreach (var variable in field.Declaration.Variables)
                        _private.Add((variable.Identifier.ValueText, Location(file, variable)));
            }
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                if (body is null) continue;
                string location = Location(file, method);
                string name = method.Identifier.ValueText;
                if (method.Modifiers.Any(SyntaxKind.PrivateKeyword) && method.AttributeLists.Count == 0 &&
                    !method.Modifiers.Any(SyntaxKind.PartialKeyword)) _private.Add((name, location));
                int lines = Lines(method);
                if (lines > 200)
                {
                    var parameters = method.ParameterList.Parameters.Select(ParameterType);
                    string qualifier = Tokens(method.ExplicitInterfaceSpecifier);
                    string key = $"{id}.{qualifier}{name}{Arity(method.Arity)}({string.Join(",", parameters)})";
                    _methods[key] = (lines, location);
                }
                var tokens = body.DescendantTokens().ToArray();
                if (tokens.Length < 80) continue;
                string text = string.Join(" ", tokens.Select(t => t.Text));
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
                if (!_copies.TryGetValue(hash, out var group)) _copies.Add(hash, group = []);
                group.Add($"{id}.{name} ({location})");
            }
        }
    }

    internal IEnumerable<string> Candidates() => _private.Where(x => _names[x.Name] == 1)
        .Select(x => $"{x.Name} ({x.Location})");

    internal IEnumerable<(bool Block, string Message)> ChangesFrom(Inventory old)
    {
        foreach (var (id, size) in Types)
        {
            var prior = old.Types.GetValueOrDefault(id) ?? new TypeSize();
            if (size.Lines > 3500 && (size.Lines > prior.Lines || size.Fields > prior.Fields))
                yield return (false, $"{id} grew from {prior.Lines} to {size.Lines} lines, mutable fields {prior.Fields} to {size.Fields}.");
        }
        foreach (var (name, current) in _methods)
        {
            int baseline = old._methods.GetValueOrDefault(name).Lines;
            if (current.Lines > baseline)
                yield return (current.Lines > 1000, $"{name} at {current.Location} grew to {current.Lines} lines.");
        }
        foreach (var (hash, group) in _copies)
            if (group.Count > 1 && group.Count > (old._copies.GetValueOrDefault(hash)?.Count ?? 0))
                yield return (false, "Repeated body in " + string.Join(", ", group));
    }

    private static string Arity(int count) => count > 0 ? $"`{count}" : "";

    // Keep signature keys independent of parameter names, default values,
    // trivia and wrapping. Include the explicit interface and passing mode.
    private static string Tokens(SyntaxNode? node) =>
        node is null ? "" : string.Concat(node.DescendantTokens().Select(t => t.Text));

    private static string ParameterType(ParameterSyntax parameter)
    {
        string mode = parameter.Modifiers.FirstOrDefault(token =>
            token.IsKind(SyntaxKind.RefKeyword) || token.IsKind(SyntaxKind.InKeyword) ||
            token.IsKind(SyntaxKind.OutKeyword)).Text;
        return (string.IsNullOrEmpty(mode) ? "" : mode + " ") + Tokens(parameter.Type);
    }

    private static string Location(string file, SyntaxNode node) =>
        $"{file}#{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

    private static int Lines(SyntaxNode node)
    {
        var span = node.GetLocation().GetLineSpan();
        return span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
    }
}
