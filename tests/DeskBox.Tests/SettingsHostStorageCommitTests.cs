using System.Text.Json.Nodes;
using DeskBox.Features.ManagedStorage;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class SettingsHostStorageCommitTests : IDisposable
{
    // Different roots model the gates held by two independent processes.
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-StorageCommit-").FullName;
    private string Data => Path.Combine(_root, "main", "data");
    private string Primary => Path.Combine(Data, "settings.json");
    private string Export => Directory.CreateDirectory(Path.Combine(_root, "export")).FullName;
    private string Pipe => "deskbox-storage-" + Guid.NewGuid().ToString("N");

    private sealed class MemorySink : ISettingsPersistenceSink
    {
        public Task<bool> SaveAsync(SettingsService owner, SettingsPersistenceCommit commit) => Task.FromResult(true);
    }

    private async Task<SettingsService> OpenMainAsync()
    {
        var service = new SettingsService(Data);
        await service.LoadAsync();
        Assert.False(service.LoadCommitFailed);
        return service;
    }

    private SettingsService OpenHost(SettingsService main, SettingsIpcClient? client = null)
    {
        var host = new SettingsService(Path.Combine(_root, "mirror"),
            client is null ? new MemorySink() : new RemoteSettingsPersistenceSink(client));
        host.AdoptExternalSnapshot(main.SerializeCurrentSettings());
        return host;
    }

    private static ManagedStorageSettingsViewModel Editor(SettingsService host) =>
        new(new ManagedStorageSettingsCoordinator(host), static key => key);

    [Fact]
    public async Task HostEditor_StorageSwitchAndExportSurviveCommitAndColdStart()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var editor = Editor(host);
        Assert.True(host.SupportsHostPreferenceCommits);
        Assert.True(editor.SyncMappedWidgetShortcuts);
        editor.SyncMappedWidgetShortcuts = false;
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(main.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, main.Settings.CustomWidgetExportRootPath);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
        Assert.DoesNotContain("hostPreferenceBase", File.ReadAllText(Primary));

        editor.SyncMappedWidgetShortcuts = true;
        editor.SetCustomWidgetExportRootPath(string.Empty);
        Assert.True(await host.FlushPendingSaveAsync());
        cold = await OpenMainAsync();
        Assert.True(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(string.Empty, cold.Settings.CustomWidgetExportRootPath);
    }

    [Fact]
    public async Task PreviewAndUnrelatedHostCommitsNeverRevertTheTwoStoragePreferences()
    {
        var main = await OpenMainAsync();
        var stale = OpenHost(main);
        main.Settings.SyncMappedWidgetShortcuts = false;
        main.Settings.CustomWidgetExportRootPath = Export;
        Assert.True(await main.SaveCheckedAsync());
        stale.Settings.Theme = "Dark";
        Assert.True(main.ApplyExternalAppearancePreview(stale.SerializeCurrentSettings()));
        Assert.False(main.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, main.Settings.CustomWidgetExportRootPath);
        Assert.True(await main.ApplyExternalSnapshotAsync(stale.SerializeCurrentSettings()));
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
        Assert.Equal("Dark", cold.Settings.Theme);
    }

    [Fact]
    public async Task HostCommit_AppliesOnlyTheChangedFieldAndKeepsMainOwnedStorageState()
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        string managed = Directory.CreateDirectory(Path.Combine(_root, "managed")).FullName;
        main.Settings.DefaultManagedStorageRootPath = managed;
        main.Settings.CustomWidgetExportRootPath = Export;
        main.Settings.ManagedStorageDesktopShortcutEnabled = true;
        Assert.True(await main.SaveCheckedAsync());
        Editor(host).SyncMappedWidgetShortcuts = false;
        string pending = host.SerializeCurrentSettings();
        Assert.True(main.ApplyExternalAppearancePreview(pending));
        Assert.True(main.Settings.SyncMappedWidgetShortcuts);
        Assert.True(await main.ApplyExternalSnapshotAsync(pending));
        Assert.True(await main.ApplyExternalSnapshotAsync(pending)); // lost reply, duplicate delivery
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
        Assert.Equal(managed, cold.Settings.DefaultManagedStorageRootPath);
        Assert.True(cold.Settings.ManagedStorageDesktopShortcutEnabled);
    }

    [Fact]
    public async Task AStaleEditOfTheSamePathIsRejectedWithoutChangingTheCurrentValue()
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        main.Settings.CustomWidgetExportRootPath = Export;
        Assert.True(await main.SaveCheckedAsync());
        byte[] before = File.ReadAllBytes(Primary);
        Editor(host).SetCustomWidgetExportRootPath(Directory.CreateDirectory(Path.Combine(_root, "new")).FullName);
        Assert.False(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        Assert.Equal(Export, main.Settings.CustomWidgetExportRootPath);
        Assert.Equal(before, File.ReadAllBytes(Primary));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("managed")]
    [InlineData("backups")]
    public async Task RevalidatesTheExportDestinationAgainstCurrentMainSlots(string folder)
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        main.Settings.DefaultManagedStorageRootPath = Directory.CreateDirectory(Path.Combine(_root, "managed")).FullName;
        main.Settings.AutomaticBackupDirectory = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        Assert.True(await main.SaveCheckedAsync());
        var before = File.ReadAllBytes(Primary);
        var editor = Editor(host);
        editor.SyncMappedWidgetShortcuts = false;
        editor.SetCustomWidgetExportRootPath(Path.Combine(_root, folder, "new"));
        Assert.False(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        Assert.True(main.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(string.Empty, main.Settings.CustomWidgetExportRootPath);
        Assert.Equal(before, File.ReadAllBytes(Primary));
    }

    [Fact]
    public async Task FailedCommitCannotLeakAnUnconfirmedStorageMutationIntoALaterLocalSave()
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        Editor(host).SyncMappedWidgetShortcuts = false;
        var json = host.SerializeCurrentSettings();
        using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(await main.ApplyExternalSnapshotAsync(json));
        Assert.True(main.Settings.SyncMappedWidgetShortcuts);
        Assert.True(await main.SaveCheckedAsync());
        Assert.True((await OpenMainAsync()).Settings.SyncMappedWidgetShortcuts);
        Assert.True(await main.ApplyExternalSnapshotAsync(json));
        Assert.False((await OpenMainAsync()).Settings.SyncMappedWidgetShortcuts);
    }

    [Fact]
    public async Task InFlightReplyCannotAcknowledgeLaterChangesOrClearTheirDebounce()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            var applied = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            sent.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            return applied;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var editor = Editor(host);
        editor.SyncMappedWidgetShortcuts = false;
        Task<bool> first = host.FlushPendingSaveAsync();
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(main.Settings.SyncMappedWidgetShortcuts);
            editor.SyncMappedWidgetShortcuts = true;
            editor.SetCustomWidgetExportRootPath(Export);
        }
        finally { resume.TrySetResult(); }
        Assert.True(await first);
        Assert.True(host.HasPendingSave);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.HasPendingSave);
        var cold = await OpenMainAsync();
        Assert.True(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
    }

    [Fact]
    public async Task AnOldPeerCannotSilentlyAcceptAndForgetStorageEdits()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        int seen = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            if (Interlocked.Increment(ref seen) == 1) return (true, "1", null);
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        Editor(host).SyncMappedWidgetShortcuts = false;
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.NotNull(host.LastPersistenceFailure);
        Assert.True(main.Settings.SyncMappedWidgetShortcuts);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.Null(host.LastPersistenceFailure);
        Assert.False((await OpenMainAsync()).Settings.SyncMappedWidgetShortcuts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostReceiptCannotUndoALaterPauseOrHideTheHostsOwnReversal(bool pauseInHost)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            var applied = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (Interlocked.Increment(ref requests) == 1) return (false, null, "lost");
            return applied;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Assert.False(await host.SaveCheckedAsync());
        Assert.NotNull(host.LastPersistenceFailure);
        Assert.True(main.Settings.ClipboardRecordingEnabled);
        Assert.True((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);

        ClipboardRecordingPolicy.SetRecordingByUser((pauseInHost ? host : main).Settings.Clipboard, false);
        if (!pauseInHost) Assert.True(await main.SaveCheckedAsync());
        host.Settings.Theme = "Light";
        Assert.True(await host.SaveCheckedAsync());
        Assert.Null(host.LastPersistenceFailure);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.True(cold.Settings.ClipboardRecordingPinnedByUser);
        Assert.Equal("Light", cold.Settings.Theme);
        Assert.DoesNotContain("hostPreference", File.ReadAllText(Primary));
    }

    [Fact]
    public async Task ALocalResumeAndPauseSupersedeOnlyTheUndeliveredRecordingEdit()
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1) return (false, null, "not delivered");
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Editor(host).SetCustomWidgetExportRootPath(Export);
        Assert.False(await host.FlushPendingSaveAsync());
        foreach (bool enabled in new[] { true, false })
        {
            ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, enabled);
            Assert.True(await main.SaveCheckedAsync());
            Assert.Equal(enabled, (await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
        }
        host.Settings.Theme = "Light";
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.Equal(Export, cold.CommittedExportRoot);
        Assert.Equal("Light", cold.Settings.Theme);
        Assert.DoesNotContain("hostPreference", File.ReadAllText(Primary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReloadedResidentResumeCannotCancelANewerPauseOnRetry(bool changeExport)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);

        // Simulate the main widget's Resume action and the settings-reloaded
        // push. The two services use separate folders for their process gates.
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
        Assert.True(await main.SaveCheckedAsync());
        string mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        File.Copy(Primary, Path.Combine(mirror, "settings.json"), overwrite: true);
        Assert.True(await host.TryReloadFromDiskAsync());
        Assert.True(host.Settings.ClipboardRecordingEnabled);

        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, false);
        if (changeExport) Editor(host).SetCustomWidgetExportRootPath(Export);
        using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(await host.FlushPendingSaveAsync());
        Assert.True(host.NeedsPreferenceConfirmation);
        Assert.True(main.Settings.ClipboardRecordingEnabled);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.True(cold.Settings.ClipboardRecordingPinnedByUser);
        Assert.Equal(changeExport ? Export : "", cold.CommittedExportRoot);
        Assert.DoesNotContain("hostPreference", File.ReadAllText(Primary));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstDeliveryChecksOnlyEditedGroupsAndAcknowledgesTheResidentsChoices(bool editRecording)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            sent.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        if (editRecording) ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Editor(host).SetCustomWidgetExportRootPath(Export);
        Task<bool> first = host.FlushPendingSaveAsync();
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
            Assert.True(await main.SaveCheckedAsync());
            if (editRecording)
            {
                ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
                Assert.True(await main.SaveCheckedAsync());
            }
        }
        finally { resume.TrySetResult(); }

        // A pause that followed an explicit resume supersedes an older
        // request to record, even when the live values match its baseline.
        Assert.Equal(!editRecording, await first);
        Assert.Equal(!editRecording, main.Settings.ClipboardRecordingEnabled);
        if (editRecording) Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.Equal(!editRecording, host.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.Equal(!editRecording, cold.Settings.ClipboardRecordingEnabled);
        Assert.Equal(Export, cold.CommittedExportRoot);
        Assert.DoesNotContain("hostPreference", File.ReadAllText(Primary));
    }

    [Fact]
    public async Task UndeliveredAttemptCannotHideALaterReversalAfterAnIndependentResidentEdit()
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1) return (false, null, "not delivered");
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var editor = Editor(host);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.False(main.Settings.ClipboardRecordingEnabled);

        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
        Editor(main).SetCustomWidgetExportRootPath(Export);
        Assert.True(await main.FlushPendingSaveAsync());
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, false);
        editor.SetCustomWidgetExportRootPath("");
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.Equal("", cold.CommittedExportRoot);
    }

    [Fact]
    public async Task WrongReceiptAndFailedStatusReadKeepAnExplicitStorageReversalPending()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            int request = Interlocked.Increment(ref requests);
            var applied = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (request == 1) return (true, "wrong receipt", null);
            if (request == 2) return (false, null, "status unavailable");
            return applied;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var editor = Editor(host);
        editor.SyncMappedWidgetShortcuts = false;
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.Equal(Export, main.CommittedExportRoot);
        Assert.False(main.CommittedMappedShortcutSync);
        editor.SyncMappedWidgetShortcuts = true;
        editor.SetCustomWidgetExportRootPath("");
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.Equal(Export, main.CommittedExportRoot);
        Assert.True(host.NeedsPreferenceConfirmation);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        var cold = await OpenMainAsync();
        Assert.True(cold.CommittedMappedShortcutSync);
        Assert.Equal("", cold.CommittedExportRoot);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnrelatedRevisionCannotStandInForAReceiptAndCannotDiscardTheDraft(bool restart)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        int requests = 0;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            var applied = await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
            if (Interlocked.Increment(ref requests) == 1) return (false, null, "lost");
            return applied;
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Assert.False(await host.SaveCheckedAsync());
        Assert.True(main.Settings.ClipboardRecordingEnabled);
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        if (restart)
            main = await OpenMainAsync();
        else
        {
            var other = OpenHost(main, client);
            Editor(other).SyncMappedWidgetShortcuts = false;
            Assert.True(await other.FlushPendingSaveAsync());
        }
        string mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        File.Copy(Primary, Path.Combine(mirror, "settings.json"), overwrite: true);
        host.Settings.SearchMaxResults = 221;
        Assert.False(await host.SaveCheckedAsync());
        Assert.NotNull(host.LastPersistenceFailure);
        Assert.False(await host.TryReloadFromDiskAsync());
        Assert.Equal(221, host.Settings.SearchMaxResults);
        Assert.NotEqual(221, main.Settings.SearchMaxResults);
        Assert.False((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
    }

    [Fact]
    public async Task RejectedWriteDoesNotAdvanceTheRevisionAndCanBeRetried()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        Editor(host).SyncMappedWidgetShortcuts = false;
        using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(await host.FlushPendingSaveAsync());
        Assert.True(main.CommittedMappedShortcutSync);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False((await OpenMainAsync()).CommittedMappedShortcutSync);
    }

    [Fact]
    public async Task ReplayedAndUnversionedPipeWritesCannotUndoARevocation()
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        string? original = null;
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, _) =>
        {
            original ??= payload;
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        string unversioned = host.SerializeCurrentSettings();
        Assert.True(await host.SaveCheckedAsync());
        Assert.True(main.Settings.ClipboardRecordingEnabled);
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        Assert.False((await client.RequestAsync(SettingsIpcMethods.SettingsCommit, original)).Ok);
        Assert.False((await client.RequestAsync(SettingsIpcMethods.SettingsCommit, "99\n" + unversioned)).Ok);
        Assert.False((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
    }

    [Fact]
    public async Task AnOlderBootSnapshotCanSaveAppearanceButCannotSubmitAProtectedWrite()
    {
        var main = await OpenMainAsync();
        string pipe = Pipe;
        var router = new SettingsIpcMethodRouter(main, null, null);
        await using var server = SettingsIpcServer.Start(pipe, router.DispatchAsync);
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        var old = JsonNode.Parse(main.SerializeCurrentSettings())!.AsObject();
        Assert.True(old.Remove("hostPreferenceRevision"));
        host.AdoptExternalSnapshot(old.ToJsonString());
        Assert.False(host.SupportsHostPreferenceCommits);
        host.Settings.Theme = "Dark";
        Assert.True(await host.SaveCheckedAsync());
        Assert.Equal("Dark", main.Settings.Theme);
        Editor(host).SyncMappedWidgetShortcuts = false;
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.NotNull(host.LastPersistenceFailure);
        Assert.True((await OpenMainAsync()).CommittedMappedShortcutSync);
        string mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        File.Copy(Primary, Path.Combine(mirror, "settings.json"), overwrite: true);
        Assert.False(await host.TryReloadFromDiskAsync());
        Assert.False(host.Settings.SyncMappedWidgetShortcuts);
    }

    [Theory]
    [InlineData(22)]
    [InlineData(24)]
    public async Task AnUnsupportedResidentFallsBackBeforePreviewsAndExitFlush(int schema)
    {
        var main = await OpenMainAsync();
        var old = JsonNode.Parse(main.SerializeCurrentSettings())!.AsObject();
        old.Remove("hostPreferenceRevision");
        old["schemaVersion"] = schema;
        var host = OpenHost(main);
        host.AdoptExternalSnapshot(old.ToJsonString());
        Assert.False(host.SupportsHostPreferenceCommits);
        old["hostPreferenceRevision"] = "invalid";
        host.AdoptExternalSnapshot(old.ToJsonString());
        Assert.False(host.SupportsHostPreferenceCommits);
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.SettingsHost.cs"));
        int check = source.IndexOf("if (!settings.SupportsHostPreferenceCommits)", StringComparison.Ordinal);
        Assert.True(check > source.IndexOf("settings.AdoptExternalSnapshot(snapshotJson)", StringComparison.Ordinal));
        Assert.True(check < source.IndexOf("SettingsHostSettingsService = settings", StringComparison.Ordinal));
        Assert.True(check < source.IndexOf("settings.AppearancePreviewChanged +=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("marker")]
    [InlineData("malformed-base")]
    [InlineData("missing-permission")]
    [InlineData("path")]
    [InlineData("unknown-version")]
    public async Task MalformedEditsCanNeverEnableShortcutsByDefault(string part)
    {
        var main = await OpenMainAsync();
        main.Settings.SyncMappedWidgetShortcuts = false;
        Assert.True(await main.SaveCheckedAsync());
        var host = OpenHost(main);
        Editor(host).SyncMappedWidgetShortcuts = true;
        var payload = JsonNode.Parse(host.SerializeCurrentSettings())!.AsObject();
        if (part == "missing") payload.Remove("syncMappedWidgetShortcuts");
        if (part == "marker") payload["hostPreferenceBase"] = 0;
        if (part == "malformed-base") payload["hostPreferenceBase"] = new JsonObject();
        if (part == "missing-permission") payload.Remove("desktopAutoOrganizePersonal");
        if (part == "path") payload["customWidgetExportRootPath"] = @"..\elsewhere";
        if (part == "unknown-version") payload["schemaVersion"] = 99;
        Assert.False(await main.ApplyExternalSnapshotAsync(payload.ToJsonString()));
        Assert.False(main.Settings.SyncMappedWidgetShortcuts);
        Assert.False((await OpenMainAsync()).Settings.SyncMappedWidgetShortcuts);
    }

    [Fact]
    public async Task TwoOldSavesAfterHostCommitPreserveStorageSettingsOnReturn()
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        var editor = Editor(host);
        editor.SyncMappedWidgetShortcuts = false;
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        foreach (int limit in new[] { 50, 200 })
        {
            var old = JsonNode.Parse(File.ReadAllText(Primary))!.AsObject();
            Assert.Equal(22, old["schemaVersion"]!.GetValue<int>());
            old.Remove(SettingsFileCompatibility.WriterKey);
            foreach (string key in old.Select(p => p.Key).Where(SettingsFileCompatibility.IsExtensionKey).ToArray())
                old.Remove(key);
            old["searchMaxResults"] = limit;
            await ResilientJsonStore.SaveAsync(Primary, old.ToJsonString());
        }
        var cold = await OpenMainAsync();
        Assert.Equal(200, cold.Settings.SearchMaxResults);
        Assert.False(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
    }

    [Fact]
    public async Task StaleAppearanceAndHostEditsCannotRestoreRevokedDesktopOrClipboardPermissions()
    {
        var main = await OpenMainAsync();
        main.Settings.DesktopAutoOrganizationEnabled = true;
        main.Settings.DesktopAutoOrganizePublicShortcuts = true;
        main.Settings.DesktopShortcutAutoUpdateEnabled = true;
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
        main.Settings.ClipboardIncludeInAutomaticBackup = true;
        Assert.True(await main.SaveCheckedAsync());
        var host = OpenHost(main);
        main.Settings.DesktopAutoOrganizationEnabled = false;
        main.Settings.DesktopAutoOrganizePublicShortcuts = false;
        main.Settings.DesktopShortcutAutoUpdateEnabled = false;
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        main.Settings.ClipboardIncludeInAutomaticBackup = false;
        Assert.True(await main.SaveCheckedAsync());

        host.Settings.Theme = "Dark";
        Assert.True(main.ApplyExternalAppearancePreview(host.SerializeCurrentSettings()));
        AssertRevoked(main);
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        AssertRevoked(await OpenMainAsync());
        Editor(host).SyncMappedWidgetShortcuts = false;
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        AssertRevoked(await OpenMainAsync());

        static void AssertRevoked(SettingsService owner)
        {
            Assert.False(owner.Settings.DesktopAutoOrganizationEnabled);
            Assert.False(owner.Settings.DesktopAutoOrganizePublicShortcuts);
            Assert.False(owner.Settings.DesktopShortcutAutoUpdateEnabled);
            Assert.False(owner.Settings.ClipboardRecordingEnabled);
            Assert.False(owner.Settings.ClipboardStandaloneRecordingAllowed);
            Assert.False(owner.Settings.ClipboardIncludeInAutomaticBackup);
        }
    }

    [Fact]
    public async Task ExplicitHostChoiceCommitsPermissionsOnlyAfterPersistence()
    {
        var main = await OpenMainAsync();
        var host = OpenHost(main);
        host.Settings.DesktopAutoOrganizationEnabled = true;
        host.Settings.DesktopAutoOrganizePersonal = false;
        host.Settings.DesktopAutoOrganizePublicShortcuts = true;
        host.Settings.DesktopPublicShortcutsBaselineUtc = DateTimeOffset.UtcNow;
        host.Settings.DesktopShortcutAutoUpdateEnabled = true;
        host.Settings.DesktopShortcutAutoUpdateBaselineUtc = DateTimeOffset.UtcNow;
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        host.Settings.ClipboardIncludeInAutomaticBackup = true;
        var json = host.SerializeCurrentSettings();
        Assert.True(main.ApplyExternalAppearancePreview(json));
        Assert.False(main.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.False(main.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.True(await main.ApplyExternalSnapshotAsync(json));
        var cold = await OpenMainAsync();
        Assert.True(cold.Settings.ClipboardRecordingEnabled);
        Assert.True(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.True(cold.Settings.ClipboardIncludeInAutomaticBackup);
        Assert.True(cold.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(cold.Settings.DesktopAutoOrganizePersonal);
        Assert.True(cold.Settings.DesktopAutoOrganizePublicShortcuts);
        Assert.Equal(host.Settings.DesktopPublicShortcutsBaselineUtc, cold.Settings.DesktopPublicShortcutsBaselineUtc);
        Assert.True(cold.Settings.DesktopShortcutAutoUpdateEnabled);
    }

    [Fact]
    public async Task UnmarkedOlderMirrorCanChangeThemeButCannotAuthorizeStorageOrRecording()
    {
        var main = await OpenMainAsync();
        var older = JsonNode.Parse(main.SerializeCurrentSettings())!.AsObject();
        older["theme"] = "Light";
        older["syncMappedWidgetShortcuts"] = false;
        older["customWidgetExportRootPath"] = Export;
        older["clipboardRecordingEnabled"] = true;
        older["clipboardStandaloneRecordingAllowed"] = true;
        older["clipboardIncludeInAutomaticBackup"] = true;
        older["desktopAutoOrganizationMasterEnabled"] = true;
        older["desktopAutoOrganizePublicShortcuts"] = true;
        Assert.True(main.ApplyExternalAppearancePreview(older.ToJsonString()));
        Assert.True(await main.ApplyExternalSnapshotAsync(older.ToJsonString()));
        var cold = await OpenMainAsync();
        Assert.Equal("Light", cold.Settings.Theme);
        Assert.True(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal("", cold.Settings.CustomWidgetExportRootPath);
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.False(cold.Settings.ClipboardIncludeInAutomaticBackup);
        Assert.False(cold.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(cold.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Fact]
    public async Task ResetDefaultsDisablesRecordingWithoutResettingStorageOrDesktopChoices()
    {
        var main = await OpenMainAsync();
        main.Settings.SyncMappedWidgetShortcuts = false;
        main.Settings.CustomWidgetExportRootPath = Export;
        main.Settings.DesktopAutoOrganizationEnabled = true;
        main.Settings.DesktopAutoOrganizePersonal = false;
        main.Settings.DesktopAutoOrganizePublicShortcuts = true;
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, true);
        main.Settings.ClipboardIncludeInAutomaticBackup = true;
        Assert.True(await main.SaveCheckedAsync());
        var host = OpenHost(main);
        SettingsService.ApplyDefaultPreferences(host.Settings);
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.SyncMappedWidgetShortcuts);
        Assert.Equal(Export, cold.Settings.CustomWidgetExportRootPath);
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.False(cold.Settings.ClipboardIncludeInAutomaticBackup);
        Assert.True(cold.Settings.DesktopAutoOrganizationEnabled);
        Assert.False(cold.Settings.DesktopAutoOrganizePersonal);
        Assert.True(cold.Settings.DesktopAutoOrganizePublicShortcuts);
    }

    [Fact]
    public async Task AStagedCommitCannotRestoreAnAutomaticallyDisabledRule()
    {
        var main = await OpenMainAsync();
        main.Settings.DesktopAutoOrganizationEnabled = true;
        Assert.True(await main.SaveCheckedAsync());
        var host = OpenHost(main);
        host.Settings.DesktopOrganizationRules.Add(new DesktopOrganizationRule
        {
            Id = "rule", TargetWidgetId = "deleted-target", Extensions = [".txt"], IsEnabled = true
        });
        Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
        Assert.False(main.Settings.DesktopAutoOrganizationEnabled);
        Assert.False((await OpenMainAsync()).Settings.DesktopAutoOrganizationEnabled);
    }

    [Fact]
    public async Task FirstLocalLoadAndFailedSaveKeepThePreviouslyCommittedStorageForFileActions()
    {
        var main = await OpenMainAsync();
        Assert.True(main.CommittedMappedShortcutSync);
        Assert.Equal("", main.CommittedExportRoot);
        var first = Editor(main);
        first.SyncMappedWidgetShortcuts = false;
        first.SetCustomWidgetExportRootPath(Export);
        Assert.True(main.CommittedMappedShortcutSync);
        Assert.Equal("", main.CommittedExportRoot);
        Assert.True(await main.FlushPendingSaveAsync());
        main = await OpenMainAsync();
        Assert.False(main.CommittedMappedShortcutSync);
        Assert.Equal(Export, main.CommittedExportRoot);
        var fallback = Editor(main);
        fallback.SyncMappedWidgetShortcuts = true;
        fallback.SetCustomWidgetExportRootPath("");
        using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(await main.FlushPendingSaveAsync());
        Assert.False(main.CommittedMappedShortcutSync);
        Assert.Equal(Export, main.CommittedExportRoot);
        Assert.True(await main.FlushPendingSaveAsync());
        Assert.True(main.CommittedMappedShortcutSync);
        Assert.Equal("", main.CommittedExportRoot);
    }

    [Fact]
    public void PhysicalAndLogicalRootsCannotHideAConflictAcrossRedirectedProfiles()
    {
        var paths = new StorageOutputAliases([
            (@"C:\Users\test", @"D:\Profiles\test"),
            (@"C:\Users\test\Documents", @"E:\Docs")
        ]);
        Assert.True(paths.Overlap(@"C:\Users\test\Documents\Reports", @"E:\Docs\Reports\data"));
        Assert.True(paths.Overlap(@"D:\Profiles\test\Backups", @"C:\Users\test\Backups\nightly"));
        Assert.False(paths.Overlap(@"C:\Users\test\Documents2", @"E:\Docs"));
        Assert.False(paths.Overlap(@"D:\Profiles\test2\data", @"C:\Users\test\data"));
        Assert.Equal(@"E:\Docs", paths.Resolve(@"C:\Users\Test\Documents"));
    }

    [Theory]
    [InlineData(StoragePathSlot.FileWidgetStorage)]
    [InlineData(StoragePathSlot.CustomWidgetExport)]
    public void OutputValidationAllowsPlannedFoldersButRejectsUnexpectedLinksAndFiles(StoragePathSlot slot)
    {
        string path = Path.Combine(_root, "planned");
        var slots = new StoragePathSlotSnapshot(null, Path.Combine(_root, "app"), null, null);
        Assert.True(StoragePathMutualExclusionValidator.ValidateCandidate(slot, path, slots, false).IsValid);
        Assert.False(Directory.Exists(path));
        File.WriteAllText(path, "keep");
        Assert.False(StoragePathMutualExclusionValidator.ValidateCandidate(slot, path, slots, false).IsValid);
        Assert.Equal("keep", File.ReadAllText(path));
        string link = Path.Combine(_root, "link");
        Assert.True(TestJunction.TryCreate(link, Export));
        try
        {
            Assert.Equal(StoragePathValidationProblem.ReparsePointInChain,
                StoragePathMutualExclusionValidator.ValidateCandidate(slot, Path.Combine(link, "new"), slots, false).Problem);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Export));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task InProcessFallbackRechecksTheExportRootAfterFolderSelection()
    {
        var main = await OpenMainAsync();
        string path = Directory.CreateDirectory(Path.Combine(_root, "selected")).FullName;
        var editor = Editor(main);
        editor.SetCustomWidgetExportRootPath(path);
        Directory.Delete(path);
        Assert.True(TestJunction.TryCreate(path, Export));
        try
        {
            Assert.False(await main.FlushPendingSaveAsync());
            Assert.Empty(main.CommittedExportRoot);
            Assert.Empty((await OpenMainAsync()).CommittedExportRoot);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Export));
        }
        finally { Directory.Delete(path); }
    }

    [Fact]
    public async Task UnsupportedExportRootNeverResetsAnExistingSelection()
    {
        var main = await OpenMainAsync();
        var editor = Editor(main);
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.True(await main.FlushPendingSaveAsync());
        const string remote = @"\\server\share\folder";
        Assert.Equal(StoragePathValidationProblem.NetworkPath,
            StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.CustomWidgetExport, remote, default, isStoreChannel: false).Problem);
        Assert.Equal(Export, editor.SetCustomWidgetExportRootPath(remote));
        Assert.Equal(Export, editor.SetCustomWidgetExportRootPath(@"..\relative"));
        Assert.False(main.HasPendingSave);
        Assert.Equal(Export, (await OpenMainAsync()).CommittedExportRoot);
    }

    [Fact]
    public async Task LayoutRescueCarriesWidgetsWithoutPublishingUnconfirmedStoragePreferences()
    {
        var main = await OpenMainAsync();
        string layout = Path.Combine(Data, "widget-layout.json");
        File.Delete(layout);
        Directory.CreateDirectory(layout);
        main.Settings.Widgets.Add(new WidgetConfig { Id = "survivor", WidgetKind = WidgetKind.Todo });
        var editor = Editor(main);
        editor.SyncMappedWidgetShortcuts = false;
        editor.SetCustomWidgetExportRootPath(Export);
        Assert.False(await main.FlushPendingSaveAsync());
        var document = JsonNode.Parse(File.ReadAllText(Primary))!;
        Assert.Equal("survivor", document["widgets"]![0]!["id"]!.GetValue<string>());
        Assert.True(document["syncMappedWidgetShortcuts"]!.GetValue<bool>());
        Assert.Equal("", document["customWidgetExportRootPath"]!.GetValue<string>());
        Assert.True(main.CommittedMappedShortcutSync);
        Assert.Equal("", main.CommittedExportRoot);
        Directory.Delete(layout);
        var cold = await OpenMainAsync();
        Assert.True(cold.CommittedMappedShortcutSync);
        Assert.Equal("", cold.CommittedExportRoot);
    }

    [Fact]
    public async Task FirstCommittedToggleRemovesOnlyManagedLinksAndRecreatesThemOnEnable()
    {
        var main = await OpenMainAsync();
        string managed = Directory.CreateDirectory(Path.Combine(_root, "storage")).FullName;
        string external = Directory.CreateDirectory(Path.Combine(_root, "external")).FullName;
        string owned = Path.Combine(managed, "folder.lnk");
        string custom = Path.Combine(managed, "my-link.lnk");
        string note = Path.Combine(external, "keep.txt");
        File.WriteAllText(note, "preserved");
        main.Settings.DefaultManagedStorageRootPath = managed;
        var widget = new WidgetConfig
        {
            Name = "folder", MappedFolderPath = external, WidgetKind = WidgetKind.File,
            FollowsDefaultStoragePath = false
        };
        main.Settings.Widgets.Add(widget);
        Assert.True(await main.SaveCheckedAsync());
        var files = new FileService();
        var manager = new WidgetManager(main, files, TestOrganizerServices.Create(main, files),
            new ThemeService(main), new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root, "quick"))),
            () => Path.Combine(_root, "desktop"), recycleManagedFolderDeletes: false);
        try
        {
            manager.SyncMappedWidgetShortcut(widget.Id);
            Assert.True(File.Exists(owned));
            ShortcutHelper.CreateOrUpdateFolderShortcut(custom, external, "mine");
            var original = File.ReadAllBytes(custom);
            var inProcess = Editor(main);
            inProcess.SyncMappedWidgetShortcuts = false;
            inProcess.SetCustomWidgetExportRootPath(Export);
            using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.False(await main.FlushPendingSaveAsync());
            manager.SyncMappedWidgetShortcut(widget.Id);
            Assert.True(manager.SyncStorageFolderEntries());
            Assert.True(File.Exists(owned));
            Assert.Equal("", main.CommittedExportRoot);
            inProcess.SyncMappedWidgetShortcuts = true;
            inProcess.SetCustomWidgetExportRootPath("");
            Assert.True(await main.FlushPendingSaveAsync());
            var host = OpenHost(main);
            Editor(host).SyncMappedWidgetShortcuts = false;
            string pending = host.SerializeCurrentSettings();
            using (File.Open(Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.False(await main.ApplyExternalSnapshotAsync(pending));
            Assert.True(File.Exists(owned));
            Assert.True(await main.ApplyExternalSnapshotAsync(pending));
            await WaitForAsync(() => !File.Exists(owned));
            host = OpenHost(main);
            Editor(host).SyncMappedWidgetShortcuts = true;
            Assert.True(await main.ApplyExternalSnapshotAsync(host.SerializeCurrentSettings()));
            await WaitForAsync(() => File.Exists(owned));
            Assert.Equal(original, File.ReadAllBytes(custom));
            Assert.Equal("preserved", File.ReadAllText(note));
        }
        finally { manager.CloseAll(); }

        static async Task WaitForAsync(Func<bool> ready)
        {
            for (int attempt = 0; attempt < 250 && !ready(); ++attempt) await Task.Delay(20);
            Assert.True(ready());
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
