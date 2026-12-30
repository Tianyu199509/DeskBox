using System.Net;
using System.Text;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class NewsRssUpgradeTests
{
    [Fact]
    public void DefaultFinanceUsesTheSmallerFeedWithoutRewritingExplicitLegacySubscriptions()
    {
        const string legacy = "https://rss.huxiu.com/";
        const string finance = "https://www.chinanews.com.cn/rss/finance.xml";
        var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.NewsRssStarterId, "zh-CN");
        var script = CustomWidgetScriptEngine.Compile(bundle.LogicJs).Compiled!;
        var manifest = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!;
        foreach (var (preset, active, custom, expected) in new[]
                 {
                     ("auto", "finance", "", finance),
                     (legacy, "finance", "", legacy),
                     ("custom", "custom", legacy, legacy)
                 })
        {
            var state = new Dictionary<string, string>(manifest.State)
            {
                ["activeChannelKey"] = active, ["syncedSettingsFeed"] = $"{preset}|{custom}"
            };
            var projection = CustomWidgetScriptEngine.Execute(script, "onInit", new CustomWidgetScriptExecutionInput
            {
                State = state, I18n = bundle.Locales!.Locales["zh-CN"], CultureName = "zh-CN",
                Settings = new Dictionary<string, string> { ["presetFeed"] = preset, ["feedUrl"] = custom }
            });
            Assert.True(projection.IsSuccess, projection.ErrorMessage);
            Assert.Equal(expected, projection.Computed["feedUrl"].GetString());
            Assert.Empty(projection.DispatchedActions);
        }
    }

    [Fact]
    public async Task ReadStateAndBookmarksSurviveChannelChangesAndBatchUndoIsScoped()
    {
        using var reader = await Reader.OpenAsync();
        var vm = reader.Vm;
        string key = vm.Computed["leadKey"].GetString()!;
        await reader.Run("openLeadReader");
        Assert.Equal("A long headline", vm.State["readerTitle"]);
        Assert.Equal("Alpha & Beta", vm.State["readerSummary"]);
        await reader.Run("toggleSaved", ("key", key));
        Assert.Single(vm.Collections["savedArticles"]);
        await reader.Run("changeView", ("view", "unread"));
        Assert.Single(vm.Computed["streamRows"].EnumerateArray());
        await reader.Run("markVisibleRead");
        Assert.Empty(vm.Computed["streamRows"].EnumerateArray());
        await reader.Run("markVisibleRead");
        var restored = Assert.Single(vm.Computed["streamRows"].EnumerateArray());
        Assert.Equal("Other story", restored.GetProperty("title").GetString());

        await reader.Run("selectChannel", ("slot", "slot1"));
        await reader.WaitForFeed("techcrunch.com");
        await reader.Run("changeView", ("view", "saved"));
        var bookmark = Assert.Single(vm.Computed["streamRows"].EnumerateArray());
        Assert.Equal(key, bookmark.GetProperty("key").GetString());
        Assert.Equal("A long headline", bookmark.GetProperty("title").GetString());
        await reader.Run("toggleSaved", ("key", key));
        Assert.Empty(vm.Collections["savedArticles"]);
    }

    [Fact]
    public async Task SubscribeValidatesInputBeforeSwitchingAndKeepsSeparateCustomSources()
    {
        using var reader = await Reader.OpenAsync();
        var vm = reader.Vm;
        reader.Draft("not a feed");
        await reader.Run("subscribe");
        Assert.Equal("true", vm.State["feedInvalid"]);
        Assert.Equal("hn", vm.State["activeChannelKey"]);
        Assert.Equal(2, vm.Collections["articles"].Count);
        reader.Draft("feed://first.example/rss");
        await reader.Run("subscribe");
        await reader.WaitForFeed("first.example");
        Assert.Equal("custom", vm.State["activeChannelKey"]);
        Assert.Equal("https://first.example/rss", vm.Computed["feedUrl"].GetString());
        var first = Assert.Single(vm.Collections["subscriptions"]);
        var oldSpec = Assert.Single(vm.ManifestInternal.Sources);
        string oldKey = vm.CapabilityHost.Network.BuildRuntimeNetworkSourceKey(oldSpec);
        var oldResult = reader.Engine.TryLoadCachedOutcome(oldSpec, "https://first.example/rss");
        Assert.NotNull(oldResult);

        reader.Draft("https://second.example/atom");
        await reader.Run("subscribe");
        await reader.WaitForFeed("second.example");
        Assert.Equal(2, vm.Collections["subscriptions"].Count);
        await reader.Run("openLeadReader");
        Assert.Equal(FeedResponses.LongTitle, vm.State["readerTitle"]);
        Assert.Equal("https://second.example/story", vm.State["readerUrl"]);
        vm.CapabilityHost.Network.ApplyNetworkOutcomeOnUi(oldSpec, oldResult!, oldKey);
        Assert.Equal("second.example", vm.State["feedTitle"]);
        await reader.Run("requestUnsubscribe", ("id", first.Id));
        await reader.Run("cancelUnsubscribe");
        Assert.Equal(2, vm.Collections["subscriptions"].Count);
        await reader.Run("requestUnsubscribe", ("id", first.Id));
        await reader.Run("confirmUnsubscribe");
        Assert.Equal("https://second.example/atom", Assert.Single(vm.Collections["subscriptions"]).GetField("url"));
        await reader.Run("requestUnsubscribe", ("id", vm.Collections["subscriptions"][0].Id));
        await reader.Run("confirmUnsubscribe");
        Assert.Empty(vm.Collections["subscriptions"]);
        Assert.Equal("hn", vm.State["activeChannelKey"]);
        Assert.Equal("https://hnrss.org/frontpage", vm.Computed["feedUrl"].GetString());
    }

    [Fact]
    public async Task ExplicitNetworkDenialDoesNotFetchOrInventHeadlines()
    {
        using var reader = await Reader.OpenAsync(denyNetwork: true);
        Assert.Equal(0, reader.RequestCount);
        Assert.Equal("error", reader.Vm.State["sourceStatus"]);
        Assert.Equal("permission", reader.Vm.State["sourceErrorKind"]);
        Assert.Equal("true", reader.Vm.Computed["showSourceWarning"].GetString());
        Assert.Empty(reader.Vm.Computed["streamRows"].EnumerateArray());
        Assert.Equal("false", reader.Vm.Computed["hasLead"].GetString());
    }

    [Fact]
    public async Task OversizedResponseExplainsTheLimitWithoutLosingPreviousStories()
    {
        using var reader = await Reader.OpenAsync();
        reader.RespondWith(new string('x', CustomWidgetNetworkSecurity.MaxResponseBytes + 1));
        Assert.False(await reader.Vm.RefreshNetworkSourcesNowAsync("mainFeed", isManualUserAction: true));
        Assert.Equal("too_large", reader.Vm.State["sourceErrorKind"]);
        Assert.Contains("1 MB", reader.Vm.Computed["errorText"].GetString());
        Assert.Equal("A long headline", reader.Vm.Computed["leadTitle"].GetString());
        Assert.Equal(2, reader.Vm.Collections["articles"].Count);
    }

    [Fact]
    public async Task FailedAndInvalidRefreshPreserveCacheWhileEmptyFeedsReplaceIt()
    {
        var temp = Directory.CreateTempSubdirectory("DeskBox-rss-v2-cache-");
        try
        {
            var script = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.NewsRssStarterId);
            var spec = Assert.Single(CustomWidgetManifestParser.Parse(script.ManifestJson).Manifest!.Sources);
            using var handler = new FeedResponses();
            var engine = new CustomWidgetNetworkSourceEngine(temp.FullName, handler);
            const string url = "https://feeds.example/feed";
            var first = await engine.FetchAsync(spec, url);
            Assert.True(first.Succeeded);
            Assert.Equal(2, first.Items.Count);
            foreach (var bad in new[] { "", "<html><head><title>Unavailable</title></head></html>",
                         "<rss></rss>", "<status>Blocked</status>", "<feed><entry></feed>",
                         "<feed>" + string.Concat(Enumerable.Repeat("<entry><title>Done</title></entry>", 16)) + "<broken>" })
            {
                handler.Body = bad;
                var result = await engine.FetchAsync(spec, url);
                Assert.False(result.Succeeded);
                Assert.Equal(2, engine.TryLoadCachedOutcome(spec, url)!.Items.Count);
                Assert.DoesNotContain("Blocked", result.ErrorMessage);
            }
            foreach (var valid in new[] { "<rss><channel><title>Empty</title></channel></rss>",
                         "<feed xmlns='http://www.w3.org/2005/Atom'><title>Empty</title></feed>" })
            {
                handler.Body = valid;
                var result = await engine.FetchAsync(spec, url);
                Assert.True(result.Succeeded, result.ErrorMessage);
                Assert.Empty(result.Items);
                Assert.Empty(engine.TryLoadCachedOutcome(spec, url)!.Items);
                Assert.Equal("", result.StateUpdates["topHeadline"].GetString());
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void FailureStatesUseLocalizedPlainCopyAndNeverSubstituteDemoArticles()
    {
        foreach (var locale in new[] { "zh-CN", "en-US" })
        {
            var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.NewsRssStarterId, locale);
            var manifest = CustomWidgetManifestParser.Parse(bundle.ManifestJson).Manifest!;
            var script = CustomWidgetScriptEngine.Compile(bundle.LogicJs).Compiled!;
            var translations = bundle.Locales!.Locales[locale];
            foreach (var (kind, key) in new[]
                     {
                         ("permission", "permissionDenied"), ("invalid_feed", "invalidFeed"),
                         ("invalid_url", "invalidUrl"), ("too_large", "feedTooLarge"), ("network", "syncErrorFallback")
                     })
            {
                var state = new Dictionary<string, string>(manifest.State)
                {
                    ["sourceStatus"] = "error", ["sourceErrorKind"] = kind,
                    ["sourceError"] = @"<error>C:\personal\file.xml</error>"
                };
                var result = CustomWidgetScriptEngine.Execute(script, "onInit", new CustomWidgetScriptExecutionInput
                {
                    State = state, I18n = translations, CultureName = locale
                });
                Assert.True(result.IsSuccess, result.ErrorMessage);
                Assert.Equal("false", result.Computed["hasLead"].GetString());
                Assert.Empty(result.Computed["streamRows"].EnumerateArray());
                Assert.Equal(translations[key], result.Computed["errorText"].GetString());
                Assert.Equal(translations[key], result.Computed["capsuleSummary"].GetString());
            }
        }
    }

    private sealed class Reader : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-rss-v2-");
        private readonly FeedResponses _handler = new();
        public int RequestCount => _handler.RequestCount;
        public CustomWidgetNetworkSourceEngine Engine { get; }
        public CustomWidgetViewModel Vm { get; }
        private readonly CustomWidgetDataStore _store;

        private Reader()
        {
            var settings = new SettingsService(Path.Combine(_root.FullName, "settings.json"));
            settings.Settings.Language = "en-US";
            var localization = new LocalizationService(settings);
            _store = new CustomWidgetDataStore("rss-test", _root.FullName);
            Engine = new CustomWidgetNetworkSourceEngine(Path.Combine(_root.FullName, "cache"), _handler);
            Vm = new CustomWidgetViewModel(new WidgetConfig { Id = "rss-test", WidgetKind = WidgetKind.Custom },
                localization, _store, isPreviewOnly: true, networkSourceEngine: Engine, settingsService: settings);
        }

        public static async Task<Reader> OpenAsync(bool denyNetwork = false)
        {
            var reader = new Reader();
            try
            {
                if (denyNetwork)
                {
                    var trust = new CustomWidgetTrustStore(reader._root.FullName);
                    trust.SetPermissionOverride("rss-test", CustomWidgetPermissionKind.PublicNetwork, false);
                    trust.SetPermissionOverride("rss-test", CustomWidgetPermissionKind.LocalNetwork, false);
                    reader.Vm.TrustStoreOverride = trust;
                }
                var bundle = CustomWidgetTemplates.GetTemplateBundle(CustomWidgetTemplates.NewsRssStarterId, "en-US");
                await reader._store.WriteWorkspaceBundleAsync(bundle.ManifestJson, bundle.LogicJs, locales: bundle.Locales);
                await reader.Vm.InitializeAsync();
                if (!denyNetwork) await reader.WaitForFeed("hnrss.org");
                return reader;
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        public Task Run(string fn, params (string Key, string Value)[] args) =>
            Vm.ExecuteActionsAsync([new CustomWidgetActionSpec("script.run", Fn: fn,
                Args: args.ToDictionary(pair => pair.Key, pair => pair.Value))]);

        public void Draft(string text) => Vm.SetStateValueWithoutRebuild("state.feedDraft", text, notifyLiveBindings: true);

        public void RespondWith(string xml) => _handler.Body = xml;

        public async Task WaitForFeed(string host)
        {
            for (int i = 0; i < 100; i++)
            {
                if (Vm.State["feedTitle"] == host && Vm.State["sourceStatus"] == "ok" &&
                    Vm.Computed.TryGetValue("leadKey", out var key) && !string.IsNullOrEmpty(key.GetString())) return;
                await Task.Delay(10);
            }
            Assert.Equal(host, Vm.State["feedTitle"]);
            Assert.Equal("ok", Vm.State["sourceStatus"]);
            Assert.False(string.IsNullOrEmpty(Vm.Computed["leadKey"].GetString()));
        }

        public void Dispose()
        {
            Vm.Dispose();
            _handler.Dispose();
            _root.Delete(recursive: true);
        }
    }

    private sealed class FeedResponses : HttpMessageHandler
    {
        internal static readonly string LongTitle = new('a', 215);
        internal string? Body { get; set; }
        internal int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            string root = request.RequestUri!.Host;
            var xml = Body ?? (root == "second.example" ? $"""
                <feed xmlns="http://www.w3.org/2005/Atom">
                  <title>{root}</title>
                  <entry><id>1</id><title>{LongTitle}</title><summary>Long form</summary><link href="/story" /></entry>
                </feed>
                """ : $"""
                <rss version="2.0">
                  <channel>
                    <title>{root}</title>
                    <item><guid>1</guid><title>A long headline</title><description>Alpha &amp; Beta</description><link>https://{root}/one</link></item>
                    <item><guid>2</guid><title>Other story</title><link>https://{root}/two</link></item>
                  </channel>
                </rss>
                """);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/rss+xml")
            });
        }
    }
}
