using System.Net.Http;
using System.IO;
using System.Text.Json;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioReferenceImageUxTests
{
    private static readonly byte[] Minimal1x1PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static StudioReferenceImageAttachment SampleAttachment(
        string id,
        string? fileName = null,
        int width = 1280,
        int height = 720,
        int byteLength = 148_480,
        string? displayName = null,
        string? fullFilePath = null) =>
        new(
            Id: id,
            FileName: fileName ?? $"{id}.png",
            MimeType: "image/png",
            Width: width,
            Height: height,
            ByteLength: byteLength,
            DisplayName: displayName,
            FullFilePath: fullFilePath);

    [Fact]
    public void SupportedPickerExtensions_AlignWithProcessorAndNativeDialogFilterSpec()
    {
        string[] expected = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];
        Assert.Equal(expected, StudioReferenceImageStripBuilder.SupportedPickerFileExtensions);

        foreach (string ext in expected)
        {
            Assert.True(StudioImageAttachmentProcessor.IsSupportedImageFilePath($"C:/mock/screenshot{ext}"));
            Assert.True(StudioImageAttachmentProcessor.IsSupportedImageFilePath($"C:/mock/SCREENSHOT{ext.ToUpperInvariant()}"));
        }

        Assert.False(StudioImageAttachmentProcessor.IsSupportedImageFilePath("C:/mock/widget.dbxwidget"));
        Assert.False(StudioImageAttachmentProcessor.IsSupportedImageFilePath("C:/mock/manifest.json"));

        string filterSpec = NativeFileOpenDialog.NormalizeFileFilterSpec(
            StudioReferenceImageStripBuilder.SupportedPickerFileExtensions,
            out bool includesShortcut);
        Assert.False(includesShortcut);
        Assert.Equal("*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif", filterSpec);
    }

    private static LocalizationService CreateIsolatedLocalization(string tempDir, string culture)
    {
        var settings = new SettingsService(Path.Combine(tempDir, $"settings-{culture}.json"));
        settings.Settings.Language = culture;
        return new LocalizationService(settings);
    }

    [Fact]
    public void ToolbarBadgeAndMetadataFormatting_RenderCleanLocalizedLabels()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"dbx-loc-zh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            LocalizationService loc = CreateIsolatedLocalization(tempDir, "zh-CN");

            Assert.Equal("参考图", StudioReferenceImageStripBuilder.FormatImageToolbarButtonLabel(loc, compactToolbar: false, attachedCount: 0));
            Assert.Equal("图片", StudioReferenceImageStripBuilder.FormatImageToolbarButtonLabel(loc, compactToolbar: true, attachedCount: 0));
            Assert.Equal("图片 · 2", StudioReferenceImageStripBuilder.FormatImageToolbarButtonLabel(loc, compactToolbar: false, attachedCount: 2));
            Assert.Equal("图片 · 4", StudioReferenceImageStripBuilder.FormatImageToolbarButtonLabel(loc, compactToolbar: true, attachedCount: 4));

            Assert.Equal("512 B", StudioReferenceImageStripBuilder.FormatByteSize(512));
            Assert.Equal("145 KB", StudioReferenceImageStripBuilder.FormatByteSize(148_480));
            Assert.Equal("1.5 MB", StudioReferenceImageStripBuilder.FormatByteSize(1_572_864));

            StudioReferenceImageAttachment att = SampleAttachment("img-1", displayName: "dashboard-ref.png");
            Assert.Equal("dashboard-ref.png", StudioReferenceImageStripBuilder.FormatAttachmentDisplayTitle(loc, att));
            Assert.Equal("1280 × 720 px · 145 KB", StudioReferenceImageStripBuilder.FormatAttachmentMetaLine(loc, att));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ResolvePromptForSubmission_SynthesizesDefaultPromptOnlyWhenImagesAreAttached()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"dbx-loc-en-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            LocalizationService loc = CreateIsolatedLocalization(tempDir, "en-US");

            Assert.Equal(
                string.Empty,
                StudioReferenceImageStripBuilder.ResolvePromptForSubmission(loc, "   ", attachedImageCount: 0, isPreviewPage: false));

            string createFallback = StudioReferenceImageStripBuilder.ResolvePromptForSubmission(
                loc,
                string.Empty,
                attachedImageCount: 1,
                isPreviewPage: false);
            Assert.Equal(loc.T("CustomWidget.Workshop.Image.DefaultCreatePrompt"), createFallback);
            Assert.False(string.IsNullOrWhiteSpace(createFallback));

            string refineFallback = StudioReferenceImageStripBuilder.ResolvePromptForSubmission(
                loc,
                null,
                attachedImageCount: 2,
                isPreviewPage: true);
            Assert.Equal(loc.T("CustomWidget.Workshop.Image.DefaultRefinePrompt"), refineFallback);

            Assert.Equal(
                "Match this glassmorphic card header",
                StudioReferenceImageStripBuilder.ResolvePromptForSubmission(
                    loc,
                    "  Match this glassmorphic card header  ",
                    attachedImageCount: 2,
                    isPreviewPage: true));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EvaluateVisionGuidance_GatesNonVisionDirectChannel_ButAllowsAgentMcpChannel()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"dbx-vis-ux-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(
                Path.Combine(tempDir, "ai-credentials.json"),
                watchExternalChanges: false);
            credStore.Upsert(new AiProviderCredentialEntry(
                ProviderId: "deepseek",
                ApiKey: "sk-test-123",
                Enabled: true,
                CustomModel: "deepseek-chat"));
            var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));
            var aiService = new DeskBoxAiService(credStore, prefs);
            var generator = new CustomWidgetAiGeneratorService(aiService);

            // 0 images attached -> never show warning or gate send
            StudioVisionGuidanceEvaluation emptyEval = StudioReferenceImageStripBuilder.EvaluateVisionGuidance(
                StudioAiChannelKind.DirectApi,
                "deepseek",
                attachedImageCount: 0,
                generator);
            Assert.False(emptyEval.ShouldShowBanner);
            Assert.False(emptyEval.ShouldGateSendOnDirectChannel);

            // External Agent MCP channel -> allow proceeding with attached images (agent reads via deskbox_get_studio_context)
            StudioVisionGuidanceEvaluation mcpEval = StudioReferenceImageStripBuilder.EvaluateVisionGuidance(
                StudioAiChannelKind.AgentMcp,
                activeDirectProviderId: null,
                attachedImageCount: 2,
                generator);
            Assert.False(mcpEval.ShouldShowBanner);
            Assert.False(mcpEval.ShouldGateSendOnDirectChannel);

            // Direct channel with non-vision model -> show inline guidance & gate direct send
            bool supportsVision = generator.ResolveVisionCapability("deepseek", "deepseek-chat").SupportsVision;
            StudioVisionGuidanceEvaluation directEval = StudioReferenceImageStripBuilder.EvaluateVisionGuidance(
                StudioAiChannelKind.DirectApi,
                "deepseek",
                attachedImageCount: 2,
                generator);
            Assert.Equal(!supportsVision, directEval.ShouldShowBanner);
            Assert.Equal(!supportsVision, directEval.ShouldGateSendOnDirectChannel);
            Assert.Equal("deepseek", directEval.ActiveProviderId);
            Assert.Equal("deepseek-chat", directEval.ActiveModel);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BuildVisionModeUpdatedEntry_And_ApplyVisionSwitch_PreserveAllVisionMetadataFields()
    {
        var existing = new AiProviderCredentialEntry(
            ProviderId: DeskBoxAiService.CustomProviderId,
            ApiKey: "sk-gateway-key",
            Region: "global",
            PlanTier: "pro",
            Enabled: true,
            CustomEndpoint: "https://gateway.example.com/v1/chat/completions",
            CustomModel: "my-vision-v1",
            ThinkingMode: "enabled",
            FetchedModels: ["my-vision-v1", "my-coder-v1"],
            ContextWindowMode: "128k",
            VisionSupportMode: "auto",
            DiscoveredVisionModels: ["gpt-4o"],
            UserEnabledVisionModels: ["my-vision-v1"]);

        AiProviderCredentialEntry supportedEntry = StudioReferenceImageStripBuilder.BuildVisionModeUpdatedEntry(
            DeskBoxAiService.CustomProviderId,
            existing,
            AiVisionSupportMode.Supported,
            "zh-CN");
        Assert.Equal("supported", supportedEntry.VisionSupportMode);
        Assert.Equal("sk-gateway-key", supportedEntry.ApiKey);
        Assert.Equal("https://gateway.example.com/v1/chat/completions", supportedEntry.CustomEndpoint);
        Assert.Equal("my-vision-v1", supportedEntry.CustomModel);
        Assert.Equal("enabled", supportedEntry.ThinkingMode);
        Assert.Equal("128k", supportedEntry.ContextWindowMode);
        Assert.Equal(["gpt-4o"], supportedEntry.DiscoveredVisionModels);
        Assert.Equal(["my-vision-v1"], supportedEntry.UserEnabledVisionModels);

        string tempDir = Path.Combine(Path.GetTempPath(), $"dbx-vis-switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var credStore = new CustomWidgetAiCredentialStore(
                Path.Combine(tempDir, "ai-credentials.json"),
                watchExternalChanges: false);
            credStore.Upsert(existing);
            var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));
            prefs.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelAgentMcp);

            var targetOption = new AiVisionCapableModelOption(
                ProviderId: DeskBoxAiService.CustomProviderId,
                ProviderDisplayName: "Custom Gateway",
                Model: "gpt-4o",
                Source: AiVisionResolutionSource.DiscoveredFromModelsApi);
            using var client = new HttpClient(new AiSetupTests.ModelHandler((_, _) =>
                Task.FromResult(AiSetupTests.Reply())));
            var service = new DeskBoxAiService(credStore, prefs, client);
            var switched = await service.SwitchProviderAsync(targetOption.ProviderId, targetOption.Model,
                null, () => true, CancellationToken.None);
            Assert.True(switched.Success, switched.ErrorMessage);

            Assert.Equal(CustomWidgetStudioPreferencesStore.ChannelDirect, prefs.PreferredStudioChannel);
            Assert.Equal(DeskBoxAiService.CustomProviderId, prefs.PreferredAiProviderId);
            AiProviderCredentialEntry? saved = credStore.Get(DeskBoxAiService.CustomProviderId);
            Assert.NotNull(saved);
            Assert.Equal("gpt-4o", saved!.CustomModel);
            Assert.Equal(["gpt-4o"], saved.DiscoveredVisionModels);
            Assert.Equal(["my-vision-v1"], saved.UserEnabledVisionModels);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MergeRestoredDraftImages_RestoresAbortedTurnImagesWithoutOverwritingNewlyAddedOnes()
    {
        StudioReferenceImageAttachment old1 = SampleAttachment("old-1");
        StudioReferenceImageAttachment old2 = SampleAttachment("old-2");
        StudioReferenceImageAttachment old3 = SampleAttachment("old-3");
        StudioReferenceImageAttachment added1 = SampleAttachment("new-1");
        StudioReferenceImageAttachment added2 = SampleAttachment("new-2");

        // Case 1: Composer stayed empty -> all in-flight images restored in order
        var emptyDraft = new List<StudioReferenceImageAttachment>();
        StudioReferenceImageStripBuilder.MergeRestoredDraftImages(emptyDraft, [old1, old2]);
        Assert.Equal(["old-1", "old-2"], emptyDraft.Select(static a => a.Id));

        // Case 2: User pasted 2 new images while 3 were in-flight -> 2 new images are strictly preserved, 2 restored fit in 4-slot cap
        var activeDraft = new List<StudioReferenceImageAttachment> { added1, added2 };
        StudioReferenceImageStripBuilder.MergeRestoredDraftImages(activeDraft, [old1, old2, old3]);
        Assert.Equal(StudioReferenceImageAttachment.MaxAttachmentsPerTurn, activeDraft.Count);
        Assert.Equal(["old-1", "old-2", "new-1", "new-2"], activeDraft.Select(static a => a.Id));
    }

    [Fact]
    public void MigrateAndRebaseDraftAttachments_PreservesFilesAndPathsAcrossWidgetCreation()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"dbx-att-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            LocalizationService loc = CreateIsolatedLocalization(tempRoot, "zh-CN");
            var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(tempRoot, "prefs.json"));
            var sessionStore = new CustomWidgetStudioSessionStore(tempRoot);
            var session = new StudioSessionController(loc, prefs: prefs, sessionStore: sessionStore);

            string draftAttDir = Path.Combine(
                sessionStore.GetCreateDraftDirectory(),
                StudioReferenceImageAttachment.SubdirectoryName);
            Directory.CreateDirectory(draftAttDir);
            string draftImgPath = Path.Combine(draftAttDir, "ref-card.png");
            File.WriteAllBytes(draftImgPath, Minimal1x1PngBytes);

            StudioReferenceImageAttachment staged = SampleAttachment(
                "att-card",
                fileName: "ref-card.png",
                fullFilePath: draftImgPath);
            session.AppendChatMessage(new StudioChatMessage
            {
                Id = "msg-u-1",
                Role = "user",
                Kind = "prompt",
                Text = "按这张参考图做一个待办卡片",
                ReferenceImages = [staged]
            });

            const string createdWidgetId = "widget-created-001";
            StudioReferenceImageStripBuilder.MigrateAndRebaseDraftAttachmentsToWidget(
                session,
                sessionStore,
                createdWidgetId);
            sessionStore.PromoteCreateSessionToWidget(
                createdWidgetId,
                briefMarkdown: "# Brief",
                revisions: [],
                chatMessages: session.ChatMessages);

            string expectedWidgetImgPath = Path.Combine(
                sessionStore.GetWidgetDirectory(createdWidgetId),
                StudioReferenceImageAttachment.SubdirectoryName,
                "ref-card.png");
            Assert.True(File.Exists(expectedWidgetImgPath));
            Assert.Equal(expectedWidgetImgPath, session.ChatMessages[0].ReferenceImages[0].FullFilePath);

            // Even if an attachment record loaded from JSON had a null or stale _studio-draft FullFilePath,
            // ResolveAttachmentFilePath resolves the promoted widget's studio-attachments file cleanly.
            StudioReferenceImageAttachment staleRecord = staged with { FullFilePath = draftImgPath };
            string? resolved = StudioReferenceImageStripBuilder.ResolveAttachmentFilePath(
                staleRecord,
                createdWidgetId,
                sessionStore);
            Assert.Equal(expectedWidgetImgPath, resolved);

            // TryReadImageBytesUnlocked reads bytes without holding any OS file handle lock.
            byte[]? unlockedBytes = StudioReferenceImageStripBuilder.TryReadImageBytesUnlocked(resolved);
            Assert.NotNull(unlockedBytes);
            Assert.Equal(Minimal1x1PngBytes, unlockedBytes);
            File.Delete(expectedWidgetImgPath);
            Assert.False(File.Exists(expectedWidgetImgPath));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildChatUserMessageStateKey_InvalidatesWhenReferenceImagesOrWidgetTargetChange()
    {
        var baseMsg = new StudioChatMessage
        {
            Id = "msg-u-1",
            Role = "user",
            Kind = "prompt",
            Text = "Make header compact"
        };
        var withImageMsg = baseMsg with
        {
            ReferenceImages = [SampleAttachment("img-a", "img-a.png")]
        };

        string keyNoImg = StudioReferenceImageStripBuilder.BuildChatUserMessageStateKey(baseMsg, null, "zh-CN:Dark");
        string keyWithImg = StudioReferenceImageStripBuilder.BuildChatUserMessageStateKey(withImageMsg, null, "zh-CN:Dark");
        string keyPromoted = StudioReferenceImageStripBuilder.BuildChatUserMessageStateKey(withImageMsg, "w-123", "zh-CN:Dark");

        Assert.NotEqual(keyNoImg, keyWithImg);
        Assert.NotEqual(keyWithImg, keyPromoted);
    }

    [Fact]
    public void All13Locales_ContainCompleteVisionAndReferenceImageKeys()
    {
        string[] requiredKeys =
        [
            "CustomWidget.AiConfig.VisionSupportLabel",
            "CustomWidget.AiConfig.VisionSupportDesc",
            "CustomWidget.AiConfig.VisionAuto",
            "CustomWidget.AiConfig.VisionSupported",
            "CustomWidget.AiConfig.VisionUnsupported",
            "CustomWidget.AiConfig.VisionBadgeTooltip",
            "CustomWidget.Workshop.Composer.VisionMenu",
            "CustomWidget.Workshop.Image.Button",
            "CustomWidget.Workshop.Image.ButtonShort",
            "CustomWidget.Workshop.Image.Tooltip",
            "CustomWidget.Workshop.Image.DragDropCaption",
            "CustomWidget.Workshop.Image.DragOverHint",
            "CustomWidget.Workshop.Image.LimitReached",
            "CustomWidget.Workshop.Image.IngestFailed",
            "CustomWidget.Workshop.Image.RemoveTooltip",
            "CustomWidget.Workshop.Image.PreviewTitle",
            "CustomWidget.Workshop.Image.PreviewMetaFormat",
            "CustomWidget.Workshop.Image.NonVisionBanner",
            "CustomWidget.Workshop.Image.SwitchVisionModel",
            "CustomWidget.Workshop.Image.EnableVisionForCurrent",
            "CustomWidget.Workshop.Image.OpenAiSettings",
            "CustomWidget.Workshop.Image.NonVisionDialogTitle",
            "CustomWidget.Workshop.Image.NonVisionDialogBody",
            "CustomWidget.Workshop.Image.SwitchToModelAction",
            "CustomWidget.Workshop.Image.DefaultCreatePrompt",
            "CustomWidget.Workshop.Image.DefaultRefinePrompt"
        ];

        string repoRoot = TestPaths.FromRepository(".");
        string stringsDir = Path.Combine(repoRoot, "src", "DeskBox", "Strings");
        string[] localeFiles = Directory.GetFiles(stringsDir, "*.json");
        Assert.Equal(14, localeFiles.Length);

        foreach (string file in localeFiles)
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
            Assert.NotNull(dict);
            foreach (string key in requiredKeys)
            {
                Assert.True(
                    dict!.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val),
                    $"Missing or empty key '{key}' in {Path.GetFileName(file)}");
            }
        }
    }
}
