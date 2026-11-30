using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Tests;

public sealed class StudioImagePipelineAndCompactionTests
{
    [Fact]
    public async Task OversizedOpaqueImage_ResizesTo1568MaxSide_CompressesJpegUnder800Kb_AndLoadsChatPart()
    {
        string tempDir = CreateTempDir();
        try
        {
            string stagingDir = Path.Combine(tempDir, StudioReferenceImageAttachment.SubdirectoryName);
            byte[] oversizedPng = await SynthesizePngBytesAsync(
                width: 2400,
                height: 1800,
                hasAlpha: false,
                noisy: false);

            string sourceFile = Path.Combine(tempDir, "dashboard-shot.png");
            await File.WriteAllBytesAsync(sourceFile, oversizedPng);

            StudioImageIngestResult fileRes = await StudioImageAttachmentProcessor.IngestFromFileAsync(
                sourceFile,
                stagingDir);
            Assert.True(fileRes.Success, fileRes.ErrorMessage);
            Assert.NotNull(fileRes.Attachment);

            StudioReferenceImageAttachment att = fileRes.Attachment!;
            Assert.StartsWith("ref-", att.Id, StringComparison.Ordinal);
            Assert.EndsWith(".jpg", att.FileName, StringComparison.Ordinal);
            Assert.Equal("image/jpeg", att.MimeType);
            Assert.Equal(1568, att.Width);
            Assert.Equal(1176, att.Height);
            Assert.InRange(att.ByteLength, 1, StudioReferenceImageAttachment.MaxEncodedBytes);
            Assert.Equal("dashboard-shot.png", att.DisplayName);
            Assert.NotNull(att.FullFilePath);
            Assert.True(File.Exists(att.FullFilePath!));

            // Content-addressed deduplication: ingesting identical bytes yields same Id & FileName
            StudioImageIngestResult dupRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                oversizedPng,
                stagingDir,
                "duplicate-shot.png");
            Assert.True(dupRes.Success, dupRes.ErrorMessage);
            Assert.Equal(att.Id, dupRes.Attachment!.Id);
            Assert.Equal(att.FileName, dupRes.Attachment.FileName);

            // Direct FullFilePath load
            AiChatImagePart? directPart = StudioImageAttachmentProcessor.TryLoadAsChatImagePart(att);
            Assert.NotNull(directPart);
            Assert.Equal("image/jpeg", directPart!.MimeType);
            Assert.Equal(1568, directPart.Width);
            Assert.Equal(1176, directPart.Height);
            byte[] roundTripBytes = Convert.FromBase64String(directPart.Base64Data);
            Assert.Equal(att.ByteLength, roundTripBytes.Length);

            // Fallback directory resolution when FullFilePath is empty or stale
            StudioReferenceImageAttachment strippedPathAtt = att with { FullFilePath = null };
            AiChatImagePart? fallbackPart = StudioImageAttachmentProcessor.TryLoadAsChatImagePart(
                strippedPathAtt,
                fallbackDirectory: stagingDir);
            Assert.NotNull(fallbackPart);
            Assert.Equal(directPart.Base64Data, fallbackPart!.Base64Data);

            // High-entropy noisy 2400x1800 BMP exercises JPEG quality ladder / fallback step-down and stays <= 800KB
            byte[] noisyBmp = SynthesizeBmpBytes(width: 2400, height: 1800, noisy: true);
            StudioImageIngestResult noisyRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                noisyBmp,
                stagingDir,
                "noisy.bmp");
            Assert.True(noisyRes.Success, noisyRes.ErrorMessage);
            Assert.NotNull(noisyRes.Attachment);
            Assert.Equal("image/jpeg", noisyRes.Attachment!.MimeType);
            Assert.True(Math.Max(noisyRes.Attachment.Width, noisyRes.Attachment.Height) <= StudioReferenceImageAttachment.MaxImageDimensionPx);
            Assert.InRange(noisyRes.Attachment.ByteLength, 1, StudioReferenceImageAttachment.MaxEncodedBytes);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AlphaPngPreservation_And_CorruptOrOversizedDimensionRejection_WorkCleanly()
    {
        string tempDir = CreateTempDir();
        try
        {
            string stagingDir = Path.Combine(tempDir, StudioReferenceImageAttachment.SubdirectoryName);

            // 1. Transparent PNG within <= 800KB preserves image/png and alpha channel
            byte[] alphaPng = await SynthesizePngBytesAsync(
                width: 480,
                height: 320,
                hasAlpha: true,
                noisy: false);
            StudioImageIngestResult alphaRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                alphaPng,
                stagingDir,
                "glass-overlay.png");
            Assert.True(alphaRes.Success, alphaRes.ErrorMessage);
            Assert.NotNull(alphaRes.Attachment);
            Assert.Equal("image/png", alphaRes.Attachment!.MimeType);
            Assert.EndsWith(".png", alphaRes.Attachment.FileName, StringComparison.Ordinal);
            Assert.Equal(480, alphaRes.Attachment.Width);
            Assert.Equal(320, alphaRes.Attachment.Height);
            Assert.InRange(alphaRes.Attachment.ByteLength, 1, StudioReferenceImageAttachment.MaxEncodedBytes);

            // 2. Empty / truncated / garbage / PNG header with corrupt body / unsupported file / >2MB chat read guard
            StudioImageIngestResult emptyRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync([], stagingDir, "empty.png");
            Assert.False(emptyRes.Success);
            Assert.Null(emptyRes.Attachment);
            Assert.False(string.IsNullOrWhiteSpace(emptyRes.ErrorMessage));

            StudioImageIngestResult textGarbageRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                "not an image payload at all!!"u8.ToArray(),
                stagingDir,
                "fake.png");
            Assert.False(textGarbageRes.Success);
            Assert.Null(textGarbageRes.Attachment);

