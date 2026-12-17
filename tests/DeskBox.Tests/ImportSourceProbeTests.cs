using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class ImportSourceProbeTests
{
    [Fact]
    public void DelayedInput_CannotRetargetAnotherWidgetFolderOrMapping()
    {
        var target = new FileImportTarget("one", @"C:\box\sub", @"C:\box");
        Assert.True(target.Matches("one", @"C:\box\sub", @"C:\box"));
        Assert.False(target.Matches("two", @"C:\box\sub", @"C:\box"));
        Assert.False(target.Matches("one", @"C:\box\other", @"C:\box"));
        Assert.False(target.Matches("one", @"C:\box\sub", @"D:\box"));
    }

    [Fact]
    public void CutReceipts_RequireEveryOriginalExactlyOnceBeforeClearing()
    {
        string[] requested = ["a", "b"];
        Assert.False(FileImportPolicy.AllMoved(requested, ["a"]));
        Assert.False(FileImportPolicy.AllMoved(requested, ["a", "a"]));
        Assert.False(FileImportPolicy.AllMoved(requested, ["a", "c"]));
        Assert.False(FileImportPolicy.AllMoved([], []));
        Assert.True(FileImportPolicy.AllMoved(requested, ["B", "a"]));
    }

    [Fact]
    public void CanceledImport_DoesNotContinueDisplayChecks()
    {
        Assert.Throws<OperationCanceledException>(() =>
            FileImportPolicy.PartitionDisplayableImportPaths(["unavailable"], new CancellationToken(true)));
    }

    [Fact]
    public async Task StalledFirstWave_DoesNotDiscardUnprobedHealthyTail()
    {
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        int exited = 0;
        int poolReaders = 0;
        var checks = new ImportSourceProbe(path =>
        {
            if (Path.GetFileName(path).StartsWith("slow", StringComparison.Ordinal))
            {
                if (Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref poolReaders);
                if (Interlocked.Increment(ref entered) == 4) blocked.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
                if (Interlocked.Increment(ref exited) == 4) finished.TrySetResult();
            }
            return ImportSourceStatus.Available;
        }, timeoutMs: 800);

        try
        {
            var pending = checks.SelectAsync(["slow1", "slow2", "slow3", "slow4", "ready"], default);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(0, Volatile.Read(ref poolReaders));
            var selection = await pending.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal("ready", Assert.Single(selection.Files).DisplayName);
            Assert.Equal(4, selection.SkippedCount);
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, Volatile.Read(ref entered));
        }
    }

    [Fact]
    public async Task RealPaths_KeepFilesAndDirectoriesAndReportMissingAndInvalid()
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-probe-");
        try
        {
            string file = Path.Combine(root.FullName, "one.txt");
            File.WriteAllText(file, "ok");
            var selection = await ImportSourceProbe.Shared.SelectAsync(
                [file, root.FullName, file.ToUpperInvariant(), file + ".missing", "\0bad"], default);
            Assert.Equal(new[] { file, root.FullName }, selection.Files.Select(x => x.Path));
            Assert.Equal(2, selection.SkippedCount);
            Assert.All(selection.Files, x => Assert.False(x.ForceManagedCopy));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SlowSource_DoesNotBlockCallerOrReorderItems()
    {
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var checks = new ImportSourceProbe(path =>
        {
            Interlocked.Increment(ref calls);
            if (Path.GetFileName(path) == "a")
            {
                slow.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            return Path.GetFileName(path) == "b" ? ImportSourceStatus.Denied : ImportSourceStatus.Available;
        });
        var pending = checks.SelectAsync(["a", "b", "c", "A"], default);
        try
        {
            await slow.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
        }
        finally { release.Set(); }
        var result = await pending;
        Assert.Equal(3, calls);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(new[] { "a", "c" }, result.Files.Select(x => x.DisplayName));
    }

    [Fact]
    public async Task CancelWhileBlocked_NeverReturnsAPartialTransferPlan()
    {
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = new ImportSourceProbe(_ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            finished.TrySetResult();
            return ImportSourceStatus.Available;
        });
        var pending = checks.SelectAsync(["slow"], cancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StalledRead_ReturnsOnlyFinishedPathsAndCannotChangeTheResultLater()
    {
        using var release = new ManualResetEventSlim();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = new ImportSourceProbe(path =>
        {
            if (Path.GetFileName(path) == "slow")
            {
                release.Wait(TimeSpan.FromSeconds(10));
                finished.TrySetResult();
            }
            return ImportSourceStatus.Available;
        }, timeoutMs: 500);
        ImportSourceSelection result;
        try
        {
            result = await checks.SelectAsync(["slow", "ready"], default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, result.SkippedCount);
            Assert.Equal("ready", Assert.Single(result.Files).DisplayName);
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(result.Files);
    }

    [Fact]
    public async Task Timeout_RetrySharesWorkerAndOtherRequestsRespectLimit()
    {
        var checks = new BoundedPathProbe<bool>(capacity: 1);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        bool Read()
        {
            Interlocked.Increment(ref calls);
            return release.Wait(TimeSpan.FromSeconds(10));
        }
        Task<bool> joined;
        try
        {
            Assert.False(await checks.RunAsync("one", Read, false, 0));
            Assert.False(await checks.RunAsync("two", Read, false, 0));
            joined = checks.RunAsync("ONE", Read, false, 5000);
        }
        finally { release.Set(); }
        Assert.True(await joined);
        Assert.Equal(1, calls);
    }
}
