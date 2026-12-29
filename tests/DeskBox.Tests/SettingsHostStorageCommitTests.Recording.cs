using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed partial class SettingsHostStorageCommitTests
{
    // Exercise the actual two entry points without starting clipboard capture.
    private void ResumeThenPause(SettingsService main)
    {
        using var history = new ClipboardHistoryService(new ClipboardStore(Path.Combine(_root, "clipboard")), main);
        using var widget = new ClipboardWidgetViewModel(
            new WidgetConfig { Id = "recording", WidgetKind = WidgetKind.Clipboard },
            history, main, new LocalizationService(main), uiDispatch: static action => action());
        Assert.True(widget.IsPaused);
        widget.ResumeMonitoring();
        Assert.False(widget.IsPaused);
        widget.TogglePause();
        Assert.True(widget.IsPaused);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("flushed")]
    [InlineData("closing")]
    public async Task AWidgetPauseSupersedesAnUndeliveredResumeEvenWithinOneDebounce(string phase)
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
        Editor(host).SetCustomWidgetExportRootPath(Export);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Assert.False(await host.FlushPendingSaveAsync());
        Assert.True(host.NeedsPreferenceConfirmation);

        ResumeThenPause(main);
        if (phase == "flushed") Assert.True(await main.FlushPendingSaveAsync());
        if (phase == "closing")
            Assert.True(await Task.Run(() => host.FlushPendingSaveAsync()));
        else
            Assert.True(await host.SaveCheckedAsync());
        Assert.True(await main.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.False(host.Settings.ClipboardRecordingEnabled);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.True(cold.Settings.ClipboardRecordingPinnedByUser);
        Assert.Equal(Export, cold.CommittedExportRoot);
        Assert.DoesNotContain("hostPreference", File.ReadAllText(Primary));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWidgetPauseAlsoSupersedesAResumeDraftedWhileAnotherSettingWaitsForAReply(bool delivered)
    {
        var main = await OpenMainAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        Assert.True(await main.SaveCheckedAsync());
        string pipe = Pipe;
        int requests = 0;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SettingsIpcServer.Start(pipe, async (_, payload, cancellation) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                sent.TrySetResult();
                await answer.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (!delivered) return (false, null, "not delivered");
            }
            return await SettingsIpcDispatch.SettingsCommitAsync(main, payload);
        });
        await using var client = await SettingsIpcClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
        var host = OpenHost(main, client);
        Editor(host).SetCustomWidgetExportRootPath(Export);
        var first = host.FlushPendingSaveAsync();
        Task<bool> closing;
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
            closing = host.FlushPendingSaveAsync();
            ResumeThenPause(main);
            Assert.True(await main.FlushPendingSaveAsync());
        }
        finally { answer.TrySetResult(); }

        // Neither the receipt nor a retry can establish which process made
        // the later choice. Keep the edit visible with a failed-save warning.
        Assert.False(await first);
        Assert.False(await closing);
        Assert.True(host.NeedsPreferenceConfirmation);
        Assert.NotNull(host.LastPersistenceFailure);
        Assert.True(host.Settings.ClipboardRecordingEnabled);
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        var cold = await OpenMainAsync();
        Assert.False(cold.Settings.ClipboardRecordingEnabled);
        Assert.False(cold.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.Equal(delivered ? Export : "", cold.CommittedExportRoot);

        // Reconcile the conflict without abandoning the other field.
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, false);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.False(host.NeedsPreferenceConfirmation);
        Assert.Null(host.LastPersistenceFailure);
        Assert.Equal(Export, (await OpenMainAsync()).CommittedExportRoot);

        // A new edit based on the acknowledged pause still works.
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        Assert.True(await host.FlushPendingSaveAsync());
        Assert.True((await OpenMainAsync()).Settings.ClipboardRecordingEnabled);
    }

    private sealed class InterleavedRecordingSink : ISettingsPersistenceSink
    {
        internal Action? AfterStaging { get; set; }

        public Task<bool> SaveAsync(SettingsService owner, SettingsPersistenceCommit commit)
        {
            if (commit.IsExternal) AfterStaging?.Invoke();
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task AWidgetPauseDuringAnAlreadyStagedHostSaveSurvivesPublication()
    {
        var sink = new InterleavedRecordingSink();
        var main = new SettingsService(Data, sink);
        await main.LoadAsync();
        ClipboardRecordingPolicy.SetRecordingByUser(main.Settings.Clipboard, false);
        var host = OpenHost(main);
        ClipboardRecordingPolicy.SetRecordingByUser(host.Settings.Clipboard, true);
        var body = host.BeginHostWrite().Body;
        bool interleaved = false;
        sink.AfterStaging = () =>
        {
            ResumeThenPause(main);
            interleaved = true;
        };
        await SettingsIpcDispatch.SettingsCommitAsync(main, "1\n" + body);
        Assert.True(interleaved);
        Assert.True(await main.FlushPendingSaveAsync());
        Assert.False(main.Settings.ClipboardRecordingEnabled);
        Assert.False(main.Settings.ClipboardStandaloneRecordingAllowed);
        Assert.True(main.Settings.ClipboardRecordingPinnedByUser);
    }
}
