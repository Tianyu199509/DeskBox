using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    // Replay previously generated fresh drafts with the current compiler, without an API call.
    [Fact]
    public void RecheckOpenLayouts()
    {
        foreach (string corpus in new[] { "widget-open-8", "widget-open-transfer-4" })
        {
            string path = TestPaths.FromRepository($"tests/DeskBox.Tests/Benchmarks/{corpus}.json");
            var prompts = JsonNode.Parse(File.ReadAllText(path))!.AsObject().SelectMany(p =>
                p.Value!.AsArray().Select(q => q!.GetValue<string>())).ToList();
            Assert.Equal(corpus == "widget-open-8" ? 12 : 4, prompts.Distinct().Count());
            Assert.All(prompts, prompt => Assert.InRange(prompt.Length, 1, 80));
        }
        if (Environment.GetEnvironmentVariable("DESKBOX_RECHECK_OPEN_LAYOUTS") is not { Length: > 0 } root) return;
        string output = Path.Combine(root, "rechecked");
        Directory.CreateDirectory(output);
        foreach (string file in Directory.GetFiles(root, "*.bundle.json"))
        {
            var bundle = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            string raw = bundle["manifestJson"]!.GetValue<string>();
            var locales = CustomWidgetLocaleCatalog.ParseCatalogJson(bundle["locales"]?.ToJsonString());
            string? source = bundle["logicJs"]?.ToString();
            var workspace = new StudioWorkspaceEngine(raw, source, locales);
            var (turn, _) = StudioAiTurnOrchestrator.BuildWorkspaceTurnResult(workspace, null, null, null, null, null, null,
                null, "zh-CN", null, true, false, "offline", "replay");
            if (!turn.Success)
            {
                File.WriteAllText(Path.Combine(output, Path.GetFileName(file) + ".error.txt"),
                    turn.ParseResult?.Diagnostics.FirstOrDefault(d => d.IsError)?.Message ?? "Rejected");
                continue;
            }
            bundle["manifestJson"] = turn.ManifestJson;
            string? effective = CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(source, turn.LogicJsPatchMode, turn.LogicJs);
            if (effective is not null) bundle["logicJs"] = effective;
            if (turn.Locales is { HasAnyLocale: true } updated)
                bundle["locales"] = JsonNode.Parse(updated.SerializeToCanonicalJson());
            File.WriteAllText(Path.Combine(output, Path.GetFileName(file)), bundle.ToJsonString());
        }
    }

    // Free-form prompts only. Expected behavior and visual judgements stay out of the model input.
    [LiveOnly]
    public async Task EvaluateOpenStudio()
    {
        string root = Environment.GetEnvironmentVariable("DESKBOX_BENCH_OUTPUT") ?? "";
        if (!File.Exists(Path.Combine(root, "open.json"))) return;
        const string provider = "deepseek";
        bool quality = Environment.GetEnvironmentVariable("DESKBOX_BENCH_OPEN_QUALITY") == "1";
        int perTurn = quality ? StudioRequestBudget.DefaultLimit : 4;
        var bank = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "open.json")))!.AsObject();
        int turns = bank.Sum(p => p.Value!.AsArray().Count);
        if (turns is < 1 or > 16 || bank.Any(p => !System.Text.RegularExpressions.Regex.IsMatch(p.Key, "^[A-Z][0-9]{2}$")))
            throw new InvalidDataException("Expected at most 16 synthetic turns.");
        string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox", "data");
        using var credentials = new CustomWidgetAiCredentialStore(source);
        using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(root, "prefs.json"));
        var resolved = new DeskBoxAiService(credentials, prefs).ResolveEffectiveSettings(provider, thinkingOverride: AiThinkingMode.Disabled);
        if (!DeskBoxAiService.IsProviderConfigured(resolved.Preset, credentials.Get(provider)) ||
            provider != resolved.Preset.Id || resolved.UsesCustomEndpoint || !resolved.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected a configured built-in DeepSeek provider.");
        await Parallel.ForEachAsync(bank, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (entry, ct) =>
        {
            var prompts = entry.Value!.AsArray();
            var guard = new Guard(new Uri(resolved.Endpoint), prompts.Count * perTurn, quality ? 8192 : 4500);
            using var http = new HttpClient(guard) { Timeout = TimeSpan.FromSeconds(115) };
            using var settings = new CustomWidgetStudioPreferencesStore(Path.Combine(root, entry.Key + "-prefs.json"));
            using var keys = new CustomWidgetAiCredentialStore(source);
            var ai = new DeskBoxAiService(keys, settings, http);
            var workshop = new CustomWidgetAiGeneratorService(ai);
            WidgetPreviewBundle? prior = null;
            var history = new List<StudioChatMessage>();
            for (int i = 0; i < prompts.Count; i++)
            {
                string prompt = prompts[i]!.ToString();
                string id = entry.Key + "-" + (i + 1);
                var row = new JsonObject { ["id"] = id, ["prompt"] = prompt, ["model"] = resolved.Model };
                int start = guard.Sends;
                guard.MaxForCase = start + perTurn;
                ai.ResetTelemetry();
                var clock = Stopwatch.StartNew();
                try
                {
                    if (i > 0 && prior is null) { row["failure"] = "no_baseline"; continue; }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(165));
                    var turn = await workshop.RunStudioTurnAsync(provider, prompt, currentManifestJson: prior?.Manifest,
                        currentLogicJs: prior?.Logic, currentLocales: prior?.Locales, recentMessages: history,
                        turnIntent: StudioProcessTracePlanner.ResolveTurnIntent(prompt, prior is not null),
                        uiLanguage: "zh-CN", thinkingOverride: AiThinkingMode.Disabled,
                        requestBudget: new StudioRequestBudget(perTurn), cancellationToken: timeout.Token);
                    row["kind"] = turn.Kind;
                    if (!turn.Success && !string.IsNullOrWhiteSpace(turn.ManifestJson))
                        await File.WriteAllTextAsync(Path.Combine(root, id + ".rejected.json"), turn.ManifestJson, ct);
                    row["model"] = turn.EffectiveModel ?? resolved.Model;
                    row["reply"] = turn.Reply;
                    row["repaired"] = turn.WasAutoRepaired;
                    row["scriptPatch"] = turn.LogicJsPatchMode.ToString();
                    if (!turn.Success || turn.Kind != "edit" || string.IsNullOrWhiteSpace(turn.ManifestJson))
                    {
                        row["failure"] = !turn.Success ? "generation" : turn.Kind;
                        row["diagnostic"] = turn.ParseResult?.Diagnostics.FirstOrDefault(d => d.IsError)?.Message;
                        continue;
                    }
                    string? logic = CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(
                        prior?.Logic, turn.LogicJsPatchMode, turn.LogicJs);
                    prior = new WidgetPreviewBundle(turn.ManifestJson, logic, turn.Locales ?? prior?.Locales);
                    var bundle = new JsonObject { ["manifestJson"] = prior.Manifest };
                    if (!string.IsNullOrWhiteSpace(prior.Logic)) bundle["logicJs"] = prior.Logic;
                    if (prior.Locales is { HasAnyLocale: true } locales)
                        bundle["locales"] = JsonNode.Parse(locales.SerializeToCanonicalJson());
                    await File.WriteAllTextAsync(Path.Combine(root, id + ".bundle.json"), bundle.ToJsonString(), ct);
                    if (turn.ProposedChecks is { Count: > 0 } checks)
                        await File.WriteAllTextAsync(Path.Combine(root, id + ".checks.json"),
                            JsonSerializer.Serialize(checks.Select(step => step.Args)), ct);
                    history.Add(new StudioChatMessage { Id = id + "-u", Role = "user", Kind = "prompt", Text = prompt });
                    history.Add(new StudioChatMessage { Id = id + "-a", Role = "assistant", Kind = "edit", Text = turn.Reply ?? "" });
                }
                catch (Exception ex) { row["failure"] = ex.GetType().Name; }
                finally
                {
                    var usage = ai.GetTelemetrySnapshot();
                    row["elapsedMs"] = clock.ElapsedMilliseconds;
                    row["requests"] = guard.Sends - start;
                    row["trace"] = new JsonArray(guard.RequestTrace.Skip(start).Select(x => (JsonNode?)x).ToArray());
                    row["http"] = guard.Sends == start ? 0 : guard.LastStatus;
                    row["inputTokens"] = usage.TotalPromptTokens;
                    row["outputTokens"] = guard.Sends == start ? 0 : Math.Max(guard.CompletionTokens, usage.TotalCompletionTokens);
                    row["cachedTokens"] = usage.TotalCachedPromptTokens;
                    await File.WriteAllTextAsync(Path.Combine(root, id + ".result.json"), row.ToJsonString(), ct);
                }
            }
        });
    }
}
