using System.Runtime.InteropServices;

namespace DeskBox.Tests;

public sealed class ClipboardRecoveryTests
{
    private static COMException Busy() => new("private test data", unchecked((int)0x800401D0));

    [Fact]
    public void NativeAndWinRtRequestsShareTheSameOrderAndSequence()
    {
        var file = ClipboardAccess.BeginWrite();
        var text = ClipboardAccess.BeginWrite();
        Assert.False(file.IsCurrentFor(file.Sequence));
        Assert.True(text.IsCurrentFor(text.Sequence));
        Assert.False(text.IsCurrentFor(unchecked(text.Sequence + 1)));
        var image = ClipboardAccess.BeginWrite();
        Assert.False(text.IsCurrentFor(text.Sequence));
        Assert.True(image.IsCurrentFor(image.Sequence));
    }

    [Fact]
    public void InstallerReceiptPreservesShutdownOwnershipAcrossSettingsIpc()
    {
        var info = Services.SettingsIpcJsonContext.Default.AppUpdateInstallResult;
        var receipt = Models.AppUpdateInstallResult.Started(shutdownScheduled: true);
        Assert.True(Services.SettingsIpcPayload.Decode(
            Services.SettingsIpcPayload.Encode(receipt, info), info)!.ShutdownScheduled);
        Assert.False(Models.AppUpdateInstallResult.Started().ShutdownScheduled);
    }

    [Fact]
    public async Task DetachedInstallerRequiresExplicitCommitFromTheMainProcess()
    {
        var id = Guid.NewGuid().ToString("N");
        string prefix = @"Local\DeskBox.Install." + id;
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready");
        using var proceed = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".proceed");
        var parsed = DeskBox.Updater.Program.UpdateOptions.Parse(["--handoff", id, "--silent"]);
        Assert.Equal(id, parsed.Handoff);
        Assert.True(parsed.Silent);
        var task = Task.Run(() => DeskBox.Updater.Program.ConfirmHandoff(id));
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.False(task.IsCompleted);
        proceed.Set();
        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(DeskBox.Updater.Program.ConfirmHandoff(Guid.NewGuid().ToString("N")));
        Assert.False(DeskBox.Updater.Program.ConfirmHandoff(""));
        Assert.Null(DeskBox.Updater.Program.UpdateOptions.Parse(["--silent"]).Handoff);
    }

    [Fact]
    public async Task BusyWriteRetriesUntilCommittedAndFlushNeverReplaysIt()
    {
        int calls = 0, flushes = 0;
        bool result = await ClipboardAccess.TryWriteCoreAsync(
            () => { if (++calls <= 2) throw Busy(); },
            () => { flushes++; throw Busy(); }, () => true, [1, 1, 1, 1], default);
        Assert.True(result);
        Assert.Equal(3, calls);
        Assert.Equal(1, flushes);
    }

    [Theory]
    [InlineData(true, true, 4)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    public async Task FailedWriteStopsAtLimitOrOnReplacementOrOtherError(bool busy, bool current, int expected)
    {
        int attempts = 0, flushes = 0;
        Assert.False(await ClipboardAccess.TryWriteCoreAsync(() =>
        {
            attempts++;
            if (busy) throw Busy();
            throw new COMException("Other failure", unchecked((int)0x80004005));
        }, () => flushes++, () => current || attempts == 0, [1, 1, 1], default));
        Assert.Equal(expected, attempts);
        Assert.Equal(0, flushes);
    }

    [Fact]
    public async Task CancellationDuringDelayDoesNotCommitAStaleCopy()
    {
        using var cts = new CancellationTokenSource();
        int attempts = 0;
        Task<bool> copy = ClipboardAccess.TryWriteCoreAsync(
            () => { attempts++; throw Busy(); }, null, () => true, [10000], cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void FailedLazyFormatEnumerationCannotEscapeIntoPasteEvent()
    {
        Assert.False(ClipboardAccess.Inspect<bool>(() => throw Busy(), false));
        Assert.False(ClipboardAccess.Inspect<bool>(() => throw new COMException("formats", unchecked((int)0x8007000E)), false));
        Assert.True(ClipboardAccess.Inspect(() => true, false));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, false)]
    [InlineData(unchecked((int)0xC000013A), false)]
    [InlineData(unchecked((int)0xC000027B), true)]
    [InlineData(unchecked((int)0xC000027C), true)]
    [InlineData(unchecked((int)0xC0000005), true)]
    [InlineData(unchecked((int)0xC0000409), true)]
    [InlineData(unchecked((int)0x800401D0), true)]
    public void OnlyFatalExitStatusesAreRestartable(int code, bool expected)
    {
        Assert.Equal(expected, CrashRecovery.IsCrash(code));
        Assert.Equal(expected, DeskBox.UpdaterPlatform.CrashRecovery.IsCrash(code));
    }

    [Fact]
    public void TwoRestartsInAnyFiveMinutesThenManualRecovery()
    {
        string first = Assert.IsType<string>(CrashRecovery.NextChain(0, 0, 1000));
        Assert.Equal((0L, 1000L), CrashRecovery.ParseChain(["--startup", first]));
        string second = Assert.IsType<string>(CrashRecovery.NextChain(0, 1000, 5000));
        Assert.Equal((1000L, 5000L), CrashRecovery.ParseChain([second]));
        Assert.Null(CrashRecovery.NextChain(1000, 5000, 300999));
        string third = Assert.IsType<string>(CrashRecovery.NextChain(1000, 5000, 301000));
        Assert.Equal((5000L, 301000L), CrashRecovery.ParseChain([third]));
        Assert.Equal((0L, 0L), CrashRecovery.ParseChain(["--recovery-chain=malformed"]));
        Assert.Equal((0L, 0L), CrashRecovery.ParseChain([]));
    }

    [Fact]
    public void InvalidWatchCommandCannotFallThroughToStartingTheAppOrInstaller()
    {
        Assert.False(CrashRecovery.TryWatch(["--settings"], out _));
        Assert.True(CrashRecovery.TryWatch([CrashRecovery.WatchArgument, "invalid"], out int code));
        Assert.NotEqual(0, code);
        Assert.True(DeskBox.UpdaterPlatform.CrashRecovery.TryWatch(
            [CrashRecovery.WatchArgument, "0", "0", Guid.NewGuid().ToString("N")], out code));
        Assert.NotEqual(0, code);
    }
}