            byte[] corruptPngBody = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0xFF, 0xEE, 0xDD, 0xCC];
            StudioImageIngestResult corruptPngRes = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                corruptPngBody,
                stagingDir,
                "corrupt.png");
            Assert.False(corruptPngRes.Success);
            Assert.Null(corruptPngRes.Attachment);

            string txtPath = Path.Combine(tempDir, "notes.txt");
            await File.WriteAllTextAsync(txtPath, "hello");
            StudioImageIngestResult unsupportedExtRes = await StudioImageAttachmentProcessor.IngestFromFileAsync(txtPath, stagingDir);
            Assert.False(unsupportedExtRes.Success);

            // Oversized > 2MB file on disk is rejected by TryLoadAsChatImagePart
            string hugeBlobPath = Path.Combine(stagingDir, "ref-oversizedblob.jpg");
            Directory.CreateDirectory(stagingDir);
            await File.WriteAllBytesAsync(hugeBlobPath, new byte[(2 * 1024 * 1024) + 64]);
            var oversizedAtt = new StudioReferenceImageAttachment(
                "ref-oversizedblob",
                "ref-oversizedblob.jpg",
                "image/jpeg",
                1200,
                900,
                (2 * 1024 * 1024) + 64,
                "huge.jpg",
                hugeBlobPath);
            Assert.Null(StudioImageAttachmentProcessor.TryLoadAsChatImagePart(oversizedAtt, stagingDir));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task SessionStore_RoundTripsChatAndDraftImages_MigratesStagingOnPromote_AndExcludesFromDbxWidgetExport()
    {
        string tempDir = CreateTempDir();
        try
        {
            var store = new CustomWidgetStudioSessionStore(tempDir);
            string draftAttachmentsDir = store.GetCreateDraftAttachmentsDirectory();

            byte[] rawImg1 = await SynthesizePngBytesAsync(640, 400, hasAlpha: false, noisy: false);
            byte[] rawImg2 = await SynthesizePngBytesAsync(320, 240, hasAlpha: true, noisy: false);
            StudioReferenceImageAttachment att1 = (await StudioImageAttachmentProcessor.IngestFromBytesAsync(rawImg1, draftAttachmentsDir, "ref1.png")).Attachment!;
            StudioReferenceImageAttachment att2 = (await StudioImageAttachmentProcessor.IngestFromBytesAsync(rawImg2, draftAttachmentsDir, "ref2.png")).Attachment!;

            const string sampleManifest = """{"schemaVersion":1,"id":"custom.vision-card","name":"Vision Card","root":"main","elements":{"main":{"type":"Stack","children":["title"]},"title":{"type":"Text","text":"Hello"}}}""";
            var rev = new StudioPersistedRevision
            {
                RevisionId = "rev-1",
                Source = "ai",
                ChangeSummary = "Initial build from reference image",
                ManifestSha256 = CustomWidgetStudioSessionStore.ComputeManifestSha256(sampleManifest),
                IsCommitted = false,
                ManifestJson = sampleManifest
            };
            var userChat = new StudioChatMessage
            {
                Id = "msg-u1",
                Role = "user",
                Kind = "prompt",
                Text = "做成参考图这样的双栏卡片",
                ReferenceImages = [att1]
            };

            // 1. Save & reload _studio-draft snapshot (StartDraftImages, RefineDraftImages, ChatMessages.ReferenceImages)
            var draftSnapshot = new StudioDraftSnapshot
            {
                StartDraftIdea = "双栏仪表盘",
                RefineDraftIdea = "微调配色",
                BriefMarkdown = "# 用途定位\n双栏仪表盘",
                Revisions = [rev],
                ChatMessages = [userChat],
                StartDraftImages = [att1],
                RefineDraftImages = [att2]
            };
            store.SaveCreateDraft(draftSnapshot);

            string rawDraftJson = await File.ReadAllTextAsync(Path.Combine(store.GetCreateDraftDirectory(), CustomWidgetStudioSessionStore.DraftFileName));
            Assert.DoesNotContain("fullFilePath", rawDraftJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"startDraftImages\"", rawDraftJson, StringComparison.Ordinal);
            Assert.Contains("\"refineDraftImages\"", rawDraftJson, StringComparison.Ordinal);
            Assert.Contains("\"referenceImages\"", rawDraftJson, StringComparison.Ordinal);

            StudioDraftSnapshot? loadedDraft = store.TryLoadCreateDraft();
            Assert.NotNull(loadedDraft);
            Assert.Single(loadedDraft!.StartDraftImages);
            Assert.Single(loadedDraft.RefineDraftImages);
            Assert.Single(loadedDraft.ChatMessages);
            Assert.Single(loadedDraft.ChatMessages[0].ReferenceImages);
            Assert.Equal(
                Path.Combine(draftAttachmentsDir, att1.FileName),
                loadedDraft.ChatMessages[0].ReferenceImages[0].FullFilePath);
            Assert.Equal(
                Path.Combine(draftAttachmentsDir, att2.FileName),
                loadedDraft.RefineDraftImages[0].FullFilePath);

            // 2. Promote create session to committed widget -> migrates studio-attachments/ and cleans _studio-draft/
            const string newWidgetId = "widget-vision-001";
            var chatList = new List<StudioChatMessage> { userChat };
            store.PromoteCreateSessionToWidget(
                newWidgetId,
                "# 用途定位\n双栏仪表盘",
                [rev with { IsCommitted = true }],
                chatList);

            Assert.False(Directory.Exists(store.GetCreateDraftDirectory()));
            string committedAttachmentPath = Path.Combine(store.GetWidgetAttachmentsDirectory(newWidgetId), att1.FileName);
            Assert.True(File.Exists(committedAttachmentPath));
            Assert.Equal(committedAttachmentPath, chatList[0].ReferenceImages[0].FullFilePath);

            // 3. Reload committed widget session -> studio-chat.json stays compact & re-hydrates FullFilePath
            string rawChatJson = await File.ReadAllTextAsync(Path.Combine(store.GetWidgetDirectory(newWidgetId), CustomWidgetStudioSessionStore.ChatFileName));
            Assert.DoesNotContain("fullFilePath", rawChatJson, StringComparison.OrdinalIgnoreCase);

            StudioLoadedSession loadedSession = store.LoadOrReconcileWidgetSession(newWidgetId, sampleManifest);
            Assert.Single(loadedSession.ChatMessages);
            Assert.Single(loadedSession.ChatMessages[0].ReferenceImages);
            Assert.Equal(committedAttachmentPath, loadedSession.ChatMessages[0].ReferenceImages[0].FullFilePath);

            // 4. .dbxwidget export excludes studio-chat.json and studio-attachments/
            string exportedPkgPath = Path.Combine(tempDir, "exported.dbxwidget");
            await CustomWidgetPackageService.ExportSharePackageFromBundleAsync(
                sampleManifest,
                rawLogicJs: null,
                locales: null,
                destinationPath: exportedPkgPath);
            using ZipArchive zip = ZipFile.OpenRead(exportedPkgPath);
            string[] zipEntries = zip.Entries.Select(static e => e.FullName).ToArray();
            Assert.Contains("manifest.json", zipEntries);
            Assert.DoesNotContain(zipEntries, static name =>
                name.Contains("studio-attachments", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("studio-chat.json", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("studio-draft.json", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Orchestrator_PassesUpToFourChatImageParts_AndRetainsThemAcrossInTurnAutoRepairRounds()
    {
        string tempDir = CreateTempDir();
        try
        {
            string stagingDir = Path.Combine(tempDir, StudioReferenceImageAttachment.SubdirectoryName);
            var fiveAttachments = new List<StudioReferenceImageAttachment>(5);
            for (int i = 0; i < 5; i++)
            {
                byte[] imgBytes = SynthesizeSolidColorBmpBytes(120 + (i * 8), 90, (byte)(20 + (i * 40)), 80, 160);
                StudioImageIngestResult res = await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                    imgBytes,
                    stagingDir,
                    $"shot-{i + 1}.bmp");
                Assert.True(res.Success);
                fiveAttachments.Add(res.Attachment!);
            }

            var credStore = new CustomWidgetAiCredentialStore(tempDir);
            credStore.Upsert(new AiProviderCredentialEntry(
                "openai",
                "sk-test-vision",
                CustomModel: "gpt-4o",
                ThinkingMode: "disabled"));
            var prefsStore = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));

            const string brokenManifestJson = """{"schemaVersion":1,"id":"custom.vision-repair","name":"Vision Metric Card","root":"main","elements":{"main":{"type":"Grid","columns":"*,*","children":["left","right"]},"left":{"type":"UnknownBrokenNode","column":0,"text":"CPU"},"right":{"type":"StatCard","column":1,"title":"RAM","value":"62%"}}}""";
            string round0WriteBundleArgs = JsonSerializer.Serialize(new Dictionary<string, object?> { ["manifestJson"] = brokenManifestJson });
            const string round0FinishArgs = """{"kind":"edit","reply":"Built grid from reference image.","changeSummary":"Create 2-col metric grid","briefUpdates":{"addConfirmed":["Two-column StatCard grid topology"],"addStylePreferences":["Fluent 2 accent & cyan semantic tokens"]}}""";

            const string round1EditArgs = """{"upsertElements":{"left":{"type":"StatCard","column":0,"title":"CPU","value":"34%","tone":"accent"}}}""";
            const string round1FinishArgs = """{"kind":"edit","reply":"Fixed StatCard element.","changeSummary":"Repair left StatCard","briefUpdates":{"addConfirmed":["Two-column StatCard grid topology"],"addStylePreferences":["Fluent 2 accent & cyan semantic tokens"]}}""";

            int httpCallCount = 0;
            var handler = new StubSseHttpMessageHandler((_, _) =>
            {
                int call = Interlocked.Increment(ref httpCallCount);
                string sse = call == 1
                    ? BuildNativeToolCallsSse([("call_wb", "write_bundle", round0WriteBundleArgs), ("call_f0", "finish_turn", round0FinishArgs)])
                    : BuildNativeToolCallsSse([("call_em", "edit_manifest", round1EditArgs), ("call_f1", "finish_turn", round1FinishArgs)]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            });

            var aiService = new DeskBoxAiService(credStore, prefsStore, new HttpClient(handler));
            var orchestrator = new StudioAiTurnOrchestrator(
                aiService,
                networkSourceEngine: null,
                diagnosticArchive: new CustomWidgetDiagnosticArchive(tempDir),
                preFlightProbe: new StudioPreFlightProbeService(null));

            var inspectedRounds = new List<(int RoundIndex, List<AiChatTurnMessage> Turns)>();
            orchestrator.OnRoundStructuredTurnsInspection = (roundIdx, turns) =>
                inspectedRounds.Add((roundIdx, turns.ToList()));

            StudioTurnResult turnResult = await orchestrator.RunStudioTurnAsync(
                providerId: "openai",
                userMessage: "Build this dashboard widget",
                uiLanguage: "en-US",
                referenceImages: fiveAttachments);

            Assert.True(turnResult.Success, turnResult.ErrorMessage);
            Assert.True(turnResult.WasAutoRepaired);
            Assert.Equal(2, httpCallCount);
            Assert.Equal(2, inspectedRounds.Count);

            // Both Round 0 (initial synthesis) and Round 1 (auto-repair round) keep structuredTurns[0] with 4 clamped AiChatImagePart items
            foreach ((int roundIdx, List<AiChatTurnMessage> roundTurns) in inspectedRounds)
            {
                Assert.NotEmpty(roundTurns);
                AiChatTurnMessage initialTurn = roundTurns[0];
                Assert.Equal("user", initialTurn.Role);
                Assert.NotNull(initialTurn.Images);
                Assert.Equal(StudioReferenceImageAttachment.MaxAttachmentsPerTurn, initialTurn.Images!.Count);
                Assert.All(initialTurn.Images, static img =>
                {
                    Assert.Equal("image/jpeg", img.MimeType);
                    Assert.False(string.IsNullOrWhiteSpace(img.Base64Data));
                    Assert.True(img.Width > 0 && img.Height > 0);
                });

                // Prompt includes Reference Image Translation Guide
                Assert.NotNull(initialTurn.Content);
                Assert.Contains("Reference Image Translation Guide", initialTurn.Content!, StringComparison.Ordinal);
                Assert.Contains("columnSpan", initialTurn.Content!, StringComparison.Ordinal);
                Assert.Contains("#1E1E2E", initialTurn.Content!, StringComparison.Ordinal);
                Assert.Contains("briefUpdates", initialTurn.Content!, StringComparison.Ordinal);

                // Short 1-liner with reference images must NOT trigger initial clarify-only directive
                Assert.DoesNotContain("Fast Requirement Confirmation", initialTurn.Content!, StringComparison.Ordinal);

                if (roundIdx == 1)
                {
                    Assert.Contains(roundTurns, static t => string.Equals(t.Role, "tool", StringComparison.Ordinal));
                }
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Compactor_ReplacesHistoricalImagesWithCompactTextMarker_WithoutBase64Bloat()
    {
        var attA = new StudioReferenceImageAttachment("ref-aaa111222333", "ref-aaa111222333.jpg", "image/jpeg", 1200, 800, 120_000, "a.png", @"C:\fake\ref-aaa111222333.jpg");
        var attB = new StudioReferenceImageAttachment("ref-bbb444555666", "ref-bbb444555666.png", "image/png", 800, 600, 90_000, "b.png", @"C:\fake\ref-bbb444555666.png");

        var history = new List<StudioChatMessage>
        {
            new()
            {
                Id = "m1",
                Role = "user",
                Kind = "prompt",
                Text = "按这两张图做成双栏监控卡片",
                ReferenceImages = [attA, attB]
            },
            new()
            {
                Id = "m2",
                Role = "assistant",
                Kind = "edit",
                Text = "已根据参考图生成双栏监控布局并写入 brief.md。"
            }
        };

        IReadOnlyList<StudioChatMessage> compactedZh = StudioContextCompactor.FilterAndClampRecentMessages(
            history,
            maxMessages: 6,
            uiLanguage: "zh-CN");
        Assert.Equal(2, compactedZh.Count);
        Assert.Contains("[附带参考图 ×2，布局结构已合入当前组件与 brief.md]", compactedZh[0].Text, StringComparison.Ordinal);
        Assert.Empty(compactedZh[0].ReferenceImages);

        IReadOnlyList<StudioChatMessage> compactedEn = StudioContextCompactor.FilterAndClampRecentMessages(
            [
                history[0] with { Text = "Match these two reference layouts" },
                history[1] with { Text = "Created two-column layout and updated brief.md." }
            ],
            maxMessages: 6,
            uiLanguage: "en-US");
        Assert.Contains("[Attached 2 reference image(s); layout structure recorded in brief.md & manifest]", compactedEn[0].Text, StringComparison.Ordinal);
        Assert.Empty(compactedEn[0].ReferenceImages);

        const string manifestJson = """{"schemaVersion":1,"id":"custom.compacted","name":"Compacted","root":"main","elements":{"main":{"type":"Stack","children":["t"]},"t":{"type":"Text","text":"Hi"}}}""";
        string followUpPromptZh = CustomWidgetTemplates.BuildStudioCoCreationUserPrompt(
            userMessage: "把右边的进度环改成紫色语义色",
            currentManifestJson: manifestJson,
            briefMarkdown: "# 用途定位\n双栏监控卡片\n\n## 已确认需求\n- 左右双栏 Grid 拓扑",
            recentMessages: history,
            uiLanguage: "zh-CN",
            referenceImageCount: 0);
        Assert.Contains("[附带参考图 ×2，布局结构已合入当前组件与 brief.md]", followUpPromptZh, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image/", followUpPromptZh, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("参考图视觉转译指南", followUpPromptZh, StringComparison.Ordinal);

        string slimRepairPrompt = StudioContextCompactor.BuildSlimRepairUserPrompt(
            userMessage: "请修复校验提示：未知属性",
            currentManifestJson: manifestJson,
            briefMarkdown: "# 用途定位\n双栏监控卡片",
            recentMessages: history,
            uiLanguage: "zh-CN");
        Assert.Contains("[附带参考图 ×2，布局结构已合入当前组件与 brief.md]", slimRepairPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image/", slimRepairPrompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpStudioContext_ExposesActiveAndRecentReferenceImages_AndUpdatesToolCatalog()
    {
        string tempDir = CreateTempDir();
        try
        {
            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var loc = new LocalizationService(settingsService);
            var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(tempDir, "studio-prefs.json"));
            var sessionStore = new CustomWidgetStudioSessionStore(tempDir);
            var session = new StudioSessionController(loc, prefs: prefs, sessionStore: sessionStore);

            string stagingDir = session.GetActiveAttachmentStagingDirectory();
            StudioReferenceImageAttachment activeComposerImg = (await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                SynthesizeSolidColorBmpBytes(300, 200, 40, 120, 220),
                stagingDir,
                "composer-paste.png")).Attachment!;
            StudioReferenceImageAttachment recentChatImg = (await StudioImageAttachmentProcessor.IngestFromBytesAsync(
                SynthesizeSolidColorBmpBytes(400, 260, 180, 90, 50),
                stagingDir,
                "chat-last-turn.png")).Attachment!;
            var missingDiskImg = new StudioReferenceImageAttachment(
                "ref-missing000000",
                "ref-missing000000.jpg",
                "image/jpeg",
                500,
                400,
                1024,
                "deleted.png",
                Path.Combine(stagingDir, "ref-missing000000.jpg"));

            Assert.True(session.TryAddComposerImage(activeComposerImg, isPreviewPage: false, out bool wasDup));
            Assert.False(wasDup);
            session.AppendChatMessage(new StudioChatMessage
            {
                Id = "u-prev",
                Role = "user",
                Kind = "prompt",
                Text = "参考上一张截图",
                ReferenceImages = [recentChatImg, activeComposerImg, missingDiskImg]
            });

            using var ctxStream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ctxStream))
            {
                writer.WriteStartObject();
                session.WriteStudioContextTo(writer, includeManifest: false, isWindowClosed: false);
                writer.WriteEndObject();
            }

            using JsonDocument ctxDoc = JsonDocument.Parse(ctxStream.ToArray());
            JsonElement refImagesArr = ctxDoc.RootElement.GetProperty("referenceImages");
            Assert.Equal(JsonValueKind.Array, refImagesArr.ValueKind);
            Assert.Equal(2, refImagesArr.GetArrayLength());

            JsonElement first = refImagesArr[0];
            Assert.Equal(activeComposerImg.Id, first.GetProperty("id").GetString());
            Assert.Equal(activeComposerImg.FullFilePath, first.GetProperty("path").GetString());
            Assert.Equal("image/jpeg", first.GetProperty("mimeType").GetString());
            Assert.Equal(300, first.GetProperty("width").GetInt32());
            Assert.Equal(200, first.GetProperty("height").GetInt32());
            Assert.Equal("composer-paste.png", first.GetProperty("displayName").GetString());

            JsonElement second = refImagesArr[1];
            Assert.Equal(recentChatImg.Id, second.GetProperty("id").GetString());
            Assert.Equal(recentChatImg.FullFilePath, second.GetProperty("path").GetString());

            // Verify MCP tools/list description mentions referenceImages on deskbox_get_studio_context
            string? toolsListJson = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            Assert.NotNull(toolsListJson);
            using JsonDocument toolsDoc = JsonDocument.Parse(toolsListJson!);
            JsonElement studioCtxTool = toolsDoc.RootElement
                .GetProperty("result")
                .GetProperty("tools")
                .EnumerateArray()
                .Single(static t => string.Equals(t.GetProperty("name").GetString(), "deskbox_get_studio_context", StringComparison.Ordinal));
            Assert.Contains("referenceImages", studioCtxTool.GetProperty("description").GetString()!, StringComparison.Ordinal);

            // Verify Agent MCP kickoff prompt embeds reference image file paths
            string agentPrompt = CustomWidgetAgentConnectorService.BuildStudioAgentMcpPrompt(
                userIdea: "Match this layout",
                uiLanguage: "en-US",
                referenceImages: [activeComposerImg]);
            Assert.Contains(activeComposerImg.FullFilePath!, agentPrompt, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task<byte[]> SynthesizePngBytesAsync(
        int width,
        int height,
        bool hasAlpha,
        bool noisy)
    {
        byte[] bgra = new byte[width * height * 4];
        uint state = 0x9E3779B9u;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = ((y * width) + x) * 4;
                if (noisy)
                {
                    state ^= state << 13;
                    state ^= state >> 17;
                    state ^= state << 5;
                    bgra[idx] = (byte)(state & 0xFF);
                    bgra[idx + 1] = (byte)((state >> 8) & 0xFF);
                    bgra[idx + 2] = (byte)((state >> 16) & 0xFF);
                }
                else
                {
                    bgra[idx] = (byte)((x * 255) / Math.Max(1, width - 1));
                    bgra[idx + 1] = (byte)((y * 255) / Math.Max(1, height - 1));
                    bgra[idx + 2] = 96;
                }

                bgra[idx + 3] = hasAlpha && ((x + y) % 3 == 0) ? (byte)112 : (byte)255;
            }
        }

        using var outStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            (uint)width,
            (uint)height,
            96.0,
            96.0,
            bgra);
        await encoder.FlushAsync();

        byte[] png = new byte[(int)outStream.Size];
        outStream.Seek(0);
        await outStream.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
        return png;
    }

    private static byte[] SynthesizeBmpBytes(int width, int height, bool noisy)
    {
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelBytesLen = rowStride * height;
        byte[] bmp = new byte[54 + pixelBytesLen];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytesLen);

        uint rng = 0xCAFEBABEu;
        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + (y * rowStride);
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + (x * 3);
                if (noisy)
                {
                    rng ^= rng << 13;
                    rng ^= rng >> 17;
                    rng ^= rng << 5;
                    bmp[px] = (byte)(rng & 0xFF);
                    bmp[px + 1] = (byte)((rng >> 8) & 0xFF);
                    bmp[px + 2] = (byte)((rng >> 16) & 0xFF);
                }
                else
                {
                    bmp[px] = (byte)(x & 0xFF);
                    bmp[px + 1] = (byte)(y & 0xFF);
                    bmp[px + 2] = 140;
                }
            }
        }

        return bmp;
    }

    private static byte[] SynthesizeSolidColorBmpBytes(int width, int height, byte b, byte g, byte r)
    {
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelBytesLen = rowStride * height;
        byte[] bmp = new byte[54 + pixelBytesLen];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytesLen);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + (y * rowStride);
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + (x * 3);
                bmp[px] = b;
                bmp[px + 1] = g;
                bmp[px + 2] = r;
            }
        }

        return bmp;
    }

    private static string BuildNativeToolCallsSse(IReadOnlyList<(string Id, string Name, string ArgsJson)> calls)
    {
        var sb = new StringBuilder();
        var toolCallsArr = calls.Select((c, idx) => new Dictionary<string, object?>
        {
            ["index"] = idx,
            ["id"] = c.Id,
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = c.Name,
                ["arguments"] = c.ArgsJson
            }
        }).ToArray();

        string chunk = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["choices"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["delta"] = new Dictionary<string, object?>
                    {
                        ["tool_calls"] = toolCallsArr
                    },
                    ["finish_reason"] = "tool_calls"
                }
            }
        });

        sb.Append("data: ").AppendLine(chunk).AppendLine().AppendLine("data: [DONE]").AppendLine();
        return sb.ToString();
    }

    [Fact]
    public void BuildChatRequestPayload_EmptyUserPromptWithStructuredTurns_OmitsRedundantEmptyUserTurn()
    {
        var resolved = new ResolvedAiInvocation(
            DeskBoxAiService.FindProviderPreset("openai"),
            "https://api.openai.com/v1/chat/completions",
            "gpt-4.1-mini",
            "sk-test",
            AiThinkingMode.Disabled,
            UsesCustomEndpoint: false);
        IReadOnlyList<AiChatTurnMessage> structuredTurns =
        [
            new AiChatTurnMessage("user", "Build a clock card"),
            new AiChatTurnMessage("assistant", "Working on it")
        ];

        byte[] payloadBytes = AiChatTransportClient.BuildChatRequestPayload(
            resolved,
            systemPrompt: "sys",
            userPrompt: string.Empty,
            stream: true,
            includeThinkingParams: false,
            isProbe: false,
            structuredTurns: structuredTurns);

        using JsonDocument doc = JsonDocument.Parse(payloadBytes);
        JsonElement messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("Build a clock card", messages[1].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dbx-img-pipe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StubSseHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
