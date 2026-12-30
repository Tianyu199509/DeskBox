using System.Text.Json.Nodes;
using DeskBox.Contracts;
using DeskBox.Features.Search;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class SettingsHostStorageCommitTests
{
    private static SearchSettingsCoordinator SearchEditor(SettingsService settings) =>
        new(settings, new LocalizationService(settings), () => null, () => null, () => null, _ => { });

    [Theory]
    [InlineData("mask")]
    [InlineData("details")]
    [InlineData("header")]
    public async Task TwoWidgetClicksNotifyTheHostOnceWithoutRewritingTheFileBeforeItsNextClick(string field)
    {
        var main = await OpenMainAsync();
        Assert.True(await main.SaveCheckedAsync());
        long writes = main.SettingsFileWriteCountForTesting;
        var router = new SettingsIpcMethodRouter(main, null, null);
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var notifications = new List<string>();
        main.LocalPersistCompleted += id =>
        {
            File.Copy(Primary, Path.Combine(_root, "mirror", "settings.json"), true);
            notifications.Add(SettingsIpcReloadPayload.Compose(id, router.LastAppliedHostCommitId));
        };
        SearchPreferenceChange Choose(bool changed) => field switch
        {
            "mask" => new(DesktopPrivacyMask: changed),
            "details" => new(ShowDetailsPane: !changed),
            _ => new(ShowSortHeader: changed)
        };
        using var widget = SearchEditor(main);
        widget.UpdatePreferences(Choose(true));
        widget.UpdatePreferences(Choose(false));
        // SaveAsync uses the debounce's same-byte skip path.
        await main.SaveAsync(notifySubscribers: false);
        await main.SaveAsync(notifySubscribers: false);
        Assert.Equal(writes, main.SettingsFileWriteCountForTesting);
        Assert.False(host.IsHostReloadEcho(Assert.Single(notifications)));
        Assert.True(await host.TryReloadFromPushAsync(() => { }));

        using var editor = SearchEditor(host);
        editor.UpdatePreferences(Choose(true));
        var intended = editor.Read().Preferences;
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.Equal(2, notifications.Count);
        Assert.True(host.IsHostReloadEcho(notifications[1]));
        using var cold = SearchEditor(await OpenMainAsync());
        Assert.Equal(intended, cold.Read().Preferences);
        Assert.Equal(intended, editor.Read().Preferences);
    }

    [Fact]
    public void AWriteOvertakenByAWidgetEditCannotConsumeItsPendingReload()
    {
        var session = new HostPreferenceSession();
        var live = new AppSettings();
        var encoded = SettingsHostPreferences.Read(live);
        session.ObserveSaved(encoded, live);
        Assert.False(session.TakeSearchReload());
        live.SearchDesktopPrivacyMask = !live.SearchDesktopPrivacyMask;
        session.ObserveLocal(live);
        session.ObserveSaved(encoded, live);
        Assert.False(session.TakeSearchReload());
        session.ObserveSaved(SettingsHostPreferences.Read(live), live);
        Assert.True(session.TakeSearchReload());
        Assert.False(session.TakeSearchReload());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("mask")]
    [InlineData("details")]
    [InlineData("header")]
    [InlineData("newer-edit")]
    public async Task OnlyAMergedWidgetChangeRefreshesTheActiveSearchEditorAfterTheLatestWrite(string scenario)
    {
        var main = await OpenMainAsync();
        string mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pushed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SettingsIpcServer.Start(pipe, async (method, payload, cancellation) =>
        {
            var result = await router.DispatchAsync(method, payload, cancellation);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            return result;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        main.LocalPersistCompleted += id =>
        {
            File.Copy(Primary, Path.Combine(mirror, "settings.json"), true);
            _ = server.SendEventAsync(SettingsIpcMethods.SettingsReloaded,
                SettingsIpcReloadPayload.Compose(id, router.LastAppliedHostCommitId));
        };
        client.EventReceived += (method, payload) =>
        {
            if (method == SettingsIpcMethods.SettingsReloaded) pushed.TrySetResult(payload);
        };
        using var editor = SearchEditor(host);
        var errors = new List<Exception>();
        using var view = new SearchSettingsViewModel(editor, action => { action(); return true; }, errors.Add);
        view.Activate();
        await view.PendingOperation;
        view.UpdatePreferences(new(OpenOnSingleClick: true));
        // The resident click is still in its debounce. The host commit
        // writes both changes, so a later identical save can skip the file.
        if (scenario is "mask" or "newer-edit") main.EditSearchSettings(s => s.SearchDesktopPrivacyMask = true);
        if (scenario == "details") main.EditSearchSettings(s => s.SearchShowDetailsPane = false);
        if (scenario == "header") main.EditSearchSettings(s => s.SearchShowSortHeader = true);

        int posts = 0;
        void PostReload() => Interlocked.Increment(ref posts);
        Task<bool> first = host.FlushPendingSaveAsync();
        Task<bool>? newer = null;
        try
        {
            bool echo = host.IsHostReloadEcho(await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(scenario == "none", echo);
            if (!echo) Assert.False(await host.TryReloadFromPushAsync(PostReload));
            Assert.Equal(0, Volatile.Read(ref posts));
            if (scenario == "newer-edit")
            {
                view.UpdatePreferences(new(OpenOnSingleClick: false, ShowSortHeader: true));
                newer = host.FlushPendingSaveAsync();
            }
        }
        finally { release.TrySetResult(); }
        Assert.True(await first);
        if (newer is not null) Assert.True(await newer);
        Assert.Equal(scenario == "none" ? 0 : 1, Volatile.Read(ref posts));
        if (posts != 0) Assert.True(await host.TryReloadFromPushAsync(PostReload));
        var shown = view.State.Preferences;
        Assert.Equal(scenario is "mask" or "newer-edit", shown.DesktopPrivacyMask);
        Assert.Equal(scenario != "details", shown.ShowDetailsPane);
        Assert.Equal(scenario is "header" or "newer-edit", shown.ShowSortHeader);
        Assert.Equal(scenario != "newer-edit", shown.OpenOnSingleClick);
        using var cold = SearchEditor(await OpenMainAsync());
        Assert.Equal(cold.Read().Preferences, shown);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResidentSearchChangesSurviveAnOlderHostRequestAndPreview(bool changePrivacyInHost, bool loseReceipt)
    {
        var main = await OpenMainAsync();
        var mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        main.LocalPersistCompleted += _ => File.Copy(Primary, Path.Combine(mirror, "settings.json"), true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            bool first = entered.TrySetResult();
            if (first) await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            var result = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            return first && loseReceipt ? (false, null, "lost") : result;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        using var editor = SearchEditor(host);
        using var widget = SearchEditor(main);
        editor.UpdatePreferences(new(OpenOnSingleClick: true, DesktopPrivacyMask: changePrivacyInHost ? true : null));
        string stale = host.SerializeCurrentSettings();
        var write = host.FlushPendingSaveAsync();
        int posts = 0;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!changePrivacyInHost) widget.UpdatePreferences(new(DesktopPrivacyMask: true));
            main.EditSearchSettings(s => s.SearchShowDetailsPane = false);
            main.SaveDebounced(notifySubscribers: false);
            main.EditSearchSettings(s => s.SearchShowSortHeader = true);
            main.SaveDebounced(notifySubscribers: false);
            Assert.True(await main.FlushPendingSaveAsync());
            Assert.False(await host.TryReloadFromPushAsync(() => Interlocked.Increment(ref posts)));
            Assert.True(main.ApplyExternalAppearancePreview(stale));
            Assert.Equal(!changePrivacyInHost, main.Settings.Search.SearchDesktopPrivacyMask);
            Assert.False(main.Settings.Search.SearchShowDetailsPane);
            Assert.True(main.Settings.Search.SearchShowSortHeader);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(!loseReceipt, await write);
        if (loseReceipt) Assert.True(await host.FlushPendingSaveAsync());
        Assert.Equal(1, posts);
        Assert.True(await host.TryReloadFromDiskAsync());
        foreach (var reader in new[] { main, host, await OpenMainAsync() })
        {
            Assert.True(reader.Settings.Search.SearchOpenOnSingleClick);
            Assert.True(reader.Settings.Search.SearchDesktopPrivacyMask);
            Assert.False(reader.Settings.Search.SearchShowDetailsPane);
            Assert.True(reader.Settings.Search.SearchShowSortHeader);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClosingHostKeepsTheResidentMaskAndCommitsOtherChangesInOneWrite(
        bool returnToOriginal, bool residentSaved)
    {
        var main = await OpenMainAsync();
        main.Settings.DesktopAutoOrganizationEnabled = true;
        main.Settings.DesktopAutoOrganizePublicShortcuts = true;
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, (method, payload, cancellation) =>
        {
            if (method == SettingsIpcMethods.SettingsCommit) Interlocked.Increment(ref requests);
            return router.DispatchAsync(method, payload, cancellation);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        using var editor = SearchEditor(host);
        using var widget = SearchEditor(main);
        host.Settings.DesktopAutoOrganizationEnabled = false;
        host.Settings.DesktopAutoOrganizePublicShortcuts = false;
        editor.UpdatePreferences(new(DesktopPrivacyMask: true, ShowDetailsPane: false, ShowSortHeader: true,
            OpenOnSingleClick: true, ResultDensity: "compact"));
        widget.UpdatePreferences(new(DesktopPrivacyMask: true));
        if (returnToOriginal) widget.UpdatePreferences(new(DesktopPrivacyMask: false));
        if (residentSaved) Assert.True(await main.FlushPendingSaveAsync());

        Assert.True((await client.RequestAsync(SettingsIpcMethods.HostFarewell, Environment.ProcessId.ToString())).Ok);
        Assert.True(await Task.Run(() => host.FlushPendingSaveAsync()));
        Assert.Equal(1, Volatile.Read(ref requests));
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.Null(host.LastPersistenceFailure);
        foreach (var reader in new[] { main, host, await OpenMainAsync() })
        {
            Assert.Equal(!returnToOriginal, reader.Settings.Search.SearchDesktopPrivacyMask);
            Assert.False(reader.Settings.Search.SearchShowDetailsPane);
            Assert.True(reader.Settings.Search.SearchShowSortHeader);
            Assert.True(reader.Settings.Search.SearchOpenOnSingleClick);
            Assert.Equal("compact", reader.Settings.Search.SearchResultDensity);
            Assert.False(reader.Settings.DesktopAutoOrganizationEnabled);
            Assert.False(reader.Settings.DesktopAutoOrganizePublicShortcuts);
        }
        if (!residentSaved) Assert.True(await main.FlushPendingSaveAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DelayedReceiptCannotUndoSearchEditsMadeAfterTheFirstWrite(bool sameSwitch, bool loseReceipt)
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            var result = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (applied.TrySetResult())
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (loseReceipt) return (false, null, "lost");
            }
            return result;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        using var editor = SearchEditor(host);
        using var widget = SearchEditor(main);
        widget.UpdatePreferences(new(DesktopPrivacyMask: true));
        widget.UpdatePreferences(new(DesktopPrivacyMask: false));
        Assert.True(await main.FlushPendingSaveAsync());
        editor.UpdatePreferences(new(ShowSortHeader: true, DesktopPrivacyMask: sameSwitch ? true : null));
        var first = host.FlushPendingSaveAsync();
        Task<bool> closing;
        try
        {
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(main.Settings.Search.SearchShowSortHeader);
            Assert.False(main.Settings.Search.SearchDesktopPrivacyMask);
            // When the first click lost to a newer resident choice, two
            // more clicks end at the original proposed value.
            if (sameSwitch) editor.UpdatePreferences(new(DesktopPrivacyMask: false));
            editor.UpdatePreferences(new(DesktopPrivacyMask: true, ShowDetailsPane: false));
            closing = host.FlushPendingSaveAsync();
        }
        finally { release.TrySetResult(); }
        Assert.Equal(!loseReceipt, await first);
        Assert.True(await closing);
        Assert.False(host.NeedsPreferenceConfirmation);
        foreach (var reader in new[] { main, host, await OpenMainAsync() })
        {
            Assert.True(reader.Settings.Search.SearchDesktopPrivacyMask);
            Assert.True(reader.Settings.Search.SearchShowSortHeader);
            Assert.False(reader.Settings.Search.SearchShowDetailsPane);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OrdinarySaveAcknowledgesWidgetChangesBeforeTheNextExplicitHostClick(
        bool widgetReturnsToOriginal, bool loseReceipt)
    {
        var main = await OpenMainAsync();
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            var response = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (applied.TrySetResult())
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (loseReceipt) return (false, null, "lost");
            }
            return response;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        using var editor = SearchEditor(host);
        editor.UpdatePreferences(new(OpenOnSingleClick: true));
        main.EditSearchSettings(search => search.SearchDesktopPrivacyMask = true);
        if (widgetReturnsToOriginal) main.EditSearchSettings(search => search.SearchDesktopPrivacyMask = false);
        var first = host.FlushPendingSaveAsync();
        Task<bool> closing;
        try
        {
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(!widgetReturnsToOriginal, main.Settings.SearchDesktopPrivacyMask);
            editor.UpdatePreferences(new(DesktopPrivacyMask: true));
            if (!widgetReturnsToOriginal) editor.UpdatePreferences(new(DesktopPrivacyMask: false));
            closing = host.FlushPendingSaveAsync();
        }
        finally { release.TrySetResult(); }
        Assert.Equal(!loseReceipt, await first);
        Assert.True(await closing);
        Assert.False(host.NeedsPreferenceConfirmation);
        foreach (var reader in new[] { main, host, await OpenMainAsync() })
        {
            Assert.True(reader.Settings.SearchOpenOnSingleClick);
            Assert.Equal(widgetReturnsToOriginal, reader.Settings.SearchDesktopPrivacyMask);
        }
    }

    [Fact]
    public async Task AResidentSearchEditAfterStagingSurvivesPublicationEvenWhenItReturnsToItsOriginalValue()
    {
        var sink = new InterleavedHostSink();
        var main = new SettingsService(Data, sink);
        await main.LoadAsync();
        var host = OpenHost(main);
        host.Settings.SearchDesktopPrivacyMask = true;
        host.Settings.SearchShowSortHeader = true;
        host.Settings.SearchResultDensity = "compact";
        sink.AfterStaging = () =>
        {
            main.EditSearchSettings(s => s.SearchDesktopPrivacyMask = true);
            main.EditSearchSettings(s => s.SearchDesktopPrivacyMask = false);
            main.EditSearchSettings(s => s.SearchShowDetailsPane = false);
        };
        Assert.True((await SettingsIpcDispatch.SettingsCommitAsync(main, "1\n" + host.BeginHostWrite().Body)).Ok);
        Assert.False(main.Settings.SearchDesktopPrivacyMask);
        Assert.False(main.Settings.SearchShowDetailsPane);
        Assert.True(main.Settings.SearchShowSortHeader);
        Assert.Equal("compact", main.Settings.SearchResultDensity);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RetryAfterLostReceiptMergesUnsavedSearchEditsButWaitsForProtectedChanges(
        bool firstDelivered, bool storageChanged)
    {
        var main = await OpenMainAsync();
        main.Settings.DesktopAutoOrganizationEnabled = true;
        main.Settings.DesktopAutoOrganizePublicShortcuts = true;
        Assert.True(await main.SaveCheckedAsync());
        int requests = 0;
        string pipe = Pipe;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            bool first = Interlocked.Increment(ref requests) == 1;
            if (first && !firstDelivered) return (false, null, "not delivered");
            var result = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            return first ? (false, null, "lost") : result;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        using var editor = SearchEditor(host);
        editor.UpdatePreferences(new(ShowSortHeader: true, ResultDensity: "compact"));
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.True(host.NeedsPreferenceConfirmation);
        Assert.Equal(firstDelivered, main.Settings.SearchShowSortHeader);

        // Hold the widget click between the in-memory mutation and disk.
        main.EditSearchSettings(s => s.SearchDesktopPrivacyMask = true);
        if (storageChanged) main.Settings.SyncMappedWidgetShortcuts = false;
        Assert.Null(await new RemoteSettingsPersistenceSink(client).ReadPreferenceStatusAsync(0));
        host.Settings.DesktopAutoOrganizationEnabled = false;
        host.Settings.DesktopAutoOrganizePublicShortcuts = false;
        if (storageChanged)
        {
            Assert.False(await host.FlushPendingSaveAsync());
            Assert.True(host.NeedsPreferenceConfirmation);
            Assert.True(main.Settings.DesktopAutoOrganizePublicShortcuts);
            Assert.True(await main.FlushPendingSaveAsync());
        }
        Assert.True(await Task.Run(() => host.FlushPendingSaveAsync()));
        Assert.False(host.NeedsPreferenceConfirmation);
        foreach (var reader in new[] { main, host, await OpenMainAsync() })
        {
            Assert.True(reader.Settings.SearchDesktopPrivacyMask);
            Assert.True(reader.Settings.SearchShowSortHeader);
            Assert.Equal("compact", reader.Settings.SearchResultDensity);
            Assert.False(reader.Settings.DesktopAutoOrganizationEnabled);
            Assert.False(reader.Settings.DesktopAutoOrganizePublicShortcuts);
            Assert.Equal(!storageChanged, reader.Settings.SyncMappedWidgetShortcuts);
        }
    }

    [Fact]
    public async Task BootRejectsLegacyHostsBeforeTheyCanShowAnIncompatibleEditor()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var reader = new SettingsIpcMethodRouter(main, null, null);
        var read = await reader.DispatchAsync(SettingsIpcMethods.SettingsSnapshot, null, CancellationToken.None);
        Assert.True(read.Ok);
        var router = new SettingsIpcMethodRouter(main, null, null, onHostBootReady: static () => { });
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        Assert.False((await client.RequestAsync(SettingsIpcMethods.SettingsSnapshot)).Ok);
        Assert.False((await client.RequestAsync(SettingsIpcMethods.SettingsSnapshot, "preferences-v2")).Ok);
        var boot = await client.RequestAsync(SettingsIpcMethods.SettingsSnapshot, HostPreferenceCommit.Protocol);
        Assert.True(boot.Ok);
        var host = new SettingsService(Path.Combine(_root, "mirror"), new RemoteSettingsPersistenceSink(client));
        host.AdoptExternalSnapshot(Assert.IsType<string>(boot.Payload));
        Assert.True(host.SupportsHostPreferenceCommits);
        using var editor = SearchEditor(host);
        editor.UpdatePreferences(new(DesktopPrivacyMask: true, ShowSortHeader: true, ShowDetailsPane: false));
        Assert.True(await host.FlushPendingSaveAsync());
        var cold = await OpenMainAsync();
        Assert.True(cold.Settings.Search.SearchDesktopPrivacyMask);
        Assert.True(cold.Settings.Search.SearchShowSortHeader);
        Assert.False(cold.Settings.Search.SearchShowDetailsPane);
    }

    [Fact]
    public async Task PreviousHostIsRejectedAtNegotiationAndCannotRestoreItsStaleSearchState()
    {
        var main = await OpenMainAsync();
        var snapshot = JsonNode.Parse(main.SerializeCurrentSettings())!.AsObject();
        var marker = snapshot["hostPreferenceRevision"]!.GetValue<string>();
        // A v2 SettingsHost parses a bare GUID. It must fail before publishing
        // its stale graph or registering a close-time save.
        Assert.False(Guid.TryParseExact(marker, "N", out _));
        var old = Guid.NewGuid().ToString("N");
        snapshot["hostPreferenceRevision"] = old;
        var host = OpenHost(main);
        host.AdoptExternalSnapshot(snapshot.ToJsonString());
        Assert.False(host.SupportsHostPreferenceCommits);
        var legacy = $"preferences-v2\n{old}\n{Guid.NewGuid():N}\n{snapshot}";
        Assert.False(HostPreferenceCommit.TryUnwrap(ref legacy, out _));
        using var editor = SearchEditor(main);
        editor.UpdatePreferences(new(DesktopPrivacyMask: true, ShowDetailsPane: false, ShowSortHeader: true));
        Assert.True(await main.FlushPendingSaveAsync());
        Assert.True(main.ApplyExternalAppearancePreview(snapshot.ToJsonString()));
        Assert.True(await main.ApplyExternalSnapshotAsync(snapshot.ToJsonString()));
        var cold = await OpenMainAsync();
        Assert.True(cold.Settings.Search.SearchDesktopPrivacyMask);
        Assert.False(cold.Settings.Search.SearchShowDetailsPane);
        Assert.True(cold.Settings.Search.SearchShowSortHeader);
    }

    [Theory]
    [InlineData("searchDesktopPrivacyMask", "privacyMask")]
    [InlineData("searchShowDetailsPane", "detailsPane")]
    [InlineData("searchShowSortHeader", "sortHeader")]
    public async Task IncompleteSearchPreferenceCommitIsRefused(string field, string group)
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        host.Settings.Search.SearchDesktopPrivacyMask = true;
        var raw = host.SerializeCurrentSettings();
        foreach (string? marker in new[] { null, "hostPreferenceBase", "hostPreferenceVersions" })
        {
            var json = JsonNode.Parse(raw)!.AsObject();
            if (marker is null) Assert.True(json.Remove(field));
            else Assert.True(json[marker]!.AsObject().Remove(group));
            Assert.False(await main.ApplyExternalSnapshotAsync(json.ToJsonString()));
            Assert.False(main.Settings.Search.SearchDesktopPrivacyMask);
        }
    }
}
