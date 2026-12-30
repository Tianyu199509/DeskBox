using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using DeskBox.Helpers;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class AiSetupTests : IDisposable
{
    internal sealed class ModelHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    internal static HttpResponseMessage Reply(string body = """{"choices":[{"message":{"content":"ready"}}]}""",
        HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-AiSetup-");
    private readonly CustomWidgetAiCredentialStore _store;
    private readonly CustomWidgetStudioPreferencesStore _prefs;

    public AiSetupTests()
    {
        _store = new(_root.FullName, watchExternalChanges: false);
        _prefs = new(Path.Combine(_root.FullName, "preferences.json"));
        _store.Upsert(new("deepseek", "original", CustomModel: "kept", Region: "cn"));
        _prefs.SetPreferredAiProviderId("deepseek");
    }

    [Theory]
    [InlineData("ollama")]
    [InlineData("lmstudio")]
    [InlineData("studio-custom")]
    public async Task RealLocalRefusal_GivesRecoveryWithoutReplacingActiveService(string id)
    {
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        string url = $"http://{unavailable.LocalEndPoint}/v1";
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var draft = new AiProviderCredentialEntry(id, id == "studio-custom" ? "test" : "", CustomEndpoint: url);
        var result = await ai.TestAndSaveProviderAsync(draft, () => true, default);
        Assert.False(result.Success);
        if (id == DeskBoxAiService.CustomProviderId)
            Assert.Equal(AiServiceFeedback.Text("Local"), result.ErrorMessage);
        else
            Assert.Contains(DeskBoxAiService.FindProviderPreset(id).DisplayName, result.ErrorMessage);
        Assert.True(AiServiceFeedback.IsGuidance(result.ErrorMessage!));
        Assert.DoesNotContain("127.0.0.1", result.ErrorMessage);
        Assert.Null(_store.Get(id));
        Assert.Equal("deepseek", ai.ResolveActiveProviderId());
        Assert.Equal("deepseek", _prefs.PreferredAiProviderId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("<html>gateway sign-in</html>")]
    [InlineData("""{"choices":[{"message":{"content":""}}]}""")]
    [InlineData("""{"error":{"message":"invalid api key secret-text"}}""")]
    [InlineData("data: [DONE]\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: {\"error\":{\"message\":\"bad secret-text\"}}\n\n")]
    public async Task EmptyOrMalformedSuccessCannotOverwriteCredentials(string body)
    {
        using var client = new HttpClient(new ModelHandler((_, _) => Task.FromResult(Reply(body))));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var saved = _store.Get("deepseek")!;
        var draft = saved with { ApiKey = "replacement", CustomEndpoint = "https://relay.invalid/v1", CustomModel = "new" };
        var result = await ai.TestAndSaveProviderAsync(draft, () => true, default);
        Assert.False(result.Success);
        Assert.DoesNotContain("secret-text", result.ErrorMessage);
        Assert.Equal(saved, _store.Get("deepseek"));
    }

    [Fact]
    public void TokenLimitChecksTheSentTopLevelFieldOnly()
    {
        Assert.False(AiTokenLimitNegotiation.HasTokenLimitField("""{"messages":[{"max_tokens":8}]}"""u8, false));
        Assert.False(AiTokenLimitNegotiation.HasTokenLimitField("""{"max_tokens":42}"""u8, true));
        Assert.True(AiTokenLimitNegotiation.HasTokenLimitField("""{"stream":true,"max_completion_tokens":42}"""u8, true));
    }

    [Fact]
    public async Task ProbeLearnsTokenFieldForExactRouteAndKeepsItsLimit()
    {
        var bodies = new List<string>();
        using var client = new HttpClient(new ModelHandler(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return bodies.Count == 1
                ? Reply("""{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead."}}""", HttpStatusCode.BadRequest)
                : Reply();
        }));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("openai", modelOverride: "gpt-5-chat-latest", apiKeyOverride: "test");
        Assert.True((await ai.TestConnectionAsync("openai", modelOverride: route.Model, apiKeyOverride: "test")).Success);
        Assert.Equal(2, bodies.Count);
        Assert.Contains("\"max_tokens\":16", bodies[0]);
        Assert.Equal(bodies[0].Replace("\"max_tokens\":", "\"max_completion_tokens\":"), bodies[1]);
        Assert.True((await AiChatTransportClient.SendMicroTaskStreamingCompletionAsync(
            ai, route, null, "max_tokens", false, 1024)).Success);
        Assert.Equal(3, bodies.Count);
        Assert.Contains("\"max_completion_tokens\":1024", bodies[2]);
        Assert.Contains("\"content\":\"max_tokens\"", bodies[2]);
        Assert.False(ai.UsesCompletionTokenLimit(route with { Model = "another-alias" }));
        Assert.False(ai.UsesCompletionTokenLimit(route with { Endpoint = "https://other.invalid/v1" }));
        ai.ClearRouteFallbacks();
        Assert.False(ai.UsesCompletionTokenLimit(route));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task StudioNegotiatesReverseDirectionWithinExistingRequestBudget(int allowance, bool succeeds)
    {
        var bodies = new List<string>();
        using var client = new HttpClient(new ModelHandler(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return bodies.Count == 1
                ? Reply("""{"error":{"param":"max_completion_tokens","code":"unsupported_parameter"}}""", HttpStatusCode.UnprocessableEntity)
                : Reply();
        }));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("openai", modelOverride: "gpt-5", apiKeyOverride: "test");
        var result = await AiChatTransportClient.SendStudioStreamingRoundAsync(
            ai, route, "system", "system", "hello", [], true, false, Stopwatch.StartNew(), null, default,
            requestBudget: new StudioRequestBudget(allowance));
        Assert.Equal(succeeds, result.Success);
        Assert.Equal(allowance, bodies.Count);
        Assert.Contains("\"max_completion_tokens\":", bodies[0]);
        if (succeeds) Assert.Equal(bodies[0].Replace("\"max_completion_tokens\":", "\"max_tokens\":"), bodies[1]);
        Assert.Equal(!succeeds, ai.UsesCompletionTokenLimit(route));
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("structured")]
    [InlineData("studio")]
    [InlineData("translation")]
    public async Task BothTokenFieldsRejected_StopsGenericRetriesAndDoesNotLearn(string path)
    {
        var sent = new List<string>();
        using var client = new HttpClient(new ModelHandler(async (request, ct) =>
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            string field = body.Contains("\"max_completion_tokens\":", StringComparison.Ordinal)
                ? "max_completion_tokens" : "max_tokens";
            sent.Add(field);
            return Reply($"Unsupported parameter: '{field}'", HttpStatusCode.BadRequest);
        }));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("deepseek");
        using var gate = new SemaphoreSlim(1, 1);
        var plan = new CustomWidgetLocaleTaskPlan("fr-FR", "Français", "French",
            CustomWidgetLocaleSyncStatus.PendingFull, 1, ["title"], [], ["title"], new Dictionary<string, string>());
        bool success = path switch
        {
            "probe" => (await ai.TestConnectionAsync("deepseek")).Success,
            "structured" => (await ai.CompleteJsonAsync("hello")).Success,
            "studio" => (await AiChatTransportClient.SendStudioStreamingRoundAsync(ai, route,
                "system", "system", "hello", [], false, false, Stopwatch.StartNew(), null, default)).Success,
            "translation" => (await new WidgetAiI18nTranslationService(ai).SendLocaleDeltaWithRetryAsync(
                route, null, "system", "hello", plan, ["title"], 0, gate, () => false, () => { }, null, default)).Success,
            _ => throw new ArgumentException(nameof(path))
        };
        Assert.False(success);
        Assert.Equal(["max_tokens", "max_completion_tokens"], sent);
        Assert.False(ai.UsesCompletionTokenLimit(route));
    }

    [Fact]
    public async Task IndependentParameterRejection_PreservesNegotiatedFieldAcrossFallback()
    {
        var bodies = new List<string>();
        using var client = new HttpClient(new ModelHandler(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return bodies.Count switch
            {
                1 => Reply("Unsupported parameter: 'max_tokens'", HttpStatusCode.BadRequest),
                2 => Reply("Unsupported parameter: 'temperature'", HttpStatusCode.UnprocessableEntity),
                _ => Reply()
            };
        }));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("openai", modelOverride: "gpt-4.1-mini", apiKeyOverride: "test");
        Assert.True((await ai.TestConnectionAsync("openai", modelOverride: route.Model, apiKeyOverride: "test")).Success);
        Assert.Equal(3, bodies.Count);
        Assert.Contains("\"max_tokens\":", bodies[0]);
        Assert.Contains("\"temperature\":", bodies[1]);
        Assert.DoesNotContain("\"temperature\":", bodies[2]);
        Assert.All(bodies.Skip(1), body => Assert.Contains("\"max_completion_tokens\":", body));
        Assert.True(ai.UsesCompletionTokenLimit(route));
    }

    [Theory]
    [InlineData(false, "Please use max_completion_tokens instead of max_tokens.")]
    [InlineData(true, "Use 'max_tokens' instead of 'max_completion_tokens'.")]
    public void TokenFieldAdviceCanNameTheReplacementFirst(bool usedCompletion, string message)
    {
        Assert.True(AiTokenLimitNegotiation.RejectsTokenLimitField(HttpStatusCode.BadRequest, message, usedCompletion));
        Assert.False(AiTokenLimitNegotiation.RejectsTokenLimitField(HttpStatusCode.BadRequest, message, !usedCompletion));
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("studio")]
    [InlineData("stream")]
    public async Task AFailedReplyWithOkStatusCannotTeachTheAlternateLimit(string path)
    {
        var attempts = 0;
        using var client = new HttpClient(new ModelHandler((_, _) =>
            Task.FromResult(++attempts == 1
                ? Reply("Use max_completion_tokens instead of max_tokens.", HttpStatusCode.BadRequest)
                : Reply("""{"error":{"message":"No model available"}}"""))));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("deepseek");
        bool success = path switch
        {
            "probe" => (await ai.TestConnectionAsync("deepseek")).Success,
            "studio" => (await AiChatTransportClient.SendStudioStreamingRoundAsync(ai, route,
                "system", "system", "hello", [], false, false, Stopwatch.StartNew(), null, default)).Success,
            _ => (await AiChatTransportClient.SendMicroTaskStreamingCompletionAsync(
                ai, route, null, "hello", false, 1024)).Success
        };
        Assert.False(success);
        Assert.Equal(2, attempts);
        Assert.False(ai.UsesCompletionTokenLimit(route));
    }

    [Theory]
    [InlineData(400, "max_tokens must be <= 8192")]
    [InlineData(400, "The value for 'max_tokens' is not supported")]
    [InlineData(400, "Unsupported parameter: temperature, max_tokens must be <= 8192")]
    [InlineData(400, "maximum context length exceeded: max_tokens")]
    [InlineData(429, "Unsupported parameter max_tokens")]
    [InlineData(422, "Unsupported parameter max_completion_tokens. Use max_tokens instead.")]
    [InlineData(400, "{\"error\":{\"param\":\"temperature\",\"message\":\"unsupported parameter max_tokens\"}}")]
    public void TokenFieldNegotiationIgnoresUnrelatedFailures(int status, string body) =>
        Assert.False(AiTokenLimitNegotiation.RejectsTokenLimitField((HttpStatusCode)status, body, false));

    [Fact]
    public async Task CandidateIsNotActiveUntilExactEndpointAndModelReplyAndSurvivesReload()
    {
        var draft = new AiProviderCredentialEntry("lmstudio", "", CustomModel: "catalog-x",
            CustomEndpoint: "http://localhost:2222/v1", FetchedModels: ["catalog-x"],
            ContextWindowMode: "32k", UserEnabledVisionModels: ["catalog-x"]);
        bool matched = false;
        using var client = new HttpClient(new ModelHandler(async (request, ct) =>
        {
            matched = request.RequestUri?.AbsoluteUri == "http://localhost:2222/v1/chat/completions" &&
                request.Headers.Authorization is null &&
                (await request.Content!.ReadAsStringAsync(ct)).Contains("catalog-x") &&
                _store.Get("lmstudio") is null && _prefs.PreferredAiProviderId == "deepseek";
            return Reply("""{"choices":[{"message":{"content":"好"}}]}""");
        }));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var result = await ai.TestAndSaveProviderAsync(draft, () => true, default);
        Assert.True(matched);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("lmstudio", ai.ResolveActiveProviderId());
        using var reloaded = new CustomWidgetAiCredentialStore(_root.FullName, watchExternalChanges: false);
        var entry = reloaded.Get("lmstudio")!;
        Assert.True(entry.Enabled);
        Assert.Equal("catalog-x", entry.CustomModel);
        Assert.Equal("32k", entry.ContextWindowMode);
        Assert.Equal(["catalog-x"], entry.UserEnabledVisionModels);
        Assert.Equal("original", reloaded.Get("deepseek")!.ApiKey);
    }

    [Fact]
    public async Task DraftEditsAndLateRepliesCannotChangeTheActiveRoute()
    {
        using var client = new HttpClient(new ModelHandler((_, _) => Task.FromResult(Reply())));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var draft = new AiProviderCredentialEntry("qwen", "candidate");
        Assert.False((await ai.TestAndSaveProviderAsync(draft, () => false, default)).Success);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ai.TestAndSaveProviderAsync(draft, () => true, cancelled.Token));
        Assert.Null(_store.Get("qwen"));
        Assert.Equal("deepseek", _prefs.PreferredAiProviderId);
    }

    [Fact]
    public async Task DiscoveryDoesNotEnableOrReplaceAnUnverifiedRoute()
    {
        using var client = new HttpClient(new ModelHandler((_, _) =>
            Task.FromResult(Reply("""{"data":[{"id":"offered"}]}"""))));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var catalog = await ai.FetchAvailableModelsAsync("lmstudio");
        Assert.True(catalog.Success);
        Assert.Null(_store.Get("lmstudio"));
        await ai.FetchAvailableModelsAsync("deepseek", "https://new.example/v1", "new",
            persistDiscoveredModels: false);
        Assert.Equal("kept", _store.Get("deepseek")!.CustomModel);
        Assert.Null(_store.Get("deepseek")!.FetchedModels);
    }

    [Theory]
    [InlineData(401, "Auth")]
    [InlineData(402, "Balance")]
    [InlineData(403, "Access")]
    [InlineData(404, "Model")]
    [InlineData(429, "Busy")]
    [InlineData(503, "Busy")]
    [InlineData(504, "Timeout")]
    public async Task ProbeCatalogWidgetStudioAndTranslationShareGuidance(int status, string reason)
    {
        const string raw = """{"error":{"message":"private diagnostic sk-do-not-display"}}""";
        using var client = new HttpClient(new ModelHandler((_, _) =>
            Task.FromResult(Reply(raw, (HttpStatusCode)status))));
        var ai = new DeskBoxAiService(_store, _prefs, client);
        var route = ai.ResolveEffectiveSettings("deepseek");
        string expected = AiServiceFeedback.Text(reason);
        Assert.DoesNotContain("CustomWidget.", expected);
        Assert.DoesNotContain("sk-do-not-display", expected);
        Assert.Equal(expected, (await ai.TestConnectionAsync("deepseek")).ErrorMessage);
        Assert.Equal(expected, (await ai.FetchAvailableModelsAsync("deepseek")).ErrorMessage);
        Assert.Equal(expected, (await ai.CompleteJsonAsync("hello")).ErrorMessage);
        var round = await AiChatTransportClient.SendStudioStreamingRoundAsync(ai, route,
            "system", "system", "hello", [], false, false, Stopwatch.StartNew(), null, default);
        Assert.Equal(expected, round.ErrorMessage);
        var micro = await AiChatTransportClient.SendMicroTaskStreamingCompletionAsync(ai, route, null, "hello", false);
        Assert.Equal(expected, micro.Error);
        var failed = await ai.SwitchProviderAsync("deepseek", "wrong", null, () => true, default);
        Assert.False(failed.Success);
        Assert.Equal("kept", _store.Get("deepseek")!.CustomModel);
    }

    [Fact]
    public void ChangedServiceCannotInheritAnUnrelatedSecret()
    {
        Assert.True(AiProviderConfigFormController.CanReuseKey("https://example.com/a", "https://example.com/b"));
        Assert.False(AiProviderConfigFormController.CanReuseKey("https://example.com", "https://new.example.com"));
        Assert.False(AiProviderConfigFormController.CanReuseKey("https://example.com", "http://example.com"));
        Assert.False(AiProviderConfigFormController.CanReuseKey("http://localhost:1111", "http://localhost:2222"));
    }

    [Fact]
    public void GalleryConfigurationNavigatesWithinSettings()
    {
        string nav = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.Navigation.cs"));
        int index = nav.IndexOf("void CustomWidgetsApiConfigButton_Click", StringComparison.Ordinal);
        Assert.True(index >= 0);
        string handler = nav[index..nav.IndexOf("private void CustomWidgetsImportButton_Click", index, StringComparison.Ordinal)];
        Assert.Contains("NavigateToSettingsSection(\"AiSettings\")", handler);
        Assert.DoesNotContain("Dialog", handler);
    }

    [Fact]
    public async Task Version162CredentialsRemainUsableAfterFailedEdit()
    {
        string path = Path.Combine(_root.FullName, "v162");
        Directory.CreateDirectory(path);
        string file = Path.Combine(path, "ai-credentials.json");
        string cipher = CustomWidgetAiCredentialStore.ProtectString("historical-test-key");
        File.WriteAllText(file, $$$"""
            {"version":1,"providers":{
              "ollama":{"cipher":"","region":"cn","planTier":"pro","enabled":false,"customModel":"legacy-local"},
              "qwen":{"cipher":"{{{cipher}}}","region":"global","planTier":"pro","enabled":true,
                "customEndpoint":"https://example.invalid/v1","customModel":"legacy-chat",
                "thinkingMode":"disabled","contextWindowMode":"32k","fetchedModels":["legacy-chat"]}
            }}
            """);
        byte[] before = File.ReadAllBytes(file);
        using var legacy = new CustomWidgetAiCredentialStore(path, watchExternalChanges: false);
        using var http = new HttpClient(new ModelHandler((_, _) =>
            Task.FromResult(Reply("failed", HttpStatusCode.Unauthorized))));
        var ai = new DeskBoxAiService(legacy, _prefs, http);
        Assert.Equal("qwen", ai.ResolveActiveProviderId());
        Assert.Equal("historical-test-key", legacy.Get("qwen")!.ApiKey);
        Assert.False(legacy.Get("ollama")!.Enabled);
        var result = await ai.TestAndSaveProviderAsync(legacy.Get("qwen")! with { ApiKey = "bad" }, () => true, default);
        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(file));
        var route = ai.ResolveEffectiveSettings("qwen");
        Assert.Equal("legacy-chat", route.Model);
        Assert.Equal("https://example.invalid/v1/chat/completions", route.Endpoint);
        Assert.Equal("historical-test-key", route.ApiKey);
    }

    [Fact]
    public async Task AnOlderTestCannotOverwriteALaterSave()
    {
        using var http = new HttpClient(new ModelHandler((_, _) =>
        {
            _store.Upsert(new("deepseek", "newer", CustomModel: "other"));
            return Task.FromResult(Reply());
        }));
        var ai = new DeskBoxAiService(_store, _prefs, http);
        var draft = new AiProviderCredentialEntry("deepseek", "typed", CustomModel: "earlier");
        Assert.False((await ai.TestAndSaveProviderAsync(draft, () => true, default)).Success);
        Assert.Equal("newer", _store.Get("deepseek")!.ApiKey);
        Assert.Equal("other", _store.Get("deepseek")!.CustomModel);
    }

    [Fact]
    public void CapabilityDetectionSupportsBothManifestGenerationsAndImplicitActions()
    {
        var manifest = new DeskBox.Models.CustomWidgetManifest();
        Assert.False(manifest.UsesAiService());
        Assert.True((manifest with { Capabilities = ["ai-run"] }).UsesAiService());
        Assert.True((manifest with { Capabilities = ["ai.run"] }).UsesAiService());
        Assert.False((manifest with { Capabilities = ["ai-monitor"] }).UsesAiService());
    }

    public void Dispose()
    {
        _prefs.Dispose();
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
