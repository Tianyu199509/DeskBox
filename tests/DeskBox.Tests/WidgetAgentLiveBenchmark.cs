using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>Manual live benchmark. No model or desktop access in ordinary CI.</summary>
public sealed partial class WidgetAgentLiveBenchmark
{
    private sealed class LiveOnlyAttribute : FactAttribute
    {
        public LiveOnlyAttribute()
        {
            if (Environment.GetEnvironmentVariable("DESKBOX_RUN_MODEL_BENCHMARK") != "live")
                Skip = "Run scripts/benchmark-widget-agent.ps1 explicitly to use a configured model.";
        }
    }

    // The model never chooses an endpoint, a desktop target, a file, or what a case asserts.
    private sealed class Guard(Uri endpoint, int limit, int? outputLimit=null) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        // Explicit stress runs can constrain just the opening replies and then observe recovery.
        public int[] InitialLimits { get; init; } = [];
        public int Sends { get; private set; }
        public int LastStatus { get; private set; }
        public int MaxForCase { get; set; }
        public string? Finish { get; private set; }
        public string? ResponseModel { get; private set; }
        public int CompletionTokens { get; private set; }
        // Transport diagnostics for manual evaluation. Never log the messages or credentials.
        internal List<string> RequestTrace { get; } = [];
        internal List<JsonObject> Parameters { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri != endpoint ||
                Sends >= Math.Min(limit, MaxForCase) || request.Content is null)
                throw new InvalidOperationException("Request outside benchmark budget or origin.");
            var payload = JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!.AsObject();
            // The default path observes the real request without reserializing or overriding any
            // parameter. A cap is only for explicitly constrained legacy/stress scenarios.
            int? limitForRequest = Sends < InitialLimits.Length ? InitialLimits[Sends] : outputLimit;
            if (limitForRequest is int cap)
            {
                payload[payload.ContainsKey("max_completion_tokens") ? "max_completion_tokens" : "max_tokens"] = cap;
                request.Content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            }
            Parameters.Add(new JsonObject
            {
                ["limit"]=(payload["max_completion_tokens"]??payload["max_tokens"])?.DeepClone(),
                ["model"]=payload["model"]?.DeepClone(), ["thinking"]=(payload["thinking"] as JsonObject)?["type"]?.DeepClone(),
                ["stream"]=payload["stream"]?.DeepClone(), ["constrained"]=limitForRequest.HasValue
            });
            Finish = ResponseModel = null;
            CompletionTokens = 0;
            Sends++;
            if (payload["messages"] is JsonArray messages)
            {
                var last = messages.LastOrDefault();
                string previous = string.Join(",", messages.OfType<JsonObject>()
                    .Where(m => m["role"]?.ToString() == "assistant" && m["tool_calls"] is JsonArray)
                    .SelectMany(m => m["tool_calls"]!.AsArray()).Select(call => call?["function"]?["name"]?.ToString()));
                RequestTrace.Add($"{messages.Count} messages, {messages.FirstOrDefault()?["content"]?.ToString().Length} system chars, {last?["role"]} {last?["content"]?.ToString().Length} chars, calls {previous}");
            }
            var response = await base.SendAsync(request,ct);
            LastStatus = (int)response.StatusCode;
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var json = doc.RootElement;
                if (json.TryGetProperty("model",out var model)) ResponseModel = model.GetString();
                if (json.TryGetProperty("choices",out var choices) && choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("finish_reason", out var reason)) Finish = reason.GetString();
                if (json.TryGetProperty("usage",out var usage) && usage.TryGetProperty("completion_tokens",out var count))
                    CompletionTokens = count.GetInt32();
            }
            return response;
        }
    }

    private sealed record Case(string Id, string Prompt, string Actions, string Query, string? Previous = null);
    private static readonly Case[] Cases =
    [
        new("read", "直接创建名为每日阅读的桌面格子，宽280高300。最突出今天已读页数，显示目标20页，提供一个主按钮再读一页，点击后加1。状态 pages 初始为0，按钮ID为add。", """[{"op":"click","id":"add"},{"op":"assert","state":"pages","value":1},{"op":"reload"},{"op":"assert","state":"pages","value":1}]""","Button"),
        new("timer", "直接创建宽360高320的专注状态格子。突出状态标题，提供解释性小字和切换按钮。状态 running 初始为 false，按钮ID为start，点击后切换状态。主标题ID为status，必须显示专注中或已暂停。", """[{"op":"click","id":"start"},{"op":"assert","id":"status","text":"专注中"},{"op":"click","id":"start"},{"op":"assert","id":"status","text":"已暂停"}]""","Text"),
        new("responsive", "直接创建宽480高300的项目概览格子。展示已完成12项、待处理5项，分别用 ID 为 doneCard 和 pendingCard 的两个 Card 展示，宽版左右并排，缩到280时上下排列，保持所有信息可读。", """[{"op":"assert","id":"doneCard","visible":true},{"op":"assert","id":"pendingCard","visible":true}]""","Grid"),
        new("repair", "只修复标题太长导致右侧按钮被裁切的问题。宽480时仍横排，宽280时上下排列，保留节点ID、初始值、按钮行为和尺寸。直接修改。", """[{"op":"assert","state":"count","value":7},{"op":"click","id":"add"},{"op":"assert","state":"count","value":8}]""","Stack",
            """{"schemaVersion":1,"name":"计数器","id":"custom.counter","defaultSize":{"width":480,"height":300},"state":{"count":"7"},"root":"body","elements":{"body":{"type":"Stack","children":["row","count"]},"row":{"type":"Stack","orientation":"horizontal","children":["title","add"]},"title":{"type":"Text","text":"今天已经完成的阅读任务","width":196},"add":{"type":"Button","width":108,"text":"再完成一次","onClick":{"type":"state.increment","key":"count","value":"1"}},"count":{"type":"Text","text":"${state.count}"}}}""")
    ];

    private static readonly Case[] DesignCases =
    [
        new("style","直接创建名为喝水记录的格子，宽280高300。使用原生设计系统，紧凑密度、紫色强调色、柔和圆角，减少动效。突出今天喝水杯数，按钮ID为drink，每点一次状态 cups 从 0 加 1。主操作只用一个强调按钮。", """[{"op":"click","id":"drink"},{"op":"assert","state":"cups","value":1}]""","design"),
        new("edit","只美化以下格子。保持尺寸、元素ID、数据与操作不变。通过设计系统使用绿色强调色、宽松间距和直角，突出 score 的当前值，只有加分使用强调按钮。", """[{"op":"assert","state":"score","value":5},{"op":"click","id":"increase"},{"op":"assert","state":"score","value":6},{"op":"click","id":"reset"},{"op":"assert","state":"score","value":0}]""","design",
            """{"schemaVersion":1,"name":"积分","id":"custom.score","defaultSize":{"width":280,"height":300},"state":{"score":5},"root":"main","elements":{"main":{"type":"Stack","children":["score","increase","reset"]},"score":{"type":"Text","text":"${state.score}"},"increase":{"type":"Button","text":"加分","onClick":{"type":"state.increment","key":"score","value":1}},"reset":{"type":"Button","text":"清空","onClick":{"type":"state.set","key":"score","value":0}}}}""")
    ];

    [LiveOnly]
    public async Task EvaluateFixedTasks()
    {
        string root = Environment.GetEnvironmentVariable("DESKBOX_BENCH_OUTPUT") ?? "";
        Assert.True(Directory.Exists(root) && File.Exists(Path.Combine(root, "run.json")));
        using var options = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root,"run.json")));
        var config = options.RootElement;
        string provider = config.GetProperty("provider").GetString()!;
        int repeats = Math.Clamp(config.GetProperty("repeats").GetInt32(), 1, 3);
        int limit = Math.Clamp(config.GetProperty("limit").GetInt32(), 1, 48);
        string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DeskBox","data");
        using var credentials = new CustomWidgetAiCredentialStore(source);
        using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(root,"prefs.json"));
        var local = new DeskBoxAiService(credentials, prefs);
        var resolved = local.ResolveEffectiveSettings(provider, thinkingOverride: AiThinkingMode.Disabled);
        if (!DeskBoxAiService.IsProviderConfigured(resolved.Preset, credentials.Get(provider)) ||
            provider != resolved.Preset.Id || resolved.UsesCustomEndpoint || !new Uri(resolved.Endpoint).IsAbsoluteUri ||
            !resolved.Endpoint.StartsWith("https://",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configure a built-in provider in DeskBox before running the live benchmark.");
        if (config.TryGetProperty("workshopExamples", out var examples) && examples.GetBoolean())
        {
            // No desktop host, prior chat, reference images or customer manifests are used here.
            var guard = new Guard(new Uri(resolved.Endpoint), limit, 5000);
            using var testClient = new HttpClient(guard) { Timeout = TimeSpan.FromSeconds(90) };
            var testService = new DeskBoxAiService(credentials, prefs, testClient);
            var workshop = new CustomWidgetAiGeneratorService(testService);
            var samples = JsonNode.Parse(File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Strings/zh-CN.json")))!;
            var results = new JsonArray();
            string[] names = ["Read", "Drink", "Week", "Expense", "Note"];
            for (int index = 0; index < names.Length; index++)
            {
                int budget = Math.Min(7, limit - guard.Sends - (names.Length - index - 1));
                if (budget < 1) break;
                int start = guard.Sends;
                guard.MaxForCase = start + budget;
                string name = names[index];
                string request = samples["CustomWidget.Workshop.Simple." + name + "Idea"]!.GetValue<string>();
                var item = new JsonObject { ["sample"] = name, ["model"] = resolved.Model };
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    var intent = DeskBox.Services.Studio.StudioProcessTracePlanner.ResolveTurnIntent(
                        request, hasExistingManifest:false, isFromInspirationOrTemplate:true);
                    var turn = await workshop.RunStudioTurnAsync(provider, request, uiLanguage:"zh-CN",
                        turnIntent:intent, thinkingOverride:AiThinkingMode.Disabled,
                        requestBudget:new StudioRequestBudget(budget), cancellationToken:timeout.Token);
                    item["kind"] = turn.Kind;
                    item["ok"] = turn.Success;
                    item["repaired"] = turn.WasAutoRepaired;
                    item["hasScript"] = !string.IsNullOrWhiteSpace(turn.LogicJs);
                    if (!string.IsNullOrWhiteSpace(turn.ManifestJson))
                    {
                        var compiled = CustomWidgetCompilerPipeline.Compile(turn.ManifestJson, turn.LogicJs, turn.Locales, runOnInitDryRun:false);
                        item["compiled"] = !compiled.HasHardErrors;
                        await File.WriteAllTextAsync(Path.Combine(root, name + ".json"), turn.ManifestJson);
                        if (turn.Locales is not null)
                            await File.WriteAllTextAsync(Path.Combine(root, name + ".locales.json"), turn.Locales.SerializeToCanonicalJson());
                        if (!string.IsNullOrWhiteSpace(turn.LogicJs))
                            await File.WriteAllTextAsync(Path.Combine(root, name + ".js"), turn.LogicJs);
                    }
                }
                catch (Exception ex) { item["failure"] = ex.GetType().Name; }
                item["requests"] = guard.Sends - start;
                item["http"] = guard.LastStatus;
                results.Add((JsonNode)item);
                await File.WriteAllTextAsync(Path.Combine(root, "examples.json"), results.ToJsonString());
            }
            Assert.True(guard.Sends <= limit);
            return;
        }
        if(config.TryGetProperty("field50",out var field50) && field50.GetBoolean())
        {
            await FieldAsync(root,provider,source,resolved.Endpoint,resolved.Model,config);
            return;
        }
        bool interaction=config.TryGetProperty("interaction",out var mode) && mode.GetBoolean();
        var handler = new Guard(new Uri(resolved.Endpoint),limit,interaction?6144:2400);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        var ai = new DeskBoxAiService(credentials, prefs, client);
        var generator = new CustomWidgetAiGeneratorService(ai);
        if(interaction)
        {
            await InteractionAsync(root,provider,Math.Min(limit,8),handler,ai,generator,config.TryGetProperty("mcpOnly",out var only) && only.GetBoolean());
            return;
        }
        if (config.TryGetProperty("natural",out var natural) && natural.GetBoolean())
        {
            await NaturalAsync(root,provider,limit,handler,ai,generator,
                config.TryGetProperty("single", out var selectedTask) ? selectedTask.GetString() : null);
            return;
        }
        if (config.TryGetProperty("complex",out var complex) && complex.GetBoolean())
        {
            await ComplexAsync(root,provider,limit,handler,ai,generator);
            return;
        }
        var output = new List<object>();
        string file = Path.Combine(root,"generation.json");
        bool designCases = config.TryGetProperty("includeDesign", out var flag) && flag.GetBoolean();
        string? single = config.TryGetProperty("single", out var singleName) ? singleName.GetString() : null;
        foreach (int round in Enumerable.Range(1,repeats))
        foreach (var task in designCases ? Cases.Concat(DesignCases) : Cases)
        foreach (string route in new[] { "mcp", "studio" })
        {
            if (!string.IsNullOrEmpty(single) && single != task.Id + "-" + route) continue;
            if (handler.Sends >= limit) return;
            int start = handler.Sends;
            handler.MaxForCase = start + 2;
            string? json = null;
            string? kind = null;
            string? localeJson = null;
            string? failure = null;
            string model = resolved.Model;
            bool autoRepaired = false;
            ai.ResetTelemetry();
            var clock = Stopwatch.StartNew();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            try
            {
                const string constraint = "仅用声明式本地组件和 state，不需要外部数据、文件、脚本、图片和权限。不得修改要求的 ID 或状态名。";
                if (route == "studio")
                {
                    var turn = await generator.RunStudioTurnAsync(provider, task.Prompt + constraint,
                        currentManifestJson:task.Previous, uiLanguage:"zh-CN", turnIntent:StudioTurnIntent.Edit,
                        thinkingOverride:AiThinkingMode.Disabled, requestBudget:new StudioRequestBudget(2),
                        cancellationToken:timeout.Token);
                    kind = turn.Kind;
                    model = turn.EffectiveModel ?? model;
                    autoRepaired = turn.WasAutoRepaired;
                    if (turn.Success && turn.Kind == "edit" && string.IsNullOrWhiteSpace(turn.LogicJs))
                    {
                        json = turn.ManifestJson;
                        localeJson = turn.Locales?.SerializeToCanonicalJson();
                    }
                    else failure = turn.Success ? "no_declarative_edit" : "generation_failed";
                }
                else
                {
                    // Use only public module contracts, never live context, absolute paths or user content.
                    string guide = await ReadTool("deskbox_get_widget_spec", "{}");
                    int offset = guide.IndexOf("Use schemaVersion", StringComparison.Ordinal);
                    if (offset < 0) throw new InvalidOperationException("Missing public contract.");
                    string capability = await ReadTool("deskbox_get_capability_spec",JsonSerializer.Serialize(new { query=task.Query }));
                    var reply = await AiChatTransportClient.SendSingleNonStreamingCompletionAsync(ai,resolved,
                        "Create DeskBox widgets. Return just one complete manifest JSON object with schemaVersion 1, id, name, defaultSize, root and flat elements. No Markdown. Element children must be arrays of IDs.\n"+guide[offset..]+"\n"+capability,
                        task.Prompt + constraint + (task.Previous is null ? "" : "\n原清单 " + task.Previous),true,false,timeout.Token,timeout.Token,2400);
                    if (reply.Success)
                    {
                        kind = "edit";
                        json = reply.Content.Trim();
                        if (json.StartsWith("```", StringComparison.Ordinal) && json.EndsWith("```",StringComparison.Ordinal))
                            json = json[(json.IndexOf('\n')+1)..^3].Trim();
                    }
                    else failure = "provider_error";
                }
            }
            catch (Exception ex) { failure = ex is OperationCanceledException ? "timeout" : ex.GetType().Name; }
            var usage = ai.GetTelemetrySnapshot();
            string? resultName = null;
            bool compiled = false;
            bool designMatches = true;
            string[] errors = [];
            if (!string.IsNullOrWhiteSpace(json))
            {
                await File.WriteAllTextAsync(Path.Combine(root,$"{round}-{task.Id}-{route}.candidate.txt"),json);
                try
                {
                    var locales = string.IsNullOrEmpty(localeJson) ? null : CustomWidgetLocaleCatalog.ParseCatalogJson(localeJson);
                    var report = CustomWidgetCompilerPipeline.Compile(json, locales:locales,runOnInitDryRun:false);
                    compiled = !report.HasHardErrors && report.Manifest is { Script:null,Sources.Count:0 } &&
                        report.Manifest.EnumerateAllNodes().All(n => n.Type is not ("MediaPlayer" or "Image" or "RecycleBin"));
                    errors = report.HardDiagnostics.Select(d=>d.Code ?? "schema").Distinct().Take(8).ToArray();
                    if (compiled)
                    {
                        var design = report.Manifest!.Design;
                        var controls = report.Manifest.EnumerateAllNodes().ToArray();
                        designMatches = task.Id switch
                        {
                            "style" => design is { Density: "compact", Accent: "violet", Corners: "soft", Motion: "reduced" } &&
                                controls.Count(n => n.Type == "Button" && n.Variant == "accent") == 1,
                            "edit" => design is { Density: "comfortable", Accent: "emerald", Corners: "square" } &&
                                controls.Any(n => n.Id == "increase" && n.Variant == "accent") &&
                                controls.Any(n => n.Id == "reset" && n.Variant != "accent") &&
                                controls.Any(n => n.Id == "score" && n.Style is "metric" or "hero" or "title") &&
                                report.Manifest.DefaultSize is { Width:280, Height:300 },
                            _ => true
                        };
                        resultName = $"{round}-{task.Id}-{route}.json";
                        await File.WriteAllTextAsync(Path.Combine(root,resultName), JsonSerializer.Serialize(new
                            {manifestJson=json, locales=localeJson,steps=JsonNode.Parse(task.Actions)}));
                    }
                    else failure = "invalid_or_out_of_scope";
                }
                catch (Exception ex) { failure = "compile_" + ex.GetType().Name; }
            }
            output.Add(new {task=task.Id,route,round,provider,model,kind,autoRepaired,compiled,designMatches,errors,failure,
                requests=handler.Sends-start,status=handler.LastStatus,elapsedMs=clock.ElapsedMilliseconds,
                handler.ResponseModel,handler.Finish,input=usage.TotalPromptTokens,completion=Math.Max(handler.CompletionTokens,usage.TotalCompletionTokens),cached=usage.TotalCachedPromptTokens,resultName});
            await File.WriteAllTextAsync(file,JsonSerializer.Serialize(output,new JsonSerializerOptions { WriteIndented=true }));
            if (handler.LastStatus is 401 or 402 or 403 or 404 or 429 || handler.LastStatus == 0) return;
        }
    }

    private static async Task<string> ReadTool(string name, string args)
    {
        string rpc = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\""+name+"\",\"arguments\":"+args+"}}";
        using var doc = JsonDocument.Parse((await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc,"unused-benchmark-pipe"))!);
        return doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }
}
