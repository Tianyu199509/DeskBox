using System.Globalization;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetTemplateV2RuntimeTests
{
    [Fact]
    public void AllTemplatesUseSchemaOneAndAdvertiseTheirRuntimeDependencies()
    {
        var dependencies = new Dictionary<string, string>
        {
            ["sys-pulse"] = "system.usageHistory",
            ["ai-pulse"] = "ai.usageHistory",
            ["countdown"] = "countdown.draft",
            ["world-clock"] = "clock.transitions",
            ["dev-toolbox"] = "text.securePassword"
        };
        foreach (string id in CustomWidgetTemplates.BuiltInTemplateIds)
        {
            var bundle = CustomWidgetTemplates.GetTemplateBundle(id);
            var doc = JsonNode.Parse(bundle.ManifestJson)!.AsObject();
            Assert.Equal("2.0.0", doc["version"]!.ToString());
            Assert.Equal(1, doc["schemaVersion"]!.GetValue<int>());
            Assert.True(JsonNode.DeepEquals(doc, JsonNode.Parse(WidgetFeatureRequirements.Stamp(bundle.ManifestJson))),
                $"Export must retain the same runtime requirements for {id}.");
            if (dependencies.TryGetValue(id, out var feature))
                Assert.Contains(feature, WidgetFeatureRequirements.Detect(doc));
        }
        Assert.False(LocalizationService.IsPureSettingsUiKey("Settings.Nav.AiSettings"));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1234, "1.2K")]
    [InlineData(1_000_000, "1.0M")]
    [InlineData(5_290_000, "5.3M")]
    [InlineData(1_275_000_000, "1.3B")]
    public void AiUsagePreservesDecimalPrecision(long tokens, string label) =>
        Assert.Equal(label, CustomWidgetAiMonitorEngine.FormatCompactTokens(tokens));

    [Fact]
    public void SystemHistoryUsesMeasuredSamplesAndSeparatesBothNetworkDirections()
    {
        var metrics = new CustomWidgetSystemMetricsSnapshot
        {
            CpuHistory = [13, 32, 45, double.NaN],
            NetHistory = [80, 160, 4],
            NetUploadHistory = [0.5, 1.875]
        };
        Assert.Equal("30", metrics.ResolveToken("cpu.average"));
        Assert.Equal("45", metrics.ResolveToken("cpu.peak"));
        Assert.Equal("20.0 MB/s", metrics.ResolveToken("net.downPeak"));
        Assert.Equal("240 KB/s", metrics.ResolveToken("net.upPeak"));
        Assert.Equal(metrics.NetHistory, metrics.ResolveHistory("$sys.net.history"));
        Assert.Equal(metrics.NetUploadHistory, metrics.ResolveHistory("$sys.net.upHistory"));
        var cold = new CustomWidgetSystemMetricsSnapshot { CpuPercent = 41 };
        Assert.Equal("41", cold.ResolveToken("cpu.average"));
        Assert.Equal("—", cold.ResolveToken("net.upPeak"));
    }

    [Fact]
    public void AdapterChangesAndCounterResetsAreNotRecordedAsTrafficPeaks()
    {
        var tracker = new WidgetNetworkThroughput();
        Guid wired = Guid.NewGuid();
        Guid wifi = Guid.NewGuid();
        tracker.Pending[wired] = (2000, 5000);
        Assert.False(tracker.Commit(0).HasDelta);
        Assert.False(tracker.IsDue(90));
        tracker.Pending[wired] = (4000, 6000);
        tracker.Pending[wifi] = (1_000_000, 200_000);
        Assert.Equal((1000d, 500d, true), tracker.Commit(2000));

        tracker.Pending[wifi] = (1_000_200, 200_050);
        Assert.Equal((200d, 50d, true), tracker.Commit(3000));
        tracker.Pending[wired] = (20_000, 10_000);
        tracker.Pending[wifi] = (15, 50);
        Assert.False(tracker.Commit(4000).HasDelta);

        tracker.Reset();
        tracker.Pending[wifi] = (42_000, 500);
        Assert.False(tracker.Commit(5000).HasDelta);
        tracker.Pending[wifi] = (42_000, 500);
        Assert.Equal((0d, 0d, true), tracker.Commit(6000));
    }

    [Theory]
    [InlineData("999", 99, "accent")]
    [InlineData("95", 94, "accent")]
    [InlineData("85", 90, "warning")]
    [InlineData("85", 96, "danger")]
    public void DiskWarningsFollowTheConfiguredThreshold(string threshold, int usage, string tone)
    {
        var doc = JsonNode.Parse(CustomWidgetTemplates.GetTemplateBundle("sys-pulse").ManifestJson)!;
        string color = doc["elements"]!["prog_drive_usage"]!["color"]!.ToString();
        var ctx = new CustomWidgetEvaluationContext
        {
            Settings = new Dictionary<string, string> { ["warnThreshold"] = threshold },
            CurrentItem = new CustomWidgetRecord { Fields = { ["percent"] = usage.ToString() } }
        };
        Assert.Equal(tone, CustomWidgetExpressionEvaluator.Interpolate(color, ctx));
    }

    [Fact]
    public void AiHistoryRetainsSmallTokenCountsAndProvidesErrorRecovery()
    {
        var snapshot = CustomWidgetAiMonitorSnapshot.Empty;
        var ctx = new CustomWidgetEvaluationContext
        {
            AiMonitor = snapshot with
            {
                LocalSummary = snapshot.LocalSummary with { Last28Days = [new(new DateOnly(2026, 2, 3), 19, 0.01)] }
            }
        };
        Assert.True(CustomWidgetExpressionEvaluator.TryResolveVirtualCollection("$ai.dailyTrend", ctx, out var history));
        Assert.Equal("0.019", Assert.Single(history).GetField("value"));
        var days = Enumerable.Range(1, 16)
            .Select(day => new CustomWidgetAiDailyBucket(new DateOnly(2026, 3, day), day * 1000, day))
            .ToArray();
        var range = ctx with { AiMonitor = snapshot with { LocalSummary = snapshot.LocalSummary with { Last28Days = days } } };
        Assert.True(CustomWidgetExpressionEvaluator.TryResolveVirtualCollection("$ai.recentUsage", range, out var recent));
        Assert.Equal(14, recent.Count);
        Assert.Equal("2026-03-16", recent[0].GetField("date"));
        Assert.Equal("2026-03-03", recent[^1].GetField("date"));
        Assert.Equal("133K", CustomWidgetExpressionEvaluator.Interpolate("${$ai.trendTokens}", range));
        Assert.Equal("$133.00", CustomWidgetExpressionEvaluator.Interpolate("${$ai.trendCost}", range));
        var doc = JsonNode.Parse(CustomWidgetTemplates.GetTemplateBundle("ai-pulse").ManifestJson)!;
        var repair = doc["elements"]!["proverrorright"]!;
        Assert.Equal("Button", repair["type"]!.ToString());
        Assert.Equal("__ai_credentials", repair["popover"]!.ToString());
    }

    [Fact]
    public async Task PrivatePackagesCarryBothOptOutFormatsWithoutWritingToTheSystemClipboard()
    {
        var view = ClipboardAccess.PrivateTextPackage("sample").GetView();
        Assert.True(view.Contains(ClipboardAccess.PrivateTextFormat));
        Assert.True(view.Contains(ClipboardAccess.ExcludeFromMonitoring));
        Assert.Equal("sample", await view.GetTextAsync());
    }

    [Fact]
    public void PasswordActionOnlyCopiesAndNeverReturnsTheSecretToScriptState()
    {
        for (int i = 0; i < 32; ++i)
        {
            string secret = WidgetPasswordGenerator.Create();
            Assert.Equal(20, secret.Length);
            Assert.Contains(secret, char.IsAsciiLetterLower);
            Assert.Contains(secret, char.IsAsciiLetterUpper);
            Assert.Contains(secret, char.IsAsciiDigit);
            Assert.Contains(secret, c => !char.IsAsciiLetterOrDigit(c));
        }

        var toolbox = CustomWidgetTemplates.GetTemplateBundle("dev-toolbox");
        var view = CustomWidgetManifestParser.Parse(toolbox.ManifestJson).Manifest!.View;
        var copy = Assert.Single(view.EnumerateAllNodes().SelectMany(n => n.OnClick),
            a => a.Type == "text.transform" && a.Format == "securePassword");
        Assert.Equal("copy", copy.Mode);
        Assert.Null(copy.Key);
        Assert.False(CustomWidgetUtilityEngine.IsSupportedTextTransform(copy.Format));
        Assert.False(new WidgetPreviewRuntime().Check("text.transform"));
    }

    [Fact]
    public void OnlyLocalTimerAndCalendarActionsAreReplayable()
    {
        foreach (string op in new[] { "pomodoro.extend", "pomodoro.setPhase", "pomodoro.skip",
                     "countdown.pin", "countdown.delete", "countdown.upsert" })
            Assert.True(new WidgetPreviewRuntime().Check(op), op);
        foreach (string op in new[] { "audio.play", "ai.run", "todo.add", "clipboard.copy", "url.open" })
            Assert.False(new WidgetPreviewRuntime().Check(op), op);
    }

    [Theory]
    [InlineData(null, 300, 900)]
    [InlineData("invalid", 300, 900)]
    [InlineData(" 2M ", 120, 120)]
    [InlineData("0m", 60, 60)]
    [InlineData("1", 10, 10)]
    [InlineData("121m", 7200, 7200)]
    [InlineData("8000", 7200, 7200)]
    public async Task TimerActionsShareDurationBoundsButKeepDistinctDefaults(
        string? value, int extension, int snooze)
    {
        using var fixture = new LocalPreview();
        var clock = new WidgetPreviewRuntime { Now = DateTimeOffset.UnixEpoch.AddDays(20000) };
        using var vm = fixture.Create(clock);
        vm.ApplyPreviewBundle("""
            {"schemaVersion":1,"id":"custom.test-duration","name":"Timer","root":"clock",
             "elements":{"clock":{"type":"Text","text":"Timer"}}}
            """, null);
        vm.StateInternal[CustomWidgetPomodoroEngine.KeyRemainingSec] = "30";
        vm.StateInternal[CustomWidgetPomodoroEngine.KeySedentaryDue] = "1";

        await vm.ExecuteActionsAsync([new("pomodoro.extend", Value: value), new("pomodoro.sedentarySnooze", Value: value)]);

        Assert.Equal((30 + extension).ToString(CultureInfo.InvariantCulture),
            vm.State[CustomWidgetPomodoroEngine.KeyRemainingSec]);
        Assert.Equal(clock.Now.AddSeconds(snooze).UtcTicks.ToString(CultureInfo.InvariantCulture),
            vm.State[CustomWidgetPomodoroEngine.KeySedentaryEndUtcTicks]);
    }

    [Fact]
    public async Task RejectedPasswordActionCannotPopulateTransformOutputOrRunItsSuccessChain()
    {
        using var fixture = new LocalPreview();
        using var vm = fixture.Create();
        vm.ApplyPreviewBundle("""
            {"schemaVersion":1,"id":"custom.test-password","name":"Tool","root":"tool",
             "elements":{"tool":{"type":"Text","text":"Tool"}}}
            """, null);
        vm.StateInternal["transformOutput"] = "previous";

        await vm.ExecuteActionsAsync([new("text.transform", Format: "securePassword", Mode: "display",
            Then: [new("state.set", Key: "copied", Value: "true")])]);

        Assert.Equal("previous", vm.State["transformOutput"]);
        Assert.DoesNotContain("copied", vm.State.Keys);
    }

    [Fact]
    public async Task HiddenSoundscapeKeepsItsDeadlineButStopsTickingWhenSilentOrSuspended()
    {
        using var fixture = new LocalPreview();
        using var vm = fixture.Create();
        vm.ApplyPreviewBundle("""
            {"schemaVersion":1,"id":"custom.sound-timer","name":"Timer",
             "script":{"entry":"logic.js","tickIntervalMs":1000},"root":"clock",
             "elements":{"clock":{"type":"Text","text":"Timer"}}}
            """, "export function onTick(ctx){ctx.computed.now = ctx.env.nowMs;}");
        vm.OnWindowVisibilityChanged(false);
        Assert.Equal(0, vm.ResolveEffectiveScriptTickIntervalMs());
        // The in-memory mirror channel exercises the real playback flag without playing sound.
        Assert.True(vm.AudioService.PlayTrack("ambient", "mirror:noise:rain", loop: true));
        Assert.Equal(1000, vm.ResolveEffectiveScriptTickIntervalMs());
        vm.SetPowerSuspended(true);
        Assert.Equal(0, vm.ResolveEffectiveScriptTickIntervalMs());
        vm.SetPowerSuspended(false);
        await vm.ExecuteActionsAsync([new("audio.stop", Id: "ambient")]);
        Assert.False(vm.IsAmbientAudioPlaying);
        Assert.Equal(0, vm.ResolveEffectiveScriptTickIntervalMs());
    }

    [Fact]
    public async Task InvalidCalendarDraftKeepsTitleAndCannotRunItsSuccessChain()
    {
        using var fixture = new LocalPreview();
        using var vm = fixture.Create();
        vm.ApplyPreviewBundle("""
            {"schemaVersion":1,"id":"custom.test-date","name":"Countdown","collections":{"events":{"maxItems":1}},
             "state":{"draftTitle":"Launch","draftDate":"2026-02-29","saved":false},
             "root":"day","elements":{"day":{"type":"Text","text":"Date"}}}
            """, null);
        CustomWidgetActionSpec save = new("countdown.upsert", Mode: "strict",
            Then: [new("state.set", Key: "saved", Value: "true")]);
        await vm.ExecuteActionsAsync([save]);
        Assert.Empty(vm.Collections["events"]);
        Assert.Equal("Launch", vm.State["draftTitle"]);
        Assert.Equal("false", vm.State["saved"]);
        await vm.ExecuteActionsAsync([new("state.set", Key: "draftDate", Value: "2028-02-29"), save]);
        Assert.Single(vm.Collections["events"]);
        Assert.Equal("true", vm.State["saved"]);
        await vm.ExecuteActionsAsync([new("state.set", Key: "draftTitle", Value: "Second"), save]);
        Assert.Equal("Launch", Assert.Single(vm.Collections["events"]).GetField("title"));
        Assert.Equal("Second", vm.State["draftTitle"]);
    }

    [Fact]
    public async Task FolderResultsRespectSnapshotLockAndCancellationBeforePublishing()
    {
        using var fixture = new LocalPreview();
        using var vm = fixture.Create();
        var source = new CustomWidgetSourceSpec("localFolder", Id: "photos", TargetCollection: "slides");
        var result = new CustomWidgetDirectoryListOutcome(true, null, "photos", []);
        using var started = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        Task<bool>? pending = null;
        vm.RunWithHeadlessStateGate(() =>
        {
            pending = Task.Run(() =>
            {
                started.Set();
                return LocalSourcePayloadHelper.ApplyLocalFolderSourceOutcomeAsync(vm, source, result, cancellation.Token);
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            cancellation.Cancel();
            Assert.DoesNotContain("slides", vm.Collections.Keys);
        });
        Assert.False(await pending!);
        Assert.DoesNotContain("folderItemCount", vm.State.Keys);
        long revision = vm.CollectionsMutationVersion;
        Assert.True(await LocalSourcePayloadHelper.ApplyLocalFolderSourceOutcomeAsync(vm, source, result, CancellationToken.None));
        Assert.Equal("0", vm.State["folderItemCount"]);
        Assert.Empty(vm.Collections["slides"]);
        Assert.True(vm.CollectionsMutationVersion > revision);
    }

    private sealed class LocalPreview : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("DeskBoxTemplateV2");
        public CustomWidgetViewModel Create(WidgetPreviewRuntime? runtime = null)
        {
            var settings = new SettingsService(Path.Combine(_dir.FullName, "settings.json"));
            return new CustomWidgetViewModel(
                new WidgetConfig { Id = "preview", Name = "Preview", WidgetKind = WidgetKind.Custom },
                new LocalizationService(settings), new CustomWidgetDataStore("preview", _dir.FullName),
                isPreviewOnly: true, settingsService: settings) { PreviewRuntime = runtime };
        }
        public void Dispose() => _dir.Delete(true);
    }
}