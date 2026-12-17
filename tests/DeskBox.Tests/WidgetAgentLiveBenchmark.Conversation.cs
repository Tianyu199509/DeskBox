using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    // Opt-in only. Each line of the synthetic corpus is a conversation, never a user session.
    [LiveOnly]
    public async Task EvaluateConversation()
    {
        string root = Environment.GetEnvironmentVariable("DESKBOX_BENCH_OUTPUT") ?? "";
        string file = Path.Combine(root,"dialogue.json");
        if (!File.Exists(file)) return;
        if (!DeskBoxDataPathService.Current.IsDevelopmentRoot)
            throw new InvalidOperationException("Use a dedicated test data root.");
        var bank = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsArray();
        string provider = Environment.GetEnvironmentVariable("DESKBOX_BENCH_PROVIDER") ?? "deepseek";
        string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox","data");
        using var credentials = new CustomWidgetAiCredentialStore(source);
        // Copy only preferences to the isolated run. Never let the test write to the user's profile.
        string settingsFile=Path.Combine(source,CustomWidgetDataStore.SubdirectoryName,"studio-prefs.json");
        CustomWidgetStudioPreferencesStore Preferences(string fileName)
        {
            string path=Path.Combine(DeskBoxDataPathService.Current.DataDirectory,fileName);
            Directory.CreateDirectory(DeskBoxDataPathService.Current.DataDirectory);
            if (File.Exists(settingsFile)) File.Copy(settingsFile,path,true);
            return new CustomWidgetStudioPreferencesStore(path);
        }
        using var prefs = Preferences("preferences.json");
        var resolved = new CustomWidgetAiGeneratorService(new DeskBoxAiService(credentials,prefs)).ResolveEffectiveStudioInvocation(provider);
        if (resolved.Preset.Id != provider || !DeskBoxAiService.IsProviderConfigured(resolved.Preset, credentials.Get(provider)) ||
            resolved.UsesCustomEndpoint || !resolved.Endpoint.StartsWith("https://",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A configured built-in provider is required.");
        if (bank.Count > 30 || bank.Any(x => x!.AsArray().Count > 8)) throw new InvalidDataException();
        int[] stress = (Environment.GetEnvironmentVariable("DESKBOX_BENCH_INITIAL_LIMITS") ?? "")
            .Split(',',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.Parse(value,System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (stress.Length>4 || stress.Any(limit=>limit is <64 or >8192))
            throw new ArgumentException("Expected up to four explicit stress limits of 64 to 8192.");
        await Parallel.ForEachAsync(Enumerable.Range(0,bank.Count),new ParallelOptions {MaxDegreeOfParallelism=1},async (index,ct) =>
        {
            var turns = bank[index]!.AsArray();
            using var keys = new CustomWidgetAiCredentialStore(source);
            using var settings = Preferences($"{index}-prefs.json");
            var guard = new Guard(new Uri(resolved.Endpoint),turns.Count * StudioRequestBudget.Maximum) {InitialLimits=stress};
            using var http = new HttpClient(guard) { Timeout=Timeout.InfiniteTimeSpan };
            var ai = new DeskBoxAiService(keys,settings,http);
            var workshop = new CustomWidgetAiGeneratorService(ai);
            var history = new List<StudioChatMessage>();
            WidgetPreviewBundle? prior = null;
            foreach (var line in turns)
            {
                string prompt = line!.GetValue<string>();
                string id = $"c{index:00}-{history.Count / 2 + 1}";
                var initial = StudioProcessTracePlanner.ResolveTurnIntent(prompt,prior is not null,
                    followingProposal:history.LastOrDefault()?.Kind=="proposal",
                    followingDiscussion:StudioConversation.Discussing(history));
                var sent = guard.Sends;
                guard.MaxForCase = sent + StudioRequestBudget.Maximum;
                var before = ai.GetTelemetrySnapshot();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var row = new JsonObject { ["id"]=id, ["request"]=prompt, ["initial"]=initial.ToString(),["profile"]=stress.Length==0?"production":"limited" };
                try
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromMinutes(12));
                    var thinking = StudioAiTurnOrchestrator.ResolveAdaptiveStudioThinkingOverride(
                        resolved, keys.Get(provider)?.FetchedModels, prompt, prior is not null, null, [], recentMessages:history);
                    var turn=await workshop.RunStudioTurnAsync(provider,prompt,prior?.Manifest,currentLogicJs:prior?.Logic,
                        currentLocales:prior?.Locales,recentMessages:history,turnIntent:initial,
                        onIntent:choice=>row["intent"]=choice.ToString(),uiLanguage:"zh-CN",
                        thinkingOverride:thinking,allowSampleData:prior is null,cancellationToken:deadline.Token);
                    row["success"]=turn.Success;
                    row["kind"]=turn.Kind;
                    row["model"]=turn.EffectiveModel;
                    row["options"]=turn.ClarifyQuestions?.Sum(q=>q.Options.Count) ?? 0;
                    row["reply"]=turn.Reply;
                    row["hasManifest"]=!string.IsNullOrWhiteSpace(turn.ManifestJson);
                    row["errors"]=new JsonArray((turn.ParseResult?.Diagnostics ?? [])
                        .Where(d=>d.IsError).Select(d=>(JsonNode?)d.Code).ToArray());
                    row["residualBlocking"]=turn.GetResidualBlockingCount();
                    row["behavior"]=turn.Verification?.Reason;
                    row["actions"]=turn.Verification?.Actions;
                    row["effects"]=turn.Verification?.Effects;
                    row["incomplete"]=turn.IncompleteOutput;
                    row["verified"]=turn.Verification?.Behavior;
                    row["simulated"]=turn.Verification?.Simulated;
                    if (turn.Success && turn.Kind=="edit" && !string.IsNullOrWhiteSpace(turn.ManifestJson))
                    {
                        var script=CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(prior?.Logic,turn.LogicJsPatchMode,turn.LogicJs);
                        prior=new WidgetPreviewBundle(turn.ManifestJson,script,turn.Locales);
                        row["manifest"]=JsonNode.Parse(turn.ManifestJson);
                        row["script"]=script;
                        row["sample"]=turn.SampleDataJson;
                        if (turn.Locales is {} locales)
                            row["locales"]=JsonNode.Parse(locales.SerializeToCanonicalJson());
                    }
                    history.Add(new(){Id=id+"u",Role="user",Kind="prompt",Text=prompt});
                    history.Add(new(){Id=id+"a",Role="assistant",Kind=turn.Kind,Text=turn.Reply??"",ClarifyQuestions=turn.ClarifyQuestions??[]});
                    if (!turn.Success)
                    {
                        row["failure"]="no_accepted_result";
                        // Keep synthetic drafts only in the isolated run directory, separate from accepted outputs.
                        if (turn.IncompleteOutput && !string.IsNullOrWhiteSpace(turn.ManifestJson))
                        {
                            var draft = new JsonObject {["manifest"]=turn.ManifestJson,["logic"]=turn.LogicJs};
                            await File.WriteAllTextAsync(Path.Combine(root,id+".draft.json"),draft.ToJsonString(),ct);
                        }
                    }
                }
                catch(Exception error) { row["error"]=error.GetType().Name; break; }
                finally
                {
                    var after = ai.GetTelemetrySnapshot();
                    row["elapsedMs"]=clock.ElapsedMilliseconds;
                    row["promptTokens"]=after.TotalPromptTokens-before.TotalPromptTokens;
                    row["outputTokens"]=after.TotalCompletionTokens-before.TotalCompletionTokens;
                    row["wire"]=new JsonArray(guard.Parameters.Skip(sent).Select(p=>(JsonNode?)p.DeepClone()).ToArray());
                    row["requests"]=guard.Sends-sent;
                    row["http"]=guard.LastStatus;
                    await File.WriteAllTextAsync(Path.Combine(root,id+".result.json"),row.ToJsonString(),ct);
                }
            }
        });
        for (int i=0; i<bank.Count; i++)
        for (int j=1; j<=bank[i]!.AsArray().Count; j++)
        {
            var result=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root,$"c{i:00}-{j}.result.json")))!;
            Assert.True(result["success"]?.GetValue<bool>()==true,$"Conversation {i} turn {j} did not complete.");
            if (result["kind"]?.ToString() is "answer" or "proposal")
                Assert.False(result["hasManifest"]!.GetValue<bool>());
        }
    }
}
