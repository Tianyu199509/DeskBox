using System.Net;
using System.Text;
using System.Text.Json;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class AiVisionCapabilityAndTransportTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    [Theory]
    // OpenAI multimodal
    [InlineData("openai", "gpt-4o")]
    [InlineData("openai", "gpt-4o-mini")]
    [InlineData("openrouter", "openai/gpt-4.1-mini")]
    [InlineData("openai", "chatgpt-4o-latest")]
    [InlineData("openai", "gpt-4.5-preview")]
    [InlineData("openai", "gpt-5")]
    [InlineData("openai", "gpt-5-mini")]
    [InlineData("openai", "o1")]
    [InlineData("openai", "o1-2024-12-17")]
    [InlineData("openai", "o1-pro")]
    [InlineData("openai", "o3")]
    [InlineData("openai", "o3-2025-04-16")]
    [InlineData("openai", "o3-pro")]
    [InlineData("openai", "o4-mini")]
    // Anthropic multimodal
    [InlineData("anthropic", "claude-3-7-sonnet-latest")]
    [InlineData("anthropic", "claude-sonnet-4-5")]
    [InlineData("anthropic", "claude-opus-4-5")]
    [InlineData("anthropic", "claude-haiku-4-5")]
    [InlineData("openrouter", "anthropic/claude-sonnet-4.5")]
    // Google Gemini & Gemma 3 multimodal
    [InlineData("gemini", "gemini-1.5-pro")]
    [InlineData("gemini", "gemini-2.5-flash")]
    [InlineData("gemini", "models/gemini-3-pro-preview")]
    [InlineData("ollama", "gemma3:4b")]
    [InlineData("ollama", "gemma3:12b")]
    [InlineData("ollama", "gemma3:27b-it-qat")]
    [InlineData("openrouter", "google/gemma-3-12b-it")]
    [InlineData("openrouter", "google/gemma-3-27b-it")]
    // Kimi, Doubao, GLM multimodal
    [InlineData("kimi", "kimi-k2.5")]
    [InlineData("kimi", "kimi-k2-5-preview")]
    [InlineData("kimi", "kimi-latest")]
    [InlineData("kimi", "moonshot-v1-32k-vision-preview")]
    [InlineData("doubao", "doubao-seed-1-6-250615")]
    [InlineData("doubao", "doubao-1-5-vision-pro-32k")]
    [InlineData("doubao", "doubao-pro-vision")]
    [InlineData("glm", "glm-4v-plus")]
    [InlineData("glm", "glm-4.1v-thinking")]
    [InlineData("glm", "glm-4.5v")]
    [InlineData("glm", "glm-4.6v")]
    // Qwen, Open-weights & explicit vision suffixes
    [InlineData("qwen", "qwen-vl-max")]
    [InlineData("qwen", "qwen2-vl-7b-instruct")]
    [InlineData("qwen", "qwen2.5-vl-72b-instruct")]
    [InlineData("qwen", "qwen3-vl-plus")]
    [InlineData("qwen", "qvq-max")]
    [InlineData("qwen", "qwen-omni-turbo")]
    [InlineData("qwen", "qwen2.5-omni-7b")]
    [InlineData("openrouter", "mistralai/pixtral-12b")]
    [InlineData("ollama", "llava:13b")]
    [InlineData("ollama", "minicpm-v:8b")]
    [InlineData("siliconflow", "OpenGVLab/InternVL2_5-78B")]
    [InlineData("groq", "llama-3.2-11b-vision-preview")]
    [InlineData("groq", "llama-3.2-90b-vision-preview")]
    [InlineData("ollama", "llama3.2-vision:11b")]
    [InlineData("deepseek", "deepseek-vl2")]
    [InlineData("studio-custom", "acme/custom-model-vl")]
    [InlineData("studio-custom", "yi-vl:6b")]
    [InlineData("studio-custom", "enterprise-vl-instruct")]
    [InlineData("studio-custom", "enterprise-vision-v2")]
    [InlineData("studio-custom", "enterprise-multimodal-7b")]
    [InlineData("studio-custom", "enterprise-omni")]
    [InlineData("studio-custom", "enterprise-omni-preview")]
    public void IsBuiltInVisionCapableModel_RecognizesWhitelistedMultimodalModels(string providerId, string model)
    {
        Assert.True(AiProviderCatalog.IsBuiltInVisionCapableModel(providerId, model));
    }

    [Theory]
    // Explicit text-only families (even under vision-capable vendor prefixes)
    [InlineData("deepseek", "deepseek-chat")]
    [InlineData("deepseek", "deepseek-reasoner")]
    [InlineData("openrouter", "deepseek/deepseek-chat-v3-0324")]
    [InlineData("openrouter", "deepseek/deepseek-r1")]
    [InlineData("doubao", "deepseek-v3-250324")]
    [InlineData("ollama", "deepseek-r1:8b")]
    [InlineData("openai", "o1-mini")]
    [InlineData("openai", "o1-preview")]
    [InlineData("openai", "o3-mini")]
    [InlineData("openai", "gpt-3.5-turbo")]
    [InlineData("groq", "openai/gpt-oss-120b")]
    [InlineData("qwen", "qwq-32b")]
    [InlineData("qwen", "qwen-coder-plus")]
    [InlineData("ollama", "qwen2.5-coder:7b")]
    [InlineData("qwen", "qwen3-coder-plus")]
    [InlineData("qwen", "qwen-plus")]
    [InlineData("qwen", "qwen-turbo")]
    [InlineData("qwen", "qwen-max")]
    [InlineData("qwen", "qwen-flash")]
    [InlineData("groq", "qwen/qwen3-32b")]
    [InlineData("qwen", "qwen3-max")]
    [InlineData("ollama", "qwen3:8b")]
    [InlineData("glm", "glm-z1-air")]
    [InlineData("glm", "glm-4-flash")]
    [InlineData("glm", "glm-4-air")]
    [InlineData("glm", "glm-4-plus")]
    [InlineData("glm", "glm-4.5")]
    [InlineData("glm", "glm-4.5-air")]
    [InlineData("glm", "glm-4.6")]
    [InlineData("kimi", "moonshot-v1-8k")]
    [InlineData("kimi", "moonshot-v1-32k")]
    [InlineData("kimi", "moonshot-v1-128k")]
    [InlineData("kimi", "kimi-k2-0711-preview")]
    [InlineData("kimi", "kimi-k2-turbo-preview")]
    [InlineData("kimi", "kimi-thinking-preview")]
    [InlineData("groq", "llama-3.3-70b-versatile")]
    [InlineData("ollama", "llama3.1:8b")]
    // Conservative default: unlisted / local / future models default to false
    [InlineData("ollama", "llama3.2")]
    [InlineData("ollama", "gemma3:1b")]
    [InlineData("lmstudio", "local-model")]
    [InlineData("glm", "glm-5.4")]
    [InlineData("studio-custom", "company-internal-llm-v2")]
    [InlineData("openai", "dall-e-3")]
    [InlineData("openai", "whisper-1")]
    [InlineData("openai", "")]
    public void IsBuiltInVisionCapableModel_RejectsTextOnlyAndUnlistedModelsConservatively(string providerId, string model)
    {
        Assert.False(AiProviderCatalog.IsBuiltInVisionCapableModel(providerId, model));
    }

    [Fact]
    public void ParseVisionCapableModelsFromModelsJson_ExtractsExplicitImageInputDeclarationsOnly()
    {
        const string modelsJson = """
        {
          "data": [
            {
              "id": "openrouter/vision-chat",
              "architecture": {
                "modality": "text+image->text",
                "input_modalities": ["text", "image"]
              }
            },
            {
              "id": "openrouter/image-generator-only",
              "architecture": {
                "modality": "text->image",
                "input_modalities": ["text"],
                "output_modalities": ["image"]
              }
            },
            {
              "id": "glm-5.4",
              "input_modalities": ["text", "image"]
            },
            {
              "id": "gateway/supported-modalities-model",
              "supported_modalities": ["text", "vision"]
            },
            {
              "id": "gateway/modalities-array-model",
              "modalities": ["text", "image"]
            },
            {
              "id": "ollama/custom-vlm:latest",
              "capabilities": ["completion", "vision", "tools"]
            },
            {
              "id": "litellm/vision-route",
              "capabilities": { "vision": true, "function_calling": true }
            },
            {
              "id": "oneapi/image-input-route",
              "capabilities": { "image_input": true }
            },
            {
              "id": "newapi/top-level-vision",
              "supports_vision": true
            },
            {
              "id": "newapi/top-level-multimodal",
              "multimodal": true
            },
            {
              "id": "plain-text-model",
              "architecture": {
                "modality": "text->text",
                "input_modalities": ["text"]
              },
              "capabilities": { "vision": false }
            },
            {
              "id": "unannotated-custom-model"
            },
            {
              "id": "dall-e-3",
              "vision": true
            }
          ]
        }
        """;

        List<string> visionModels = AiChatTransportClient.ParseVisionCapableModelsFromModelsJson(modelsJson);

        Assert.Equal(
            [
                "openrouter/vision-chat",
                "glm-5.4",
                "gateway/supported-modalities-model",
                "gateway/modalities-array-model",
                "ollama/custom-vlm:latest",
                "litellm/vision-route",
                "oneapi/image-input-route",
                "newapi/top-level-vision",
                "newapi/top-level-multimodal"
            ],
            visionModels);
    }

    [Fact]
    public void CredentialStore_PersistsVisionFieldsAndLoadsLegacyFilesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-vision-cred-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string credPath = Path.Combine(tempDir, "ai-credentials.json");
            // 1. Backward compatibility: legacy file without vision keys
            string cipher = CustomWidgetAiCredentialStore.ProtectString("sk-legacy-key");
            string legacyJson = $$"""
            {
              "version": 1,
              "providers": {
                "glm": {
                  "cipher": "{{cipher}}",
                  "region": "cn",
                  "planTier": "pro",
                  "enabled": true,
                  "customModel": "glm-4.5"
                }
              }
            }
            """;
            File.WriteAllText(credPath, legacyJson, Encoding.UTF8);

            var legacyStore = new CustomWidgetAiCredentialStore(tempDir);
            AiProviderCredentialEntry? legacyEntry = legacyStore.Get("glm");
            Assert.NotNull(legacyEntry);
            Assert.Equal("sk-legacy-key", legacyEntry.ApiKey);
            Assert.Equal("auto", legacyEntry.VisionSupportMode);
            Assert.Null(legacyEntry.DiscoveredVisionModels);
            Assert.Null(legacyEntry.UserEnabledVisionModels);

            // 2. Round-trip new vision fields (normalized and deduplicated)
            legacyStore.Upsert(legacyEntry with
            {
                VisionSupportMode = "SUPPORTED",
                DiscoveredVisionModels = [" glm-4.5v ", "glm-5.4-vision", "GLM-4.5V", ""],
                UserEnabledVisionModels = [" glm-5.4 ", "GLM-5.4"]
            });

            var reloadedStore = new CustomWidgetAiCredentialStore(tempDir);
            AiProviderCredentialEntry? reloaded = reloadedStore.Get("glm");
            Assert.NotNull(reloaded);
            Assert.Equal("supported", reloaded.VisionSupportMode);
            Assert.Equal(["glm-4.5v", "glm-5.4-vision"], reloaded.DiscoveredVisionModels);
            Assert.Equal(["glm-5.4"], reloaded.UserEnabledVisionModels);

            // 3. Changing endpoint clears DiscoveredVisionModels while keeping VisionSupportMode & UserEnabledVisionModels
            reloadedStore.UpdateStudioSettings("glm", customEndpoint: "https://relay.example.com/v1/chat/completions");
            AiProviderCredentialEntry? afterEndpointChange = new CustomWidgetAiCredentialStore(tempDir).Get("glm");
            Assert.NotNull(afterEndpointChange);
            Assert.Equal("supported", afterEndpointChange.VisionSupportMode);
            Assert.Null(afterEndpointChange.DiscoveredVisionModels);
            Assert.Equal(["glm-5.4"], afterEndpointChange.UserEnabledVisionModels);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FetchModelsAndResolveVisionCapability_HonorsPrecedencePersistenceAndConfiguredOptions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-vision-res-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));

            using var httpClient = new HttpClient(new StubHttpHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                {
                    const string body = """
                    {
                      "data": [
                        { "id": "glm-4.5" },
                        { "id": "glm-5.4", "input_modalities": ["text", "image"] },
                        { "id": "glm-custom-text" }
                      ]
                    }
                    """;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }));

            var aiService = new DeskBoxAiService(credStore, prefsStore, httpClient);
            credStore.Upsert(new AiProviderCredentialEntry("glm", "sk-glm-test", CustomModel: "glm-4.5"));
            credStore.Upsert(new AiProviderCredentialEntry("openai", "sk-openai-test", CustomModel: "gpt-4.1-mini"));
            prefsStore.SetPreferredAiProviderId("glm");

            // Before /models fetch: glm-5.4 is unknown -> conservatively disabled; glm-4.5v is in built-in whitelist
            Assert.Equal(
                new AiVisionCapabilityResolution(false, AiVisionResolutionSource.DefaultConservativeDisabled),
                aiService.ResolveVisionCapability("glm", "glm-5.4"));
            Assert.Equal(
                new AiVisionCapabilityResolution(true, AiVisionResolutionSource.BuiltInWhitelist),
                aiService.ResolveVisionCapability("glm", "glm-4.5v"));

            // Fetch /models -> discovers glm-5.4 supports vision and persists DiscoveredVisionModels
            AiModelListResult listRes = await aiService.FetchAvailableModelsAsync("glm", persistDiscoveredModels: true);
            Assert.True(listRes.Success);
            Assert.Equal(["glm-5.4"], listRes.DiscoveredVisionModels);
            Assert.Equal(
                new AiVisionCapabilityResolution(true, AiVisionResolutionSource.DiscoveredFromModelsApi),
                aiService.ResolveVisionCapability("glm", "glm-5.4"));
            Assert.Equal(
                new AiVisionCapabilityResolution(false, AiVisionResolutionSource.DefaultConservativeDisabled),
                aiService.ResolveVisionCapability("glm", "glm-custom-text"));

            // Reloading a brand-new DeskBoxAiService from disk still knows glm-5.4 is vision-capable
            var reloadedStore = new CustomWidgetAiCredentialStore(tempDir);
            var reloadedAi = new DeskBoxAiService(reloadedStore, prefsStore, new HttpClient());
            Assert.Equal(
                new AiVisionCapabilityResolution(true, AiVisionResolutionSource.DiscoveredFromModelsApi),
                reloadedAi.ResolveVisionCapability("glm", "glm-5.4"));

            // Per-model user override enables glm-custom-text without enabling glm-4.5
            reloadedAi.SetModelVisionSupportOverride("glm", "glm-custom-text", supported: true);
            Assert.Equal(
                new AiVisionCapabilityResolution(true, AiVisionResolutionSource.UserOverrideSupported),
                reloadedAi.ResolveVisionCapability("glm", "glm-custom-text"));
            Assert.Equal(
                new AiVisionCapabilityResolution(false, AiVisionResolutionSource.DefaultConservativeDisabled),
                reloadedAi.ResolveVisionCapability("glm", "glm-4.5"));

            // GetConfiguredVisionCapableOptions puts active provider ("glm") first, followed by "openai"
            IReadOnlyList<AiVisionCapableModelOption> options = reloadedAi.GetConfiguredVisionCapableOptions();
            Assert.NotEmpty(options);
            Assert.Equal("glm", options[0].ProviderId);
            Assert.Contains(options, o => o.ProviderId == "glm" && o.Model == "glm-5.4" && o.Source == AiVisionResolutionSource.DiscoveredFromModelsApi);
            Assert.Contains(options, o => o.ProviderId == "glm" && o.Model == "glm-custom-text" && o.Source == AiVisionResolutionSource.UserOverrideSupported);
            Assert.DoesNotContain(options, o => o.ProviderId == "glm" && o.Model == "glm-4.5");
            Assert.Contains(options, o => o.ProviderId == "openai" && o.Model == "gpt-4.1-mini" && o.Source == AiVisionResolutionSource.BuiltInWhitelist);

            // Disabling a built-in vision model sets provider VisionSupportMode = "unsupported"
            reloadedAi.SetModelVisionSupportOverride("openai", "gpt-4.1-mini", supported: false);
            Assert.Equal(
                new AiVisionCapabilityResolution(false, AiVisionResolutionSource.UserOverrideUnsupported),
                reloadedAi.ResolveVisionCapability("openai", "gpt-4.1-mini"));

            // Re-enabling resets VisionSupportMode from "unsupported" to "auto" and adds model to UserEnabledVisionModels
            reloadedAi.SetModelVisionSupportOverride("openai", "gpt-4.1-mini", supported: true);
            Assert.Equal(
                new AiVisionCapabilityResolution(true, AiVisionResolutionSource.UserOverrideSupported),
                reloadedAi.ResolveVisionCapability("openai", "gpt-4.1-mini"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildChatRequestPayload_PreservesStringContentWithoutImages_AndEmitsMultimodalArrayWithImages()
    {
        CustomWidgetAiProviderPreset openai = DeskBoxAiService.FindProviderPreset("openai");
        var resolved = new ResolvedAiInvocation(
            openai,
            openai.DefaultEndpoint,
            "gpt-4.1-mini",
            "sk-test",
            AiThinkingMode.Disabled,
            UsesCustomEndpoint: false);

        // 1. Null/empty images -> exact string "content" wire format preserved
        byte[] textOnlyBytes = AiChatTransportClient.BuildChatRequestPayload(
            resolved,
            systemPrompt: "Sys",
            userPrompt: "Build a clock widget",
            stream: true,
            includeThinkingParams: false,
            isProbe: false,
            structuredTurns:
            [
                new AiChatTurnMessage("assistant", "Working"),
                new AiChatTurnMessage("user", "Make it dark", Images: [])
            ]);

        using (JsonDocument textDoc = JsonDocument.Parse(textOnlyBytes))
        {
            JsonElement messages = textDoc.RootElement.GetProperty("messages");
            Assert.Equal(4, messages.GetArrayLength());
            Assert.Equal(JsonValueKind.String, messages[1].GetProperty("content").ValueKind);
            Assert.Equal("Build a clock widget", messages[1].GetProperty("content").GetString());
            Assert.Equal(JsonValueKind.String, messages[3].GetProperty("content").ValueKind);
            Assert.Equal("Make it dark", messages[3].GetProperty("content").GetString());
        }

        // 2. Multimodal userImages + structuredTurns user message with Images
        byte[] multimodalBytes = AiChatTransportClient.BuildChatRequestPayload(
            resolved,
            systemPrompt: "Sys",
            userPrompt: "Match this reference card",
            stream: true,
            includeThinkingParams: false,
            isProbe: false,
            userImages:
            [
                new AiChatImagePart("image/png", "iVBORw0KGgo=", 400, 300),
                new AiChatImagePart("", "/9j/4AAQSkZJRg==", 800, 600)
            ],
            structuredTurns:
            [
                new AiChatTurnMessage("assistant", "Need second angle"),
                new AiChatTurnMessage(
                    "user",
                    "Here is hover state",
                    Images: [new AiChatImagePart("image/webp", "UklGRg==")])
            ]);

        using (JsonDocument mmDoc = JsonDocument.Parse(multimodalBytes))
        {
            JsonElement messages = mmDoc.RootElement.GetProperty("messages");
            JsonElement firstUserContent = messages[1].GetProperty("content");
            Assert.Equal(JsonValueKind.Array, firstUserContent.ValueKind);
            Assert.Equal(3, firstUserContent.GetArrayLength());

            Assert.Equal("text", firstUserContent[0].GetProperty("type").GetString());
            Assert.Equal("Match this reference card", firstUserContent[0].GetProperty("text").GetString());

            Assert.Equal("image_url", firstUserContent[1].GetProperty("type").GetString());
            Assert.Equal("data:image/png;base64,iVBORw0KGgo=", firstUserContent[1].GetProperty("image_url").GetProperty("url").GetString());

            Assert.Equal("image_url", firstUserContent[2].GetProperty("type").GetString());
            Assert.Equal("data:image/jpeg;base64,/9j/4AAQSkZJRg==", firstUserContent[2].GetProperty("image_url").GetProperty("url").GetString());

            // Assistant stays string content
            Assert.Equal(JsonValueKind.String, messages[2].GetProperty("content").ValueKind);

            // Follow-up structured user turn with image uses multimodal array
            JsonElement followUpContent = messages[3].GetProperty("content");
            Assert.Equal(JsonValueKind.Array, followUpContent.ValueKind);
            Assert.Equal(2, followUpContent.GetArrayLength());
            Assert.Equal("text", followUpContent[0].GetProperty("type").GetString());
            Assert.Equal("Here is hover state", followUpContent[0].GetProperty("text").GetString());
            Assert.Equal("data:image/webp;base64,UklGRg==", followUpContent[1].GetProperty("image_url").GetProperty("url").GetString());
        }
    }

    [Fact]
    public void AiContextBudgetResolver_AccountsForAttachedImageTokenOverhead()
    {
        CustomWidgetAiProviderPreset openai = DeskBoxAiService.FindProviderPreset("openai");
        var compact16k = new ResolvedAiInvocation(
            openai,
            openai.DefaultEndpoint,
            "gpt-4.1-mini",
            "sk-test",
            AiThinkingMode.Disabled,
            UsesCustomEndpoint: false,
            ContextWindowMode: AiContextWindowMode.Compact16k);

        Assert.Equal(3_600, AiContextBudgetResolver.EstimateImageTokens(3));
        Assert.Equal(4_800, AiContextBudgetResolver.EstimateImageTokens(9));

        int counted = AiContextBudgetResolver.CountAttachedImages(
            [new AiChatImagePart("image/png", "abc"), new AiChatImagePart("image/png", "   ")],
            [new AiChatTurnMessage("user", "hi", Images: [new AiChatImagePart("image/jpeg", "def")])]);
        Assert.Equal(2, counted);

        AiContextBudget withoutImages = AiContextBudgetResolver.Resolve(
            compact16k,
            estimatedPromptChars: 33_000,
            attachedImageCount: 0);
        AiContextBudget withThreeImages = AiContextBudgetResolver.Resolve(
            compact16k,
            estimatedPromptChars: 33_000,
            attachedImageCount: 3);

        Assert.True(
            withThreeImages.MaxStudioOutputTokens < withoutImages.MaxStudioOutputTokens,
            $"Expected attached images to reserve input budget and reduce output cap ({withThreeImages.MaxStudioOutputTokens} < {withoutImages.MaxStudioOutputTokens}).");
    }

    [Fact]
    public void AiProviderConfigFormController_UsesExactVisionKeysWithCleanPreMergeFallbacks()
    {
        var zhEchoController = new AiProviderConfigFormController(
            translate: static key => key,
            format: static (key, _) => key,
            resolveCulture: static () => "zh-CN");
        Assert.Equal("图片理解", zhEchoController.GetVisionSupportLabel());
        Assert.Contains("保守白名单", zhEchoController.GetVisionSupportDescription(), StringComparison.Ordinal);
        Assert.Equal(
            "自动识别（白名单与接口探测）",
            zhEchoController.TranslateWithFallback("CustomWidget.AiConfig.VisionAuto", "自动识别（白名单与接口探测）", "Auto"));

        var enTranslatedController = new AiProviderConfigFormController(
            translate: static key => key == "CustomWidget.AiConfig.VisionSupportLabel" ? "Vision Capability" : key,
            format: static (key, _) => key,
            resolveCulture: static () => "en-US");
        Assert.Equal("Vision Capability", enTranslatedController.GetVisionSupportLabel());
        Assert.Contains("Conservative whitelist", enTranslatedController.GetVisionSupportDescription(), StringComparison.Ordinal);
    }
}
