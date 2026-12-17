using System.Net;
using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioLongConversationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // A deterministic model lets this exercise the real streaming transport, gates and
    // session storage over many turns without credentials, network access, or billing.
    private sealed class ScriptedModel : HttpMessageHandler
    {
        internal int Turn;
        internal bool ReadOnly;
        internal string LastUser = "";
        internal string PackIndex = "";
        internal Dictionary<string, object> Changes = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            using var wire = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token));
            var messages = wire.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            // The delivery check has no tools. Only inspect the actual conversation request.
            if (!wire.RootElement.TryGetProperty("tools",out _))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(
                    JsonSerializer.Serialize(new {choices=new[]{new{message=new{role="assistant",content="""{"delivery":"present"}"""},finish_reason="stop"}}}),
                    Encoding.UTF8,"application/json") };
            LastUser = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            PackIndex = messages[1].GetProperty("content").GetString()!;
            var finish = new Dictionary<string, object>(Changes)
            {
                ["kind"] = ReadOnly ? "answer" : "edit",
                ["reply"] = $"回合 {Turn}"
            };
            var calls = new List<object>();
            void Tool(string name, object args) => calls.Add(new
            {
                index = calls.Count, id = $"id-{Turn}-{calls.Count}", type = "function",
                function = new { name, arguments = JsonSerializer.Serialize(args) }
            });
            if (!ReadOnly)
            {
                if (Turn == 1)
                {
                    Tool("write_bundle", new { manifest = new { schemaVersion = 1, id = "custom.session", name = "项目",
                        state = new { query = "" }, collections = new { entries = new { fields = new[] { "title" }, maxItems = 50 } },
                        root = "main", elements = new
                        {
                            main = new { type = "Stack", children = new[] { "title", "entries" } },
                            title = new { type = "Text", text = "版本 1" },
                            entries = new { type = "List", items = "entries", itemTemplate = "row" },
                            row = new { type = "Text", text = "${$item.title}" }
                        } } });
                }
                else
                {
                    var upsert = new Dictionary<string, object> { ["title"] = new { text = $"版本 {Turn}" } };
                    if (Turn == 8)
                    {
                        upsert["main"] = new { children = new[] { "title", "search", "entries" } };
                        upsert["search"] = new { type = "Input", bind = "state.query", placeholder = "筛选" };
                        upsert["entries"] = new { filter = "!state.query || ($item.title || '').toLowerCase().includes(state.query.toLowerCase())" };
                    }
                    Tool("edit_manifest", new { upsertElements = upsert });
                }
            }
            Tool("finish_turn", finish);
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = "tool_calls" } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public async Task TwentyTurns_KeepDecisionsAcrossResumeAndUndo_WithoutResendingArchivedHistory()
    {
        string dir = Directory.CreateTempSubdirectory("studio-20-turn-").FullName;
        try
        {
            using var credentials = new CustomWidgetAiCredentialStore(dir);
            credentials.Upsert(new AiProviderCredentialEntry("openai", "unit-test", CustomEndpoint: "https://fixture.invalid/v1/chat/completions", CustomModel: "gpt-4.1", ThinkingMode: "disabled"));
            using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(dir, "prefs.json"));
            var store = new CustomWidgetStudioSessionStore(dir);
            var loc = new LocalizationService(new SettingsService(Path.Combine(dir, "settings.json")));
            StudioSessionController Open() => new(loc, prefs: prefs, sessionStore: store);
            var session = Open();
            using var model = new ScriptedModel();
            using var client = new HttpClient(model);
            var gen = new CustomWidgetAiGeneratorService(new DeskBoxAiService(credentials, prefs, client));
            string[] packs = ["forms-and-inputs", "layout-and-overlays", "lists-and-collections", "network-and-feeds"];
            int beforeChange = -1;
            for (int turn = 1; turn <= 20; turn++)
            {
                model.Turn = turn;
                model.ReadOnly = turn is 6 or 11 or 16;
                string user = turn switch
                {
                    1 => "建立项目，引用标记 FIRST_RAW_ONLY",
                    2 => "只能手动刷新，暂时先做筛选，提醒稍后再做",
                    8 => "增加搜索输入框，按标题筛选集合",
                    14 => "将后续刷新方案改为每小时自动刷新",
                    _ => model.ReadOnly ? $"解释当前版本 {turn}" : $"把版本标签改成 {turn}"
                };
                model.Changes = turn switch
                {
                    1 => new() { ["briefPurpose"] = "项目看板" },
                    2 => new() { ["addConfirmed"] = new[] { "只允许手动刷新" }, ["addNextSteps"] = new[] { "做筛选", "做提醒" }, ["addOpenQuestions"] = new[] { "验证空数据" } },
                    8 => new() { ["completeSteps"] = new[] { "做筛选" } },
                    14 => new() { ["removeNotes"] = new[] { "只允许手动刷新" }, ["addConfirmed"] = new[] { "每小时刷新" } },
                    16 => new() { ["addConfirmed"] = new[] { "未确认的建议" } },
                    _ => new()
                };
                if (turn == 14) beforeChange = session.RevisionIndex;
                var res = await gen.RunStudioTurnAsync("openai", user, currentManifestJson: session.CurrentManifestJson,
                    briefMarkdown: session.BriefMarkdown, recentMessages: session.ChatMessages, sessionCapabilityPackIds: packs,
                    turnIntent: model.ReadOnly ? StudioTurnIntent.Answer : StudioTurnIntent.Edit, uiLanguage: "zh-CN");
                Assert.True(res.Success, res.ErrorMessage);
                Assert.True(model.PackIndex.Length < 500);
                if (turn == 14 || turn == 20)
                {
                    Assert.Contains("只允许手动刷新", model.LastUser);
                    Assert.DoesNotContain("FIRST_RAW_ONLY", model.LastUser);
                }
                session.AppendChatMessage(new StudioChatMessage { Id = "u"+turn, Role = "user", Kind = "prompt", Text = user });
                string? revision = null;
                if (model.ReadOnly)
                {
                    Assert.Null(res.BriefUpdates);
                    Assert.Empty(res.ManifestJson);
                }
                else
                {
                    revision = session.AddRevision(res.ManifestJson, $"v{turn}", true).RevisionId;
                    session.MergeTurnBriefUpdates(res.BriefUpdates, res.ParseResult?.Manifest, user);
                }
                session.AppendChatMessage(new StudioChatMessage { Id = "a"+turn, Role = "assistant", Kind = res.Kind,
                    Text = res.Reply, LinkedRevisionId = revision });
                if (turn == 2)
                {
                    var b = CustomWidgetStudioSessionStore.ParseBriefMarkdown(session.BriefMarkdown);
                    session.BriefMarkdown = CustomWidgetStudioSessionStore.FormatBriefMarkdown(b with { PinnedConstraints = ["保留数据"] });
                    session.StampCurrentBrief();
                }
                if (turn == 14)
                {
                    var changed = CustomWidgetStudioSessionStore.ParseBriefMarkdown(session.BriefMarkdown);
                    Assert.DoesNotContain("只允许手动刷新", changed.ConfirmedRequirements);
                    Assert.Contains("每小时刷新", changed.ConfirmedRequirements);
                }
                if (turn == 16)
                {
                    session.PersistActiveDraftIfDirty();
                    session = Open();
                    Assert.True(session.RestoreDraftState(store.TryLoadCreateDraft()!));
                    Assert.True(session.IsPendingStepContinuation("继续"));
                    Assert.False(session.IsPendingStepContinuation("继续讨论两个方案"));
                    Assert.True(session.SelectRevisionIndex(beforeChange));
                    var previous = CustomWidgetStudioSessionStore.ParseBriefMarkdown(session.BriefMarkdown);
                    Assert.Contains("只允许手动刷新", previous.ConfirmedRequirements);
                    Assert.DoesNotContain("每小时刷新", previous.ConfirmedRequirements);
                    Assert.Contains(session.ChatMessages, m => m.Id == "a16" && m.IsSuperseded);
                }
            }

            using var artifact = JsonDocument.Parse(session.CurrentManifestJson!);
            var elements = artifact.RootElement.GetProperty("elements");
            Assert.Equal("state.query", elements.GetProperty("search").GetProperty("bind").GetString());
            Assert.Contains("state.query", elements.GetProperty("entries").GetProperty("filter").GetString());
            Assert.Equal("版本 20", elements.GetProperty("title").GetProperty("text").GetString());
            var brief = CustomWidgetStudioSessionStore.ParseBriefMarkdown(session.BriefMarkdown);
            Assert.Equal(["做提醒"], brief.NextSteps);
            Assert.Equal(["做筛选"], brief.CompletedSteps);
            Assert.Equal(["验证空数据"], brief.OpenQuestions);
            Assert.Equal(["保留数据"], brief.PinnedConstraints);
            Assert.DoesNotContain("未确认的建议", session.BriefMarkdown);
            Assert.InRange(session.ChatMessages.Count, 1, 16);
            int expandedChars = CustomWidgetCapabilityRegistry.BuildCachedCapabilityPrefixMessage(packs, true, out _).Length;
            output.WriteLine($"20-turn transport replay: legacy pack contracts {expandedChars} chars; actual wire index {model.PackIndex.Length} chars; live messages {session.ChatMessages.Count}.");

            var archived = new List<StudioChatMessage>();
            string? head = session.ChatMessages[0].EarlierPageId;
            store.PromoteCreateSessionToWidget("saved", session.BriefMarkdown, session.Revisions, session.ChatMessages);
            while (head is not null)
            {
                var page = store.ReadHistoryPage("saved", head);
                Assert.InRange(page.Count, 1, 8);
                archived.AddRange(page);
                head = page[0].EarlierPageId;
            }
            Assert.Contains(archived, m => m.Text.Contains("FIRST_RAW_ONLY", StringComparison.Ordinal));
            var source = Assert.Single(archived.Where(m => m.Id == "u2"));
            Assert.Contains("+ 只允许手动刷新", source.DecisionChanges);
            Assert.NotNull(source.DecisionRevisionId);
            Assert.Equal(40, archived.Concat(session.ChatMessages).Select(m=>m.Id).Distinct().Count());
            Assert.Empty(store.ReadHistoryPage("saved", "../unrelated"));
            store.ClearWidgetCoCreationHistory("saved");
            Assert.Empty(store.ReadHistoryPage("saved", session.ChatMessages[0].EarlierPageId));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void DurableDecisions_RetainEarlyConstraintsWhenTwentyIndependentEditsAccumulate()
    {
        var brief = new CustomWidgetDesignBrief { Purpose = "Portfolio" };
        for (int i = 1; i <= 20; i++)
            brief = CustomWidgetStudioSessionStore.ApplyBriefUpdates(brief, new StudioBriefUpdateSpec
            {
                AddConfirmed = [$"rule {i} · " + new string('约', 95)],
                AddRejected = [$"excluded {i}"]
            });
        var disk = CustomWidgetStudioSessionStore.FormatBriefMarkdown(brief);
        var recovered = CustomWidgetStudioSessionStore.ParseBriefMarkdown(disk);
        Assert.Equal(brief.ConfirmedRequirements, recovered.ConfirmedRequirements);
        Assert.Equal(brief.RejectedIdeas, recovered.RejectedIdeas);
        var wire = CustomWidgetStudioSessionStore.CompactBriefForTurn(disk, true);
        Assert.Contains(brief.ConfirmedRequirements[0], wire);
        Assert.Contains(brief.RejectedIdeas[^1], wire);
    }

    [Fact]
    public void ArchivePromotion_PreservesImageReferencesAndDiscardsOnlyUncommittedPages()
    {
        string dir = Directory.CreateTempSubdirectory("studio-pages-").FullName;
        try
        {
            var store = new CustomWidgetStudioSessionStore(dir);
            var imageDir = store.GetCreateDraftAttachmentsDirectory();
            Directory.CreateDirectory(imageDir);
            string name = "reference.png";
            File.WriteAllBytes(Path.Combine(imageDir, name), [1, 2, 3]);
            var pageId = store.ArchiveChatPage(null, [new StudioChatMessage
            {
                Id = "u1", Role = "user", Kind = "prompt", Text = "original",
                ReferenceImages = [new StudioReferenceImageAttachment("one", name, "image/png", 1, 1, 3)]
            }]);
            var tail = new StudioChatMessage { Id = "u2", Role = "user", Kind = "prompt", Text = "follow-up", EarlierPageId = pageId };
            store.PromoteCreateSessionToWidget("saved", null, [], [tail]);
            string orphan = store.ArchiveChatPage("saved", [tail]);
            store.DiscardWidgetDraft("saved");
            Assert.Empty(store.ReadHistoryPage("saved", orphan));
            var msg = Assert.Single(store.ReadHistoryPage("saved", pageId));
            var image = Assert.Single(msg.ReferenceImages);
            Assert.True(File.Exists(image.FullFilePath));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(image.FullFilePath!));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void DiscardWidgetDraft_PreservesCommittedAttachmentsWhenArchivedPageIsUnreadable()
    {
        string dir = Directory.CreateTempSubdirectory("studio-unreadable-history-").FullName;
        try
        {
            var store = new CustomWidgetStudioSessionStore(dir);
            var imageDir = store.GetCreateDraftAttachmentsDirectory();
            Directory.CreateDirectory(imageDir);
            const string name = "reference.png";
            File.WriteAllBytes(Path.Combine(imageDir, name), [1, 2, 3]);
            var pageId = store.ArchiveChatPage(null, [new StudioChatMessage
            {
                Id = "u1", Role = "user", Kind = "prompt", Text = "original",
                ReferenceImages = [new StudioReferenceImageAttachment("one", name, "image/png", 1, 1, 3)]
            }]);
            var tail = new StudioChatMessage { Id = "u2", Role = "user", Kind = "prompt", Text = "follow-up", EarlierPageId = pageId };
            store.PromoteCreateSessionToWidget("saved", null, [], [tail]);
            var page = Assert.Single(store.ReadHistoryPage("saved", pageId));
            var file = Assert.Single(page.ReferenceImages).FullFilePath!;
            string archive = Assert.Single(Directory.GetFiles(dir, pageId + ".json", SearchOption.AllDirectories));
            File.WriteAllText(archive, "{");
            store.DiscardWidgetDraft("saved");
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task PressureCompactsBeforeFirstRequestAndKeepsCurrentPromptAndPinnedRule()
    {
        string dir = Directory.CreateTempSubdirectory("studio-pressure-").FullName;
        try
        {
            using var credentials = new CustomWidgetAiCredentialStore(dir);
            credentials.Upsert(new AiProviderCredentialEntry("openai", "unit-test", CustomEndpoint: "https://fixture.invalid/v1/chat/completions",
                CustomModel: "gpt-4.1", ThinkingMode: "disabled", ContextWindowMode: "32k"));
            using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(dir, "prefs.json"));
            using var model = new ScriptedModel { ReadOnly = true };
            using var client = new HttpClient(model);
            var generator = new CustomWidgetAiGeneratorService(new DeskBoxAiService(credentials, prefs, client));
            var history = Enumerable.Range(1, 4).Select(i => new StudioChatMessage
                { Id = "h"+i, Kind = "answer", Role = "assistant", Text = "HISTORY_MARKER_"+i }).ToList();
            string prompt = "解释这段内容：" + new string('x', 73500) + " END_CURRENT";
            var result = await generator.RunStudioTurnAsync("openai", prompt, recentMessages: history,
                briefMarkdown: "## Pinned constraints\n- MANUAL_ONLY", turnIntent: StudioTurnIntent.Answer);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Contains(prompt, model.LastUser);
            Assert.Contains("MANUAL_ONLY", model.LastUser);
            Assert.Contains("HISTORY_MARKER_3", model.LastUser);
            Assert.DoesNotContain("HISTORY_MARKER_2", model.LastUser);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void CompactWireHistory_KeepsUserImageAndCompleteLatestToolTransaction()
    {
        var image = new AiChatImagePart("image/png", "AA==");
        var messages = new List<AiChatTurnMessage> { new("user", "original", Images: [image]) };
        for (int i = 0; i < 5; i++)
        {
            messages.Add(new("assistant", "", ToolCalls: [new("call"+i, "read_workspace", "{}")]));
            messages.Add(new("tool", new string('a', 2048), ToolCallId: "call"+i, ToolName: "read_workspace"));
        }
        var updated = StudioContextCompactor.ReplaceImagePrompt(messages, "current request and pinned decisions");
        var compact = StudioContextCompactor.FitRecentToolExchanges(updated, 5120);
        Assert.Equal(3, compact.Count);
        Assert.Equal("current request and pinned decisions", compact[0].Content);
        Assert.Same(image, Assert.Single(compact[0].Images!));
        Assert.Equal("call4", Assert.Single(compact[1].ToolCalls!).Id);
        Assert.Equal("call4", compact[2].ToolCallId);
        Assert.Equal("original", messages[0].Content);
        Assert.Equal(11, messages.Count);
    }

    [Fact]
    public void LargeDraft_RecoversLatestMetadataWithoutRewritingRevisionBodies()
    {
        string dir = Directory.CreateTempSubdirectory("studio-draft-overlay-").FullName;
        try
        {
            var store = new CustomWidgetStudioSessionStore(dir);
            string payload = new string('a', 72000);
            var rev = new StudioPersistedRevision { RevisionId = "r1", Source = "ai", ChangeSummary = "first",
                ManifestSha256 = "first", ManifestJson = payload };
            var draft = new StudioDraftSnapshot { Revisions = [rev, rev with { RevisionId = "r2" }], SelectedRevisionIndex = 1 };
            store.SaveCreateDraft(draft);
            string basePath = Path.Combine(store.GetCreateDraftDirectory(), CustomWidgetStudioSessionStore.DraftFileName);
            string original = File.ReadAllText(basePath);
            store.SaveCreateDraft(draft with { RefineDraftIdea = "next", SelectedRevisionIndex = 0, BriefMarkdown = "pinned constraints" });
            Assert.Equal(original, File.ReadAllText(basePath));
            var recovered = new CustomWidgetStudioSessionStore(dir).TryLoadCreateDraft();
            Assert.NotNull(recovered);
            Assert.Equal("next", recovered.RefineDraftIdea);
            Assert.Equal(0, recovered.SelectedRevisionIndex);
            Assert.Equal("pinned constraints", recovered.BriefMarkdown);
            Assert.Equal(["r1","r2"], recovered.Revisions.Select(r => r.RevisionId));
            Assert.Equal(payload, recovered.Revisions[1].ManifestJson);

            // Another writer replaces the base: the obsolete overlay must not override its metadata.
            new CustomWidgetStudioSessionStore(dir).SaveCreateDraft(draft with { RefineDraftIdea = "replacement" });
            Assert.Equal("replacement", store.TryLoadCreateDraft()!.RefineDraftIdea);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void WidgetRuntime_LastConsumerReleasesService_WithoutDisposingInjectedClients()
    {
        var first = WidgetAiRuntime.Acquire();
        var action = WidgetAiRuntime.Acquire();
        Assert.Same(first.Service, action.Service);
        var credentials = first.Service.CredentialStore;
        Assert.False(credentials.HasFileWatcher);
        EventHandler observer = (_, _) => { };
        credentials.CredentialsChanged += observer;
        Assert.True(credentials.HasFileWatcher);
        credentials.CredentialsChanged -= observer;
        Assert.False(credentials.HasFileWatcher);
        first.Dispose();
        first.Dispose();
        Assert.True(WidgetAiRuntime.IsActive);
        action.Dispose();
        Assert.False(WidgetAiRuntime.IsActive);
        using var client = new HttpClient();
        var injected = new DeskBoxAiService(httpClient: client);
        using (var lease = WidgetAiRuntime.Acquire(injected))
            Assert.Same(injected, lease.Service);
        Assert.False(WidgetAiRuntime.IsActive);
        Assert.NotNull(client.DefaultRequestHeaders);
    }
}
