using System.Text.Json.Nodes;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class SettingsHostStorageCommitTests
{
    [Theory]
    [InlineData("immediate")]
    [InlineData("debounced")]
    [InlineData("newer")]
    [InlineData("refused")]
    public async Task ResidentResumeDuringAppearanceSaveReachesTheHostWithoutAnotherPush(string scenario)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        string path = Path.Combine(mirror, "settings.json");
        main.LocalPersistCompleted += _ => File.Copy(Primary, path, overwrite: true);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int posts = 0;
        void Post()
        {
            Interlocked.Increment(ref posts);
            ready.TrySetResult();
        }
        host.Settings.Theme = "Dark";
        host.SaveDebounced(notifySubscribers: false);
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
        Assert.True(await main.SaveCheckedAsync());
        Assert.True(host.HasPendingSave);
        Assert.False(host.IsHostReloadEcho(SettingsIpcReloadPayload.Compose(100, null)));
        Assert.False(await host.TryReloadFromPushAsync(Post));
        Assert.False(await host.TryReloadFromPushAsync(Post));
        Assert.Equal(0, posts);
        if (scenario == "refused")
        {
            using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.False(await host.FlushPendingSaveAsync());
            Assert.NotNull(host.LastPersistenceFailure);
            Assert.False(await host.TryReloadFromPushAsync(Post));
            Assert.Equal("Dark", host.Settings.Theme);
            Assert.Equal(0, posts);
        }
        if (scenario != "debounced") Assert.True(await host.FlushPendingSaveAsync());
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, posts);
        Assert.False(host.HasPendingSave);
        Assert.True(main.Settings.ClipboardRecordingEnabled);
        Assert.Equal("Dark", main.Settings.Theme);
        string echo = SettingsIpcReloadPayload.Compose(101, host.LatestOutboundCommitId);
        Assert.True(host.IsHostReloadEcho(echo));
        if (scenario == "newer")
        {
            // The dispatch was queued. Another edit wins before it runs.
            host.Settings.Theme = "Light";
            host.SaveDebounced(notifySubscribers: false);
            Assert.False(await host.TryReloadFromPushAsync(Post));
            Assert.True(await host.FlushPendingSaveAsync());
            Assert.Equal(2, posts);
            Assert.True(host.IsHostReloadEcho(echo));
        }
        int changes = 0;
        host.SettingsChanged += () => changes++;
        Assert.True(await host.TryReloadFromPushAsync(Post));
        Assert.Equal(1, changes);
        Assert.True(host.Settings.ClipboardRecordingEnabled);
        Assert.Equal(scenario == "newer" ? "Light" : "Dark", host.Settings.Theme);
        Assert.Equal(host.Settings.Theme, (await OpenMainAsync()).Settings.Theme);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("export")]
    [InlineData("recording")]
    [InlineData("backup")]
    [InlineData("desktop")]
    [InlineData("shortcut")]
    [InlineData("privacy")]
    [InlineData("details")]
    [InlineData("header")]
    public async Task ReturningToTheSameValueSupersedesAnEarlierEditOfTheSameGroup(string group)
    {
        var now = DateTimeOffset.UtcNow;
        void Choose(SettingsService owner, bool on)
        {
            var settings = owner.Settings;
            switch (group)
            {
                case "sync": settings.SyncMappedWidgetShortcuts = on; break;
                case "export": settings.CustomWidgetExportRootPath = on ? Export : ""; break;
                case "recording": ClipboardRecordingPolicy.SetRecordingByUser(settings.Clipboard, on); break;
                case "backup": settings.ClipboardIncludeInAutomaticBackup = on; break;
                case "desktop":
                    settings.DesktopAutoOrganizationEnabled = on;
                    settings.DesktopAutoOrganizePublicShortcuts = on;
                    settings.DesktopPublicShortcutsBaselineUtc = on ? now : null;
                    break;
                case "shortcut":
                    settings.DesktopShortcutAutoUpdateEnabled = on;
                    settings.DesktopShortcutAutoUpdateBaselineUtc = on ? now : null;
                    break;
                case "privacy": settings.Search.SearchDesktopPrivacyMask = on; break;
                case "details": settings.Search.SearchShowDetailsPane = on; break;
                case "header": settings.Search.SearchShowSortHeader = on; break;
                default: throw new ArgumentOutOfRangeException(nameof(group));
            }
        }

        var main = await OpenMainAsync();
        Choose(main, false);
        Assert.True(await main.SaveCheckedAsync());
        var before = SettingsHostPreferences.Read(main.Settings);
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        Choose(host, true);
        Choose(main, true);
        Assert.True(await main.SaveCheckedAsync());
        Assert.NotEqual(before, SettingsHostPreferences.Read(main.Settings));
        Choose(main, false);
        Assert.True(await main.SaveCheckedAsync());
        Assert.Equal(before, SettingsHostPreferences.Read(main.Settings));

        if (group is "privacy" or "details" or "header")
        {
            Assert.True(await host.FlushPendingSaveAsync());
            Assert.False(host.NeedsPreferenceConfirmation);
        }
        else
        {
            Assert.False(await host.FlushPendingSaveAsync());
            Assert.True(host.NeedsPreferenceConfirmation);
        }
        Assert.Equal(before, SettingsHostPreferences.Read(main.Settings));
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.Equal(before, SettingsHostPreferences.Read(host.Settings));
        Assert.Equal(before, SettingsHostPreferences.Read((await OpenMainAsync()).Settings));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtectedPipeWriteRequiresACompleteVersionForEveryGroup(bool omitAll)
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        string[] frame = host.BeginHostWrite().Body.Split('\n', 4);
        var payload = JsonNode.Parse(frame[3])!.AsObject();
        if (omitAll) Assert.True(payload.Remove("hostPreferenceVersions"));
        else Assert.True(payload["hostPreferenceVersions"]!.AsObject().Remove("recording"));
        frame[3] = payload.ToJsonString();
        Assert.False((await client.RequestAsync(SettingsIpcMethods.SettingsCommit,
            "1\n" + string.Join('\n', frame))).Ok);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        Assert.False((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
    }

    [Theory]
    [InlineData("unsaved")]
    [InlineData("stale-file")]
    [InlineData("restart")]
    [InlineData("unavailable")]
    [InlineData("unsubmitted-draft")]
    public async Task ReloadRequiresMatchingDiskValuesAndAStableResident(string situation)
    {
        var main = await OpenMainAsync();
        var mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            if (situation == "unavailable") return (false, null, "unavailable");
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var before = host.Settings;
        main.Settings.Theme = "Light";
        Assert.True(await main.SaveCheckedAsync());
        File.Copy(Primary, Path.Combine(mirror, "settings.json"));
        if (situation is "unsaved" or "stale-file")
        {
            ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
            if (situation == "stale-file") Assert.True(await main.SaveCheckedAsync());
        }
        if (situation == "restart") main = await OpenMainAsync();
        if (situation == "unsubmitted-draft") host.Settings.SyncMappedWidgetShortcuts = false;

        Assert.False(await host.TryReloadFromDiskAsync());
        Assert.Same(before, host.Settings);
        Assert.Equal(situation != "unsubmitted-draft", host.Settings.SyncMappedWidgetShortcuts);
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.Equal(0, host.LatestOutboundCommitId);
        Assert.Null(host.LastPersistenceFailure);
    }

    [Theory]
    [InlineData("reload")]
    [InlineData("preview")]
    [InlineData("edit")]
    public async Task LateStatusCannotReplaceANewerReloadOrUserEdit(string newer)
    {
        var main = await OpenMainAsync();
        var mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        string path = Path.Combine(mirror, "settings.json");
        var queried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            var result = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (queried.TrySetResult()) await reply.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            return result;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        main.Settings.Theme = "Light";
        Assert.True(await main.SaveCheckedAsync());
        File.Copy(Primary, path);
        int posts = 0;
        var first = host.TryReloadFromPushAsync(() => Interlocked.Increment(ref posts));
        Task<bool>? second = null;
        try
        {
            await queried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (newer == "reload")
            {
                main.Settings.Theme = "Dark";
                ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
                Assert.True(await main.SaveCheckedAsync());
                File.Copy(Primary, path, overwrite: true);
                second = host.TryReloadFromDiskAsync();
            }
            else
            {
                host.Settings.Theme = "Dark";
                if (newer == "preview") host.NotifyAppearancePreviewNow();
                else Editor(host).SyncMappedWidgetShortcuts = false;
            }
        }
        finally { reply.TrySetResult(); }
        Assert.False(await first);
        if (second is not null) Assert.True(await second);
        Assert.Equal("Dark", host.Settings.Theme);
        Assert.Equal(newer == "reload", host.Settings.ClipboardRecordingEnabled);
        Assert.Equal(newer != "edit", host.Settings.SyncMappedWidgetShortcuts);
        if (newer == "edit") Assert.True(await host.FlushPendingSaveAsync());
        Assert.Equal(newer == "edit" ? 1 : 0, Volatile.Read(ref posts));
    }

    private sealed class PausedDispatcher : SynchronizationContext
    {
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state) =>
            _ = Resume.Task.ContinueWith(_ => callback(state), TaskScheduler.Default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingHostCanFlushANewerPauseWhileTheFirstSaveWaitsForTheDispatcher(bool loseReceipt)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            var applied = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (sent.TrySetResult())
            {
                await answer.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (loseReceipt) return (false, null, "lost");
            }
            return applied;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        int changes = 0;
        host.SettingsChanged += () => Interlocked.Increment(ref changes);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        var dispatcher = new PausedDispatcher();
        var prior = SynchronizationContext.Current;
        Task<bool> first;
        try
        {
            SynchronizationContext.SetSynchronizationContext(dispatcher);
            first = host.SaveCheckedAsync();
        }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }

        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.Settings.ClipboardRecordingEnabled);
            ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, false);
            // The window's close handler waits on this worker while the
            // original click's UI continuation cannot run.
            var closing = Task.Run(() => host.FlushPendingSaveAsync());
            answer.TrySetResult();
            Assert.True(await closing.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, Volatile.Read(ref changes));
            Assert.False(host.HasPendingSave);
            Assert.False(host.NeedsPreferenceConfirmation);
            Assert.False((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
        }
        finally
        {
            answer.TrySetResult();
            dispatcher.Resume.TrySetResult();
        }
        Assert.Equal(!loseReceipt, await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(loseReceipt ? 0 : 1, Volatile.Read(ref changes));
    }

    [Fact]
    public async Task CanceledSignOutKeepsTheSettingsWindowAndConfirmationFlushesOnlyTheFinalEdit()
    {
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml.cs"));
        Assert.Contains("return _hostSession.Handle(message, wParam, ExitForSessionEnd);", source, StringComparison.Ordinal);
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var session = new AppLifecycleRecoveryWatcher.SessionEnd();
        int exits = 0;
        Task<bool>? flush = null;
        void ExitForSessionEnd()
        {
            exits++;
            flush = Task.Run(() => host.FlushPendingSaveAsync());
        }

        host.Settings.Theme = "Dark";
        Assert.Equal((nint)1, session.Handle(0x0011, 0, ExitForSessionEnd));
        Assert.Equal((nint)0, session.Handle(0x0016, 0, ExitForSessionEnd));
        Assert.Equal(0, exits);
        Assert.Null(flush);
        host.Settings.Theme = "Light";
        host.Settings.SyncMappedWidgetShortcuts = false;
        Assert.Equal((nint)1, session.Handle(0x0011, 0, ExitForSessionEnd));
        Assert.Equal((nint)0, session.Handle(0x0016, 1, ExitForSessionEnd));
        Assert.Equal((nint)0, session.Handle(0x0016, 1, ExitForSessionEnd));
        Assert.Equal(1, exits);
        Assert.True(await flush!.WaitAsync(TimeSpan.FromSeconds(5)));
        var cold = await OpenMainAsync();
        Assert.Equal("Light", cold.Settings.Theme);
        Assert.False(cold.CommittedMappedShortcutSync);
    }
}
