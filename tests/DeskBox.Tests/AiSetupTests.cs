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
